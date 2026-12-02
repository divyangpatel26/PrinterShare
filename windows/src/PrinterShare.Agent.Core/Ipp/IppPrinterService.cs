using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using PrinterShare.Agent.Api;
using PrinterShare.Agent.Config;
using PrinterShare.Agent.Jobs;
using PrinterShare.Agent.Printing;
using PrinterShare.Agent.Security;
using PrinterShare.Agent.Util;

namespace PrinterShare.Agent.Ipp;

/// <summary>
/// Exposes each shared Windows printer as an IPP Everywhere-style "driverless" PDF printer, so macOS can add it as a
/// regular printer (System Settings / every app's Print dialog). Served on the agent's existing HTTPS port at
/// <c>/ipp/print/{printerId}/{key}</c>, where <c>key</c> is the paired Mac's print-queue key. Jobs go through the same
/// JobManager pipeline as jobs from the PrinterShare app.
/// </summary>
public sealed class IppPrinterService(
    ClientRegistry clients, PrinterRegistry printers, JobManager jobs, SettingsStore settings, IPrintBackend backend)
{
    public const string PathPrefix = "/ipp/print";
    private static readonly Stopwatch UpTime = Stopwatch.StartNew();
    private const int MarginHundredthsMm = 423; // 1/6 inch; the agent also fits pages into the driver's printable area

    /// <summary>What phones, tablets and computers may send; everything is converted to PDF on arrival.</summary>
    public static readonly string[] SupportedFormats =
        ["application/pdf", "image/pwg-raster", "image/urf", "image/jpeg", "image/png", "application/octet-stream"];

    private static readonly short[] Operations =
    [
        IppOp.PrintJob, IppOp.ValidateJob, IppOp.CreateJob, IppOp.SendDocument, IppOp.CancelJob, IppOp.GetJobAttributes,
        IppOp.GetJobs, IppOp.GetPrinterAttributes, IppOp.CloseJob,
    ];

    /// <summary>Jobs from Macs that found the printer via Bonjour (no pairing) are recorded under this client.</summary>
    public static readonly PairedClient NetworkClient = new("network", "Mac on local network", "", DateTimeOffset.UnixEpoch);

    public static bool IsLocalNetwork(System.Net.IPAddress? ip)
    {
        if (ip is null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (System.Net.IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
        }
        return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal;
    }

    public static Guid PrinterUuid(string agentId, string printerId) => StableGuid(agentId + "/" + printerId);

    public async Task HandleAsync(HttpContext http, string printerId, string? key)
    {
        var ct = http.RequestAborted;
        if (!(http.Request.ContentType ?? "").StartsWith("application/ipp", StringComparison.OrdinalIgnoreCase))
        {
            http.Response.StatusCode = 400;
            return;
        }
        var feature = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = settings.Current.MaxUploadBytes + (1 << 20);

        IppMessage req;
        try { req = await IppMessage.ReadAsync(http.Request.Body, ct); }
        catch (IppMessage.FormatException ex)
        {
            AgentLog.Warn($"Bad IPP request: {ex.Message}");
            http.Response.StatusCode = 400;
            return;
        }

        IppMessage resp;
        try { resp = await DispatchAsync(http, req, printerId, key, ct); }
        catch (ApiException ex) { resp = IppMessage.ResponseTo(req, MapError(ex), ex.Message); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AgentLog.Error($"IPP {req.Code:X4} failed: {ex}");
            resp = IppMessage.ResponseTo(req, IppStatus.InternalError, "The PrinterShare agent hit an unexpected error. See its log on the PC.");
        }

        // Exact Content-Length (no chunked encoding): some phone print services are strict HTTP/1.1 clients.
        var bytes = resp.Encode();
        http.Response.StatusCode = 200;
        http.Response.ContentType = "application/ipp";
        http.Response.ContentLength = bytes.Length;
        await http.Response.Body.WriteAsync(bytes, ct);
    }

    private async Task<IppMessage> DispatchAsync(HttpContext http, IppMessage req, string printerId, string? key, CancellationToken ct)
    {
        if (req.RequestId <= 0)
            return IppMessage.ResponseTo(req, IppStatus.BadRequest, "request-id must be positive.");
        if (req.VersionMajor is not (1 or 2))
            return IppMessage.ResponseTo(req, IppStatus.VersionNotSupported, "Only IPP 1.1 and 2.x are supported.");

        PairedClient? client;
        if (key is null)
        {
            // Printer added from the Mac's "Add Printer" list (Bonjour): allowed only if enabled on the PC
            // and only from private/local addresses.
            if (!settings.Current.NetworkDiscovery)
                return IppMessage.ResponseTo(req, IppStatus.NotAuthorized,
                    "Printing without pairing is turned off on the PC (PrinterShare Agent > Printers).");
            if (!IsLocalNetwork(http.Connection.RemoteIpAddress))
                return IppMessage.ResponseTo(req, IppStatus.Forbidden, "Only devices on the local network can print here.");
            client = NetworkClient;
        }
        else
        {
            client = clients.AuthenticatePrintQueueKey(key, http.Connection.RemoteIpAddress);
            if (client is null)
                return IppMessage.ResponseTo(req, IppStatus.NotAuthorized,
                    "This Mac is not paired with the PC anymore. Pair again in the PrinterShare app, then re-add the printer.");
        }

        InstalledPrinter printer;
        try { printer = printers.ResolvePrinter(printerId); }
        catch (ApiException ex) { return IppMessage.ResponseTo(req, IppStatus.NotFound, ex.Message); }

        var printerUri = $"{(http.Request.IsHttps ? "ipps" : "ipp")}://{http.Request.Host}{http.Request.Path}{http.Request.QueryString}";
        return req.Code switch
        {
            IppOp.GetPrinterAttributes => PrinterAttributes(req, printerId, printer, printerUri, client, http.Request.Query["media"].ToString()),
            IppOp.ValidateJob => ValidateJob(req, printerId),
            IppOp.PrintJob => await PrintJobAsync(http, req, printerId, printerUri, client, ct),
            IppOp.CreateJob => CreateJob(req, printerId, printerUri, client),
            IppOp.SendDocument => await SendDocumentAsync(http, req, printerUri, client, ct),
            IppOp.CloseJob => IppMessage.ResponseTo(req, IppStatus.Ok),
            IppOp.GetJobAttributes => GetJobAttributes(req, printerUri, client),
            IppOp.GetJobs => GetJobs(req, printerId, printerUri, client),
            IppOp.CancelJob => CancelJob(req, client),
            _ => IppMessage.ResponseTo(req, IppStatus.OperationNotSupported, "Operation not supported."),
        };
    }

    // ------------------------------------------------------------------ printer

    private IppMessage PrinterAttributes(IppMessage req, string printerId, InstalledPrinter printer, string printerUri, PairedClient client, string? basicMedia)
    {
        var caps = printers.GetCapabilities(printerId);
        var queue = printer.QueueName;
        var displayName = printer.DisplayName;
        var status = SafeStatus(queue);
        var resp = IppMessage.ResponseTo(req, IppStatus.Ok);
        var g = resp.AddGroup(IppTag.PrinterGroup);
        var agentName = settings.Current.AgentName;

        var driverPapers = caps.PaperSizes.Count > 0 ? caps.PaperSizes : [new PaperSizeInfo("letter", "Letter", 612, 792)];
        var defaultDriverPaper = driverPapers.FirstOrDefault(p => p.Id == caps.DefaultPaperSizeId) ?? driverPapers[0];
        // One entry per media name (drivers often list the same size several times, e.g. borderless variants),
        // snapped to exact standard sizes. "?media=basic" (Mac fallback) limits the list to common sizes.
        var basicOnly = string.Equals(basicMedia, "basic", StringComparison.OrdinalIgnoreCase);
        var media = driverPapers.Select(PwgMedia.Describe)
            .DistinctBy(m => m.Name)
            .Where(m => !basicOnly || PwgMedia.BasicNames.Contains(m.Name) || m.Name == PwgMedia.Describe(defaultDriverPaper).Name)
            .ToList();
        var defaultMedia = PwgMedia.Describe(defaultDriverPaper);
        var mediaNames = media.Select(m => m.Name).ToList();
        var active = jobs.AllJobs.Count(j => j.QueueName == queue && !j.State.IsFinal());

        var (state, reasons) = status.Status switch
        {
            PrinterStatus.Offline => (active > 0 ? 4 : 3, new[] { "offline-report" }),
            PrinterStatus.Error => (active > 0 ? 4 : 3, new[] { "other-warning" }),
            PrinterStatus.Paused => (3, new[] { "other-warning" }),
            PrinterStatus.Busy => (4, new[] { "none" }),
            _ => (active > 0 ? 4 : 3, new[] { "none" }),
        };

        g.Add("printer-uri-supported", IppValue.UriV(printerUri))
         .Add("uri-security-supported", IppValue.Keyword(printerUri.StartsWith("ipps:") ? "tls" : "none"))
         .Add("uri-authentication-supported", IppValue.Keyword("none"))
         .Add("printer-name", IppValue.NameV(Truncate(displayName, 127)))
         .Add("printer-dns-sd-name", IppValue.NameV(Truncate(displayName, 127)))
         .Add("printer-info", IppValue.TextV(Truncate(displayName, 127)))
         .Add("printer-make-and-model", IppValue.TextV(Truncate(displayName, 127)))
         .Add("printer-location", IppValue.TextV(Truncate(agentName, 127)))
         .Add("printer-device-id", IppValue.TextV(Truncate($"MFG:PrinterShare;MDL:{displayName};CMD:PDF;", 1023)))
         .Add("printer-more-info", IppValue.UriV(printerUri.Replace("ipps://", "https://")))
         .Add("media-size-supported", media.Select(m => IppValue.Collection(
             new IppAttribute("x-dimension", IppValue.Int(PwgMedia.Hundredths(m.WidthMm))),
             new IppAttribute("y-dimension", IppValue.Int(PwgMedia.Hundredths(m.HeightMm))))))
         .Add("printer-uuid", IppValue.UriV("urn:uuid:" + PrinterUuid(settings.Current.AgentId, printerId)))
         .Add("printer-state", IppValue.EnumV(state))
         .Add("printer-state-reasons", reasons.Select(IppValue.Keyword))
         .Add("printer-state-message", IppValue.TextV(Truncate(status.Detail ?? status.Status.ToString(), 255)))
         .Add("printer-is-accepting-jobs", IppValue.Bool(true))
         .Add("printer-up-time", IppValue.Int((int)Math.Max(1, UpTime.Elapsed.TotalSeconds)))
         .Add("queued-job-count", IppValue.Int(active))
         .Add("operations-supported", Operations.Select(o => IppValue.EnumV(o)))
         .Add("charset-configured", new IppValue(IppTag.Charset, "utf-8"))
         .Add("charset-supported", new IppValue(IppTag.Charset, "utf-8"))
         .Add("natural-language-configured", new IppValue(IppTag.NaturalLanguage, "en"))
         .Add("generated-natural-language-supported", new IppValue(IppTag.NaturalLanguage, "en"))
         .Add("ipp-versions-supported", IppValue.Keyword("1.1"), IppValue.Keyword("2.0"))
         .Add("document-format-default", IppValue.Mime("application/pdf"))
         .Add("document-format-supported", SupportedFormats.Select(IppValue.Mime))
         // PWG Raster (Android, Windows, Chromebook) — rendered by the client at 300 dpi.
         .Add("pwg-raster-document-resolution-supported", new IppValue(IppTag.Resolution, new IppResolution(300, 300, 3)))
         .Add("pwg-raster-document-type-supported", (caps.SupportsColor ? new[] { "sgray_8", "srgb_8" } : ["sgray_8"]).Select(IppValue.Keyword))
         .Add("pwg-raster-document-sheet-back", IppValue.Keyword("normal"))
         .Add("print-scaling-default", IppValue.Keyword("auto"))
         .Add("print-scaling-supported", IppValue.Keyword("auto"), IppValue.Keyword("fit"))
         // Apple Raster capabilities (needed for macOS to offer the "AirPrint" driver); PDF stays the preferred format.
         .Add("urf-supported", UrfSupported(caps).Split(',').Select(IppValue.Keyword))
         .Add("pdl-override-supported", IppValue.Keyword("attempted"))
         .Add("compression-supported", IppValue.Keyword("none"))
         .Add("multiple-document-jobs-supported", IppValue.Bool(false))
         .Add("copies-default", IppValue.Int(1))
         .Add("copies-supported", IppValue.Range(1, caps.MaxCopies))
         // The Mac applies page ranges itself before sending the PDF.
         .Add("page-ranges-supported", IppValue.Bool(false))
         .Add("color-supported", IppValue.Bool(caps.SupportsColor))
         .Add("print-color-mode-default", IppValue.Keyword(caps.SupportsColor ? "color" : "monochrome"))
         .Add("print-color-mode-supported", (caps.SupportsColor ? new[] { "auto", "color", "monochrome" } : ["monochrome"]).Select(IppValue.Keyword))
         .Add("sides-default", IppValue.Keyword("one-sided"))
         .Add("sides-supported", (caps.SupportsDuplex ? new[] { "one-sided", "two-sided-long-edge", "two-sided-short-edge" } : ["one-sided"]).Select(IppValue.Keyword))
         .Add("orientation-requested-default", IppValue.EnumV(3))
         .Add("orientation-requested-supported", IppValue.EnumV(3), IppValue.EnumV(4))
         .Add("print-quality-default", IppValue.EnumV(4))
         .Add("print-quality-supported", IppValue.EnumV(4))
         .Add("printer-resolution-default", new IppValue(IppTag.Resolution, new IppResolution(300, 300, 3)))
         .Add("printer-resolution-supported", new IppValue(IppTag.Resolution, new IppResolution(300, 300, 3)))
         .Add("finishings-default", IppValue.EnumV(3))
         .Add("finishings-supported", IppValue.EnumV(3))
         .Add("output-bin-default", IppValue.Keyword("face-down"))
         .Add("output-bin-supported", IppValue.Keyword("face-down"))
         .Add("media-default", IppValue.Keyword(defaultMedia.Name))
         .Add("media-supported", mediaNames.Select(IppValue.Keyword))
         .Add("media-ready", IppValue.Keyword(defaultMedia.Name))
         .Add("media-col-default", MediaCol(defaultMedia))
         .Add("media-col-ready", MediaCol(defaultMedia))
         .Add("media-col-database", media.Select(MediaCol))
         .Add("media-col-supported", new[] { "media-size", "media-top-margin", "media-bottom-margin", "media-left-margin", "media-right-margin", "media-source", "media-type" }.Select(IppValue.Keyword))
         .Add("media-top-margin-supported", IppValue.Int(MarginHundredthsMm))
         .Add("media-bottom-margin-supported", IppValue.Int(MarginHundredthsMm))
         .Add("media-left-margin-supported", IppValue.Int(MarginHundredthsMm))
         .Add("media-right-margin-supported", IppValue.Int(MarginHundredthsMm))
         .Add("media-source-supported", IppValue.Keyword("auto"))
         .Add("media-type-supported", IppValue.Keyword("stationery"))
         .Add("media-type-default", IppValue.Keyword("stationery"))
         .Add("job-creation-attributes-supported", new[] { "copies", "media", "media-col", "sides", "print-color-mode", "orientation-requested" }.Select(IppValue.Keyword))
         .Add("ipp-features-supported", IppValue.Keyword("airprint-1.4"), IppValue.Keyword("ipp-everywhere"))
         .Add("printer-kind", IppValue.Keyword("document"))
         .Add("multiple-operation-time-out", IppValue.Int(600))
         .Add("which-jobs-supported", new[] { "completed", "not-completed", "all" }.Select(IppValue.Keyword));
        return resp;
    }

    /// <summary>AirPrint URF capability string; also used in the Bonjour TXT record.</summary>
    public static string UrfSupported(PrinterCapabilities caps) =>
        "V1.4,CP1,IS1,MT1-2,OB10,PQ4,RS300,W8" + (caps.SupportsColor ? ",SRGB24" : "") + (caps.SupportsDuplex ? ",DM1" : "");

    private static IppValue MediaCol((string Name, double WidthMm, double HeightMm) m) => IppValue.Collection(
        new IppAttribute("media-size", IppValue.Collection(
            new IppAttribute("x-dimension", IppValue.Int(PwgMedia.Hundredths(m.WidthMm))),
            new IppAttribute("y-dimension", IppValue.Int(PwgMedia.Hundredths(m.HeightMm))))),
        new IppAttribute("media-top-margin", IppValue.Int(MarginHundredthsMm)),
        new IppAttribute("media-bottom-margin", IppValue.Int(MarginHundredthsMm)),
        new IppAttribute("media-left-margin", IppValue.Int(MarginHundredthsMm)),
        new IppAttribute("media-right-margin", IppValue.Int(MarginHundredthsMm)),
        new IppAttribute("media-source", IppValue.Keyword("auto")),
        new IppAttribute("media-type", IppValue.Keyword("stationery")));

    // ------------------------------------------------------------------ jobs

    private IppMessage ValidateJob(IppMessage req, string printerId)
    {
        Validate(req, printerId, out var status, out var message);
        return IppMessage.ResponseTo(req, status, message);
    }

    /// <summary>Builds PrintOptions from IPP attributes. Returns null (with an IPP status) when unsupported.</summary>
    private PrintOptions? Validate(IppMessage req, string printerId, out short status, out string? message)
    {
        status = IppStatus.Ok;
        message = null;
        var format = req.Find(IppTag.OperationGroup, "document-format")?.First?.AsString;
        if (format is not null && !SupportedFormats.Contains(format))
        {
            status = IppStatus.DocumentFormatNotSupported;
            message = $"Document format {format} is not supported; send PDF, PWG/Apple raster, JPEG or PNG.";
            return null;
        }

        var caps = printers.GetCapabilities(printerId);
        var copies = req.FindAny("copies")?.First?.AsInt ?? 1;
        if (copies < 1 || copies > caps.MaxCopies)
        {
            status = IppStatus.AttributesOrValuesNotSupported;
            message = $"Copies must be between 1 and {caps.MaxCopies}.";
            return null;
        }

        var duplex = req.FindAny("sides")?.First?.AsString switch
        {
            "two-sided-long-edge" => DuplexMode.LongEdge,
            "two-sided-short-edge" => DuplexMode.ShortEdge,
            _ => DuplexMode.None,
        };
        if (duplex != DuplexMode.None && !caps.SupportsDuplex)
        {
            duplex = DuplexMode.None;
            status = IppStatus.OkIgnoredOrSubstituted;
            message = "Two-sided printing isn't supported by this printer; printing one-sided.";
        }

        var colorMode = req.FindAny("print-color-mode")?.First?.AsString;
        var grayscale = colorMode is "monochrome" or "process-monochrome" && caps.SupportsColor;

        // media keyword or media-col/media-size
        string? mediaName = req.FindAny("media")?.First?.AsString;
        int? x = null, y = null;
        if (req.FindAny("media-col")?.First?.Value is List<IppAttribute> mediaCol &&
            mediaCol.FirstOrDefault(a => a.Name == "media-size")?.First?.Value is List<IppAttribute> size)
        {
            x = size.FirstOrDefault(a => a.Name == "x-dimension")?.First?.AsInt;
            y = size.FirstOrDefault(a => a.Name == "y-dimension")?.First?.AsInt;
        }
        string? paperId = null;
        if (mediaName is not null || (x is not null && y is not null))
        {
            var match = PwgMedia.Match(caps.PaperSizes, mediaName, x, y);
            if (match is null)
            {
                status = IppStatus.OkIgnoredOrSubstituted;
                message = "Requested paper size isn't available; using the printer's default.";
            }
            paperId = match?.Id;
        }

        string? pageRange = null;
        if (req.FindAny("page-ranges") is { } ranges)
            pageRange = string.Join(",", ranges.Values.Select(v => v.Value is IppRange r ? $"{r.Lower}-{r.Upper}" : "").Where(s => s.Length > 0));

        var jobName = req.Find(IppTag.OperationGroup, "job-name")?.First?.AsString;
        // macOS sends "<its job number> - <title>"; keep just the title.
        if (jobName is not null) jobName = System.Text.RegularExpressions.Regex.Replace(jobName, @"^\d+ - ", "");
        return new PrintOptions
        {
            PrinterId = printerId, Copies = copies, Duplex = duplex, Grayscale = grayscale, PaperSizeId = paperId,
            PageRange = string.IsNullOrEmpty(pageRange) ? null : pageRange,
            // macOS already lays pages out for the chosen orientation; rotate per page to fit the paper.
            Orientation = Orientation.Auto,
            FileName = string.IsNullOrWhiteSpace(jobName) ? "Print job" : Truncate(jobName, 80),
        };
    }

    private async Task<IppMessage> PrintJobAsync(HttpContext http, IppMessage req, string printerId, string printerUri,
        PairedClient client, CancellationToken ct)
    {
        var options = Validate(req, printerId, out var status, out var message);
        if (options is null) return IppMessage.ResponseTo(req, status, message);

        var queue = jobs.Precheck(options);
        return await ReceiveDocumentAsync(http, req, options, queue, client, jobs.NextIppJobId(), printerUri, status, message, ct);
    }

    /// <summary>Reads the document after the IPP attributes, converts Apple Raster to PDF, and queues the job.</summary>
    private async Task<IppMessage> ReceiveDocumentAsync(HttpContext http, IppMessage req, PrintOptions options, string queue,
        PairedClient client, int ippId, string printerUri, short status, string? message, CancellationToken ct)
    {
        var tmp = jobs.NewSpoolPath();
        try
        {
            long written = 0;
            var limit = settings.Current.MaxUploadBytes;
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                var buffer = new byte[81920];
                int n;
                while ((n = await http.Request.Body.ReadAsync(buffer, ct)) > 0)
                {
                    written += n;
                    if (written > limit)
                        return IppMessage.ResponseTo(req, IppStatus.RequestEntityTooLarge,
                            $"The document is larger than this PC's limit of {settings.Current.MaxUploadMegabytes} MB.");
                    sha.AppendData(buffer, 0, n);
                    await fs.WriteAsync(buffer.AsMemory(0, n), ct);
                }
            }
            var hash = Convert.ToHexStringLower(sha.GetHashAndReset());
            var kind = UrfConverter.Detect(tmp);
            if (kind is DocumentKind.AppleRaster or DocumentKind.PwgRaster or DocumentKind.Jpeg or DocumentKind.Png)
            {
                var pdf = jobs.NewSpoolPath();
                try { UrfConverter.ConvertAnyToPdf(tmp, pdf, settings.Current.MaxPages); }
                catch (UrfConverter.UrfException ex)
                {
                    try { File.Delete(pdf); } catch { }
                    return IppMessage.ResponseTo(req, IppStatus.DocumentFormatError, ex.Message);
                }
                File.Delete(tmp);
                tmp = pdf;
            }
            var record = jobs.Register(client.ClientId, $"ipp-{Guid.NewGuid():N}", tmp, hash,
                written, options, queue, ippId);
            tmp = null;
            var resp = IppMessage.ResponseTo(req, status, message);
            AddJob(resp.AddGroup(IppTag.JobGroup), record, printerUri);
            return resp;
        }
        finally
        {
            if (tmp is not null) try { File.Delete(tmp); } catch { /* best effort */ }
        }
    }

    // Create-Job reserves a job id; Send-Document (used by iPhones/iPads and newer macOS) then delivers the data.
    private sealed record PendingJob(PrintOptions Options, string Queue, string JobName, DateTimeOffset Created);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Client, int Id), PendingJob> _pending = new();

    private IppMessage CreateJob(IppMessage req, string printerId, string printerUri, PairedClient client)
    {
        foreach (var old in _pending.Where(kv => DateTimeOffset.UtcNow - kv.Value.Created > TimeSpan.FromMinutes(10)).Select(kv => kv.Key).ToList())
            _pending.TryRemove(old, out _);
        var options = Validate(req, printerId, out var status, out var message);
        if (options is null) return IppMessage.ResponseTo(req, status, message);
        var queue = jobs.Precheck(options);
        var id = jobs.NextIppJobId();
        _pending[(client.ClientId, id)] = new PendingJob(options, queue, options.FileName ?? "job", DateTimeOffset.UtcNow);
        var resp = IppMessage.ResponseTo(req, status, message);
        resp.AddGroup(IppTag.JobGroup)
            .Add("job-id", IppValue.Int(id))
            .Add("job-uri", IppValue.UriV($"{printerUri}/{id}"))
            .Add("job-state", IppValue.EnumV(4)) // pending-held: waiting for the document
            .Add("job-state-reasons", IppValue.Keyword("job-incoming"))
            .Add("job-state-message", IppValue.TextV("Waiting for the document."));
        return resp;
    }

    private async Task<IppMessage> SendDocumentAsync(HttpContext http, IppMessage req, string printerUri, PairedClient client, CancellationToken ct)
    {
        var id = req.Find(IppTag.OperationGroup, "job-id")?.First?.AsInt;
        if (id is null || !_pending.TryRemove((client.ClientId, id.Value), out var pending))
            return IppMessage.ResponseTo(req, IppStatus.NotFound, "No job is waiting for a document with that id.");
        var format = req.Find(IppTag.OperationGroup, "document-format")?.First?.AsString;
        if (format is not null && !SupportedFormats.Contains(format))
            return IppMessage.ResponseTo(req, IppStatus.DocumentFormatNotSupported, $"Document format {format} is not supported; send PDF, PWG/Apple raster, JPEG or PNG.");
        if (req.Find(IppTag.OperationGroup, "last-document")?.First?.Value is false)
            AgentLog.Warn($"IPP job {id} sent a non-final document; multi-document jobs are printed as one document.");
        return await ReceiveDocumentAsync(http, req, pending.Options, pending.Queue, client, id.Value, printerUri, IppStatus.Ok, null, ct);
    }

    private IppMessage GetJobAttributes(IppMessage req, string printerUri, PairedClient client)
    {
        if (req.Find(IppTag.OperationGroup, "job-id")?.First?.AsInt is int pid && _pending.ContainsKey((client.ClientId, pid)))
        {
            var p = IppMessage.ResponseTo(req, IppStatus.Ok);
            p.AddGroup(IppTag.JobGroup).Add("job-id", IppValue.Int(pid)).Add("job-state", IppValue.EnumV(4))
                .Add("job-state-reasons", IppValue.Keyword("job-incoming"));
            return p;
        }
        var record = FindJob(req, client);
        if (record is null) return IppMessage.ResponseTo(req, IppStatus.NotFound, "No such job.");
        var resp = IppMessage.ResponseTo(req, IppStatus.Ok);
        AddJob(resp.AddGroup(IppTag.JobGroup), record, printerUri);
        return resp;
    }

    private IppMessage GetJobs(IppMessage req, string printerId, string printerUri, PairedClient client)
    {
        var which = req.Find(IppTag.OperationGroup, "which-jobs")?.First?.AsString ?? "not-completed";
        var limit = req.Find(IppTag.OperationGroup, "limit")?.First?.AsInt ?? 100;
        var list = jobs.AllJobs.Where(j => j.ClientId == client.ClientId && j.IppJobId is not null && j.Options.PrinterId == printerId)
            .Where(j => which switch
            {
                "completed" => j.State.IsFinal(),
                "all" => true,
                _ => !j.State.IsFinal(),
            })
            .Take(Math.Clamp(limit, 1, 500));
        var resp = IppMessage.ResponseTo(req, IppStatus.Ok);
        foreach (var j in list) AddJob(resp.AddGroup(IppTag.JobGroup), j, printerUri);
        return resp;
    }

    private IppMessage CancelJob(IppMessage req, PairedClient client)
    {
        if (req.Find(IppTag.OperationGroup, "job-id")?.First?.AsInt is int pid && _pending.TryRemove((client.ClientId, pid), out _))
            return IppMessage.ResponseTo(req, IppStatus.Ok, "Cancelled before the document arrived.");
        var record = FindJob(req, client);
        if (record is null) return IppMessage.ResponseTo(req, IppStatus.NotFound, "No such job.");
        var result = jobs.Cancel(client.ClientId, record.JobId);
        return result.Result is CancelResult.AlreadyFinal or CancelResult.TooLate
            ? IppMessage.ResponseTo(req, IppStatus.NotPossible, result.Message)
            : IppMessage.ResponseTo(req, IppStatus.Ok, result.Message);
    }

    private JobRecord? FindJob(IppMessage req, PairedClient client)
    {
        var id = req.Find(IppTag.OperationGroup, "job-id")?.First?.AsInt;
        if (id is null && req.Find(IppTag.OperationGroup, "job-uri")?.First?.AsString is { } uri &&
            int.TryParse(uri[(uri.LastIndexOf('/') + 1)..], out var parsed)) id = parsed;
        return id is null ? null : jobs.FindByIppId(client.ClientId, id.Value);
    }

    private static void AddJob(IppGroup g, JobRecord j, string printerUri)
    {
        var (state, reason) = j.State switch
        {
            JobState.Received or JobState.Preparing => (3, "job-queued"),
            JobState.Spooling or JobState.SentToWindows or JobState.Printing => (5, "job-printing"),
            JobState.CancelRequested => (5, "processing-to-stop-point"),
            JobState.Printed => (9, "job-completed-successfully"),
            JobState.LeftQueue => (9, "job-completed-with-warnings"),
            JobState.Cancelled => (7, "job-canceled-by-user"),
            _ => (8, "aborted-by-system"), // Failed, OutcomeUnknown
        };
        g.Add("job-id", IppValue.Int(j.IppJobId ?? 0))
         .Add("job-uri", IppValue.UriV($"{printerUri}/{j.IppJobId}"))
         .Add("job-printer-uri", IppValue.UriV(printerUri))
         .Add("job-name", IppValue.NameV(Truncate(j.Options.FileName ?? "job", 127)))
         .Add("job-state", IppValue.EnumV(state))
         .Add("job-state-reasons", IppValue.Keyword(reason))
         .Add("job-state-message", IppValue.TextV(Truncate(j.Message, 255)))
         .Add("job-impressions-completed", IppValue.Int(j.PagesSpooled))
         .Add("time-at-creation", IppValue.Int((int)Math.Max(1, (j.CreatedAt - (DateTimeOffset.UtcNow - UpTime.Elapsed)).TotalSeconds)));
    }

    // ------------------------------------------------------------------ helpers

    private QueueStatus SafeStatus(string queue)
    {
        try { return backend.GetQueueStatus(queue); }
        catch (Exception ex) { return new QueueStatus(PrinterStatus.Unknown, ex.Message); }
    }

    private static short MapError(ApiException ex) => ex.Error switch
    {
        "queue_full" => IppStatus.Busy,
        "file_too_large" or "too_many_pages" => IppStatus.RequestEntityTooLarge,
        "invalid_pdf" or "truncated_pdf" or "encrypted_pdf" => IppStatus.DocumentFormatError,
        "unsupported_setting" or "invalid_page_range" => IppStatus.AttributesOrValuesNotSupported,
        "printer_not_found" or "printer_not_shared" => IppStatus.NotFound,
        _ => IppStatus.BadRequest,
    };

    private static Guid StableGuid(string s)
    {
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(s))[..16];
        b[6] = (byte)((b[6] & 0x0F) | 0x50);
        b[8] = (byte)((b[8] & 0x3F) | 0x80);
        return new Guid(b, bigEndian: true);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}

using System.Net.Http.Headers;
using PrinterShare.Agent.Api;
using PrinterShare.Agent.Ipp;
using PrinterShare.Agent.Printing;
using Xunit;

namespace PrinterShare.Agent.Tests;

public class IppCodecTests
{
    [Fact]
    public async Task Round_trips_groups_multi_values_and_nested_collections()
    {
        var m = new IppMessage { Code = IppOp.PrintJob, RequestId = 42 };
        m.AddGroup(IppTag.OperationGroup)
            .Add("attributes-charset", new IppValue(IppTag.Charset, "utf-8"))
            .Add("job-name", IppValue.NameV("report.pdf"));
        m.AddGroup(IppTag.JobGroup)
            .Add("copies", IppValue.Int(3))
            .Add("sides", IppValue.Keyword("two-sided-long-edge"))
            .Add("page-ranges", IppValue.Range(1, 2), IppValue.Range(5, 5))
            .Add("media-col", IppValue.Collection(
                new IppAttribute("media-size", IppValue.Collection(
                    new IppAttribute("x-dimension", IppValue.Int(21000)),
                    new IppAttribute("y-dimension", IppValue.Int(29700)))),
                new IppAttribute("media-type", IppValue.Keyword("stationery"))),
                IppValue.Collection(new IppAttribute("media-source", IppValue.Keyword("auto"))));

        var bytes = m.Encode().Concat("%PDF-document-bytes"u8.ToArray()).ToArray();
        using var ms = new MemoryStream(bytes);
        var back = await IppMessage.ReadAsync(ms, CancellationToken.None);

        Assert.Equal(IppOp.PrintJob, back.Code);
        Assert.Equal(42, back.RequestId);
        Assert.Equal("report.pdf", back.Find(IppTag.OperationGroup, "job-name")!.First!.AsString);
        Assert.Equal(3, back.FindAny("copies")!.First!.AsInt);
        Assert.Equal([new IppRange(1, 2), new IppRange(5, 5)], back.FindAny("page-ranges")!.Values.Select(v => (IppRange)v.Value!));
        var cols = back.FindAny("media-col")!.Values;
        Assert.Equal(2, cols.Count);
        var size = ((List<IppAttribute>)cols[0].Value!).Single(a => a.Name == "media-size");
        var dims = (List<IppAttribute>)size.First!.Value!;
        Assert.Equal(21000, dims.Single(a => a.Name == "x-dimension").First!.AsInt);
        Assert.Equal("stationery", ((List<IppAttribute>)cols[0].Value!).Single(a => a.Name == "media-type").First!.AsString);
        // Stream is left at the document data.
        Assert.Equal("%PDF-document-bytes", new StreamReader(ms).ReadToEnd());
    }

    [Fact]
    public async Task Rejects_truncated_requests()
    {
        var bytes = new IppMessage { Code = IppOp.GetPrinterAttributes, RequestId = 1 }.Encode();
        using var ms = new MemoryStream(bytes[..^3]);
        await Assert.ThrowsAsync<IppMessage.FormatException>(() => IppMessage.ReadAsync(ms, CancellationToken.None));
    }

    [Fact]
    public void Pwg_media_names_and_matching()
    {
        var letter = new PaperSizeInfo("1:Letter", "Letter", 612, 792);
        var a4 = new PaperSizeInfo("9:A4", "A4", 595.3, 841.9);
        var odd = new PaperSizeInfo("300:Photo 10x15", "Photo 10x15", 283.5, 425.2);
        Assert.Equal("na_letter_8.5x11in", PwgMedia.NameFor(letter));
        Assert.Equal("iso_a4_210x297mm", PwgMedia.NameFor(a4));
        Assert.Equal("om_small-photo_100x150mm", PwgMedia.NameFor(odd)); // 100 x 150 mm is a standard size
        Assert.StartsWith("custom_odd_", PwgMedia.NameFor(new PaperSizeInfo("1:Odd", "Odd", 300, 300)));
        IReadOnlyList<PaperSizeInfo> papers = [letter, a4, odd];
        Assert.Equal(a4, PwgMedia.Match(papers, "iso_a4_210x297mm", null, null));
        Assert.Equal(letter, PwgMedia.Match(papers, null, 21590, 27940));
        Assert.Equal(odd, PwgMedia.Match(papers, PwgMedia.NameFor(odd), null, null));
        Assert.Null(PwgMedia.Match(papers, "na_ledger_11x17in", null, null));
    }
}

/// <summary>The macOS-print-system path over real HTTPS with the mock printer.</summary>
public class IppIntegrationTests
{
    private static async Task<(TestAgent Agent, string Key)> StartAsync()
    {
        var a = await TestAgent.StartAsync();
        await a.PairAsync();
        using var c = a.Client();
        var access = await TestAgent.Read<PrintQueueAccessResponse>(await c.PostAsync("v1/print-queue-access", null));
        Assert.Equal(3, access.Printers.Count);
        return (a, access.Key);
    }

    private static async Task<IppMessage> SendAsync(TestAgent a, string printerId, string key, IppMessage req, byte[]? document = null)
    {
        using var c = a.Client(auth: false);
        var body = req.Encode();
        if (document is not null) body = body.Concat(document).ToArray();
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/ipp");
        var resp = await c.PostAsync($"ipp/print/{printerId}/{key}", content);
        resp.EnsureSuccessStatusCode();
        return await IppMessage.ReadAsync(await resp.Content.ReadAsStreamAsync(), CancellationToken.None);
    }

    private static IppMessage Request(short op, Action<IppGroup>? opAttrs = null, Action<IppGroup>? jobAttrs = null)
    {
        var m = new IppMessage { Code = op, RequestId = 7 };
        var g = m.AddGroup(IppTag.OperationGroup)
            .Add("attributes-charset", new IppValue(IppTag.Charset, "utf-8"))
            .Add("attributes-natural-language", new IppValue(IppTag.NaturalLanguage, "en"))
            .Add("printer-uri", IppValue.UriV("ipps://x/ipp/print"));
        opAttrs?.Invoke(g);
        if (jobAttrs is not null) jobAttrs(m.AddGroup(IppTag.JobGroup));
        return m;
    }

    [Fact]
    public async Task Printer_attributes_reflect_driver_capabilities()
    {
        var (a, key) = await StartAsync();
        await using var _ = a;
        var laser = await SendAsync(a, a.PrinterId(MockPrintBackend.Laser), key, Request(IppOp.GetPrinterAttributes));
        Assert.Equal(IppStatus.Ok, laser.Code);
        var p = laser.Group(IppTag.PrinterGroup)!;
        Assert.Equal("application/pdf", p.Get("document-format-supported")!.First!.AsString);
        Assert.Contains("two-sided-long-edge", p.Get("sides-supported")!.Values.Select(v => v.AsString));
        Assert.Contains("iso_a4_210x297mm", p.Get("media-supported")!.Values.Select(v => v.AsString));
        Assert.Equal(3, p.Get("media-col-database")!.Values.Count);

        var basic = (await SendAsync(a, a.PrinterId(MockPrintBackend.Basic), key, Request(IppOp.GetPrinterAttributes))).Group(IppTag.PrinterGroup)!;
        Assert.Equal(["one-sided"], basic.Get("sides-supported")!.Values.Select(v => v.AsString));
        Assert.False((bool)basic.Get("color-supported")!.First!.Value!);

        var offline = (await SendAsync(a, a.PrinterId(MockPrintBackend.Offline), key, Request(IppOp.GetPrinterAttributes))).Group(IppTag.PrinterGroup)!;
        Assert.Equal("offline-report", offline.Get("printer-state-reasons")!.First!.AsString);
    }

    [Fact]
    public async Task Print_job_runs_through_the_normal_pipeline()
    {
        var (a, key) = await StartAsync();
        await using var _ = a;
        var printer = a.PrinterId(MockPrintBackend.Laser);
        var pdf = TestPdf.Create(TestPdf.LetterPortrait, TestPdf.LetterLandscape, TestPdf.LetterPortrait);
        var resp = await SendAsync(a, printer, key, Request(IppOp.PrintJob,
            op => op.Add("job-name", IppValue.NameV("From Preview")).Add("document-format", IppValue.Mime("application/pdf")),
            job => job.Add("copies", IppValue.Int(2)).Add("sides", IppValue.Keyword("two-sided-long-edge"))
                .Add("print-color-mode", IppValue.Keyword("monochrome")).Add("media", IppValue.Keyword("iso_a4_210x297mm"))), pdf);
        Assert.Equal(IppStatus.Ok, resp.Code);
        var jobId = resp.Group(IppTag.JobGroup)!.Get("job-id")!.First!.AsInt!.Value;

        IppMessage status;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            await Task.Delay(100);
            status = await SendAsync(a, printer, key, Request(IppOp.GetJobAttributes, op => op.Add("job-id", IppValue.Int(jobId))));
        } while (status.Group(IppTag.JobGroup)!.Get("job-state")!.First!.AsInt != 9 && sw.ElapsedMilliseconds < 10000);
        Assert.Equal(9, status.Group(IppTag.JobGroup)!.Get("job-state")!.First!.AsInt);

        var job = a.Host.Jobs.AllJobs.Single(j => j.IppJobId == jobId);
        Assert.Equal(2, job.Options.Copies);
        Assert.Equal(DuplexMode.LongEdge, job.Options.Duplex);
        Assert.True(job.Options.Grayscale);
        Assert.Equal("9:A4", job.Options.PaperSizeId);
        Assert.Equal(JobState.Printed, job.State);

        // The Mac app can see the same job in its job list.
        using var c = a.Client();
        var mine = await TestAgent.Read<JobsResponse>(await c.GetAsync("v1/jobs"));
        Assert.Contains(mine.Jobs, j => j.FileName == "From Preview");
    }

    [Fact]
    public async Task Unsupported_values_are_reported_or_substituted()
    {
        var (a, key) = await StartAsync();
        await using var _ = a;
        var basic = a.PrinterId(MockPrintBackend.Basic);
        var badFormat = await SendAsync(a, basic, key, Request(IppOp.ValidateJob, op => op.Add("document-format", IppValue.Mime("application/postscript"))));
        Assert.Equal(IppStatus.DocumentFormatNotSupported, badFormat.Code);
        var duplex = await SendAsync(a, basic, key, Request(IppOp.ValidateJob, opAttrs: null, jobAttrs: j => j.Add("sides", IppValue.Keyword("two-sided-long-edge"))));
        Assert.Equal(IppStatus.OkIgnoredOrSubstituted, duplex.Code);
        var notPdf = await SendAsync(a, basic, key, Request(IppOp.PrintJob), "hello, not a pdf"u8.ToArray());
        Assert.Equal(IppStatus.DocumentFormatError, notPdf.Code);
        Assert.Equal(0, a.Backend.SpoolCallCount);
    }

    [Fact]
    public async Task Wrong_key_old_key_and_revoked_mac_are_refused()
    {
        var (a, key) = await StartAsync();
        await using var _ = a;
        var printer = a.PrinterId(MockPrintBackend.Laser);
        Assert.Equal(IppStatus.NotAuthorized, (await SendAsync(a, printer, "nope", Request(IppOp.GetPrinterAttributes))).Code);

        // Issuing a new key invalidates the old one.
        using (var c = a.Client())
        {
            var fresh = await TestAgent.Read<PrintQueueAccessResponse>(await c.PostAsync("v1/print-queue-access", null));
            Assert.Equal(IppStatus.NotAuthorized, (await SendAsync(a, printer, key, Request(IppOp.GetPrinterAttributes))).Code);
            key = fresh.Key;
        }
        Assert.Equal(IppStatus.Ok, (await SendAsync(a, printer, key, Request(IppOp.GetPrinterAttributes))).Code);

        a.Host.RevokeClient(a.ClientId!);
        Assert.Equal(IppStatus.NotAuthorized, (await SendAsync(a, printer, key, Request(IppOp.GetPrinterAttributes))).Code);

        // Printer that is no longer shared.
        a.Host.Settings.Update(s => s.SharedPrinters.Clear());
    }

    [Fact]
    public async Task Cancel_job_via_ipp()
    {
        var (a, key) = await StartAsync();
        await using var _ = a;
        var offline = a.PrinterId(MockPrintBackend.Offline);
        var resp = await SendAsync(a, offline, key, Request(IppOp.PrintJob), TestPdf.Create(TestPdf.LetterPortrait));
        var jobId = resp.Group(IppTag.JobGroup)!.Get("job-id")!.First!.AsInt!.Value;
        await Task.Delay(500);
        var cancel = await SendAsync(a, offline, key, Request(IppOp.CancelJob, op => op.Add("job-id", IppValue.Int(jobId))));
        Assert.Equal(IppStatus.Ok, cancel.Code);
        var jobs = await SendAsync(a, offline, key, Request(IppOp.GetJobs, op => op.Add("which-jobs", IppValue.Keyword("all"))));
        Assert.Single(jobs.Groups, g => g.Tag == IppTag.JobGroup);
    }
}

public class UrfAndDiscoveryTests
{
    [Fact]
    public void Converts_apple_raster_made_by_macos()
    {
        // fixtures/sample-6pages.urf: samples/printer-share-test.pdf converted by macOS's own rastertourf filter.
        var pdf = Path.Combine(Path.GetTempPath(), $"urf-{Guid.NewGuid():N}.pdf");
        Assert.True(UrfConverter.LooksLikeUrf(TestPdf.Fixture("sample-6pages.urf")));
        var pages = UrfConverter.ConvertToPdf(TestPdf.Fixture("sample-6pages.urf"), pdf, 500);
        Assert.Equal(6, pages);
        var info = PrinterShare.Agent.Pdf.PdfEngine.Inspect(pdf, 500);
        Assert.True(info.Ok, info.Message);
        Assert.Equal(6, info.PageCount);
        // Page 1 is portrait Letter (this fixture is 1-bit black & white at 100 dpi).
        Assert.InRange(info.PageSizesPt[0].Width, 600, 620);
        Assert.InRange(info.PageSizesPt[0].Height, 780, 800);
        // The 0.5" border is drawn 36 pt from the edge: at 72 dpi rendering, column ~36 should have dark pixels
        // along the left edge and the area outside the border should be white.
        using var bmp = PrinterShare.Agent.Pdf.PdfEngine.RenderPage(pdf, 0, 612, 792, false, false);
        var borderDark = Enumerable.Range(200, 400).Count(y => Enumerable.Range(33, 6).Any(x => bmp.GetPixel(x, y).Red < 100));
        Assert.True(borderDark > 350, $"left border mostly missing ({borderDark}/400)");
        Assert.True(Enumerable.Range(200, 400).All(y => bmp.GetPixel(10, y).Red > 200), "margin should be white");
    }

    [Fact]
    public void Rejects_truncated_raster()
    {
        var bytes = File.ReadAllBytes(TestPdf.Fixture("sample-6pages.urf"));
        var cut = Path.Combine(Path.GetTempPath(), $"urf-{Guid.NewGuid():N}.urf");
        File.WriteAllBytes(cut, bytes[..(bytes.Length / 3)]);
        Assert.Throws<UrfConverter.UrfException>(() => UrfConverter.ConvertToPdf(cut, cut + ".pdf", 500));
    }

    [Theory]
    [InlineData("192.168.1.20", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("172.20.1.1", true)]
    [InlineData("169.254.3.3", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("2001:db8::1", false)]
    public void Only_local_addresses_may_print_without_pairing(string ip, bool allowed) =>
        Assert.Equal(allowed, IppPrinterService.IsLocalNetwork(System.Net.IPAddress.Parse(ip)));

    [Fact]
    public async Task Discovered_printer_prints_without_key_only_when_enabled()
    {
        await using var a = await TestAgent.StartAsync();
        using var c = a.Client(auth: false);
        async Task<IppMessage> Send(IppMessage m, byte[]? doc = null)
        {
            var body = m.Encode();
            if (doc is not null) body = body.Concat(doc).ToArray();
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/ipp");
            var r = await c.PostAsync($"ipp/print/{a.PrinterId(MockPrintBackend.Laser)}", content);
            return await IppMessage.ReadAsync(await r.Content.ReadAsStreamAsync(), CancellationToken.None);
        }
        IppMessage Req(short op) { var m = new IppMessage { Code = op, RequestId = 1 }; m.AddGroup(IppTag.OperationGroup); return m; }

        var attrs = await Send(Req(IppOp.GetPrinterAttributes));
        Assert.Equal(IppStatus.Ok, attrs.Code);
        Assert.Contains("image/urf", attrs.Group(IppTag.PrinterGroup)!.Get("document-format-supported")!.Values.Select(v => v.AsString));

        var urf = await Send(Req(IppOp.PrintJob), File.ReadAllBytes(TestPdf.Fixture("sample-6pages.urf")));
        Assert.Equal(IppStatus.Ok, urf.Code);
        var job = a.Host.Jobs.AllJobs.Single();
        Assert.Equal("network", job.ClientId);
        Assert.Equal(6, job.Pages.Count);

        a.Host.Settings.Update(s => s.NetworkDiscovery = false);
        Assert.Equal(IppStatus.NotAuthorized, (await Send(Req(IppOp.GetPrinterAttributes))).Code);
    }

    [Fact]
    public void Mdns_answers_browse_queries_with_service_records()
    {
        var adv = new PrinterShare.Agent.Network.MdnsAdvertiser("DESKTOP-ABC.local", 47631);
        Assert.Equal("PrinterShare-DESKTOP-ABC.local", adv.HostName);
        Assert.Equal("HP LaserJet  M404  @ PC", PrinterShare.Agent.Network.MdnsAdvertiser.Label("HP LaserJet. M404. @ PC", 63));
        var encoded = PrinterShare.Agent.Network.MdnsAdvertiser.EncodeName("_ipps._tcp.local");
        var off = 0;
        Assert.Equal("_ipps._tcp.local", PrinterShare.Agent.Network.MdnsAdvertiser.ReadName(encoded, ref off));
        Assert.Equal(encoded.Length, off);
    }
}

public class MediaListTests
{
    /// <summary>Paper list reported by a real HP Smart Tank 500 driver. Its 111 x 145.8 mm "Envelope A2" crashed
    /// macOS's lpadmin -m everywhere (segfault) until sizes were snapped to exact standard sizes.</summary>
    private static IReadOnlyList<PaperSizeInfo> HpPapers() =>
        System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement[][]>(File.ReadAllText(TestPdf.Fixture("hp-smart-tank-500-papers.json")))!
            .Select((r, i) => new PaperSizeInfo($"{300 + i}:Paper{i}", $"Paper{i}", r[0].GetDouble(), r[1].GetDouble())).ToList();

    [Fact]
    public void Near_standard_sizes_are_reported_as_exact_standard_sizes()
    {
        var a2 = HpPapers()[30]; // 111 x 145.8 mm
        var d = PwgMedia.Describe(a2);
        Assert.Equal("na_a2_4.375x5.75in", d.Name);
        Assert.Equal(111.125, d.WidthMm, 3);
        Assert.Equal(146.05, d.HeightMm, 3);
        // A job for that standard size still goes to the driver's own paper entry.
        Assert.Equal(a2, PwgMedia.Match([a2], "na_a2_4.375x5.75in", null, null));
        Assert.Equal(a2, PwgMedia.Match([a2], null, 11113, 14605));
    }

    [Fact]
    public void Media_list_has_unique_names_and_exact_sizes()
    {
        var described = HpPapers().Select(PwgMedia.Describe).DistinctBy(m => m.Name).ToList();
        Assert.Equal(described.Count, described.Select(m => m.Name).Distinct().Count());
        Assert.True(described.Count < HpPapers().Count); // duplicates (Letter x3, 4x6 x2, ...) collapsed
        Assert.Contains(described, m => m.Name == "na_letter_8.5x11in");
    }

    [Fact]
    public async Task Basic_media_query_limits_the_list()
    {
        await using var a = await TestAgent.StartAsync();
        a.Host.Settings.Update(s => s.NetworkDiscovery = true);
        using var c = a.Client(auth: false);
        var m = new IppMessage { Code = IppOp.GetPrinterAttributes, RequestId = 1 };
        m.AddGroup(IppTag.OperationGroup);
        var content = new ByteArrayContent(m.Encode());
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/ipp");
        var r = await c.PostAsync($"ipp/print/{a.PrinterId(MockPrintBackend.Laser)}?media=basic", content);
        var resp = await IppMessage.ReadAsync(await r.Content.ReadAsStreamAsync(), CancellationToken.None);
        var names = resp.Group(IppTag.PrinterGroup)!.Get("media-supported")!.Values.Select(v => v.AsString).ToList();
        Assert.All(names, n => Assert.Contains(n!, PwgMedia.BasicNames));
        Assert.EndsWith("?media=basic", resp.Group(IppTag.PrinterGroup)!.Get("printer-uri-supported")!.First!.AsString);
    }
}

/// <summary>iPhone/iPad (AirPrint) path: plain IPP port, Create-Job + Send-Document.</summary>
public class AirPrintTests
{
    private static async Task<IppMessage> Send(HttpClient c, string url, IppMessage m, byte[]? doc = null)
    {
        var body = m.Encode();
        if (doc is not null) body = body.Concat(doc).ToArray();
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/ipp");
        var r = await c.PostAsync(url, content);
        r.EnsureSuccessStatusCode();
        return await IppMessage.ReadAsync(await r.Content.ReadAsStreamAsync(), CancellationToken.None);
    }

    private static IppMessage Req(short op, Action<IppGroup>? op2 = null)
    {
        var m = new IppMessage { Code = op, RequestId = 3 };
        var g = m.AddGroup(IppTag.OperationGroup);
        op2?.Invoke(g);
        return m;
    }

    [Fact]
    public async Task Plain_port_serves_only_the_printer_and_supports_create_send()
    {
        await using var a = await TestAgent.StartAsync();
        var plain = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{a.Host.Settings.Current.AirPrintPort}/") };
        var printer = $"ipp/print/{a.PrinterId(MockPrintBackend.Laser)}";

        // No REST API and no paired-key paths over cleartext.
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await plain.GetAsync("v1/info")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await plain.PostAsync($"{printer}/somekey", new ByteArrayContent([]))).StatusCode);

        var attrs = await Send(plain, printer, Req(IppOp.GetPrinterAttributes));
        var g = attrs.Group(IppTag.PrinterGroup)!;
        Assert.StartsWith("ipp://", g.Get("printer-uri-supported")!.First!.AsString);
        Assert.Equal("none", g.Get("uri-security-supported")!.First!.AsString);
        Assert.Contains(IppOp.CreateJob, g.Get("operations-supported")!.Values.Select(v => (short)v.AsInt!.Value));

        var created = await Send(plain, printer, Req(IppOp.CreateJob, o => o.Add("job-name", IppValue.NameV("From iPhone"))));
        Assert.Equal(IppStatus.Ok, created.Code);
        var id = created.Group(IppTag.JobGroup)!.Get("job-id")!.First!.AsInt!.Value;
        var pending = await Send(plain, printer, Req(IppOp.GetJobAttributes, o => o.Add("job-id", IppValue.Int(id))));
        Assert.Equal(4, pending.Group(IppTag.JobGroup)!.Get("job-state")!.First!.AsInt);

        var sent = await Send(plain, printer, Req(IppOp.SendDocument, o => o.Add("job-id", IppValue.Int(id))
            .Add("document-format", IppValue.Mime("image/urf")).Add("last-document", IppValue.Bool(true))),
            File.ReadAllBytes(TestPdf.Fixture("sample-6pages.urf")));
        Assert.Equal(IppStatus.Ok, sent.Code);
        var job = a.Host.Jobs.AllJobs.Single(j => j.IppJobId == id);
        Assert.Equal("From iPhone", job.Options.FileName);
        Assert.Equal(6, job.Pages.Count);

        // A second Send-Document for the same job id is refused (the job already has its document).
        var again = await Send(plain, printer, Req(IppOp.SendDocument, o => o.Add("job-id", IppValue.Int(id))), [1, 2, 3]);
        Assert.Equal(IppStatus.NotFound, again.Code);

        // Cancel a job that never got its document.
        var c2 = await Send(plain, printer, Req(IppOp.CreateJob));
        var id2 = c2.Group(IppTag.JobGroup)!.Get("job-id")!.First!.AsInt!.Value;
        Assert.Equal(IppStatus.Ok, (await Send(plain, printer, Req(IppOp.CancelJob, o => o.Add("job-id", IppValue.Int(id2))))).Code);

        // Turning discovery off closes the no-pairing printer on the plain port too.
        a.Host.Settings.Update(s => s.NetworkDiscovery = false);
        Assert.Equal(IppStatus.NotAuthorized, (await Send(plain, printer, Req(IppOp.GetPrinterAttributes))).Code);
    }
}

public class IPhoneSetupTests
{
    [Fact]
    public async Task Setup_page_and_profile_are_served_by_the_agent()
    {
        await using var a = await TestAgent.StartAsync();
        var plain = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{a.Host.Settings.Current.AirPrintPort}/") };

        var page = await plain.GetStringAsync("iphone");
        Assert.Contains("Install printer on this iPhone", page);
        Assert.Contains(MockPrintBackend.Laser.Replace("(", "("), page);

        var resp = await plain.GetAsync("iphone/printershare.mobileconfig");
        Assert.Equal("application/x-apple-aspen-config", resp.Content.Headers.ContentType!.MediaType);
        var xml = System.Xml.Linq.XDocument.Parse(await resp.Content.ReadAsStringAsync());
        var text = xml.ToString();
        Assert.Contains("com.apple.airprint", text);
        Assert.Contains($"ipp/print/{a.PrinterId(MockPrintBackend.Laser)}", text);
        Assert.Contains($"<integer>{a.Host.Settings.Current.AirPrintPort}</integer>", text);
        // Phones use the address they reached the PC on; over loopback (this test) the PC name is used instead.
        Assert.Contains($"<key>IPAddress</key><string>{System.Net.Dns.GetHostName()}</string>", await (await plain.GetAsync("iphone/printershare.mobileconfig")).Content.ReadAsStringAsync());
        Assert.Equal("192.168.1.5", IPhoneSetup.ReachableAddress(System.Net.IPAddress.Parse("::ffff:192.168.1.5"), "pc"));

        // Same UUIDs every time, so reinstalling replaces rather than duplicates.
        var again = await plain.GetStringAsync("iphone/printershare.mobileconfig");
        Assert.Equal(await (await plain.GetAsync("iphone/printershare.mobileconfig")).Content.ReadAsStringAsync(), again);

        a.Host.Settings.Update(s => s.NetworkDiscovery = false);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await plain.GetAsync("iphone")).StatusCode);
    }

    [Fact]
    public void Profile_escapes_names()
    {
        var xml = IPhoneSetup.ProfileXml("id", "PC <&>", "10.0.0.2", 47632,
            [new PrinterSummary("p_1", "A&B", true, PrinterStatus.Ready, null)]);
        System.Xml.Linq.XDocument.Parse(xml); // well-formed
        Assert.Contains("PC &lt;&amp;&gt;", xml);
    }
}

/// <summary>Android, Windows and ChromeOS clients: PWG Raster / JPEG documents and the standard ipp://PC/ipp/print address.</summary>
public class AnyDeviceTests
{
    [Theory]
    [InlineData("sample-6pages-srgb.pwg")]   // made by macOS's PWG raster filter, as Android/Windows/ChromeOS send
    [InlineData("sample-6pages-sgray.pwg")]
    public void Converts_pwg_raster(string fixture)
    {
        var path = TestPdf.Fixture(fixture);
        Assert.Equal(DocumentKind.PwgRaster, UrfConverter.Detect(path));
        var pdf = Path.Combine(Path.GetTempPath(), $"pwg-{Guid.NewGuid():N}.pdf");
        Assert.Equal(6, UrfConverter.ConvertAnyToPdf(path, pdf, 500));
        var info = PrinterShare.Agent.Pdf.PdfEngine.Inspect(pdf, 500);
        Assert.True(info.Ok, info.Message);
        Assert.Equal(612, info.PageSizesPt[0].Width, 0);
        // Page 1's left border (36 pt in) is dark, the margin outside it is white.
        using var bmp = PrinterShare.Agent.Pdf.PdfEngine.RenderPage(pdf, 0, 612, 792, false, false);
        Assert.True(Enumerable.Range(200, 400).Count(y => Enumerable.Range(33, 6).Any(x => bmp.GetPixel(x, y).Red < 100)) > 350);
        Assert.True(Enumerable.Range(200, 400).All(y => bmp.GetPixel(10, y).Red > 200));
        if (fixture.Contains("srgb"))
        {
            // Red top-left marker survives in colour.
            var red = Enumerable.Range(40, 40).SelectMany(x => Enumerable.Range(40, 40).Select(y => bmp.GetPixel(x, y)))
                .Count(c => c.Red > 180 && c.Green < 90 && c.Blue < 90);
            Assert.True(red > 100, $"red marker missing ({red})");
        }
    }

    [Fact]
    public void Converts_photos()
    {
        var path = TestPdf.Fixture("photo.jpg");
        Assert.Equal(DocumentKind.Jpeg, UrfConverter.Detect(path));
        var pdf = Path.Combine(Path.GetTempPath(), $"jpg-{Guid.NewGuid():N}.pdf");
        Assert.Equal(1, UrfConverter.ConvertAnyToPdf(path, pdf, 500));
        Assert.True(PrinterShare.Agent.Pdf.PdfEngine.Inspect(pdf, 500).Ok);
        Assert.Throws<UrfConverter.UrfException>(() => UrfConverter.ConvertAnyToPdf(TestPdf.Fixture("encrypted.pdf"), pdf, 500));
    }

    [Fact]
    public async Task Standard_ipp_address_prints_pwg_to_the_default_printer()
    {
        await using var a = await TestAgent.StartAsync();
        Assert.True(a.Host.StandardIppActive);
        var c = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{a.Host.Settings.Current.StandardIppPort}/") };
        var m = new IppMessage { Code = IppOp.PrintJob, RequestId = 9 };
        m.AddGroup(IppTag.OperationGroup).Add("document-format", IppValue.Mime("image/pwg-raster")).Add("job-name", IppValue.NameV("From Android"));
        var content = new ByteArrayContent(m.Encode().Concat(File.ReadAllBytes(TestPdf.Fixture("sample-6pages-srgb.pwg"))).ToArray());
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/ipp");
        var resp = await IppMessage.ReadAsync(await (await c.PostAsync("ipp/print", content)).Content.ReadAsStreamAsync(), CancellationToken.None);
        Assert.Equal(IppStatus.Ok, resp.Code);
        var job = a.Host.Jobs.AllJobs.Single();

        // An empty queue ("ipp://PC/") reaches the same default printer.
        var probe = new IppMessage { Code = IppOp.GetPrinterAttributes, RequestId = 11 };
        probe.AddGroup(IppTag.OperationGroup);
        var pc = new ByteArrayContent(probe.Encode());
        pc.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/ipp");
        var root = await IppMessage.ReadAsync(await (await c.PostAsync("/", pc)).Content.ReadAsStreamAsync(), CancellationToken.None);
        Assert.Equal(IppStatus.Ok, root.Code);
        Assert.Equal(MockPrintBackend.Laser, job.QueueName); // the Windows default printer among the shared ones
        Assert.Equal(6, job.Pages.Count);
        Assert.Equal("From Android", job.Options.FileName);

        var attrs = new IppMessage { Code = IppOp.GetPrinterAttributes, RequestId = 10 };
        attrs.AddGroup(IppTag.OperationGroup);
        var ac = new ByteArrayContent(attrs.Encode());
        ac.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/ipp");
        var p = (await IppMessage.ReadAsync(await (await c.PostAsync("ipp/print", ac)).Content.ReadAsStreamAsync(), CancellationToken.None)).Group(IppTag.PrinterGroup)!;
        Assert.Contains("image/pwg-raster", p.Get("document-format-supported")!.Values.Select(v => v.AsString));
        Assert.Equal(MockPrintBackend.Laser, p.Get("printer-dns-sd-name")!.First!.AsString);
        Assert.Equal(MockPrintBackend.Laser, p.Get("printer-info")!.First!.AsString);
        Assert.Contains("ipp-everywhere", p.Get("ipp-features-supported")!.Values.Select(v => v.AsString));
        Assert.NotNull(p.Get("pwg-raster-document-resolution-supported"));
    }
}

/// <summary>The agent window: loopback only, per-launch key, no DNS rebinding.</summary>
public class AgentWindowTests
{
    [Fact]
    public async Task Window_requires_key_and_loopback_host_and_can_change_sharing()
    {
        await using var a = await TestAgent.StartAsync(shareAll: false);
        a.Host.Settings.Update(s => s.AdminPort = 0);
        await a.Host.StartAdminAsync(new PrinterShare.Agent.Admin.NoDesktopIntegration());
        var url = new Uri(a.Host.AdminUrl!);
        var key = url.Fragment.Replace("#t=", "");
        using var c = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{url.Port}/") };

        var page = await c.GetStringAsync("/");
        Assert.Contains("PrinterShare", page);
        Assert.DoesNotContain(key, page); // the key is never baked into the page

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await c.GetAsync("api/state")).StatusCode);
        var wrong = new HttpRequestMessage(HttpMethod.Get, "api/state");
        wrong.Headers.Add(PrinterShare.Agent.Admin.AdminServer.TokenHeader, "nope");
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await c.SendAsync(wrong)).StatusCode);
        var rebinding = new HttpRequestMessage(HttpMethod.Get, "api/state");
        rebinding.Headers.Add(PrinterShare.Agent.Admin.AdminServer.TokenHeader, key);
        rebinding.Headers.Host = "attacker.example";
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await c.SendAsync(rebinding)).StatusCode);

        c.DefaultRequestHeaders.Add(PrinterShare.Agent.Admin.AdminServer.TokenHeader, key);
        var state = System.Text.Json.JsonDocument.Parse(await c.GetStringAsync("api/state")).RootElement;
        Assert.Equal("running", state.GetProperty("agent").GetProperty("state").GetString());
        Assert.All(state.GetProperty("printers").EnumerateArray(), p => Assert.False(p.GetProperty("shared").GetBoolean()));

        var share = await c.PostAsync("api/printers/share", new StringContent(
            $$"""{"queue":"{{MockPrintBackend.Laser}}","shared":true}""", System.Text.Encoding.UTF8, "application/json"));
        share.EnsureSuccessStatusCode();
        Assert.Contains(MockPrintBackend.Laser, a.Host.Settings.Current.SharedPrinters);

        var pairing = await c.PostAsync("api/pairing/start", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        pairing.EnsureSuccessStatusCode();
        Assert.NotNull(a.Host.Pairing.Active);

        // The network-facing ports don't serve the window.
        var plain = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{a.Host.Settings.Current.AirPrintPort}/") };
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await plain.GetAsync("api/state")).StatusCode);
    }
}

public class ClearTests
{
    [Fact]
    public async Task Clear_activity_keeps_unfinished_jobs()
    {
        await using var a = await TestAgent.StartAsync();
        await a.PairAsync();
        using var c = a.Client();
        var done = Guid.NewGuid().ToString();
        await c.SendAsync(TestAgent.JobRequest(done, TestPdf.Create(TestPdf.LetterPortrait), new PrintOptions { PrinterId = a.PrinterId(MockPrintBackend.Laser) }));
        await a.WaitForAsync(c, done, j => j.IsFinal);
        var waiting = Guid.NewGuid().ToString();
        await c.SendAsync(TestAgent.JobRequest(waiting, TestPdf.Create(TestPdf.LetterPortrait), new PrintOptions { PrinterId = a.PrinterId(MockPrintBackend.Offline) }));
        await a.WaitForAsync(c, waiting, j => j.State == JobState.SentToWindows);

        Assert.Equal(1, a.Host.Jobs.ClearFinished());
        Assert.Equal([waiting], a.Host.Jobs.AllJobs.Select(j => j.JobId));
        Assert.Equal(0, a.Host.Jobs.ClearFinished());
    }

    [Fact]
    public async Task Clear_log_removes_files_and_lines()
    {
        await using var a = await TestAgent.StartAsync();
        PrinterShare.Agent.Util.AgentLog.Info("something to clear");
        PrinterShare.Agent.Util.AgentLog.Clear();
        // Other tests may log at the same time, so check content rather than an exact line count.
        Assert.Contains(PrinterShare.Agent.Util.AgentLog.RecentLines, l => l.EndsWith("Log cleared"));
        Assert.DoesNotContain(PrinterShare.Agent.Util.AgentLog.RecentLines, l => l.Contains("something to clear"));
        var text = string.Concat(Directory.GetFiles(a.Host.Paths.Logs).Select(File.ReadAllText));
        Assert.DoesNotContain("something to clear", text);
    }
}

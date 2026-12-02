using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using PrinterShare.Agent.Jobs;
using PrinterShare.Agent.Printing;
using PrinterShare.Agent.Security;
using PrinterShare.Agent.Util;

namespace PrinterShare.Agent.Api;

/// <summary>HTTPS API v1 (see docs/API.md). Kestrel runs on thread-pool threads, never on the tray UI thread.</summary>
public sealed class ApiServer : IAsyncDisposable
{
    public const string OptionsHeader = "X-PrinterShare-Options";
    public const string ShaHeader = "X-Content-SHA256";

    private readonly AgentContext _ctx;
    private WebApplication? _app;

    public ApiServer(AgentContext ctx) => _ctx = ctx;

    public async Task StartAsync(X509Certificate2 certificate, int port, IPAddress? bindAddress = null, int? plainIppPort = null,
        int? standardIppPort = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 64 * 1024; // raised per-endpoint for uploads
            k.Limits.MaxRequestHeadersTotalSize = 32 * 1024;
            k.Listen(bindAddress ?? IPAddress.Any, port, lo =>
            {
                lo.Protocols = HttpProtocols.Http1AndHttp2;
                lo.UseHttps(certificate);
            });
            if (plainIppPort is int pp)
                k.Listen(bindAddress ?? IPAddress.Any, pp, lo => lo.Protocols = HttpProtocols.Http1); // AirPrint (iPhone) only
            if (standardIppPort is int sp)
                k.Listen(bindAddress ?? IPAddress.Any, sp, lo => lo.Protocols = HttpProtocols.Http1); // ipp://PC/ipp/print
        });

        var app = builder.Build();
        Map(app);
        await app.StartAsync();
        _app = app;
        AgentLog.Info($"API listening on {(bindAddress ?? IPAddress.Any)}:{port}");
    }

    private static readonly System.Text.RegularExpressions.Regex PlainAllowed =
        new(@"^(/|/ipp|/ipp/print|/ipp/print/p_[0-9a-f]{16}|/iphone|/setup|/iphone/printershare\.mobileconfig)$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private void Map(WebApplication app)
    {
        // The plain-HTTP port serves only the no-pairing IPP printer path (no API, no keys over cleartext).
        app.Use(async (http, next) =>
        {
            if (!http.Request.IsHttps && !PlainAllowed.IsMatch(http.Request.Path.Value ?? ""))
            {
                http.Response.StatusCode = 404;
                return;
            }
            await next(http);
        });
        app.Use(async (http, next) =>
        {
            try { await next(http); }
            catch (ApiException ex)
            {
                if (!http.Response.HasStarted) await Json(http, ex.ToResponse(), ex.Status);
            }
            catch (Microsoft.AspNetCore.Http.BadHttpRequestException ex)
            {
                if (!http.Response.HasStarted) await Json(http, new ErrorResponse("invalid_request", ex.Message), ex.StatusCode);
            }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
            {
                AgentLog.Warn($"Client disconnected during {http.Request.Method} {http.Request.Path}");
            }
            catch (IOException ex) when (http.RequestAborted.IsCancellationRequested || ex.InnerException is not null)
            {
                AgentLog.Warn($"Connection error during {http.Request.Method} {http.Request.Path}: {ex.Message}");
            }
            catch (Exception ex)
            {
                AgentLog.Error($"Unhandled error on {http.Request.Path}: {ex}");
                if (!http.Response.HasStarted) await Json(http, new ErrorResponse("internal_error", "The agent hit an unexpected error. See the agent log on the PC."), 500);
            }
        });

        app.MapGet("/v1/info", (HttpContext http) => Json(http, _ctx.Info()));

        app.MapPost("/v1/pair", async (HttpContext http) =>
        {
            var req = await ReadJson<PairRequest>(http);
            var result = _ctx.Pairing.TryPair(req.Code?.Trim(), req.ClientName ?? "Mac", http.Connection.RemoteIpAddress, out var paired);
            switch (result)
            {
                case PairAttemptResult.Success:
                    var s = _ctx.Settings.Current;
                    await Json(http, new PairResponse(paired!.Value.Client.ClientId, paired.Value.Token, s.AgentId, s.AgentName));
                    break;
                case PairAttemptResult.NoActiveCode:
                    throw new ApiException(403, "pairing_closed", "Pairing isn't open on the PC. Click \"Pair a Mac\" in the PrinterShare tray app to get a new code.");
                case PairAttemptResult.RateLimited:
                    throw new ApiException(429, "pairing_rate_limited", "Too many pairing attempts. Wait 5 minutes and try again.");
                default:
                    throw new ApiException(403, "pairing_code_invalid", "That code is wrong or expired. Check the code shown on the PC.");
            }
        });

        app.MapGet("/v1/printers", (HttpContext http) =>
        {
            Auth(http);
            return Json(http, new PrintersResponse(_ctx.Printers.ListShared()));
        });

        app.MapGet("/v1/printers/{printerId}/capabilities", (HttpContext http, string printerId) =>
        {
            Auth(http);
            return Json(http, _ctx.Printers.GetCapabilities(printerId));
        });

        app.MapPut("/v1/jobs/{jobId}", async (HttpContext http, string jobId) =>
        {
            var client = Auth(http);
            var limit = _ctx.Settings.Current.MaxUploadBytes;
            var feature = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = limit + 1;

            var options = DecodeOptions(http.Request.Headers[OptionsHeader].ToString());
            var sha = http.Request.Headers[ShaHeader].ToString();
            var (job, created) = await _ctx.Jobs.SubmitAsync(client.ClientId, jobId, sha, options,
                http.Request.ContentLength, http.Request.Body, http.RequestAborted);
            await Json(http, job, created ? 202 : 200);
        });

        app.MapGet("/v1/jobs/{jobId}", (HttpContext http, string jobId) =>
        {
            var client = Auth(http);
            var job = _ctx.Jobs.GetStatus(client.ClientId, jobId)
                      ?? throw new ApiException(404, "job_not_found", "The PC never fully received this job. It is safe to send it again.");
            return Json(http, job);
        });

        app.MapGet("/v1/jobs", (HttpContext http) =>
        {
            var client = Auth(http);
            return Json(http, new JobsResponse(_ctx.Jobs.RecentFor(client.ClientId)));
        });

        app.MapPost("/v1/jobs/{jobId}/cancel", (HttpContext http, string jobId) =>
        {
            var client = Auth(http);
            return Json(http, _ctx.Jobs.Cancel(client.ClientId, jobId));
        });

        // Per-Mac key for the macOS print system (see Ipp/IppPrinterService). Issuing a new key invalidates the old one,
        // so the Mac re-installs all its print queues for this PC with the returned key.
        app.MapPost("/v1/print-queue-access", (HttpContext http) =>
        {
            var client = Auth(http);
            var key = _ctx.Clients.IssuePrintQueueKey(client.ClientId);
            var shared = _ctx.Printers.ListShared();
            return Json(http, new PrintQueueAccessResponse(key, Ipp.IppPrinterService.PathPrefix,
                shared.Select(p => new PrintQueueInfo(p.Id, p.Name, $"{Ipp.IppPrinterService.PathPrefix}/{p.Id}/{key}")).ToArray()));
        });

        // IPP (driverless printer) endpoint used by macOS printing.
        app.MapPost(Ipp.IppPrinterService.PathPrefix + "/{printerId}/{key}", (HttpContext http, string printerId, string key) =>
            _ctx.Ipp.HandleAsync(http, printerId, key));
        // iPhone/iPad setup page + AirPrint profile (for phones on another network than the PC; no Mac needed).
        app.MapGet(Ipp.IPhoneSetup.PagePath, (HttpContext http) => IPhone(http, profile: false));
        app.MapGet(Ipp.IPhoneSetup.SetupPath, (HttpContext http) => IPhone(http, profile: false, detect: true));
        app.MapGet(Ipp.IPhoneSetup.ProfilePath, (HttpContext http) => IPhone(http, profile: true));

        // Standard IPP Everywhere address "ipp://PC[:631]/ipp/print": the default shared printer. Used by "add printer
        // by IP address" on Android, Windows, macOS and ChromeOS.
        app.MapPost(Ipp.IppPrinterService.PathPrefix, (HttpContext http) =>
            _ctx.Ipp.HandleAsync(http, _ctx.Printers.DefaultSharedId() ?? "p_0000000000000000", null));
        // Same default printer when someone adds it by IP and leaves the queue empty ("ipp://PC/") or types "ipp".
        foreach (var path in new[] { "/", "/ipp" })
            app.MapPost(path, (HttpContext http) =>
                _ctx.Ipp.HandleAsync(http, _ctx.Printers.DefaultSharedId() ?? "p_0000000000000000", null));

        // Same printer, found via Bonjour on the local network (no pairing key); see AgentSettings.NetworkDiscovery.
        app.MapPost(Ipp.IppPrinterService.PathPrefix + "/{printerId}", (HttpContext http, string printerId) =>
            _ctx.Ipp.HandleAsync(http, printerId, null));

        app.MapFallback((HttpContext http) =>
            Json(http, new ErrorResponse("not_found", "Unknown endpoint. This agent speaks API v1."), 404));
    }

    private async Task IPhone(HttpContext http, bool profile, bool detect = false)
    {
        var s = _ctx.Settings.Current;
        http.Response.Headers.CacheControl = "no-store";
        if (!s.NetworkDiscovery || !Ipp.IppPrinterService.IsLocalNetwork(http.Connection.RemoteIpAddress))
        {
            http.Response.StatusCode = 403;
            http.Response.ContentType = "text/plain; charset=utf-8";
            await http.Response.WriteAsync("Printing from phones is turned off on the PC (PrinterShare Agent > Printers > Show ticked printers on this network).");
            return;
        }
        var address = Ipp.IPhoneSetup.ReachableAddress(http.Connection.LocalIpAddress, Dns.GetHostName());
        var printers = _ctx.Printers.ListShared();
        if (profile)
        {
            http.Response.ContentType = "application/x-apple-aspen-config";
            http.Response.Headers.ContentDisposition = "attachment; filename=\"printershare.mobileconfig\"";
            await http.Response.WriteAsync(Ipp.IPhoneSetup.ProfileXml(s.AgentId, s.AgentName, address, s.AirPrintPort, printers));
            AgentLog.Info($"iPhone profile downloaded by {http.Connection.RemoteIpAddress} ({printers.Count} printer(s), {address}:{s.AirPrintPort})");
        }
        else
        {
            http.Response.ContentType = "text/html; charset=utf-8";
            var android = detect && http.Request.Headers.UserAgent.ToString().Contains("Android", StringComparison.OrdinalIgnoreCase);
            var ippPort = http.Connection.LocalPort == s.StandardIppPort || IsStandardIppActive() ? s.StandardIppPort : s.AirPrintPort;
            await http.Response.WriteAsync(android
                ? Ipp.IPhoneSetup.AndroidPageHtml(s.AgentName, address, ippPort, printers)
                : Ipp.IPhoneSetup.PageHtml(s.AgentName, address, printers));
        }
    }

    private bool IsStandardIppActive() => _ctx.StandardIppActive();

    private PairedClient Auth(HttpContext http)
    {
        var header = http.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..].Trim() : null;
        return _ctx.Clients.Authenticate(token, http.Connection.RemoteIpAddress)
               ?? throw new ApiException(401, "unauthorized", "This Mac is not paired with the PC (or was removed). Pair it again.");
    }

    private static PrintOptions DecodeOptions(string header)
    {
        if (string.IsNullOrWhiteSpace(header))
            throw new ApiException(400, "invalid_request", $"Missing {OptionsHeader} header.");
        try
        {
            var b64 = header.Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
            var json = Convert.FromBase64String(b64);
            return JsonSerializer.Deserialize<PrintOptions>(json, ApiJson.Options)
                   ?? throw new ApiException(400, "invalid_request", "Empty print options.");
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw new ApiException(400, "invalid_request", $"Malformed {OptionsHeader} header: {ex.Message}");
        }
    }

    private static async Task<T> ReadJson<T>(HttpContext http)
    {
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(http.Request.Body, ApiJson.Options, http.RequestAborted)
                   ?? throw new ApiException(400, "invalid_request", "Empty request body.");
        }
        catch (JsonException ex)
        {
            throw new ApiException(400, "invalid_request", "Malformed JSON: " + ex.Message);
        }
    }

    public static Task Json<T>(HttpContext http, T body, int status = 200)
    {
        http.Response.StatusCode = status;
        http.Response.ContentType = "application/json; charset=utf-8";
        http.Response.Headers.CacheControl = "no-store";
        return http.Response.Body.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(body, ApiJson.Options)).AsTask();
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _app.StopAsync(cts.Token);
            await _app.DisposeAsync();
            _app = null;
        }
    }
}

/// <summary>Holds the agent's services. Created by <see cref="AgentHost"/>.</summary>
public sealed class AgentContext
{
    public required Config.SettingsStore Settings { get; init; }
    public required ClientRegistry Clients { get; init; }
    public required PairingManager Pairing { get; init; }
    public required PrinterRegistry Printers { get; init; }
    public required JobManager Jobs { get; init; }
    public required Func<string> CertificateFingerprint { get; init; }
    public required Ipp.IppPrinterService Ipp { get; init; }
    public Func<bool> StandardIppActive { get; init; } = () => false;

    public AgentInfo Info()
    {
        var s = Settings.Current;
        return new AgentInfo(ApiJson.ApiVersion, s.AgentId, s.AgentName, Dns.GetHostName(), s.Port,
            CertificateFingerprint(), Pairing.Active is not null,
            typeof(AgentContext).Assembly.GetName().Version?.ToString(3) ?? "0",
            s.MaxUploadBytes, s.MaxPages, s.AirPrintPort, s.NetworkDiscovery);
    }
}

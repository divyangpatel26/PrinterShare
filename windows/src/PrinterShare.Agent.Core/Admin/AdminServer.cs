using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using PrinterShare.Agent.Api;
using PrinterShare.Agent.Util;

namespace PrinterShare.Agent.Admin;

/// <summary>Things only the desktop app can do (Windows registry, firewall, Explorer). The dev host uses a stand-in.</summary>
public interface IDesktopIntegration
{
    bool LaunchAtSignIn { get; set; }
    bool CanManageFirewall { get; }
    /// <summary>Adds the inbound rules (UAC prompt). Returns false if declined or failed.</summary>
    Task<bool> AddFirewallRulesAsync();
    /// <summary>e.g. "Wi-Fi: Private"; null if unknown.</summary>
    string? NetworkProfiles();
    void OpenDataFolder();
}

public sealed class NoDesktopIntegration : IDesktopIntegration
{
    public bool LaunchAtSignIn { get; set; }
    public bool CanManageFirewall => false;
    public Task<bool> AddFirewallRulesAsync() => Task.FromResult(false);
    public string? NetworkProfiles() => null;
    public void OpenDataFolder() { }
}

/// <summary>
/// The agent's own window (shown in WebView2 by the tray app). Served on a separate Kestrel instance bound to
/// 127.0.0.1 only, so nothing on the network can reach it. Every API call needs the per-launch token (sent as a
/// header, which other web pages can't add) and a loopback Host header (blocks DNS-rebinding).
/// </summary>
public sealed class AdminServer : IAsyncDisposable
{
    public const string TokenHeader = "X-Admin-Token";
    private readonly AgentHost _host;
    private readonly IDesktopIntegration _desktop;
    private readonly byte[] _token;
    private WebApplication? _app;

    public int Port { get; private set; }
    public string Token { get; }
    public string Url => $"http://127.0.0.1:{Port}/#t={Token}";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public AdminServer(AgentHost host, IDesktopIntegration desktop)
    {
        _host = host;
        _desktop = desktop;
        Token = ClientTokenString();
        _token = Encoding.ASCII.GetBytes(Token);
    }

    private static string ClientTokenString() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public async Task StartAsync(int port)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 16 * 1024;
            k.Listen(IPAddress.Loopback, port, lo => lo.Protocols = HttpProtocols.Http1);
        });
        var app = builder.Build();
        app.Use(async (http, next) =>
        {
            var hostHeader = http.Request.Host.Host;
            if (hostHeader is not ("127.0.0.1" or "localhost") || !IPAddress.IsLoopback(http.Connection.RemoteIpAddress ?? IPAddress.None))
            {
                http.Response.StatusCode = 403;
                return;
            }
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            http.Response.Headers["X-Frame-Options"] = "DENY";
            // Everything under /api needs the key, except the QR image (an <img> can't send headers; it only
            // encodes the public phone-setup link that the page shows anyway).
            if (http.Request.Path.StartsWithSegments("/api") && http.Request.Path != "/api/qr.svg")
            {
                var sent = Encoding.ASCII.GetBytes(http.Request.Headers[TokenHeader].ToString());
                if (sent.Length != _token.Length || !CryptographicOperations.FixedTimeEquals(sent, _token))
                {
                    http.Response.StatusCode = 401;
                    return;
                }
            }
            await next(http);
        });
        Map(app);
        await app.StartAsync();
        _app = app;
        Port = port;
        AgentLog.Info($"Agent window available on 127.0.0.1:{port}");
    }

    private void Map(WebApplication app)
    {
        app.MapGet("/", async (HttpContext http) =>
        {
            http.Response.ContentType = "text/html; charset=utf-8";
            http.Response.Headers.ContentSecurityPolicy =
                "default-src 'none'; img-src 'self' data:; style-src 'unsafe-inline'; script-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'";
            await http.Response.WriteAsync(Page.Value);
        });

        app.MapGet("/api/state", (HttpContext http) => Reply(BuildState()));

        app.MapGet("/api/qr.svg", async (HttpContext http) =>
        {
            var url = SetupUrl();
            http.Response.ContentType = "image/svg+xml";
            if (url is null) { http.Response.StatusCode = 404; return; }
            using var gen = new QRCoder.QRCodeGenerator();
            using var data = gen.CreateQrCode(url, QRCoder.QRCodeGenerator.ECCLevel.M);
            await http.Response.WriteAsync(new QRCoder.SvgQRCode(data).GetGraphic(8, "#1B2430", "#FFFFFF", drawQuietZones: true));
        });

        app.MapPost("/api/printers/share", async (HttpContext http) =>
        {
            var b = await Body(http);
            var queue = b.GetProperty("queue").GetString() ?? "";
            var shared = b.GetProperty("shared").GetBoolean();
            if (_host.Printers.SafeList().All(p => !string.Equals(p.QueueName, queue, StringComparison.OrdinalIgnoreCase)))
                return Reply(new { error = "That printer isn't installed on this PC anymore." }, 404);
            _host.Settings.Update(s =>
            {
                s.SharedPrinters.RemoveAll(p => string.Equals(p, queue, StringComparison.OrdinalIgnoreCase));
                if (shared) s.SharedPrinters.Add(queue);
            });
            AgentLog.Info($"Printer '{queue}' {(shared ? "shared" : "unshared")}");
            return Reply(BuildState());
        });

        app.MapPost("/api/discovery", async (HttpContext http) =>
        {
            var on = (await Body(http)).GetProperty("enabled").GetBoolean();
            _host.Settings.Update(s => s.NetworkDiscovery = on);
            return Reply(BuildState());
        });

        app.MapPost("/api/startup", async (HttpContext http) =>
        {
            _desktop.LaunchAtSignIn = (await Body(http)).GetProperty("enabled").GetBoolean();
            return Reply(BuildState());
        });

        app.MapPost("/api/pairing/start", (HttpContext http) =>
        {
            if (_host.State != AgentRunState.Running)
                return Reply(new { error = "PrinterShare isn't running, so a Mac can't connect right now." }, 409);
            _host.Pairing.StartPairing();
            return Reply(BuildState());
        });

        app.MapPost("/api/pairing/stop", (HttpContext http) => { _host.Pairing.StopPairing(); return Reply(BuildState()); });

        app.MapPost("/api/macs/remove", async (HttpContext http) =>
        {
            _host.RevokeClient((await Body(http)).GetProperty("clientId").GetString() ?? "");
            return Reply(BuildState());
        });

        app.MapPost("/api/jobs/cancel", async (HttpContext http) =>
        {
            var b = await Body(http);
            var r = _host.Jobs.Cancel(b.GetProperty("clientId").GetString() ?? "", b.GetProperty("jobId").GetString() ?? "");
            return Reply(new { message = r.Message, state = BuildState() });
        });

        app.MapPost("/api/firewall", async (HttpContext http) =>
        {
            var ok = await _desktop.AddFirewallRulesAsync();
            return Reply(new { ok, state = BuildState() });
        });

        app.MapPost("/api/open-data-folder", (HttpContext http) => { _desktop.OpenDataFolder(); return Reply(new { ok = true }); });

        app.MapPost("/api/certificate/regenerate", async (HttpContext http) =>
        {
            await _host.RegenerateCertificateAsync();
            return Reply(BuildState());
        });

        app.MapGet("/api/log", (HttpContext http) => Reply(new { lines = AgentLog.RecentLines.TakeLast(150) }));

        app.MapPost("/api/activity/clear", (HttpContext http) =>
        {
            var removed = _host.Jobs.ClearFinished();
            return Reply(new { removed, state = BuildState() });
        });

        app.MapPost("/api/log/clear", (HttpContext http) =>
        {
            AgentLog.Clear();
            return Reply(new { lines = AgentLog.RecentLines.TakeLast(150) });
        });
    }

    // ------------------------------------------------------------------ state

    private string? Lan() => AgentHost.LanAddresses().Select(a => a.Address).FirstOrDefault();

    private string? SetupUrl() => Lan() is { } ip && _host.Settings.Current.NetworkDiscovery
        ? $"http://{ip}:{_host.Settings.Current.AirPrintPort}/setup" : null;

    public object BuildState()
    {
        var s = _host.Settings.Current;
        var ip = Lan();
        var installed = _host.Printers.SafeList();
        var printers = installed.Select(p =>
        {
            Printing.QueueStatus st;
            try { st = _host.Backend.GetQueueStatus(p.QueueName); } catch (Exception ex) { st = new(PrinterStatus.Unknown, ex.Message); }
            return new
            {
                queue = p.QueueName,
                name = p.DisplayName,
                isDefault = p.IsDefault,
                shared = s.SharedPrinters.Contains(p.QueueName, StringComparer.OrdinalIgnoreCase),
                status = st.Status.ToString().ToLowerInvariant(),
                detail = st.Detail,
            };
        }).ToList();

        var clients = _host.Clients.All;
        var names = clients.ToDictionary(c => c.ClientId, c => c.Name);
        var jobs = _host.Jobs.AllJobs.Take(60).Select(j => new
        {
            clientId = j.ClientId,
            jobId = j.JobId,
            document = j.Options.FileName ?? "Document",
            from = j.ClientId == Ipp.IppPrinterService.NetworkClient.ClientId ? "Phone, tablet or computer"
                : names.TryGetValue(j.ClientId, out var n) ? n : "Removed Mac",
            printer = installed.FirstOrDefault(p => string.Equals(p.QueueName, j.QueueName, StringComparison.OrdinalIgnoreCase))?.DisplayName ?? j.QueueName,
            state = j.State.ToString(),
            message = j.Message,
            pages = j.Pages.Count,
            pagesSent = j.PagesSpooled,
            copies = j.Options.Copies,
            createdAt = j.CreatedAt,
            final = j.State.IsFinal(),
        }).ToList();

        var pairing = _host.Pairing.Active;
        var ippPort = _host.PublicIppPort;
        return new
        {
            agent = new
            {
                state = _host.State.ToString().ToLowerInvariant(),
                detail = _host.StateDetail,
                pcName = s.AgentName,
                hostname = Dns.GetHostName(),
                addresses = AgentHost.LanAddresses().Select(a => new { iface = a.Interface, address = a.Address }),
                version = typeof(AdminServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "",
                fingerprint = _host.CertificateFingerprint,
                macPort = s.Port,
                ippPort,
                standardIppActive = _host.StandardIppActive,
            },
            ip,
            ippUrl = ip is null ? null : ippPort == 631 ? $"ipp://{ip}/ipp/print" : $"ipp://{ip}:{ippPort}/ipp/print",
            windowsUrl = ip is null ? null : $"http://{ip}:{ippPort}/ipp/print",
            setupUrl = SetupUrl(),
            networkDiscovery = s.NetworkDiscovery,
            launchAtSignIn = _desktop.LaunchAtSignIn,
            canManageFirewall = _desktop.CanManageFirewall,
            networkProfiles = _desktop.NetworkProfiles(),
            printers,
            pairing = pairing is null ? null : new { code = pairing.Value.Code, expiresAt = pairing.Value.ExpiresAt },
            macs = clients.Select(c => new { clientId = c.ClientId, name = c.Name, pairedAt = c.CreatedAt, lastSeenAt = c.LastSeenAt, lastAddress = c.LastAddress }),
            jobs,
        };
    }

    // ------------------------------------------------------------------ helpers

    private static async Task<JsonElement> Body(HttpContext http)
    {
        try { return await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, Json, http.RequestAborted); }
        catch (JsonException) { throw new Microsoft.AspNetCore.Http.BadHttpRequestException("Malformed JSON."); }
    }

    private static IResult Reply(object body, int status = 200) =>
        Microsoft.AspNetCore.Http.Results.Json(body, Json, statusCode: status);

    private static readonly Lazy<string> Page = new(() =>
    {
        using var s = typeof(AdminServer).Assembly.GetManifestResourceStream("PrinterShare.Agent.Admin.admin.html")
                      ?? throw new InvalidOperationException("admin.html resource missing");
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    });

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await _app.StopAsync(cts.Token);
            await _app.DisposeAsync();
            _app = null;
        }
    }
}

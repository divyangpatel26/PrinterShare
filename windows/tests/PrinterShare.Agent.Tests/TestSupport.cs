using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PrinterShare.Agent;
using PrinterShare.Agent.Api;
using PrinterShare.Agent.Printing;
using PrinterShare.Agent.Security;
using PrinterShare.Agent.Util;
using SkiaSharp;

namespace PrinterShare.Agent.Tests;

public static class TestPdf
{
    public static readonly SizeD LetterPortrait = new(612, 792);
    public static readonly SizeD LetterLandscape = new(792, 612);

    /// <summary>Creates a PDF whose pages each have a red square in the TOP-LEFT corner and a page label.</summary>
    public static byte[] Create(params SizeD[] pages)
    {
        using var ms = new MemoryStream();
        using (var doc = SKDocument.CreatePdf(ms))
        {
            for (var i = 0; i < pages.Length; i++)
            {
                var p = pages[i];
                using var canvas = doc.BeginPage((float)p.Width, (float)p.Height);
                canvas.Clear(SKColors.White);
                using var red = new SKPaint { Color = SKColors.Red };
                canvas.DrawRect(0, 0, (float)p.Width / 5, (float)p.Height / 5, red);
                using var font = new SKFont(SKTypeface.Default, 48);
                using var black = new SKPaint { Color = SKColors.Black };
                canvas.DrawText($"Page {i + 1}", (float)p.Width / 2 - 80, (float)p.Height / 2, font, black);
                doc.EndPage();
            }
            doc.Close();
        }
        return ms.ToArray();
    }

    public static string WriteTemp(byte[] bytes)
    {
        var path = Path.Combine(Path.GetTempPath(), "ps-test-" + Guid.NewGuid().ToString("N") + ".pdf");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);
}

public sealed class ManualTime : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>A real agent (HTTPS, pairing, jobs) on loopback with the mock printer.</summary>
public sealed class TestAgent : IAsyncDisposable
{
    public string DataDir { get; }
    public MockPrintBackend Backend { get; }
    public AgentHost Host { get; private set; } = null!;
    public int Port { get; }
    public string? Token { get; set; }
    public string? ClientId { get; private set; }

    private TestAgent(string dataDir, MockPrintBackend backend, int port)
    {
        DataDir = dataDir; Backend = backend; Port = port;
    }

    public static async Task<TestAgent> StartAsync(bool shareAll = true, Action<TestAgent>? beforeStart = null, string? dataDir = null, MockPrintBackend? backend = null)
    {
        dataDir ??= Path.Combine(Path.GetTempPath(), "ps-agent-" + Guid.NewGuid().ToString("N"));
        backend ??= new MockPrintBackend(Path.Combine(dataDir, "out")) { PrintDuration = TimeSpan.FromMilliseconds(200) };
        var agent = new TestAgent(dataDir, backend, FreePort());
        agent.Host = new AgentHost(backend, new PassThroughProtector(), new AgentPaths(dataDir));
        agent.Host.Jobs.MonitorInterval = TimeSpan.FromMilliseconds(100);
        agent.Host.Settings.Update(s =>
        {
            s.Port = agent.Port;
            s.AirPrintPort = FreePort();
            s.StandardIppPort = FreePort();
            if (shareAll) s.SharedPrinters = backend.ListInstalledPrinters().Select(p => p.QueueName).ToList();
        });
        beforeStart?.Invoke(agent);
        await agent.Host.StartAsync(IPAddress.Loopback);
        if (agent.Host.State != AgentRunState.Running) throw new Exception("Agent failed: " + agent.Host.StateDetail);
        return agent;
    }

    /// <summary>Restart against the same data directory (simulates closing and reopening the agent).</summary>
    public async Task<TestAgent> RestartAsync(Action<TestAgent>? beforeStart = null)
    {
        await Host.DisposeAsync();
        var next = await StartAsync(shareAll: false, beforeStart, DataDir, Backend);
        next.Token = Token; next.ClientId = ClientId;
        return next;
    }

    public static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>HttpClient that pins the agent certificate by SHA-256 fingerprint, like the Mac app.</summary>
    public HttpClient Client(string? pinnedFingerprint = null, bool auth = true)
    {
        var expected = pinnedFingerprint ?? Host.CertificateFingerprint;
        var handler = new SocketsHttpHandler
        {
            SslOptions =
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    cert is not null && Fingerprint.Format(SHA256.HashData(cert.GetRawCertData())) == expected,
            },
        };
        var c = new HttpClient(handler) { BaseAddress = new Uri($"https://127.0.0.1:{Port}/") };
        if (auth && Token is not null) c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return c;
    }

    public async Task PairAsync(string name = "Test Mac")
    {
        var code = Host.Pairing.StartPairing().Code;
        using var c = Client(auth: false);
        var resp = await c.PostAsync("v1/pair", JsonContent(new PairRequest(code, name)));
        resp.EnsureSuccessStatusCode();
        var pair = await Read<PairResponse>(resp);
        Token = pair.Token; ClientId = pair.ClientId;
    }

    public static StringContent JsonContent<T>(T value) =>
        new(JsonSerializer.Serialize(value, ApiJson.Options), Encoding.UTF8, "application/json");

    public static async Task<T> Read<T>(HttpResponseMessage r) =>
        JsonSerializer.Deserialize<T>(await r.Content.ReadAsStringAsync(), ApiJson.Options)!;

    public static HttpRequestMessage JobRequest(string jobId, byte[] pdf, PrintOptions options, string? sha = null, HttpContent? content = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Put, $"v1/jobs/{jobId}")
        {
            Content = content ?? new ByteArrayContent(pdf),
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        req.Headers.Add(ApiServer.ShaHeader, sha ?? Convert.ToHexStringLower(SHA256.HashData(pdf)));
        var json = JsonSerializer.SerializeToUtf8Bytes(options, ApiJson.Options);
        req.Headers.Add(ApiServer.OptionsHeader, Convert.ToBase64String(json).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
        return req;
    }

    public string PrinterId(string queue) => PrinterRegistry.IdFor(queue);

    public async Task<JobStatusResponse> WaitForAsync(HttpClient c, string jobId, Func<JobStatusResponse, bool> done, int timeoutMs = 15000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        JobStatusResponse? last = null;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var r = await c.GetAsync($"v1/jobs/{jobId}");
            if (r.IsSuccessStatusCode)
            {
                last = await Read<JobStatusResponse>(r);
                if (done(last)) return last;
            }
            await Task.Delay(50);
        }
        throw new TimeoutException($"Job {jobId} stuck at {last?.State}: {last?.Message}");
    }

    public async ValueTask DisposeAsync()
    {
        await Host.DisposeAsync();
        try { Directory.Delete(DataDir, true); } catch { }
    }
}

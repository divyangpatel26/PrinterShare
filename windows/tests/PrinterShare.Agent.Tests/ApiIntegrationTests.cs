using System.Net;
using System.Text.Json;
using PrinterShare.Agent.Api;
using PrinterShare.Agent.Jobs;
using PrinterShare.Agent.Printing;
using Xunit;

namespace PrinterShare.Agent.Tests;

/// <summary>End-to-end over real HTTPS on loopback, with the mock printer. Not a physical print.</summary>
public class ApiIntegrationTests
{
    private static string NewJobId() => Guid.NewGuid().ToString();

    private static PrintOptions Opts(TestAgent a, string queue = MockPrintBackend.Laser, string? range = null,
        int copies = 1, DuplexMode duplex = DuplexMode.None, Orientation o = Orientation.Auto) => new()
    {
        PrinterId = a.PrinterId(queue), PageRange = range, Copies = copies, Duplex = duplex, Orientation = o, FileName = "test.pdf",
    };

    [Fact]
    public async Task Info_is_public_and_fingerprint_matches_tls_certificate()
    {
        await using var a = await TestAgent.StartAsync();
        using var c = a.Client(auth: false);
        var info = await TestAgent.Read<AgentInfo>(await c.GetAsync("v1/info"));
        Assert.Equal(1, info.ApiVersion);
        Assert.Equal(a.Host.CertificateFingerprint, info.CertSha256);
        Assert.False(info.PairingOpen);

        // A client pinned to a different fingerprint must refuse the connection.
        using var wrong = a.Client(pinnedFingerprint: "0000 0000");
        await Assert.ThrowsAsync<HttpRequestException>(() => wrong.GetAsync("v1/info"));
    }

    [Fact]
    public async Task Pairing_wrong_code_closed_and_revocation()
    {
        await using var a = await TestAgent.StartAsync();
        using (var anon = a.Client(auth: false))
        {
            var closed = await anon.PostAsync("v1/pair", TestAgent.JsonContent(new PairRequest("123456", "Mac")));
            Assert.Equal(HttpStatusCode.Forbidden, closed.StatusCode);
            Assert.Equal("pairing_closed", (await TestAgent.Read<ErrorResponse>(closed)).Error);

            var code = a.Host.Pairing.StartPairing().Code;
            var bad = await anon.PostAsync("v1/pair", TestAgent.JsonContent(new PairRequest(code == "000000" ? "999999" : "000000", "Mac")));
            Assert.Equal("pairing_code_invalid", (await TestAgent.Read<ErrorResponse>(bad)).Error);

            Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("v1/printers")).StatusCode);
        }

        await a.PairAsync();
        using var c = a.Client();
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("v1/printers")).StatusCode);

        a.Host.RevokeClient(a.ClientId!);
        var after = await c.GetAsync("v1/printers");
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        Assert.Equal("unauthorized", (await TestAgent.Read<ErrorResponse>(after)).Error);
    }

    [Fact]
    public async Task Lists_only_shared_printers_with_capabilities()
    {
        await using var a = await TestAgent.StartAsync(shareAll: false);
        a.Host.Settings.Update(s => s.SharedPrinters = [MockPrintBackend.Basic]);
        await a.PairAsync();
        using var c = a.Client();
        var list = await TestAgent.Read<PrintersResponse>(await c.GetAsync("v1/printers"));
        Assert.Equal([MockPrintBackend.Basic], list.Printers.Select(p => p.Name));

        var caps = await TestAgent.Read<PrinterCapabilities>(await c.GetAsync($"v1/printers/{list.Printers[0].Id}/capabilities"));
        Assert.False(caps.SupportsDuplex);
        Assert.False(caps.SupportsColor);
        Assert.Contains(caps.PaperSizes, p => p.Name == "A4");

        var notShared = await c.GetAsync($"v1/printers/{a.PrinterId(MockPrintBackend.Laser)}/capabilities");
        Assert.Equal("printer_not_shared", (await TestAgent.Read<ErrorResponse>(notShared)).Error);
    }

    [Fact]
    public async Task Prints_selected_pages_in_order_with_mixed_orientation()
    {
        await using var a = await TestAgent.StartAsync();
        await a.PairAsync();
        using var c = a.Client();
        var pdf = TestPdf.Create(TestPdf.LetterPortrait, TestPdf.LetterLandscape, TestPdf.LetterPortrait, TestPdf.LetterLandscape);
        var id = NewJobId();
        var resp = await c.SendAsync(TestAgent.JobRequest(id, pdf, Opts(a, range: "2-4")));
        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
        var first = await TestAgent.Read<JobStatusResponse>(resp);
        Assert.Equal(3, first.PagesToPrint);

        var done = await a.WaitForAsync(c, id, j => j.IsFinal);
        Assert.Equal(JobState.Printed, done.State);
        Assert.Equal(3, done.PagesSpooled);

        var manifest = ReadManifest(a);
        var sides = manifest.GetProperty("sides").EnumerateArray().ToList();
        Assert.Equal([2, 3, 4], sides.Select(s => s.GetProperty("page").GetInt32()));
        Assert.Equal([true, false, true], sides.Select(s => s.GetProperty("rotated").GetBoolean()));

        // Temp document is deleted once Windows has the job.
        Assert.Empty(Directory.GetFiles(a.Host.Paths.Spool));
    }

    [Fact]
    public async Task Duplicate_submission_returns_existing_job_and_never_reprints()
    {
        await using var a = await TestAgent.StartAsync();
        await a.PairAsync();
        using var c = a.Client();
        var pdf = TestPdf.Create(TestPdf.LetterPortrait);
        var id = NewJobId();
        Assert.Equal(HttpStatusCode.Accepted, (await c.SendAsync(TestAgent.JobRequest(id, pdf, Opts(a)))).StatusCode);
        await a.WaitForAsync(c, id, j => j.IsFinal);

        var again = await c.SendAsync(TestAgent.JobRequest(id, pdf, Opts(a)));
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var dup = await TestAgent.Read<JobStatusResponse>(again);
        Assert.True(dup.Duplicate);
        Assert.Equal(JobState.Printed, dup.State);
        Assert.Equal(1, a.Backend.SpoolCallCount);

        // Same id with a different document or settings is rejected.
        var otherDoc = await c.SendAsync(TestAgent.JobRequest(id, TestPdf.Create(TestPdf.LetterLandscape), Opts(a)));
        Assert.Equal(HttpStatusCode.Conflict, otherDoc.StatusCode);
        Assert.Equal("job_id_conflict", (await TestAgent.Read<ErrorResponse>(otherDoc)).Error);
        var otherOpts = await c.SendAsync(TestAgent.JobRequest(id, pdf, Opts(a, copies: 2)));
        Assert.Equal(HttpStatusCode.Conflict, otherOpts.StatusCode);
        Assert.Equal(1, a.Backend.SpoolCallCount);
    }

    [Fact]
    public async Task Job_ids_are_scoped_per_mac()
    {
        await using var a = await TestAgent.StartAsync();
        await a.PairAsync("Mac A");
        using var ca = a.Client();
        var id = NewJobId();
        await ca.SendAsync(TestAgent.JobRequest(id, TestPdf.Create(TestPdf.LetterPortrait), Opts(a)));
        await a.PairAsync("Mac B");
        using var cb = a.Client();
        Assert.Equal(HttpStatusCode.NotFound, (await cb.GetAsync($"v1/jobs/{id}")).StatusCode);
    }

    [Fact]
    public async Task Interrupted_or_corrupted_uploads_create_nothing()
    {
        await using var a = await TestAgent.StartAsync();
        await a.PairAsync();
        using var c = a.Client();
        var pdf = TestPdf.Create(TestPdf.LetterPortrait, TestPdf.LetterPortrait);
        var id = NewJobId();

        // Wrong checksum (e.g. corrupted in transit).
        var bad = await c.SendAsync(TestAgent.JobRequest(id, pdf, Opts(a), sha: new string('a', 64)));
        Assert.Equal("checksum_mismatch", (await TestAgent.Read<ErrorResponse>(bad)).Error);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"v1/jobs/{id}")).StatusCode);

        // Connection drops mid-upload.
        var content = new StreamContent(new FailingStream(pdf, failAfter: pdf.Length / 2));
        content.Headers.ContentLength = pdf.Length;
        await Assert.ThrowsAnyAsync<Exception>(() => c.SendAsync(TestAgent.JobRequest(id, pdf, Opts(a), content: content)));
        await Task.Delay(300);
        using var c2 = a.Client();
        Assert.Equal(HttpStatusCode.NotFound, (await c2.GetAsync($"v1/jobs/{id}")).StatusCode);
        Assert.Empty(Directory.GetFiles(a.Host.Paths.Spool));

        // Retrying with the same id now succeeds and prints once.
        Assert.Equal(HttpStatusCode.Accepted, (await c2.SendAsync(TestAgent.JobRequest(id, pdf, Opts(a)))).StatusCode);
        Assert.Equal(JobState.Printed, (await a.WaitForAsync(c2, id, j => j.IsFinal)).State);
        Assert.Equal(1, a.Backend.SpoolCallCount);
    }

    [Fact]
    public async Task Validation_errors_are_specific()
    {
        await using var a = await TestAgent.StartAsync(beforeStart: t => t.Host.Settings.Update(s => { s.MaxPages = 3; s.MaxUploadMegabytes = 1; }));
        await a.PairAsync();
        using var c = a.Client();
        var pdf = TestPdf.Create(TestPdf.LetterPortrait, TestPdf.LetterPortrait);

        async Task<string> Err(HttpRequestMessage req) => (await TestAgent.Read<ErrorResponse>(await c.SendAsync(req))).Error;

        Assert.Equal("invalid_page_range", await Err(TestAgent.JobRequest(NewJobId(), pdf, Opts(a, range: "1-5"))));
        Assert.Equal("invalid_page_range", await Err(TestAgent.JobRequest(NewJobId(), pdf, Opts(a, range: "x"))));
        Assert.Equal("unsupported_setting", await Err(TestAgent.JobRequest(NewJobId(), pdf, Opts(a, MockPrintBackend.Basic, duplex: DuplexMode.LongEdge))));
        Assert.Equal("unsupported_setting", await Err(TestAgent.JobRequest(NewJobId(), pdf, Opts(a) with { PaperSizeId = "nope" })));
        Assert.Equal("unsupported_setting", await Err(TestAgent.JobRequest(NewJobId(), pdf, Opts(a, copies: 0))));
        Assert.Equal("encrypted_pdf", await Err(TestAgent.JobRequest(NewJobId(), File.ReadAllBytes(TestPdf.Fixture("encrypted.pdf")), Opts(a))));
        Assert.Equal("truncated_pdf", await Err(TestAgent.JobRequest(NewJobId(), pdf[..(pdf.Length / 2)], Opts(a))));
        Assert.Equal("invalid_pdf", await Err(TestAgent.JobRequest(NewJobId(), "not a pdf, just some text bytes"u8.ToArray(), Opts(a))));
        Assert.Equal("too_many_pages", await Err(TestAgent.JobRequest(NewJobId(), TestPdf.Create(Enumerable.Repeat(TestPdf.LetterPortrait, 4).ToArray()), Opts(a))));
        // Oversized: the agent answers before reading the body; Expect: 100-continue lets the client see that answer.
        var big = TestAgent.JobRequest(NewJobId(), new byte[2 * 1024 * 1024], Opts(a));
        big.Headers.ExpectContinue = true;
        Assert.Equal("file_too_large", await Err(big));
        var info = await TestAgent.Read<AgentInfo>(await c.GetAsync("v1/info"));
        Assert.Equal(1024 * 1024, info.MaxUploadBytes);
        Assert.Equal(3, info.MaxPages);
        Assert.Equal("printer_not_found", await Err(TestAgent.JobRequest(NewJobId(), pdf, Opts(a) with { PrinterId = "p_missing" })));
        Assert.Equal("invalid_request", await Err(TestAgent.JobRequest("bad id!", pdf, Opts(a))));
        Assert.Equal(0, a.Backend.SpoolCallCount);
        Assert.Empty(Directory.GetFiles(a.Host.Paths.Spool));
    }

    [Fact]
    public async Task Agent_side_copies_when_driver_cannot()
    {
        await using var a = await TestAgent.StartAsync();
        await a.PairAsync();
        using var c = a.Client();
        var id = NewJobId();
        await c.SendAsync(TestAgent.JobRequest(id, TestPdf.Create(TestPdf.LetterPortrait, TestPdf.LetterPortrait), Opts(a, MockPrintBackend.Basic, copies: 3)));
        var done = await a.WaitForAsync(c, id, j => j.IsFinal);
        Assert.Equal(6, done.PagesSpooled);
        var m = ReadManifest(a);
        Assert.False(m.GetProperty("driver_copies").GetBoolean());
        Assert.Equal([1, 2, 1, 2, 1, 2], m.GetProperty("sides").EnumerateArray().Select(s => s.GetProperty("page").GetInt32()));
    }

    [Fact]
    public async Task Offline_printer_keeps_job_waiting_with_clear_message()
    {
        await using var a = await TestAgent.StartAsync();
        await a.PairAsync();
        using var c = a.Client();
        var list = await TestAgent.Read<PrintersResponse>(await c.GetAsync("v1/printers"));
        Assert.Equal(PrinterStatus.Offline, list.Printers.Single(p => p.Name == MockPrintBackend.Offline).Status);

        var id = NewJobId();
        await c.SendAsync(TestAgent.JobRequest(id, TestPdf.Create(TestPdf.LetterPortrait), Opts(a, MockPrintBackend.Offline)));
        var waiting = await a.WaitForAsync(c, id, j => j.Message.Contains("offline"));
        Assert.Equal(JobState.SentToWindows, waiting.State);
        Assert.False(waiting.IsFinal);

        var cancel = await TestAgent.Read<CancelResponse>(await c.PostAsync($"v1/jobs/{id}/cancel", null));
        Assert.Equal(CancelResult.CancelRequestedBestEffort, cancel.Result);
        Assert.Equal(JobState.Cancelled, (await a.WaitForAsync(c, id, j => j.IsFinal)).State);
    }

    [Fact]
    public async Task Cancel_before_spooling_is_reliable_and_during_spooling_is_best_effort()
    {
        await using var a = await TestAgent.StartAsync();
        a.Backend.PerSideDelay = TimeSpan.FromMilliseconds(400);
        await a.PairAsync();
        using var c = a.Client();
        var pdf = TestPdf.Create(Enumerable.Repeat(TestPdf.LetterPortrait, 6).ToArray());
        var first = NewJobId();
        var second = NewJobId();
        await c.SendAsync(TestAgent.JobRequest(first, pdf, Opts(a)));
        await c.SendAsync(TestAgent.JobRequest(second, pdf, Opts(a)));
        await a.WaitForAsync(c, first, j => j.State == JobState.Spooling && j.PagesSpooled >= 1);

        var c2 = await TestAgent.Read<CancelResponse>(await c.PostAsync($"v1/jobs/{second}/cancel", null));
        Assert.Equal(CancelResult.Cancelled, c2.Result);
        Assert.Equal(JobState.Cancelled, c2.Job.State);

        var c1 = await TestAgent.Read<CancelResponse>(await c.PostAsync($"v1/jobs/{first}/cancel", null));
        Assert.Equal(CancelResult.CancelRequestedBestEffort, c1.Result);
        var j1 = await a.WaitForAsync(c, first, j => j.IsFinal);
        Assert.Equal(JobState.Cancelled, j1.State);
        Assert.Contains("may still print", j1.Message);
        Assert.Equal(1, a.Backend.SpoolCallCount); // second job never reached the spooler
    }

    [Fact]
    public async Task Driver_failure_mid_job_reports_uncertainty_not_retry()
    {
        await using var a = await TestAgent.StartAsync();
        a.Backend.FailAfterSides = 2;
        await a.PairAsync();
        using var c = a.Client();
        var id = NewJobId();
        await c.SendAsync(TestAgent.JobRequest(id, TestPdf.Create(Enumerable.Repeat(TestPdf.LetterPortrait, 4).ToArray()), Opts(a)));
        var j = await a.WaitForAsync(c, id, x => x.IsFinal);
        Assert.Equal(JobState.OutcomeUnknown, j.State);
        Assert.Equal(1, a.Backend.SpoolCallCount);
    }

    [Fact]
    public async Task Restart_recovery_requeues_unspooled_and_flags_interrupted_spooling()
    {
        var a = await TestAgent.StartAsync();
        await a.PairAsync();
        var printer = a.PrinterId(MockPrintBackend.Laser);
        var dataDir = a.DataDir;

        // Stop the agent (keeping its data dir), then write the state a crash would leave behind.
        await a.Host.DisposeAsync();

        var pdfPath = Path.Combine(dataDir, "spool", "pending.pdf");
        File.WriteAllBytes(pdfPath, TestPdf.Create(TestPdf.LetterPortrait));
        var store = new JobStore(Path.Combine(dataDir, "jobs.json"));
        JobRecord Rec(string id, JobState s, string doc, string? spool) => new()
        {
            ClientId = a.ClientId!, JobId = id, Sha256 = new string('0', 64), OptionsKey = "k", QueueName = MockPrintBackend.Laser,
            DocumentName = doc, State = s, SpoolPath = spool, Pages = [0], PageSizes = [TestPdf.LetterPortrait],
            Options = new PrintOptions { PrinterId = printer }, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        };
        store.TryAdd(Rec("received-job", JobState.Received, "doc-received", pdfPath));
        store.TryAdd(Rec("crashed-mid-spool", JobState.Spooling, "doc-crashed", null));
        store.TryAdd(Rec("crashed-after-accept", JobState.Spooling, "doc-accepted", null));
        File.WriteAllBytes(Path.Combine(dataDir, "spool", "orphan.pdf"), [1, 2, 3]);
        a.Backend.PrintDuration = TimeSpan.FromSeconds(1);
        a.Backend.InjectQueuedJob(MockPrintBackend.Laser, "doc-accepted"); // Windows already has this one

        await using var b = await TestAgent.StartAsync(shareAll: true, dataDir: dataDir, backend: a.Backend);
        b.Token = a.Token;
        using var c = b.Client();

        Assert.Equal(JobState.Printed, (await b.WaitForAsync(c, "received-job", j => j.IsFinal)).State);
        var crashed = await b.WaitForAsync(c, "crashed-mid-spool", j => j.IsFinal);
        Assert.Equal(JobState.OutcomeUnknown, crashed.State);
        Assert.Contains("Check the printer", crashed.Message);
        var accepted = await b.WaitForAsync(c, "crashed-after-accept", j => j.IsFinal);
        Assert.Equal(JobState.Printed, accepted.State);
        Assert.False(File.Exists(Path.Combine(dataDir, "spool", "orphan.pdf")));
        Assert.Equal(1, a.Backend.SpoolCallCount); // only the never-spooled job was spooled
        try { Directory.Delete(dataDir, true); } catch { }
    }

    [Fact]
    public async Task Queue_limit_is_enforced()
    {
        await using var a = await TestAgent.StartAsync(beforeStart: t => t.Host.Settings.Update(s => s.MaxQueuedJobs = 1));
        a.Backend.PerSideDelay = TimeSpan.FromMilliseconds(500);
        await a.PairAsync();
        using var c = a.Client();
        var pdf = TestPdf.Create(TestPdf.LetterPortrait, TestPdf.LetterPortrait);
        await c.SendAsync(TestAgent.JobRequest(NewJobId(), pdf, Opts(a)));
        var full = await c.SendAsync(TestAgent.JobRequest(NewJobId(), pdf, Opts(a)));
        Assert.Equal((HttpStatusCode)429, full.StatusCode);
        Assert.Equal("queue_full", (await TestAgent.Read<ErrorResponse>(full)).Error);
    }

    private static JsonElement ReadManifest(TestAgent a)
    {
        var file = Directory.GetFiles(Path.Combine(a.DataDir, "out"), "manifest.json", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc).First();
        return JsonDocument.Parse(File.ReadAllText(file)).RootElement;
    }

    private sealed class FailingStream(byte[] data, int failAfter) : Stream
    {
        private int _pos;
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= failAfter) throw new IOException("Simulated network drop");
            var n = Math.Min(Math.Min(count, failAfter - _pos), 4096);
            Array.Copy(data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }
}

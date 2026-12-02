using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using PrinterShare.Agent.Api;
using PrinterShare.Agent.Config;
using PrinterShare.Agent.Pdf;
using PrinterShare.Agent.Printing;
using PrinterShare.Agent.Util;

namespace PrinterShare.Agent.Jobs;

/// <summary>Persisted job state. Enough to answer status queries and recover safely after a restart.</summary>
public sealed class JobRecord
{
    public required string ClientId { get; set; }
    public required string JobId { get; set; }
    public required string Sha256 { get; set; }
    public required string OptionsKey { get; set; }
    public required PrintOptions Options { get; set; }
    public required string QueueName { get; set; }
    public required string DocumentName { get; set; }
    public JobState State { get; set; }
    public string Message { get; set; } = "";
    public string? ErrorCode { get; set; }
    public List<int> Pages { get; set; } = [];
    public List<SizeD> PageSizes { get; set; } = [];
    public int PagesSpooled { get; set; }
    public string? SpoolPath { get; set; }
    public bool SeenInQueue { get; set; }
    public bool PrintedSeen { get; set; }
    public bool CancelRequested { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    /// <summary>Set for jobs that arrived through the macOS print system (IPP).</summary>
    public int? IppJobId { get; set; }

    public string Key => JobStore.KeyOf(ClientId, JobId);

    public JobStatusResponse ToResponse(bool duplicate = false) => new(
        JobId, State, Message, ErrorCode, Options.PrinterId, QueueName, Options.FileName,
        Pages.Count, PagesSpooled, CreatedAt, UpdatedAt, State.IsFinal(), duplicate);
}

public sealed class JobStore
{
    private readonly string _file;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, JobRecord> _jobs;

    public JobStore(string file)
    {
        _file = file;
        _jobs = (AtomicFile.ReadJson<List<JobRecord>>(file, ApiJson.Options) ?? []).ToDictionary(j => j.Key);
    }

    public static string KeyOf(string clientId, string jobId) => clientId + "/" + jobId;

    public JobRecord? Get(string key) { lock (_gate) return _jobs.GetValueOrDefault(key); }

    public IReadOnlyList<JobRecord> All() { lock (_gate) return _jobs.Values.OrderByDescending(j => j.CreatedAt).ToArray(); }

    public bool TryAdd(JobRecord r)
    {
        lock (_gate)
        {
            if (!_jobs.TryAdd(r.Key, r)) return false;
            Save();
            return true;
        }
    }

    /// <summary>Mutates a record under the store lock and persists it. Returns false if the record is gone.</summary>
    public bool Update(string key, Action<JobRecord> change, bool persist = true)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(key, out var r)) return false;
            change(r);
            r.UpdatedAt = DateTimeOffset.UtcNow;
            if (persist) Save();
            return true;
        }
    }

    public void RemoveWhere(Func<JobRecord, bool> predicate)
    {
        lock (_gate)
        {
            foreach (var k in _jobs.Where(kv => predicate(kv.Value)).Select(kv => kv.Key).ToList()) _jobs.Remove(k);
            Save();
        }
    }

    private void Save() => AtomicFile.WriteJson(_file, _jobs.Values.ToList(), ApiJson.Options);
}

/// <summary>
/// Owns the job lifecycle: idempotent submission, a single sequential print worker, Windows queue monitoring,
/// cancellation, restart recovery, and temp-file cleanup.
/// </summary>
public sealed partial class JobManager : IDisposable
{
    private readonly JobStore _store;
    private readonly PrinterRegistry _printers;
    private readonly IPrintBackend _backend;
    private readonly SettingsStore _settings;
    private readonly AgentPaths _paths;
    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _active = new();
    private readonly ConcurrentDictionary<string, byte> _uploading = new();
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _worker, _monitor;

    public TimeSpan MonitorInterval { get; set; } = TimeSpan.FromSeconds(2);

    public event Action? JobsChanged;

    public JobManager(JobStore store, PrinterRegistry printers, IPrintBackend backend, SettingsStore settings, AgentPaths paths)
    {
        _store = store; _printers = printers; _backend = backend; _settings = settings; _paths = paths;
    }

    public IReadOnlyList<JobRecord> AllJobs => _store.All();

    /// <summary>Removes finished jobs (printed, failed, cancelled…) from the history. Jobs still waiting or printing
    /// stay, because they are still being tracked. Returns how many were removed.</summary>
    public int ClearFinished()
    {
        var removed = _store.All().Count(j => j.State.IsFinal());
        if (removed == 0) return 0;
        _store.RemoveWhere(j => j.State.IsFinal());
        AgentLog.Info($"Activity cleared ({removed} finished job(s) removed)");
        JobsChanged?.Invoke();
        return removed;
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{8,64}$")]
    private static partial Regex JobIdPattern();

    public void Start()
    {
        Recover();
        _worker = Task.Factory.StartNew(WorkerLoop, TaskCreationOptions.LongRunning).Unwrap();
        _monitor = Task.Run(MonitorLoop);
    }

    // ---------------------------------------------------------------- submission

    public async Task<(JobStatusResponse Job, bool Created)> SubmitAsync(
        string clientId, string jobId, string declaredSha256, PrintOptions options, long? contentLength, Stream body, CancellationToken ct)
    {
        if (!JobIdPattern().IsMatch(jobId))
            throw new ApiException(400, "invalid_request", "Job id must be 8–64 characters of A–Z, a–z, 0–9, '-' or '_'.");
        declaredSha256 = declaredSha256.Trim().ToLowerInvariant();
        if (declaredSha256.Length != 64 || !declaredSha256.All(Uri.IsHexDigit))
            throw new ApiException(400, "invalid_request", "X-Content-SHA256 must be the hex SHA-256 of the PDF.");

        var key = JobStore.KeyOf(clientId, jobId);
        var optionsKey = options.CanonicalKey();

        // Idempotency: decided from the declared hash BEFORE reading the body, so a retry never re-uploads or re-prints.
        if (CheckExisting(key, declaredSha256, optionsKey) is { } existing) return (existing, false);

        if (!_uploading.TryAdd(key, 0))
            throw new ApiException(409, "upload_in_progress", "This job is already being uploaded. Wait, then check its status.");
        string? tmp = null;
        try
        {
            var s = _settings.Current;
            if (contentLength is null)
                throw new ApiException(411, "invalid_request", "Content-Length is required.");
            if (contentLength > s.MaxUploadBytes)
                throw new ApiException(413, "file_too_large", $"The PDF is larger than this PC's limit of {s.MaxUploadMegabytes} MB.");
            var queue = Precheck(options);

            // Stream to a private temp file while hashing.
            tmp = NewSpoolPath();
            long written = 0;
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                var buffer = new byte[81920];
                int n;
                while ((n = await body.ReadAsync(buffer, ct)) > 0)
                {
                    written += n;
                    if (written > contentLength || written > s.MaxUploadBytes)
                        throw new ApiException(413, "file_too_large", "The upload is larger than declared.");
                    sha.AppendData(buffer, 0, n);
                    await fs.WriteAsync(buffer.AsMemory(0, n), ct);
                }
            }
            if (written != contentLength)
                throw new ApiException(400, "upload_incomplete", "The upload ended early. Nothing was printed; send it again.");
            var actual = Convert.ToHexStringLower(sha.GetHashAndReset());
            if (actual != declaredSha256)
                throw new ApiException(400, "checksum_mismatch", "The file arrived damaged (checksum mismatch). Nothing was printed; send it again.");

            var record = Register(clientId, jobId, tmp, actual, written, options, queue, ippJobId: null);
            tmp = null; // owned by the record now
            return (record.ToResponse(), true);
        }
        finally
        {
            _uploading.TryRemove(key, out _);
            if (tmp is not null) TryDelete(tmp);
        }
    }

    public string NewSpoolPath() => Path.Combine(_paths.Spool, Guid.NewGuid().ToString("N") + ".pdf");

    /// <summary>Checks queue capacity and options before any document bytes are accepted. Returns the Windows queue.</summary>
    public string Precheck(PrintOptions options)
    {
        var pending = _store.All().Count(j => j.State is JobState.Received or JobState.Preparing or JobState.Spooling);
        if (pending >= _settings.Current.MaxQueuedJobs)
            throw new ApiException(429, "queue_full", $"The PC already has {pending} jobs waiting. Try again when some finish.");
        return _printers.ValidateOptions(options).Queue;
    }

    /// <summary>Validates a fully received document and queues it. On success the record owns <paramref name="tmp"/>;
    /// on failure (ApiException) the caller must delete it.</summary>
    public JobRecord Register(string clientId, string jobId, string tmp, string sha256, long bytes, PrintOptions options,
        string queue, int? ippJobId)
    {
        var info = PdfEngine.Inspect(tmp, _settings.Current.MaxPages);
        if (!info.Ok)
        {
            var (status, code) = info.Problem switch
            {
                PdfProblem.Encrypted => (422, "encrypted_pdf"),
                PdfProblem.Truncated => (422, "truncated_pdf"),
                PdfProblem.TooManyPages => (413, "too_many_pages"),
                _ => (422, "invalid_pdf"),
            };
            throw new ApiException(status, code, info.Message);
        }

        IReadOnlyList<int> pages;
        try { pages = PageRange.Parse(options.PageRange, info.PageCount); }
        catch (PageRange.PageRangeException ex) { throw new ApiException(422, "invalid_page_range", ex.Message, "page_range"); }

        var now = DateTimeOffset.UtcNow;
        var record = new JobRecord
        {
            ClientId = clientId, JobId = jobId, Sha256 = sha256, OptionsKey = options.CanonicalKey(), Options = options,
            QueueName = queue, DocumentName = DocumentNameFor(clientId, jobId, options.FileName),
            State = JobState.Received, Message = "Received by the PC. Waiting to print.",
            Pages = pages.ToList(), PageSizes = info.PageSizesPt.ToList(), SpoolPath = tmp,
            CreatedAt = now, UpdatedAt = now, IppJobId = ippJobId,
        };
        if (!_store.TryAdd(record))
            throw new ApiException(409, "upload_in_progress", "This job id was just created by another request.");
        AgentLog.Info($"Job {jobId} received from {clientId}{(ippJobId is null ? "" : " via IPP (phone, tablet or computer)")}: {bytes} bytes, {pages.Count} page(s), queue '{queue}'");
        _queue.Writer.TryWrite(record.Key);
        JobsChanged?.Invoke();
        return record;
    }

    private int _ippJobCounter = -1;

    /// <summary>IPP job ids are small integers, unique per agent installation.</summary>
    public int NextIppJobId()
    {
        if (_ippJobCounter < 0)
            Interlocked.CompareExchange(ref _ippJobCounter, _store.All().Select(j => j.IppJobId ?? 0).DefaultIfEmpty(0).Max(), -1);
        return Interlocked.Increment(ref _ippJobCounter);
    }

    public JobRecord? FindByIppId(string clientId, int ippJobId) =>
        _store.All().FirstOrDefault(j => j.ClientId == clientId && j.IppJobId == ippJobId);

    public JobRecord? Find(string clientId, string jobId) => _store.Get(JobStore.KeyOf(clientId, jobId));

    private JobStatusResponse? CheckExisting(string key, string sha, string optionsKey)
    {
        var existing = _store.Get(key);
        if (existing is null) return null;
        if (existing.Sha256 != sha || existing.OptionsKey != optionsKey)
            throw new ApiException(409, "job_id_conflict",
                "This job id was already used for a different document or different settings. Nothing new was printed.");
        AgentLog.Info($"Duplicate submission of job {existing.JobId}; returning existing status {existing.State}");
        return existing.ToResponse(duplicate: true);
    }

    public JobStatusResponse? GetStatus(string clientId, string jobId) =>
        _store.Get(JobStore.KeyOf(clientId, jobId))?.ToResponse();

    public IReadOnlyList<JobStatusResponse> RecentFor(string clientId, int max = 50) =>
        _store.All().Where(j => j.ClientId == clientId).Take(max).Select(j => j.ToResponse()).ToArray();

    // ---------------------------------------------------------------- cancellation

    public CancelResponse Cancel(string clientId, string jobId)
    {
        var key = JobStore.KeyOf(clientId, jobId);
        var r = _store.Get(key) ?? throw new ApiException(404, "job_not_found", "The PC has no job with that id.");
        CancelResult result;
        string message;
        switch (r.State)
        {
            case var s when s.IsFinal():
                result = CancelResult.AlreadyFinal; message = "The job is already finished.";
                break;
            case JobState.Received:
                _store.Update(key, j => { j.State = JobState.Cancelled; j.Message = "Cancelled before anything was sent to the printer."; j.CancelRequested = true; });
                DeleteSpoolFile(key);
                result = CancelResult.Cancelled; message = "Cancelled. Nothing was sent to the printer.";
                break;
            case JobState.Preparing or JobState.Spooling:
                _store.Update(key, j => { j.CancelRequested = true; j.Message = "Stopping…"; });
                if (_active.TryGetValue(key, out var cts)) cts.Cancel();
                result = CancelResult.CancelRequestedBestEffort;
                message = "Stopping. Pages already handed to Windows may still print.";
                break;
            case JobState.SentToWindows or JobState.Printing:
                if (_backend.TryCancelQueuedJob(r.QueueName, r.DocumentName))
                {
                    _store.Update(key, j => { j.State = JobState.CancelRequested; j.CancelRequested = true; j.Message = "Asked Windows to cancel. Pages already at the printer may still print."; });
                    result = CancelResult.CancelRequestedBestEffort; message = "Asked Windows to cancel (best effort).";
                }
                else
                {
                    result = CancelResult.TooLate; message = "Windows no longer has this job; it may already have printed.";
                }
                break;
            default: // CancelRequested
                result = CancelResult.CancelRequestedBestEffort; message = "Cancellation already requested.";
                break;
        }
        AgentLog.Info($"Cancel job {jobId}: {result}");
        JobsChanged?.Invoke();
        return new CancelResponse(result, message, _store.Get(key)!.ToResponse());
    }

    /// <summary>Called when a Mac is revoked: anything not yet handed to Windows is cancelled.</summary>
    public void CancelPendingForClient(string clientId)
    {
        foreach (var j in _store.All().Where(j => j.ClientId == clientId && j.State is JobState.Received or JobState.Preparing or JobState.Spooling))
            Cancel(clientId, j.JobId);
    }

    // ---------------------------------------------------------------- worker

    private async Task WorkerLoop()
    {
        try
        {
            await foreach (var key in _queue.Reader.ReadAllAsync(_shutdown.Token))
            {
                try { Process(key); }
                catch (Exception ex)
                {
                    AgentLog.Error($"Worker error on {key}: {ex}");
                }
                JobsChanged?.Invoke();
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Process(string key)
    {
        var r = _store.Get(key);
        if (r is null || r.State != JobState.Received) return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        _active[key] = cts;
        var keepDocument = false;
        try
        {
            _store.Update(key, j => { j.State = JobState.Preparing; j.Message = "Preparing pages."; });
            JobsChanged?.Invoke();

            try { _printers.ValidateOptions(r.Options); }
            catch (ApiException ex)
            {
                Fail(key, ex.Error, ex.Message);
                return;
            }
            if (r.SpoolPath is null || !File.Exists(r.SpoolPath)) { Fail(key, "document_missing", "The document is no longer on the PC. Send it again."); return; }
            if (_shutdown.IsCancellationRequested && !(_store.Get(key)?.CancelRequested ?? false))
            {
                // Agent is quitting: nothing reached Windows, so leave it queued for the next start.
                _store.Update(key, j => { j.State = JobState.Received; j.Message = "Received by the PC. Waiting to print."; });
                keepDocument = true;
                return;
            }
            if (cts.IsCancellationRequested || (_store.Get(key)?.CancelRequested ?? false))
            {
                _store.Update(key, j => { j.State = JobState.Cancelled; j.Message = "Cancelled before anything was sent to the printer."; });
                return;
            }

            // Persist "spooling" BEFORE touching the spooler: if we crash after this point, recovery reports
            // "outcome unknown" instead of printing a second copy.
            _store.Update(key, j => { j.State = JobState.Spooling; j.Message = "Sending pages to Windows."; j.PagesSpooled = 0; });
            JobsChanged?.Invoke();

            var lastSave = DateTime.UtcNow;
            SpoolResult result;
            try
            {
                result = _backend.Spool(new SpoolRequest(key, r.QueueName, r.DocumentName, r.SpoolPath, r.Pages, r.PageSizes,
                    r.Options, _settings.Current.RenderDpi, sides =>
                    {
                        var persist = DateTime.UtcNow - lastSave > TimeSpan.FromSeconds(2);
                        if (persist) lastSave = DateTime.UtcNow;
                        _store.Update(key, j => j.PagesSpooled = sides, persist);
                        JobsChanged?.Invoke();
                    }), cts.Token);
            }
            catch (Exception ex)
            {
                AgentLog.Error($"Spool exception for {r.JobId}: {ex.GetType().Name}: {ex.Message}");
                var spooled = _store.Get(key)?.PagesSpooled ?? 0;
                result = new SpoolResult(SpoolResultKind.Failed, spooled, "spool_failed", ex.Message);
            }

            switch (result.Kind)
            {
                case SpoolResultKind.Completed:
                    _store.Update(key, j =>
                    {
                        j.State = JobState.SentToWindows; j.PagesSpooled = result.SidesSpooled;
                        j.Message = "Windows accepted the job. Waiting for the printer.";
                    });
                    AgentLog.Info($"Job {r.JobId} spooled ({result.SidesSpooled} sides)");
                    break;
                case SpoolResultKind.Cancelled:
                    _store.Update(key, j =>
                    {
                        j.State = JobState.Cancelled; j.PagesSpooled = result.SidesSpooled;
                        j.Message = result.SidesSpooled == 0
                            ? "Cancelled before anything was sent to the printer."
                            : "Stopped while sending to Windows. Pages already sent may still print.";
                    });
                    break;
                default:
                    if (result.SidesSpooled == 0)
                        Fail(key, result.ErrorCode ?? "spool_failed", "Windows could not print this job: " + (result.Error ?? "unknown error"));
                    else
                        _store.Update(key, j =>
                        {
                            j.State = JobState.OutcomeUnknown; j.ErrorCode = result.ErrorCode; j.PagesSpooled = result.SidesSpooled;
                            j.Message = $"Printing failed after {result.SidesSpooled} page(s) were sent to Windows; some may print. Check the printer before resending.";
                        });
                    break;
            }
        }
        finally
        {
            _active.TryRemove(key, out _);
            if (!keepDocument) DeleteSpoolFile(key);
        }
    }

    private void Fail(string key, string code, string message)
    {
        _store.Update(key, j => { j.State = JobState.Failed; j.ErrorCode = code; j.Message = message; });
        AgentLog.Warn($"Job {key} failed: {code}");
    }

    // ---------------------------------------------------------------- monitoring

    private async Task MonitorLoop()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            try { await Task.Delay(MonitorInterval, _shutdown.Token); }
            catch (OperationCanceledException) { return; }
            try { MonitorOnce(); }
            catch (Exception ex) { AgentLog.Error($"Monitor error: {ex.Message}"); }
        }
    }

    public void MonitorOnce()
    {
        var changed = false;
        foreach (var r in _store.All().Where(j => j.State is JobState.SentToWindows or JobState.Printing or JobState.CancelRequested))
        {
            if (r.State == JobState.CancelRequested && r.SpoolPath is not null && _active.ContainsKey(r.Key)) continue;
            QueueJobObservation obs;
            try { obs = _backend.ObserveJob(r.QueueName, r.DocumentName); }
            catch (Exception ex) { AgentLog.Warn($"Queue query failed for {r.JobId}: {ex.Message}"); continue; }

            var before = (r.State, r.Message);
            _store.Update(r.Key, j =>
            {
                if (obs.Found)
                {
                    j.SeenInQueue = true;
                    if (obs.IsPrinted || obs.IsCompleted) j.PrintedSeen = true;
                    if (j.State == JobState.CancelRequested) return;
                    if (j.PrintedSeen)
                    {
                        j.State = JobState.Printed; j.Message = "Windows reports the job printed.";
                    }
                    else if (obs.ProblemText is { } problem)
                    {
                        j.Message = $"Waiting in the Windows queue: {problem}.";
                    }
                    else if (obs.IsPrinting)
                    {
                        j.State = JobState.Printing; j.Message = "Printing.";
                    }
                }
                else
                {
                    if (j.State == JobState.CancelRequested)
                    {
                        j.State = j.PrintedSeen ? JobState.Printed : JobState.Cancelled;
                        j.Message = j.PrintedSeen ? "Windows reports the job printed before it could be cancelled."
                            : "Cancelled in Windows. Pages already at the printer may still print.";
                    }
                    else if (j.PrintedSeen)
                    {
                        j.State = JobState.Printed; j.Message = "Windows reports the job printed.";
                    }
                    else
                    {
                        j.State = JobState.LeftQueue;
                        j.Message = "Windows finished with the job, but the printer did not confirm it printed. Check the printer.";
                    }
                }
            }, persist: false);
            var after = _store.Get(r.Key);
            if (after is not null && (after.State, after.Message) != before)
            {
                _store.Update(r.Key, _ => { }); // persist
                changed = true;
            }
        }
        if (changed) JobsChanged?.Invoke();
    }

    // ---------------------------------------------------------------- recovery & cleanup

    private void Recover()
    {
        var requeue = new List<JobRecord>();
        foreach (var r in _store.All())
        {
            switch (r.State)
            {
                case JobState.Received or JobState.Preparing:
                    if (r.CancelRequested)
                        _store.Update(r.Key, j => { j.State = JobState.Cancelled; j.Message = "Cancelled before anything was sent to the printer."; });
                    else if (r.SpoolPath is not null && File.Exists(r.SpoolPath))
                    {
                        _store.Update(r.Key, j => { j.State = JobState.Received; j.Message = "Received by the PC. Waiting to print (agent restarted)."; });
                        requeue.Add(r);
                    }
                    else Fail(r.Key, "document_missing", "The agent restarted and the document was lost before printing. Send it again.");
                    break;
                case JobState.Spooling:
                    QueueJobObservation obs;
                    try { obs = _backend.ObserveJob(r.QueueName, r.DocumentName); } catch { obs = QueueJobObservation.NotFound; }
                    if (obs.Found && !obs.IsSpooling)
                        _store.Update(r.Key, j => { j.State = JobState.SentToWindows; j.Message = "Recovered after restart: Windows has the job."; });
                    else
                        _store.Update(r.Key, j =>
                        {
                            j.State = JobState.OutcomeUnknown; j.ErrorCode = "agent_interrupted";
                            j.Message = "The agent stopped while sending this job to Windows. It may have printed partly or fully. Check the printer before printing again.";
                        });
                    AgentLog.Warn($"Recovered job {r.JobId} from 'spooling' as {_store.Get(r.Key)!.State}");
                    break;
            }
        }

        // Delete documents that no waiting job needs (crash leftovers, finished jobs).
        var keep = new HashSet<string>(_store.All().Where(j => j.State == JobState.Received && j.SpoolPath is not null)
            .Select(j => Path.GetFullPath(j.SpoolPath!)), StringComparer.OrdinalIgnoreCase);
        foreach (var f in Directory.EnumerateFiles(_paths.Spool))
            if (!keep.Contains(Path.GetFullPath(f))) TryDelete(f);

        var cutoff = DateTimeOffset.UtcNow.AddDays(-_settings.Current.JobRetentionDays);
        _store.RemoveWhere(j => j.State.IsFinal() && j.UpdatedAt < cutoff);

        foreach (var r in requeue.OrderBy(r => r.CreatedAt)) _queue.Writer.TryWrite(r.Key);
    }

    private void DeleteSpoolFile(string key)
    {
        var r = _store.Get(key);
        if (r?.SpoolPath is null) return;
        TryDelete(r.SpoolPath);
        _store.Update(key, j => j.SpoolPath = null);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) { AgentLog.Warn($"Could not delete temp file: {ex.GetType().Name}"); }
    }

    private static string DocumentNameFor(string clientId, string jobId, string? fileName)
    {
        var name = new string((fileName ?? "document.pdf").Where(c => !char.IsControl(c)).ToArray());
        if (name.Length > 80) name = name[..80];
        var shortJob = jobId.Replace("-", "");
        shortJob = shortJob[..Math.Min(12, shortJob.Length)];
        return $"PrinterShare {clientId[^4..]}-{shortJob} {name}";
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        _queue.Writer.TryComplete();
        try { Task.WaitAll([_worker ?? Task.CompletedTask, _monitor ?? Task.CompletedTask], TimeSpan.FromSeconds(10)); } catch { }
    }
}

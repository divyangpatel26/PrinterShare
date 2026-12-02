using System.Collections.Concurrent;
using System.Text.Json;
using PrinterShare.Agent.Api;
using PrinterShare.Agent.Pdf;
using SkiaSharp;

namespace PrinterShare.Agent.Printing;

/// <summary>
/// A fake printer for tests and the dev host. It runs the real render + layout path and writes each spooled
/// sheet side to PNG, so page order and rotation can be inspected. It is NOT evidence of a physical print.
/// </summary>
public sealed class MockPrintBackend : IPrintBackend
{
    public const string Laser = "Mock Laser (duplex, color)";
    public const string Basic = "Mock Basic (simplex, mono, 1 copy)";
    public const string Offline = "Mock Offline Printer";

    private readonly string _outputDir;
    private readonly ConcurrentDictionary<string, MockJob> _jobs = new();

    /// <summary>How long a mock job stays "printing" before it is reported printed and removed.</summary>
    public TimeSpan PrintDuration { get; set; } = TimeSpan.FromSeconds(2);
    /// <summary>Delay per side while spooling (lets tests cancel mid-spool).</summary>
    public TimeSpan PerSideDelay { get; set; } = TimeSpan.Zero;
    /// <summary>If set, Spool throws after this many sides (simulates a driver failure).</summary>
    public int? FailAfterSides { get; set; }
    /// <summary>If true, completed jobs vanish without ever reporting "printed" (common for real USB printers).</summary>
    public bool ReportPrinted { get; set; } = true;

    public int SpoolCallCount;

    public MockPrintBackend(string outputDir)
    {
        _outputDir = outputDir;
        Directory.CreateDirectory(outputDir);
    }

    private sealed class MockJob
    {
        public required string Queue;
        public DateTimeOffset SpooledAt;
        public bool Cancelled;
    }

    public IReadOnlyList<InstalledPrinter> ListInstalledPrinters() =>
        [new(Laser, true), new(Basic, false), new(Offline, false)];

    public QueueStatus GetQueueStatus(string queueName) => queueName == Offline
        ? new QueueStatus(PrinterStatus.Offline, "Printer is offline")
        : new QueueStatus(PrinterStatus.Ready, null);

    private static readonly PaperSizeInfo Letter = new("1:Letter", "Letter", 612, 792);
    private static readonly PaperSizeInfo A4 = new("9:A4", "A4", 595.3, 841.9);
    private static readonly PaperSizeInfo Legal = new("5:Legal", "Legal", 612, 1008);

    /// <summary>Test hook: paper list for the Laser mock, as JSON [[widthPt, heightPt, name], ...]
    /// (e.g. captured from a real driver), via PRINTERSHARE_MOCK_PAPERS.</summary>
    private static readonly PaperSizeInfo[]? CustomPapers = LoadCustomPapers();

    private static PaperSizeInfo[]? LoadCustomPapers()
    {
        var path = Environment.GetEnvironmentVariable("PRINTERSHARE_MOCK_PAPERS");
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        var rows = JsonSerializer.Deserialize<JsonElement[][]>(File.ReadAllText(path))!;
        return rows.Select((r, i) => new PaperSizeInfo($"{300 + i}:{r[2].GetString()}", r[2].GetString()!, r[0].GetDouble(), r[1].GetDouble())).ToArray();
    }

    public DriverCapabilities GetCapabilities(string queueName) => queueName switch
    {
        Laser when CustomPapers is not null => new DriverCapabilities(CustomPapers, CustomPapers[0].Id, true, true, 999),
        Basic => new DriverCapabilities([Letter, A4], Letter.Id, false, false, 1),
        _ => new DriverCapabilities([Letter, A4, Legal], Letter.Id, true, true, 999),
    };

    public SpoolResult Spool(SpoolRequest r, CancellationToken ct)
    {
        Interlocked.Increment(ref SpoolCallCount);
        var caps = GetCapabilities(r.QueueName);
        var paper = caps.PaperSizes.FirstOrDefault(p => p.Id == r.Options.PaperSizeId) ?? caps.PaperSizes[0];
        var dir = Path.Combine(_outputDir, Sanitize(r.DocumentName));
        Directory.CreateDirectory(dir);
        File.Copy(r.PdfPath, Path.Combine(dir, "input.pdf"), overwrite: true); // exactly what the agent received

        // 0.25" hard margins, like many laser printers. Units: points.
        var paperSize = new SizeD(paper.WidthPt, paper.HeightPt);
        if (LayoutCalculator.PaperLandscape(r.Options.Orientation)) paperSize = new SizeD(paperSize.Height, paperSize.Width);
        var printable = new SizeD(paperSize.Width - 36, paperSize.Height - 36);

        var duplex = r.Options.Duplex != DuplexMode.None;
        var driverCopies = r.Options.Copies <= caps.MaxDriverCopies;
        var sequence = PageSequence.Build(r.Pages, driverCopies ? 1 : r.Options.Copies, duplex);
        const int dpi = 72; // small PNGs; real backend uses printer DPI
        var manifest = new List<object>();
        var sides = 0;
        foreach (var item in sequence)
        {
            if (ct.IsCancellationRequested) return new SpoolResult(SpoolResultKind.Cancelled, sides);
            if (FailAfterSides is { } f && sides >= f)
                return new SpoolResult(SpoolResultKind.Failed, sides, "driver_error", "Simulated driver failure.");
            if (PerSideDelay > TimeSpan.Zero) Thread.Sleep(PerSideDelay);

            using var sheet = new SKBitmap((int)paperSize.Width * dpi / 72, (int)paperSize.Height * dpi / 72);
            using (var canvas = new SKCanvas(sheet))
            {
                canvas.Clear(SKColors.White);
                if (item.PageIndex is int pi)
                {
                    var place = LayoutCalculator.Place(printable, r.PageSizesPt[pi], r.Options.Orientation);
                    using var page = PdfEngine.RenderPage(r.PdfPath, pi,
                        (int)Math.Round((place.Rotate90 ? place.Destination.Height : place.Destination.Width) * dpi / 72),
                        (int)Math.Round((place.Rotate90 ? place.Destination.Width : place.Destination.Height) * dpi / 72),
                        place.Rotate90, r.Options.Grayscale);
                    var dest = SKRect.Create((float)(18 + place.Destination.X) * dpi / 72, (float)(18 + place.Destination.Y) * dpi / 72,
                        (float)place.Destination.Width * dpi / 72, (float)place.Destination.Height * dpi / 72);
                    using (var img = SKImage.FromBitmap(page)) canvas.DrawImage(img, dest, new SKSamplingOptions(SKFilterMode.Linear));
                    manifest.Add(new { side = sides + 1, page = pi + 1, rotated = place.Rotate90 });
                }
                else manifest.Add(new { side = sides + 1, page = (int?)null, rotated = false });
            }
            using (var fs = File.Create(Path.Combine(dir, $"side-{sides + 1:D3}.png")))
                sheet.Encode(fs, SKEncodedImageFormat.Png, 90);
            sides++;
            r.OnSideSpooled(sides);
        }
        File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(new
        {
            queue = r.QueueName, paper = paper.Name, copies = r.Options.Copies, driver_copies = driverCopies,
            duplex = r.Options.Duplex.ToString(), grayscale = r.Options.Grayscale, sides = manifest,
        }, new JsonSerializerOptions { WriteIndented = true }));
        _jobs[r.DocumentName] = new MockJob { Queue = r.QueueName, SpooledAt = DateTimeOffset.UtcNow };
        return new SpoolResult(SpoolResultKind.Completed, sides);
    }

    public QueueJobObservation ObserveJob(string queueName, string documentName)
    {
        if (!_jobs.TryGetValue(documentName, out var j)) return QueueJobObservation.NotFound;
        if (j.Cancelled) { _jobs.TryRemove(documentName, out _); return QueueJobObservation.NotFound; }
        if (queueName == Offline) return new QueueJobObservation(true, IsOffline: true, IsInError: true);
        var age = DateTimeOffset.UtcNow - j.SpooledAt;
        if (age < PrintDuration) return new QueueJobObservation(true, IsPrinting: true);
        if (ReportPrinted && age < PrintDuration * 2) return new QueueJobObservation(true, IsPrinted: true);
        _jobs.TryRemove(documentName, out _);
        return QueueJobObservation.NotFound;
    }

    public bool TryCancelQueuedJob(string queueName, string documentName)
    {
        if (!_jobs.TryGetValue(documentName, out var j)) return false;
        j.Cancelled = true;
        return true;
    }

    /// <summary>Test hook: pretend a job is sitting in the queue (e.g. after an agent crash).</summary>
    public void InjectQueuedJob(string queue, string documentName) =>
        _jobs[documentName] = new MockJob { Queue = queue, SpooledAt = DateTimeOffset.UtcNow };

    private static string Sanitize(string s) => string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
}

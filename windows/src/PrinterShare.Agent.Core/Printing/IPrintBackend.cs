using PrinterShare.Agent.Api;

namespace PrinterShare.Agent.Printing;

public sealed record InstalledPrinter(string QueueName, bool IsDefault, string? DriverDisplayName = null)
{
    public string DisplayName => string.IsNullOrWhiteSpace(DriverDisplayName) ? QueueName : DriverDisplayName;
}

public sealed record QueueStatus(PrinterStatus Status, string? Detail);

/// <summary>Capabilities reported by the driver, before mapping to API ids.</summary>
public sealed record DriverCapabilities(
    IReadOnlyList<PaperSizeInfo> PaperSizes,
    string? DefaultPaperSizeId,
    bool SupportsDuplex,
    bool SupportsColor,
    int MaxDriverCopies);

public sealed record SpoolRequest(
    string JobKey,
    string QueueName,
    string DocumentName,
    string PdfPath,
    IReadOnlyList<int> Pages,
    IReadOnlyList<SizeD> PageSizesPt,
    PrintOptions Options,
    int RenderDpi,
    Action<int> OnSideSpooled);

public enum SpoolResultKind { Completed, Cancelled, Failed }

public sealed record SpoolResult(SpoolResultKind Kind, int SidesSpooled, string? ErrorCode = null, string? Error = null);

/// <summary>A point-in-time view of our job in the Windows print queue.</summary>
public sealed record QueueJobObservation(
    bool Found,
    bool IsSpooling = false,
    bool IsPrinting = false,
    bool IsPrinted = false,
    bool IsCompleted = false,
    bool IsDeleting = false,
    bool IsInError = false,
    bool IsOffline = false,
    bool IsPaperOut = false,
    bool IsPaused = false,
    bool NeedsUserIntervention = false)
{
    public static readonly QueueJobObservation NotFound = new(false);

    public string? ProblemText =>
        IsOffline ? "Printer is offline" :
        IsPaperOut ? "Printer is out of paper" :
        NeedsUserIntervention ? "Printer needs attention" :
        IsInError ? "Printer reported an error" :
        IsPaused ? "Job or printer is paused" : null;
}

/// <summary>Everything OS-specific about printing. Implemented with System.Drawing.Printing + System.Printing on Windows,
/// and by <see cref="MockPrintBackend"/> for tests and the cross-platform dev host.</summary>
public interface IPrintBackend
{
    IReadOnlyList<InstalledPrinter> ListInstalledPrinters();
    QueueStatus GetQueueStatus(string queueName);
    DriverCapabilities GetCapabilities(string queueName);

    /// <summary>Synchronously renders and spools the job. Must honour <paramref name="ct"/> between pages.</summary>
    SpoolResult Spool(SpoolRequest request, CancellationToken ct);

    QueueJobObservation ObserveJob(string queueName, string documentName);
    bool TryCancelQueuedJob(string queueName, string documentName);
}

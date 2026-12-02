using System.Text.Json;
using System.Text.Json.Serialization;

namespace PrinterShare.Agent.Api;

/// <summary>Wire contract for API v1. Keep in sync with docs/API.md and mac/Sources/PrinterShareCore/APIModels.swift.</summary>
public static class ApiJson
{
    public const int ApiVersion = 1;
    public const int DefaultPort = 47631;

    public static readonly JsonSerializerOptions Options = Create();

    public static JsonSerializerOptions Create()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false,
        };
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower));
        return o;
    }
}

public sealed record AgentInfo(
    int ApiVersion,
    string AgentId,
    string AgentName,
    string Hostname,
    int Port,
    string CertSha256,
    bool PairingOpen,
    string AgentVersion,
    long MaxUploadBytes,
    int MaxPages,
    int AirprintPort,
    bool NetworkPrinting);

public sealed record PairRequest(string Code, string ClientName);

public sealed record PairResponse(string ClientId, string Token, string AgentId, string AgentName);

public sealed record PrintQueueInfo(string PrinterId, string Name, string Path);

/// <summary>Everything the Mac needs to add the shared printers to the macOS print system.</summary>
public sealed record PrintQueueAccessResponse(string Key, string PathPrefix, IReadOnlyList<PrintQueueInfo> Printers);

public sealed record ErrorResponse(string Error, string Message, string? Field = null);

public enum PrinterStatus { Ready, Busy, Offline, Error, Paused, Unknown }

public sealed record PrinterSummary(
    string Id,
    string Name,
    bool IsDefault,
    PrinterStatus Status,
    string? StatusDetail);

public sealed record PrintersResponse(IReadOnlyList<PrinterSummary> Printers);

public sealed record PaperSizeInfo(string Id, string Name, double WidthPt, double HeightPt);

public sealed record PrinterCapabilities(
    string PrinterId,
    IReadOnlyList<PaperSizeInfo> PaperSizes,
    string? DefaultPaperSizeId,
    bool SupportsDuplex,
    bool SupportsColor,
    int MaxCopies,
    IReadOnlyList<Orientation> Orientations);

public enum Orientation { Auto, Portrait, Landscape }

public enum DuplexMode { None, LongEdge, ShortEdge }

/// <summary>Print options sent with a job. Null means "printer default".</summary>
public sealed record PrintOptions
{
    public required string PrinterId { get; init; }
    public int Copies { get; init; } = 1;
    /// <summary>e.g. "1-3,5". Null/empty = all pages. 1-based, inclusive.</summary>
    public string? PageRange { get; init; }
    public string? PaperSizeId { get; init; }
    public Orientation Orientation { get; init; } = Orientation.Auto;
    public DuplexMode Duplex { get; init; } = DuplexMode.None;
    public bool Grayscale { get; init; }
    public string? FileName { get; init; }

    /// <summary>Stable representation used for idempotency comparison (file name excluded: cosmetic only).</summary>
    public string CanonicalKey() =>
        string.Join("|", PrinterId, Copies, (PageRange ?? "").Replace(" ", ""), PaperSizeId ?? "",
            Orientation, Duplex, Grayscale);
}

public enum JobState
{
    /// <summary>Stored and validated on the PC, waiting for the print worker.</summary>
    Received,
    /// <summary>Opening the PDF and applying settings. Nothing has reached Windows yet.</summary>
    Preparing,
    /// <summary>Pages are being handed to the Windows spooler. A crash here leaves the outcome unknown.</summary>
    Spooling,
    /// <summary>Windows accepted the complete spool job.</summary>
    SentToWindows,
    /// <summary>The Windows queue reports the job is printing.</summary>
    Printing,
    /// <summary>The Windows queue reported the job as printed/completed before removing it.</summary>
    Printed,
    /// <summary>The job left the Windows queue without a reliable "printed" signal.</summary>
    LeftQueue,
    Failed,
    CancelRequested,
    Cancelled,
    /// <summary>The agent stopped while handing the job to Windows; it may or may not have printed.</summary>
    OutcomeUnknown,
}

public sealed record JobStatusResponse(
    string JobId,
    JobState State,
    string Message,
    string? ErrorCode,
    string PrinterId,
    string? PrinterName,
    string? FileName,
    int PagesToPrint,
    int PagesSpooled,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool IsFinal,
    bool Duplicate);

public sealed record JobsResponse(IReadOnlyList<JobStatusResponse> Jobs);

public enum CancelResult { Cancelled, CancelRequestedBestEffort, TooLate, AlreadyFinal }

public sealed record CancelResponse(CancelResult Result, string Message, JobStatusResponse Job);

public static class JobStateExtensions
{
    public static bool IsFinal(this JobState s) => s is JobState.Printed or JobState.LeftQueue or JobState.Failed
        or JobState.Cancelled or JobState.OutcomeUnknown;
}

using System.Security.Cryptography;
using System.Text;
using PrinterShare.Agent.Api;
using PrinterShare.Agent.Config;

namespace PrinterShare.Agent.Printing;

public sealed class ApiException(int status, string error, string message, string? field = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Error { get; } = error;
    public string? Field { get; } = field;
    public ErrorResponse ToResponse() => new(Error, Message, Field);
}

/// <summary>Maps shared Windows queues to stable API ids and validates print options against driver capabilities.</summary>
public sealed class PrinterRegistry(IPrintBackend backend, SettingsStore settings)
{
    public static string IdFor(string queueName) =>
        "p_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(queueName.ToUpperInvariant())))[..16].ToLowerInvariant();

    public IReadOnlyList<PrinterSummary> ListShared()
    {
        var installed = SafeList();
        var shared = settings.Current.SharedPrinters;
        return installed
            .Where(p => shared.Contains(p.QueueName, StringComparer.OrdinalIgnoreCase))
            .Select(p =>
            {
                var st = SafeStatus(p.QueueName);
                return new PrinterSummary(IdFor(p.QueueName), p.DisplayName, p.IsDefault, st.Status, st.Detail);
            })
            .ToArray();
    }

    /// <summary>Printer served at the plain "/ipp/print" address: Windows' default printer if shared, else the first shared.</summary>
    public string? DefaultSharedId()
    {
        var shared = ListShared();
        return (shared.FirstOrDefault(p => p.IsDefault) ?? shared.FirstOrDefault())?.Id;
    }

    public IReadOnlyList<InstalledPrinter> SafeList()
    {
        try { return backend.ListInstalledPrinters(); }
        catch (Exception ex) { Util.AgentLog.Error($"Listing printers failed: {ex.Message}"); return []; }
    }

    private QueueStatus SafeStatus(string q)
    {
        try { return backend.GetQueueStatus(q); }
        catch (Exception ex) { return new QueueStatus(PrinterStatus.Unknown, ex.Message); }
    }

    /// <summary>Resolves an API printer id to a shared queue, or throws 404/403-style API errors.</summary>
    public string ResolveQueue(string printerId) => ResolvePrinter(printerId).QueueName;

    public InstalledPrinter ResolvePrinter(string printerId)
    {
        var installed = SafeList().FirstOrDefault(p => IdFor(p.QueueName) == printerId);
        if (installed is null)
            throw new ApiException(404, "printer_not_found", "That printer is no longer installed on the PC. Refresh the printer list.");
        if (!settings.Current.SharedPrinters.Contains(installed.QueueName, StringComparer.OrdinalIgnoreCase))
            throw new ApiException(403, "printer_not_shared", $"\"{installed.QueueName}\" is not shared. Tick it in the PrinterShare app on the PC.");
        return installed;
    }

    public PrinterCapabilities GetCapabilities(string printerId)
    {
        var queue = ResolveQueue(printerId);
        var d = backend.GetCapabilities(queue);
        return new PrinterCapabilities(
            printerId, d.PaperSizes, d.DefaultPaperSizeId, d.SupportsDuplex, d.SupportsColor,
            // Copies beyond the driver's limit are produced by the agent (collated), so expose the agent limit.
            settings.Current.MaxCopies,
            [Orientation.Auto, Orientation.Portrait, Orientation.Landscape]);
    }

    /// <summary>Checks options that don't depend on the document. Unsupported settings are rejected, never silently dropped.</summary>
    public (string Queue, PrinterCapabilities Caps) ValidateOptions(PrintOptions o)
    {
        var caps = GetCapabilities(o.PrinterId);
        if (o.Copies < 1 || o.Copies > caps.MaxCopies)
            throw new ApiException(422, "unsupported_setting", $"Copies must be between 1 and {caps.MaxCopies}.", "copies");
        if (o.Duplex != DuplexMode.None && !caps.SupportsDuplex)
            throw new ApiException(422, "unsupported_setting", "This printer's driver does not report two-sided printing. Choose one-sided.", "duplex");
        if (o.PaperSizeId is not null && caps.PaperSizes.All(p => p.Id != o.PaperSizeId))
            throw new ApiException(422, "unsupported_setting", "The selected paper size is not offered by this printer's driver.", "paper_size_id");
        if (!Enum.IsDefined(o.Orientation))
            throw new ApiException(422, "unsupported_setting", "Unknown orientation.", "orientation");
        // Grayscale is always honoured: the agent renders pages in grayscale itself and also asks the driver for mono.
        return (ResolveQueue(o.PrinterId), caps);
    }
}

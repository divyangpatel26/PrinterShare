using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Printing;
using System.Printing;
using PrinterShare.Agent.Api;
using PrinterShare.Agent.Pdf;
using PrinterShare.Agent.Printing;
using PrinterShare.Agent.Util;
using SkiaSharp;
using Orientation = PrinterShare.Agent.Api.Orientation;

namespace PrinterShare.Agent.Windows;

/// <summary>
/// Real Windows printing for the logged-in user's queues.
/// - Enumeration/capabilities/printing: System.Drawing.Printing (GDI+ PrintDocument). Supported on Windows for desktop
///   apps; Microsoft does not support it inside Windows services, which is why the agent is a per-user tray app.
/// - Queue and job status: System.Printing (PrintQueue / PrintSystemJobInfo).
/// Each page is rendered by PDFium to a bitmap at up to the printer's resolution and drawn into the printable area,
/// so the printer driver never sees raw PDF bytes.
/// </summary>
public sealed class WindowsPrintBackend : IPrintBackend
{
    public IReadOnlyList<InstalledPrinter> ListInstalledPrinters()
    {
        string? def = null;
        try { def = new PrinterSettings().PrinterName; } catch { /* no default printer */ }
        return PrinterSettings.InstalledPrinters.Cast<string>()
            .Select(n => new InstalledPrinter(n, string.Equals(n, def, StringComparison.OrdinalIgnoreCase), ModelForGenericQueue(n)))
            .ToArray();
    }

    private static string? ModelForGenericQueue(string name)
    {
        if (!string.Equals(name.Split('\\')[^1], "Default Printer", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            using var queue = OpenQueue(name, out var server);
            using var owner = server;
            return queue.QueueDriver?.Name;
        }
        catch (PrintSystemException) { return null; }
    }

    private static PrintQueue OpenQueue(string name, out PrintServer server)
    {
        if (name.StartsWith(@"\\"))
        {
            var idx = name.IndexOf('\\', 2);
            server = new PrintServer(name[..idx]);
            return server.GetPrintQueue(name[(idx + 1)..]);
        }
        server = new LocalPrintServer();
        return server.GetPrintQueue(name);
    }

    public QueueStatus GetQueueStatus(string queueName)
    {
        try
        {
            using var q = OpenQueue(queueName, out var server);
            using var _ = server;
            q.Refresh();
            if (q.IsOffline || q.IsNotAvailable || q.IsServerUnknown)
                return new QueueStatus(PrinterStatus.Offline, "Printer is offline or disconnected (check USB cable and power).");
            if (q.IsPaused) return new QueueStatus(PrinterStatus.Paused, "The Windows queue is paused.");
            if (q.IsOutOfPaper || q.HasPaperProblem) return new QueueStatus(PrinterStatus.Error, "Paper problem (out of paper or jammed).");
            if (q.IsPaperJammed) return new QueueStatus(PrinterStatus.Error, "Paper jam.");
            if (q.IsDoorOpened) return new QueueStatus(PrinterStatus.Error, "A printer door is open.");
            if (q.NeedUserIntervention || q.IsInError) return new QueueStatus(PrinterStatus.Error, "Printer needs attention.");
            if (q.IsPrinting || q.IsBusy || q.NumberOfJobs > 0)
                return new QueueStatus(PrinterStatus.Busy, q.NumberOfJobs > 0 ? $"{q.NumberOfJobs} job(s) in queue" : "Busy");
            return new QueueStatus(PrinterStatus.Ready, null);
        }
        catch (Exception ex)
        {
            return new QueueStatus(PrinterStatus.Unknown, ex.Message);
        }
    }

    public DriverCapabilities GetCapabilities(string queueName)
    {
        var ps = new PrinterSettings { PrinterName = queueName };
        if (!ps.IsValid) throw new ApiException(404, "printer_not_found", $"Windows can't open printer \"{queueName}\".");
        var papers = new List<PaperSizeInfo>();
        foreach (PaperSize p in ps.PaperSizes)
        {
            if (p.Width <= 0 || p.Height <= 0) continue; // "Custom" placeholders
            var id = $"{p.RawKind}:{p.PaperName}";
            if (papers.Any(x => x.Id == id)) continue;
            papers.Add(new PaperSizeInfo(id, p.PaperName, p.Width * 0.72, p.Height * 0.72)); // 1/100 in -> pt
        }
        string? def = null;
        try { var d = ps.DefaultPageSettings.PaperSize; def = $"{d.RawKind}:{d.PaperName}"; } catch { }
        return new DriverCapabilities(papers, papers.Any(p => p.Id == def) ? def : papers.FirstOrDefault()?.Id,
            ps.CanDuplex, ps.SupportsColor, Math.Max(1, ps.MaximumCopies));
    }

    public SpoolResult Spool(SpoolRequest r, CancellationToken ct)
    {
        using var doc = new PrintDocument();
        doc.PrinterSettings.PrinterName = r.QueueName;
        if (!doc.PrinterSettings.IsValid)
            return new SpoolResult(SpoolResultKind.Failed, 0, "printer_not_found", $"Windows can't open printer \"{r.QueueName}\".");
        doc.DocumentName = r.DocumentName;
        doc.PrintController = new StandardPrintController(); // no "Printing page N" dialog
        doc.OriginAtMargins = false;

        var ps = doc.PrinterSettings;
        var o = r.Options;
        var duplex = o.Duplex != DuplexMode.None;
        if (duplex && !ps.CanDuplex)
            return new SpoolResult(SpoolResultKind.Failed, 0, "unsupported_setting", "This printer no longer reports two-sided printing.");

        var driverCopies = o.Copies <= Math.Max(1, (int)ps.MaximumCopies);
        if (driverCopies && o.Copies > 1) { ps.Copies = (short)o.Copies; ps.Collate = true; }

        var paperLandscape = LayoutCalculator.PaperLandscape(o.Orientation);
        // GDI duplex is named by page-turn direction relative to the paper as oriented.
        ps.Duplex = o.Duplex switch
        {
            DuplexMode.LongEdge => paperLandscape ? Duplex.Horizontal : Duplex.Vertical,
            DuplexMode.ShortEdge => paperLandscape ? Duplex.Vertical : Duplex.Horizontal,
            _ => Duplex.Simplex,
        };

        var pageSettings = doc.DefaultPageSettings;
        if (o.PaperSizeId is not null)
        {
            var match = ps.PaperSizes.Cast<PaperSize>().FirstOrDefault(p => $"{p.RawKind}:{p.PaperName}" == o.PaperSizeId);
            if (match is null)
                return new SpoolResult(SpoolResultKind.Failed, 0, "unsupported_setting", "The selected paper size is no longer offered by the driver.");
            pageSettings.PaperSize = match;
        }
        pageSettings.Landscape = paperLandscape;
        if (o.Grayscale && ps.SupportsColor) pageSettings.Color = false;

        var sequence = PageSequence.Build(r.Pages, driverCopies ? 1 : o.Copies, duplex);
        var index = 0;
        var cancelled = false;
        Exception? pageError = null;

        doc.PrintPage += (_, e) =>
        {
            try
            {
                if (ct.IsCancellationRequested) { cancelled = true; e.Cancel = true; return; }
                var item = sequence[index];
                if (item.PageIndex is int pi)
                {
                    var g = e.Graphics!;
                    g.PageUnit = GraphicsUnit.Display; // 1/100 inch on printers
                    var bounds = g.VisibleClipBounds;  // printable area, already in the paper's orientation
                    var place = LayoutCalculator.Place(new SizeD(bounds.Width, bounds.Height), r.PageSizesPt[pi], o.Orientation);
                    var deviceDpi = (int)Math.Max(72, Math.Min(g.DpiX, g.DpiY));
                    var dpi = Math.Min(r.RenderDpi, deviceDpi);
                    var destW = place.Destination.Width / 100.0 * dpi;
                    var destH = place.Destination.Height / 100.0 * dpi;
                    // Render the unrotated page; rotation (if any) is done after rendering.
                    var (pw, ph) = place.Rotate90 ? (destH, destW) : (destW, destH);
                    using var sk = PdfEngine.RenderPage(r.PdfPath, pi, (int)Math.Round(pw), (int)Math.Round(ph), place.Rotate90, o.Grayscale);
                    using var bmp = ToGdiBitmap(sk);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(bmp, new RectangleF(
                        (float)(bounds.X + place.Destination.X), (float)(bounds.Y + place.Destination.Y),
                        (float)place.Destination.Width, (float)place.Destination.Height));
                }
                index++;
                r.OnSideSpooled(index);
                e.HasMorePages = index < sequence.Count;
            }
            catch (Exception ex)
            {
                pageError = ex;
                e.Cancel = true;
            }
        };

        try
        {
            doc.Print();
        }
        catch (Exception ex)
        {
            AgentLog.Error($"PrintDocument.Print failed: {ex.GetType().Name}: {ex.Message}");
            return new SpoolResult(SpoolResultKind.Failed, index, "spool_failed", ex.Message);
        }
        if (pageError is not null)
            return new SpoolResult(SpoolResultKind.Failed, index, "render_failed", pageError.Message);
        if (cancelled) return new SpoolResult(SpoolResultKind.Cancelled, index);
        return new SpoolResult(SpoolResultKind.Completed, index);
    }

    private static Bitmap ToGdiBitmap(SKBitmap sk)
    {
        var bmp = new Bitmap(sk.Width, sk.Height, PixelFormat.Format32bppPArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, sk.Width, sk.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
        try
        {
            var info = new SKImageInfo(sk.Width, sk.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var src = sk.PeekPixels();
            using var dst = new SKPixmap(info, data.Scan0, data.Stride);
            if (src is null || !src.ReadPixels(dst))
                throw new InvalidOperationException("Could not convert rendered page to a GDI bitmap.");
        }
        finally { bmp.UnlockBits(data); }
        return bmp;
    }

    public QueueJobObservation ObserveJob(string queueName, string documentName)
    {
        using var q = OpenQueue(queueName, out var server);
        using var _ = server;
        q.Refresh();
        foreach (var j in q.GetPrintJobInfoCollection())
        {
            using (j)
            {
                if (!string.Equals(j.Name, documentName, StringComparison.Ordinal)) continue;
                j.Refresh();
                return new QueueJobObservation(true,
                    IsSpooling: j.IsSpooling,
                    IsPrinting: j.IsPrinting,
                    IsPrinted: j.IsPrinted,
                    IsCompleted: j.IsCompleted,
                    IsDeleting: j.IsDeleting || j.IsDeleted,
                    IsInError: j.IsInError || q.IsInError,
                    IsOffline: j.IsOffline || q.IsOffline || q.IsNotAvailable,
                    IsPaperOut: j.IsPaperOut || q.IsOutOfPaper,
                    IsPaused: j.IsPaused || q.IsPaused,
                    NeedsUserIntervention: j.IsUserInterventionRequired || q.NeedUserIntervention);
            }
        }
        return QueueJobObservation.NotFound;
    }

    public bool TryCancelQueuedJob(string queueName, string documentName)
    {
        try
        {
            using var q = OpenQueue(queueName, out var server);
            using var _ = server;
            foreach (var j in q.GetPrintJobInfoCollection())
            {
                using (j)
                {
                    if (j.Name != documentName) continue;
                    j.Cancel();
                    return true;
                }
            }
        }
        catch (Exception ex) { AgentLog.Warn($"Cancel in Windows queue failed: {ex.Message}"); }
        return false;
    }
}

using PrinterShare.Agent.Api;

namespace PrinterShare.Agent.Printing;

public readonly record struct SizeD(double Width, double Height)
{
    public bool IsLandscape => Width > Height;
}

public readonly record struct RectD(double X, double Y, double Width, double Height);

/// <summary>Where and how one PDF page is drawn inside the printable area.</summary>
public readonly record struct PagePlacement(bool Rotate90, RectD Destination, double Scale);

public static class LayoutCalculator
{
    /// <summary>
    /// Fits a PDF page into the printable box, preserving aspect ratio and centring it.
    /// In <see cref="Orientation.Auto"/> mode the paper stays in its default (portrait) orientation and pages
    /// whose orientation differs from the box are rotated 90° clockwise, which handles mixed portrait/landscape PDFs
    /// without relying on per-page orientation switches in the driver. With an explicit orientation the paper is
    /// set to that orientation and pages are not rotated (the user's choice wins; pages are scaled to fit).
    /// </summary>
    /// <param name="printable">Printable area in device-independent units (any unit; result uses the same).</param>
    /// <param name="page">PDF page size (points; only the aspect ratio matters).</param>
    public static PagePlacement Place(SizeD printable, SizeD page, Orientation mode)
    {
        if (printable.Width <= 0 || printable.Height <= 0) throw new ArgumentException("Printable area is empty.");
        if (page.Width <= 0 || page.Height <= 0) throw new ArgumentException("Page has no size.");

        var rotate = mode == Orientation.Auto
                     && page.Width != page.Height
                     && printable.Width != printable.Height
                     && page.IsLandscape != printable.IsLandscape;

        var effective = rotate ? new SizeD(page.Height, page.Width) : page;
        var scale = Math.Min(printable.Width / effective.Width, printable.Height / effective.Height);
        var w = effective.Width * scale;
        var h = effective.Height * scale;
        var dest = new RectD((printable.Width - w) / 2, (printable.Height - h) / 2, w, h);
        return new PagePlacement(rotate, dest, scale);
    }

    /// <summary>Whether the paper itself should be set to landscape.</summary>
    public static bool PaperLandscape(Orientation mode) => mode == Orientation.Landscape;
}

/// <summary>One sheet side to emit: a PDF page index, or a blank (padding for duplex between copies).</summary>
public readonly record struct SequenceItem(int? PageIndex)
{
    public bool IsBlank => PageIndex is null;
}

public static class PageSequence
{
    /// <summary>
    /// Builds the exact order of sides to spool when the agent does copies itself (driver can't).
    /// Collated copies; for duplex, an odd-length copy gets a blank back side so the next copy starts on a new sheet.
    /// </summary>
    public static IReadOnlyList<SequenceItem> Build(IReadOnlyList<int> pages, int copies, bool duplex)
    {
        if (copies < 1) throw new ArgumentOutOfRangeException(nameof(copies));
        var list = new List<SequenceItem>(pages.Count * copies + copies);
        for (var c = 0; c < copies; c++)
        {
            foreach (var p in pages) list.Add(new SequenceItem(p));
            if (duplex && pages.Count % 2 == 1 && c < copies - 1) list.Add(new SequenceItem(null));
        }
        return list;
    }
}

using System.Globalization;
using System.Text;
using PrinterShare.Agent.Api;

namespace PrinterShare.Agent.Ipp;

/// <summary>Maps Windows driver paper sizes to PWG 5101.1 self-describing media names (e.g. iso_a4_210x297mm) and back.</summary>
public static class PwgMedia
{
    private sealed record Known(string Name, double WidthMm, double HeightMm);

    // PWG 5101.1 standard sizes (subset covering common driver paper lists). Sizes within 2 mm of one of these are
    // reported as exactly that size: macOS's printer setup (lpadmin -m everywhere) crashes on sizes that are *almost*
    // a standard size (seen with HP's 111 x 145.8 mm "Envelope A2").
    private static readonly Known[] Table =
    [
        new("na_letter_8.5x11in", 215.9, 279.4), new("na_legal_8.5x14in", 215.9, 355.6),
        new("na_executive_7.25x10.5in", 184.15, 266.7), new("na_ledger_11x17in", 279.4, 431.8),
        new("na_invoice_5.5x8.5in", 139.7, 215.9), new("na_index-3x5_3x5in", 76.2, 127),
        new("na_index-4x6_4x6in", 101.6, 152.4), new("na_5x7_5x7in", 127, 177.8), new("na_index-5x8_5x8in", 127, 203.2),
        new("na_govt-letter_8x10in", 203.2, 254), new("na_foolscap_8.5x13in", 215.9, 330.2),
        new("na_number-10_4.125x9.5in", 104.775, 241.3), new("na_number-9_3.875x8.875in", 98.425, 225.425),
        new("na_monarch_3.875x7.5in", 98.425, 190.5), new("na_personal_3.625x6.5in", 92.075, 165.1),
        new("na_a2_4.375x5.75in", 111.125, 146.05), new("na_c5_6.5x9.5in", 165.1, 241.3), new("na_6x9_6x9in", 152.4, 228.6),
        new("na_4x12_4x12in", 101.6, 304.8), new("oe_photo-l_3.5x5in", 88.9, 127), new("na_oficio_8.5x13.4in", 215.9, 340.36),
        new("iso_a3_297x420mm", 297, 420), new("iso_a4_210x297mm", 210, 297), new("iso_a5_148x210mm", 148, 210),
        new("iso_a6_105x148mm", 105, 148), new("iso_b4_250x353mm", 250, 353), new("iso_b5_176x250mm", 176, 250),
        new("iso_b6_125x176mm", 125, 176), new("iso_c4_229x324mm", 229, 324), new("iso_c5_162x229mm", 162, 229),
        new("iso_c6_114x162mm", 114, 162), new("iso_dl_110x220mm", 110, 220),
        new("jis_b4_257x364mm", 257, 364), new("jis_b5_182x257mm", 182, 257), new("jis_b6_128x182mm", 128, 182),
        new("jpn_hagaki_100x148mm", 100, 148), new("jpn_oufuku_148x200mm", 148, 200),
        new("jpn_chou3_120x235mm", 120, 235), new("jpn_chou4_90x205mm", 90, 205),
        new("om_small-photo_100x150mm", 100, 150), new("om_folio_210x330mm", 210, 330),
        new("prc_16k_146x215mm", 146, 215), new("prc_32k_97x151mm", 97, 151),
    ];

    /// <summary>Common sizes only; used when the Mac asks for a minimal list (fallback if lpadmin still fails).</summary>
    public static readonly HashSet<string> BasicNames =
    [
        "na_letter_8.5x11in", "na_legal_8.5x14in", "na_executive_7.25x10.5in", "iso_a4_210x297mm", "iso_a5_148x210mm",
        "iso_a6_105x148mm", "jis_b5_182x257mm", "na_index-4x6_4x6in", "na_5x7_5x7in", "na_number-10_4.125x9.5in", "iso_dl_110x220mm",
    ];

    /// <summary>The size to report over IPP: the standard size if within 2 mm, otherwise the driver's own.</summary>
    public static (string Name, double WidthMm, double HeightMm) Describe(PaperSizeInfo p)
    {
        var w = p.WidthPt * PtToMm;
        var h = p.HeightPt * PtToMm;
        var known = Table.Where(k => Math.Abs(k.WidthMm - w) <= 2 && Math.Abs(k.HeightMm - h) <= 2)
            .OrderBy(k => Math.Abs(k.WidthMm - w) + Math.Abs(k.HeightMm - h)).FirstOrDefault();
        return known is not null ? (known.Name, known.WidthMm, known.HeightMm) : (NameFor(p), Math.Round(w, 2), Math.Round(h, 2));
    }

    public const double PtToMm = 25.4 / 72.0;

    /// <summary>IPP media-size units are hundredths of a millimetre.</summary>
    public static int Hundredths(double mm) => (int)Math.Round(mm * 100);

    public static string NameFor(PaperSizeInfo p)
    {
        var w = p.WidthPt * PtToMm;
        var h = p.HeightPt * PtToMm;
        var known = Table.Where(k => Math.Abs(k.WidthMm - w) <= 2 && Math.Abs(k.HeightMm - h) <= 2)
            .OrderBy(k => Math.Abs(k.WidthMm - w) + Math.Abs(k.HeightMm - h)).FirstOrDefault();
        if (known is not null) return known.Name;
        return $"custom_{Slug(p.Name)}_{F(w)}x{F(h)}mm";
    }

    /// <summary>Picks the driver paper matching an IPP media keyword or media-size (hundredths of mm), within 2 mm.</summary>
    public static PaperSizeInfo? Match(IReadOnlyList<PaperSizeInfo> papers, string? keyword, int? xHundredths, int? yHundredths)
    {
        double? w = null, h = null;
        if (xHundredths is int x && yHundredths is int y) { w = x / 100.0; h = y / 100.0; }
        else if (keyword is not null)
        {
            var exact = papers.FirstOrDefault(p => NameFor(p) == keyword);
            if (exact is not null) return exact;
            (w, h) = DimensionsFromName(keyword);
        }
        if (w is null || h is null) return null;
        return papers
            .Select(p => (p, d: Math.Abs(p.WidthPt * PtToMm - w.Value) + Math.Abs(p.HeightPt * PtToMm - h.Value)))
            .Where(t => t.d < 4)
            .OrderBy(t => t.d)
            .Select(t => t.p)
            .FirstOrDefault();
    }

    /// <summary>Parses the trailing "WxHmm" / "WxHin" of a PWG self-describing name.</summary>
    public static (double? W, double? H) DimensionsFromName(string name)
    {
        var last = name.Split('_').LastOrDefault() ?? "";
        var unit = last.EndsWith("mm") ? 1.0 : last.EndsWith("in") ? 25.4 : 0;
        if (unit == 0) return (null, null);
        var dims = last[..^2].Split('x');
        if (dims.Length != 2) return (null, null);
        if (!double.TryParse(dims[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var a) ||
            !double.TryParse(dims[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var b)) return (null, null);
        return (a * unit, b * unit);
    }

    private static string F(double v) => Math.Round(v, 2).ToString("0.##", CultureInfo.InvariantCulture);

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s.ToLowerInvariant())
            sb.Append(c is >= 'a' and <= 'z' or >= '0' and <= '9' ? c : '-');
        var r = sb.ToString().Trim('-');
        return r.Length == 0 ? "paper" : r.Length > 30 ? r[..30] : r;
    }
}

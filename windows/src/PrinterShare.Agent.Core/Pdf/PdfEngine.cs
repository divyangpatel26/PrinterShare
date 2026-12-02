using PDFtoImage;
using PDFtoImage.Exceptions;
using PrinterShare.Agent.Printing;
using SkiaSharp;

namespace PrinterShare.Agent.Pdf;

public enum PdfProblem { None, NotPdf, Truncated, Encrypted, Invalid, Empty, TooManyPages }

public sealed record PdfInspection(PdfProblem Problem, string Message, int PageCount, IReadOnlyList<SizeD> PageSizesPt)
{
    public bool Ok => Problem == PdfProblem.None;
}

/// <summary>
/// PDF validation and rasterization through PDFium (via PDFtoImage). PDFium is not thread-safe, so every call
/// goes through a single process-wide gate.
/// </summary>
public static class PdfEngine
{
    private static readonly Lock Gate = new();

    public static PdfInspection Inspect(string path, int maxPages)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length < 16)
            return Fail(PdfProblem.NotPdf, "The file is empty or is not a PDF.");

        // Structural checks PDFium would otherwise silently "repair".
        using (var fs = File.OpenRead(path))
        {
            var head = new byte[Math.Min(1024, (int)info.Length)];
            fs.ReadExactly(head);
            if (IndexOf(head, "%PDF-"u8) < 0)
                return Fail(PdfProblem.NotPdf, "The file is not a PDF (missing %PDF header).");

            var tailLen = (int)Math.Min(4096, info.Length);
            fs.Seek(-tailLen, SeekOrigin.End);
            var tail = new byte[tailLen];
            fs.ReadExactly(tail);
            if (IndexOf(tail, "%%EOF"u8) < 0)
                return Fail(PdfProblem.Truncated, "The PDF looks truncated (no end-of-file marker). Re-export or re-download it.");
        }

        try
        {
            IList<System.Drawing.SizeF> sizes;
            lock (Gate)
            {
                using var fs = File.OpenRead(path);
                sizes = Conversion.GetPageSizes(fs, leaveOpen: false);
            }
            if (sizes.Count == 0) return Fail(PdfProblem.Empty, "The PDF has no pages.");
            if (sizes.Count > maxPages)
                return new PdfInspection(PdfProblem.TooManyPages,
                    $"The PDF has {sizes.Count} pages; this PC accepts at most {maxPages}.", sizes.Count, []);
            var list = sizes.Select(s => new SizeD(s.Width, s.Height)).ToArray();
            if (list.Any(s => s.Width <= 0 || s.Height <= 0))
                return Fail(PdfProblem.Invalid, "The PDF has a page with no size.");
            return new PdfInspection(PdfProblem.None, "OK", list.Length, list);
        }
        catch (PdfPasswordProtectedException)
        {
            return Fail(PdfProblem.Encrypted, "The PDF is password-protected. Remove the password (e.g. in Preview: File > Export as PDF) and try again.");
        }
        catch (PdfUnsupportedSecuritySchemeException)
        {
            return Fail(PdfProblem.Encrypted, "The PDF uses an unsupported encryption scheme. Export an unencrypted copy and try again.");
        }
        catch (PdfException ex)
        {
            return Fail(PdfProblem.Invalid, $"The PDF could not be opened ({ex.GetType().Name.Replace("Exception", "")}).");
        }
    }

    /// <summary>Renders one page to exactly <paramref name="pixelWidth"/>×<paramref name="pixelHeight"/> of the
    /// UNROTATED page, then rotates 90° counter-clockwise (top of page ends up on the left) when asked.</summary>
    public static SKBitmap RenderPage(string path, int pageIndex, int pixelWidth, int pixelHeight, bool rotate90Ccw, bool grayscale)
    {
        pixelWidth = Math.Max(1, pixelWidth);
        pixelHeight = Math.Max(1, pixelHeight);
        SKBitmap bmp;
        lock (Gate)
        {
            using var fs = File.OpenRead(path);
            var options = new RenderOptions(
                Dpi: 300, Width: pixelWidth, Height: pixelHeight,
                WithAnnotations: true, WithFormFill: true, WithAspectRatio: false,
                Rotation: PdfRotation.Rotate0, AntiAliasing: PdfAntiAliasing.All,
                BackgroundColor: SKColors.White, Bounds: null, UseTiling: false,
                DpiRelativeToBounds: false, Grayscale: grayscale);
            bmp = Conversion.ToImage(fs, page: pageIndex, leaveOpen: false, password: null, options: options);
        }
        if (!rotate90Ccw) return bmp;
        using (bmp) return RotateCcw(bmp);
    }

    public static SKBitmap RotateCcw(SKBitmap src)
    {
        var dst = new SKBitmap(src.Height, src.Width, src.ColorType, src.AlphaType);
        using var canvas = new SKCanvas(dst);
        canvas.Clear(SKColors.White);
        // Map (x, y) -> (y, W - 1 - x): rotate -90° about origin, then shift down by source width.
        canvas.Translate(0, src.Width);
        canvas.RotateDegrees(-90);
        using var img = SKImage.FromBitmap(src);
        canvas.DrawImage(img, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest));
        canvas.Flush();
        return dst;
    }

    private static PdfInspection Fail(PdfProblem p, string m) => new(p, m, 0, []);

    private static int IndexOf(ReadOnlySpan<byte> hay, ReadOnlySpan<byte> needle) => hay.IndexOf(needle);
}

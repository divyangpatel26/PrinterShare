using System.Buffers.Binary;
using SkiaSharp;

namespace PrinterShare.Agent.Ipp;

/// <summary>Document formats phones, tablets and computers send to an IPP printer.</summary>
public enum DocumentKind { Pdf, AppleRaster, PwgRaster, Jpeg, Png, Unknown }

/// <summary>
/// Turns what IPP clients send into PDF so everything goes through the one PDF → Windows-driver pipeline:
/// <list type="bullet">
/// <item>Apple Raster (URF, "UNIRAST") — iPhone/iPad/Mac AirPrint.</item>
/// <item>PWG Raster ("RaS2", PWG 5102.4) — Android Default Print Service, Windows IPP class driver, Chromebooks.</item>
/// <item>JPEG / PNG — photo printing from phones.</item>
/// </list>
/// Both raster formats use the same run-length encoding: per line group a repeat byte (n+1 identical lines), then
/// 0x00–0x7F = next unit repeated code+1 times, 0x80 = rest of line blank, 0x81–0xFF = 257-code literal units.
/// </summary>
public static class UrfConverter
{
    public static readonly byte[] Magic = "UNIRAST\0"u8.ToArray();
    private static readonly byte[] PwgMagic = "RaS2"u8.ToArray();
    private const int PwgHeaderSize = 1796;

    public sealed class UrfException(string m) : Exception(m);

    public static DocumentKind Detect(string path)
    {
        using var fs = File.OpenRead(path);
        var head = new byte[1024];
        var n = fs.Read(head);
        var h = head.AsSpan(0, n);
        if (h.StartsWith(Magic)) return DocumentKind.AppleRaster;
        if (h.StartsWith(PwgMagic)) return DocumentKind.PwgRaster;
        if (h.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF })) return DocumentKind.Jpeg;
        if (h.StartsWith(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' })) return DocumentKind.Png;
        if (h.IndexOf("%PDF-"u8) >= 0) return DocumentKind.Pdf;
        return DocumentKind.Unknown;
    }

    public static bool LooksLikeUrf(string path) => Detect(path) == DocumentKind.AppleRaster;

    /// <summary>Converts any non-PDF format above to PDF. Returns the page count.</summary>
    public static int ConvertAnyToPdf(string input, string pdfPath, int maxPages) => Detect(input) switch
    {
        DocumentKind.AppleRaster => ConvertToPdf(input, pdfPath, maxPages),
        DocumentKind.PwgRaster => ConvertPwgToPdf(input, pdfPath, maxPages),
        DocumentKind.Jpeg or DocumentKind.Png => ConvertImageToPdf(input, pdfPath),
        _ => throw new UrfException("Unsupported document format."),
    };

    // ------------------------------------------------------------------ Apple Raster (URF)

    public static int ConvertToPdf(string urfPath, string pdfPath, int maxPages)
    {
        using var input = new BufferedStream(File.OpenRead(urfPath), 1 << 16);
        var head = Read(input, 12);
        if (!head.AsSpan(0, 8).SequenceEqual(Magic)) throw new UrfException("Not an Apple Raster (URF) document.");

        return WritePdf(pdfPath, maxPages, () =>
        {
            var ph = new byte[32];
            var n = input.ReadAtLeast(ph, 32, throwOnEndOfStream: false);
            if (n == 0) return null;
            if (n < 32) throw new UrfException("The raster document is truncated.");
            int bpp = ph[0];
            var width = (int)BinaryPrimitives.ReadUInt32BigEndian(ph.AsSpan(12));
            var height = (int)BinaryPrimitives.ReadUInt32BigEndian(ph.AsSpan(16));
            var dpi = (int)BinaryPrimitives.ReadUInt32BigEndian(ph.AsSpan(20));
            var kind = bpp switch
            {
                1 => PixelKind.Bits1BlackIsOne,
                8 => PixelKind.Gray8WhiteHigh,
                24 or 32 => PixelKind.Rgb,
                _ => throw new UrfException("Unsupported raster page format."),
            };
            CheckSize(width, height, dpi, dpi);
            return (DecodeRle(input, bpp, width, height, kind), width * 72f / dpi, height * 72f / dpi);
        });
    }

    // ------------------------------------------------------------------ PWG Raster

    public static int ConvertPwgToPdf(string pwgPath, string pdfPath, int maxPages)
    {
        using var input = new BufferedStream(File.OpenRead(pwgPath), 1 << 16);
        if (!Read(input, 4).AsSpan().SequenceEqual(PwgMagic)) throw new UrfException("Not a PWG Raster document.");

        return WritePdf(pdfPath, maxPages, () =>
        {
            var h = new byte[PwgHeaderSize];
            var n = input.ReadAtLeast(h, PwgHeaderSize, throwOnEndOfStream: false);
            if (n == 0) return null;
            if (n < PwgHeaderSize) throw new UrfException("The raster document is truncated.");
            uint U(int o) => BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(o));
            var xdpi = (int)U(276); var ydpi = (int)U(280);
            var width = (int)U(372); var height = (int)U(376);
            var bitsPerColor = (int)U(384); var bpp = (int)U(388);
            var colorOrder = (int)U(396); var colorSpace = (int)U(400);
            if (colorOrder != 0 || bitsPerColor is not (1 or 8))
                throw new UrfException("Unsupported PWG raster format (only chunky 1/8-bit pages are supported).");
            var kind = (colorSpace, bpp) switch
            {
                (18 or 0, 8) => PixelKind.Gray8WhiteHigh,  // sgray / W: 255 = white
                (3, 1) => PixelKind.Bits1BlackIsOne,       // black_1
                (3, 8) => PixelKind.Gray8BlackHigh,        // black_8: 255 = black
                (19 or 20 or 1, 24) => PixelKind.Rgb,      // srgb / adobe-rgb / rgb
                _ => throw new UrfException($"Unsupported PWG raster color space {colorSpace} at {bpp} bits per pixel."),
            };
            CheckSize(width, height, xdpi, ydpi);
            return (DecodeRle(input, bpp, width, height, kind), width * 72f / xdpi, height * 72f / ydpi);
        });
    }

    // ------------------------------------------------------------------ JPEG / PNG

    /// <summary>One page sized to the photo's aspect ratio; the print pipeline then fits/rotates it onto the paper.</summary>
    public static int ConvertImageToPdf(string imagePath, string pdfPath)
    {
        using var codec = SKCodec.Create(imagePath) ?? throw new UrfException("The image can't be read.");
        using var raw = SKBitmap.Decode(codec) ?? throw new UrfException("The image can't be decoded.");
        using var bmp = ApplyOrientation(raw, codec.EncodedOrigin);
        if (bmp.Width > 20000 || bmp.Height > 20000) throw new UrfException("The image is too large.");
        // 300 px per inch nominal size; only the aspect ratio really matters.
        return WritePdf(pdfPath, 1, () => null, (bmp, bmp.Width * 72f / 300, bmp.Height * 72f / 300));
    }

    private static SKBitmap ApplyOrientation(SKBitmap src, SKEncodedOrigin origin)
    {
        if (origin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default) return src.Copy();
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var dst = new SKBitmap(swap ? src.Height : src.Width, swap ? src.Width : src.Height);
        using var c = new SKCanvas(dst);
        switch (origin)
        {
            case SKEncodedOrigin.BottomRight: c.RotateDegrees(180, dst.Width / 2f, dst.Height / 2f); break;
            case SKEncodedOrigin.RightTop: c.Translate(dst.Width, 0); c.RotateDegrees(90); break;
            case SKEncodedOrigin.LeftBottom: c.Translate(0, dst.Height); c.RotateDegrees(270); break;
            case SKEncodedOrigin.TopRight: c.Scale(-1, 1, dst.Width / 2f, 0); break;
            case SKEncodedOrigin.BottomLeft: c.Scale(1, -1, 0, dst.Height / 2f); break;
        }
        using var img = SKImage.FromBitmap(src);
        c.DrawImage(img, 0, 0, new SKSamplingOptions(SKFilterMode.Linear));
        return dst;
    }

    // ------------------------------------------------------------------ shared

    private enum PixelKind { Bits1BlackIsOne, Gray8WhiteHigh, Gray8BlackHigh, Rgb }

    private static void CheckSize(int width, int height, int xdpi, int ydpi)
    {
        if (width is <= 0 or > 20000 || height is <= 0 or > 30000 || xdpi is <= 0 or > 2400 || ydpi is <= 0 or > 2400)
            throw new UrfException("Unsupported raster page size.");
    }

    /// <summary>Writes pages produced by <paramref name="nextPage"/> (null = no more) into a PDF.</summary>
    private static int WritePdf(string pdfPath, int maxPages, Func<(SKBitmap Bitmap, float WidthPt, float HeightPt)?> nextPage,
        (SKBitmap Bitmap, float WidthPt, float HeightPt)? first = null)
    {
        using var output = File.Create(pdfPath);
        using var doc = SKDocument.CreatePdf(output);
        var pages = 0;
        var pending = first;
        while (true)
        {
            var page = pending ?? nextPage();
            pending = null;
            if (page is not { } p) break;
            using (var bitmap = first is null ? p.Bitmap : null) // caller owns the bitmap for single images
            {
                if (++pages > maxPages) throw new UrfException($"The document has more than {maxPages} pages.");
                using var canvas = doc.BeginPage(p.WidthPt, p.HeightPt);
                using var img = SKImage.FromBitmap(p.Bitmap);
                canvas.DrawImage(img, SKRect.Create(0, 0, p.WidthPt, p.HeightPt), new SKSamplingOptions(SKFilterMode.Linear));
                doc.EndPage();
            }
            if (first is not null) break;
        }
        if (pages == 0) throw new UrfException("The raster document has no pages.");
        doc.Close();
        return pages;
    }

    /// <summary>Decodes one run-length encoded raster page. A unit is one pixel (8/24/32 bpp) or one byte of 8 pixels (1 bpp).</summary>
    private static SKBitmap DecodeRle(Stream s, int bpp, int width, int height, PixelKind kind)
    {
        var unitBytes = bpp == 1 ? 1 : bpp / 8;
        var unitsPerLine = bpp == 1 ? (width + 7) / 8 : width;
        var blank = kind is PixelKind.Bits1BlackIsOne or PixelKind.Gray8BlackHigh ? (byte)0x00 : (byte)0xFF;
        var line = new byte[unitsPerLine * unitBytes];
        var bmp = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        var pixels = new byte[width * 4];
        var y = 0;
        while (y < height)
        {
            var repeat = ReadByte(s) + 1;
            Array.Fill(line, blank);
            var x = 0;
            while (x < unitsPerLine)
            {
                var code = ReadByte(s);
                if (code == 0x80) break;
                if (code < 0x80)
                {
                    var unit = Read(s, unitBytes);
                    for (var i = 0; i <= code && x < unitsPerLine; i++, x++) unit.CopyTo(line, x * unitBytes);
                }
                else
                {
                    for (var i = 0; i < 257 - code; i++)
                    {
                        var unit = Read(s, unitBytes);
                        if (x < unitsPerLine) unit.CopyTo(line, x * unitBytes);
                        x++;
                    }
                }
            }
            for (var i = 0; i < width; i++)
            {
                byte r, g, b;
                switch (kind)
                {
                    case PixelKind.Bits1BlackIsOne: r = g = b = (line[i >> 3] & (0x80 >> (i & 7))) != 0 ? (byte)0 : (byte)255; break;
                    case PixelKind.Gray8WhiteHigh: r = g = b = line[i]; break;
                    case PixelKind.Gray8BlackHigh: r = g = b = (byte)(255 - line[i]); break;
                    default: r = line[i * unitBytes]; g = line[i * unitBytes + 1]; b = line[i * unitBytes + 2]; break;
                }
                pixels[i * 4] = r; pixels[i * 4 + 1] = g; pixels[i * 4 + 2] = b; pixels[i * 4 + 3] = 255;
            }
            for (var r = 0; r < repeat && y < height; r++, y++)
                System.Runtime.InteropServices.Marshal.Copy(pixels, 0, bmp.GetPixels() + y * bmp.RowBytes, pixels.Length);
        }
        return bmp;
    }

    private static int ReadByte(Stream s)
    {
        var b = s.ReadByte();
        if (b < 0) throw new UrfException("The raster document is truncated.");
        return b;
    }

    private static byte[] Read(Stream s, int n)
    {
        var b = new byte[n];
        if (s.ReadAtLeast(b, n, throwOnEndOfStream: false) < n) throw new UrfException("The raster document is truncated.");
        return b;
    }
}

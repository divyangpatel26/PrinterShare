using System.Buffers.Binary;
using SkiaSharp;

namespace PrinterShare.Agent.Ipp;

/// <summary>
/// Converts Apple Raster (URF, "UNIRAST") — the format AirPrint clients may send — into a PDF with one image per page,
/// so it goes through the normal PDF pipeline. macOS normally sends PDF to this printer (cheaper filter); URF support
/// is here so the "AirPrint" driver choice in System Settings always works.
/// Format: "UNIRAST\0" + page count, then per page a 32-byte header (bpp, color space, duplex, quality, ..., width,
/// height, dpi) followed by run-length encoded lines.
/// </summary>
public static class UrfConverter
{
    public static readonly byte[] Magic = "UNIRAST\0"u8.ToArray();

    public sealed class UrfException(string m) : Exception(m);

    public static bool LooksLikeUrf(string path)
    {
        using var fs = File.OpenRead(path);
        var head = new byte[8];
        return fs.Read(head) == 8 && head.AsSpan().SequenceEqual(Magic);
    }

    public static int ConvertToPdf(string urfPath, string pdfPath, int maxPages)
    {
        using var input = new BufferedStream(File.OpenRead(urfPath), 1 << 16);
        var head = Read(input, 12);
        if (!head.AsSpan(0, 8).SequenceEqual(Magic)) throw new UrfException("Not an Apple Raster (URF) document.");

        using var output = File.Create(pdfPath);
        using var doc = SKDocument.CreatePdf(output);
        var pages = 0;
        while (true)
        {
            var ph = new byte[32];
            var n = input.ReadAtLeast(ph, 32, throwOnEndOfStream: false);
            if (n == 0) break;
            if (n < 32) throw new UrfException("The raster document is truncated.");
            if (++pages > maxPages) throw new UrfException($"The document has more than {maxPages} pages.");

            int bpp = ph[0];
            var width = (int)BinaryPrimitives.ReadUInt32BigEndian(ph.AsSpan(12));
            var height = (int)BinaryPrimitives.ReadUInt32BigEndian(ph.AsSpan(16));
            var dpi = (int)BinaryPrimitives.ReadUInt32BigEndian(ph.AsSpan(20));
            if (bpp is not (1 or 8 or 24 or 32) || width is <= 0 or > 20000 || height is <= 0 or > 30000 || dpi is <= 0 or > 2400)
                throw new UrfException("Unsupported raster page format.");

            using var bmp = DecodePage(input, bpp, width, height);
            var wPt = width * 72f / dpi;
            var hPt = height * 72f / dpi;
            using var canvas = doc.BeginPage(wPt, hPt);
            using var img = SKImage.FromBitmap(bmp);
            canvas.DrawImage(img, SKRect.Create(0, 0, wPt, hPt), new SKSamplingOptions(SKFilterMode.Linear));
            doc.EndPage();
        }
        if (pages == 0) throw new UrfException("The raster document has no pages.");
        doc.Close();
        return pages;
    }

    /// <summary>
    /// Decodes one page. Lines come in groups: a repeat byte (n+1 identical lines), then codes per line:
    /// 0x00–0x7F = next unit repeated code+1 times; 0x80 = rest of line white; 0x81–0xFF = 257-code literal units.
    /// A "unit" is one pixel (8/24/32 bpp) or one byte of 8 pixels (1 bpp, 1 = black).
    /// </summary>
    private static SKBitmap DecodePage(Stream s, int bpp, int width, int height)
    {
        var unitBytes = bpp == 1 ? 1 : bpp / 8;
        var unitsPerLine = bpp == 1 ? (width + 7) / 8 : width;
        var white = bpp == 1 ? (byte)0x00 : (byte)0xFF;
        var line = new byte[unitsPerLine * unitBytes];
        var bmp = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        var pixels = new byte[width * 4];
        var y = 0;
        while (y < height)
        {
            var repeat = ReadByte(s) + 1;
            Array.Fill(line, white);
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
                if (bpp == 1) r = g = b = (line[i >> 3] & (0x80 >> (i & 7))) != 0 ? (byte)0 : (byte)255;
                else if (bpp == 8) r = g = b = line[i];
                else { r = line[i * unitBytes]; g = line[i * unitBytes + 1]; b = line[i * unitBytes + 2]; }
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

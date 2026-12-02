using SkiaSharp;

// The PrinterShare mark, exactly as drawn in the agent window (26×26 viewBox, see assets/logo.svg):
// slate printer body, white paper in and out, cyan / magenta / yellow ink dots.
var outDir = Path.GetFullPath(args.Length > 0 ? args[0] : "assets");
Directory.CreateDirectory(outDir);

var key = SKColor.Parse("#1B2430");
var paperBg = SKColor.Parse("#FBFCFE");
var cyan = SKColor.Parse("#0089C7");
var magenta = SKColor.Parse("#C21E73");
var yellow = SKColor.Parse("#E9A800");

void DrawMark(SKCanvas c, float x, float y, float size)
{
    c.Save();
    c.Translate(x, y);
    c.Scale(size / 26f);
    using var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
    using var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f, Color = key };
    fill.Color = key;
    c.DrawRoundRect(new SKRect(2, 9, 24, 19), 3, 3, fill);
    fill.Color = SKColors.White;
    var top = new SKRect(7, 3, 19, 10);
    c.DrawRoundRect(top, 1, 1, fill); c.DrawRoundRect(top, 1, 1, stroke);
    var sheet = new SKRect(7, 16, 19, 24);
    c.DrawRoundRect(sheet, 1, 1, fill); c.DrawRoundRect(sheet, 1, 1, stroke);
    foreach (var (cx, col) in new[] { (9f, cyan), (13f, magenta), (17f, yellow) })
    {
        fill.Color = col;
        c.DrawCircle(cx, 20, 1.3f, fill);
    }
    c.Restore();
}

SKBitmap Icon(int px)
{
    var bmp = new SKBitmap(px, px, SKColorType.Bgra8888, SKAlphaType.Premul);
    using var c = new SKCanvas(bmp);
    c.Clear(SKColors.Transparent);
    // Drawn extent of the mark in viewBox units, including the 1.6-unit outlines: x 2..24, y 2.2..24.8.
    const float minX = 2f, minY = 2.2f, w = 22f, h = 22.6f;
    var unit = px * 0.94f / h;                      // ~3% margin all round
    var size = unit * 26f;
    DrawMark(c, (px - w * unit) / 2 - minX * unit, (px - h * unit) / 2 - minY * unit, size);
    return bmp;
}

byte[] Png(SKBitmap b) { using var d = b.Encode(SKEncodedImageFormat.Png, 100); return d.ToArray(); }

// 32-bit BMP (DIB) entry for an .ico: BITMAPINFOHEADER with doubled height, bottom-up BGRA, then AND mask.
byte[] IcoDib(SKBitmap b)
{
    int w = b.Width, h = b.Height, maskStride = ((w + 31) / 32) * 4;
    using var ms = new MemoryStream();
    using var bw = new BinaryWriter(ms);
    bw.Write(40); bw.Write(w); bw.Write(h * 2); bw.Write((short)1); bw.Write((short)32); bw.Write(0);
    bw.Write(w * h * 4 + maskStride * h); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
    for (var y = h - 1; y >= 0; y--)
        for (var x = 0; x < w; x++)
        {
            var p = b.GetPixel(x, y); // unpremultiplied
            bw.Write(p.Blue); bw.Write(p.Green); bw.Write(p.Red); bw.Write(p.Alpha);
        }
    bw.Write(new byte[maskStride * h]); // alpha channel is authoritative; mask all "opaque"
    return ms.ToArray();
}

// Multi-size .ico: small sizes as DIB (best compatibility, incl. NSIS), 256 as PNG.
var sizes = new[] { 16, 20, 24, 32, 40, 48, 64, 96, 128, 256 };
var entries = sizes.Select(s => { using var b = Icon(s); return (s, data: s >= 256 ? Png(b) : IcoDib(b)); }).ToList();
using (var fs = File.Create(Path.Combine(outDir, "PrinterShare.ico")))
using (var bw = new BinaryWriter(fs))
{
    bw.Write((short)0); bw.Write((short)1); bw.Write((short)entries.Count);
    var offset = 6 + 16 * entries.Count;
    foreach (var (s, data) in entries)
    {
        bw.Write((byte)(s >= 256 ? 0 : s)); bw.Write((byte)(s >= 256 ? 0 : s));
        bw.Write((byte)0); bw.Write((byte)0); bw.Write((short)1); bw.Write((short)32);
        bw.Write(data.Length); bw.Write(offset);
        offset += data.Length;
    }
    foreach (var (_, data) in entries) bw.Write(data);
}
using (var big = Icon(512)) File.WriteAllBytes(Path.Combine(outDir, "logo-512.png"), Png(big));

// 24-bit BMP writer (NSIS wizard images must be BMP).
void SaveBmp(SKBitmap b, string name)
{
    int w = b.Width, h = b.Height, stride = (w * 3 + 3) & ~3;
    using var fs = File.Create(Path.Combine(outDir, name));
    using var bw = new BinaryWriter(fs);
    bw.Write((byte)'B'); bw.Write((byte)'M'); bw.Write(54 + stride * h); bw.Write(0); bw.Write(54);
    bw.Write(40); bw.Write(w); bw.Write(h); bw.Write((short)1); bw.Write((short)24); bw.Write(0);
    bw.Write(stride * h); bw.Write(3780); bw.Write(3780); bw.Write(0); bw.Write(0);
    var pad = new byte[stride - w * 3];
    for (var y = h - 1; y >= 0; y--)
    {
        for (var x = 0; x < w; x++) { var p = b.GetPixel(x, y); bw.Write(p.Blue); bw.Write(p.Green); bw.Write(p.Red); }
        bw.Write(pad);
    }
}

SKTypeface Face(SKFontStyle style) =>
    SKFontManager.Default.MatchFamily("Segoe UI", style) ?? SKFontManager.Default.MatchFamily("Helvetica Neue", style)
    ?? SKTypeface.Default;

// Welcome / finish page image: 164×314 is NSIS MUI2's size at 100% (rendered at 2× and scaled down for sharpness).
SKBitmap Welcome(int scale)
{
    int w = 164 * scale, h = 314 * scale;
    var bmp = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
    using var c = new SKCanvas(bmp);
    c.Clear(paperBg);
    // Slate printer-slot band along the top, echoing the agent window's status sheet.
    using var band = new SKPaint { Color = key, IsAntialias = true };
    c.DrawRect(0, 0, w, 14 * scale, band);
    var mark = 112f * scale;
    DrawMark(c, (w - mark) / 2, 86 * scale, mark);
    using var title = new SKFont(Face(SKFontStyle.Bold), 19 * scale);
    using var sub = new SKFont(Face(SKFontStyle.Normal), 10.5f * scale);
    using var ink = new SKPaint { Color = key, IsAntialias = true };
    using var muted = new SKPaint { Color = SKColor.Parse("#4F5B6C"), IsAntialias = true };
    c.DrawText("PrinterShare", w / 2f, 222 * scale, SKTextAlign.Center, title, ink);
    c.DrawText("Agent", w / 2f, 240 * scale, SKTextAlign.Center, sub, muted);
    // Ink-colour rule near the bottom.
    var segW = 26f * scale; var y = 286f * scale; var x0 = (w - segW * 3) / 2;
    foreach (var (i, col) in new[] { (0, cyan), (1, magenta), (2, yellow) })
        c.DrawRect(x0 + i * segW, y, segW, 4 * scale, new SKPaint { Color = col });
    return bmp;
}

SKBitmap Header(int scale)
{
    int w = 150 * scale, h = 57 * scale;
    var bmp = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
    using var c = new SKCanvas(bmp);
    c.Clear(SKColors.White); // MUI2 header background is white
    var mark = 44f * scale;
    DrawMark(c, w - mark - 8 * scale, (h - mark) / 2, mark);
    return bmp;
}

SKBitmap Downscale(SKBitmap src, int w, int h)
{
    var dst = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
    using var c = new SKCanvas(dst);
    using var img = SKImage.FromBitmap(src);
    c.DrawImage(img, new SKRect(0, 0, w, h), new SKSamplingOptions(SKCubicResampler.Mitchell));
    return dst;
}

using (var hi = Welcome(2)) using (var lo = Downscale(hi, 164, 314)) SaveBmp(lo, "installer-welcome.bmp");
using (var hi = Header(2)) using (var lo = Downscale(hi, 150, 57)) SaveBmp(lo, "installer-header.bmp");

File.WriteAllText(Path.Combine(outDir, "logo.svg"), """
    <svg xmlns="http://www.w3.org/2000/svg" width="26" height="26" viewBox="0 0 26 26">
      <rect x="2" y="9" width="22" height="10" rx="3" fill="#1B2430"/>
      <rect x="7" y="3" width="12" height="7" rx="1" fill="#fff" stroke="#1B2430" stroke-width="1.6"/>
      <rect x="7" y="16" width="12" height="8" rx="1" fill="#fff" stroke="#1B2430" stroke-width="1.6"/>
      <circle cx="9" cy="20" r="1.3" fill="#0089C7"/><circle cx="13" cy="20" r="1.3" fill="#C21E73"/><circle cx="17" cy="20" r="1.3" fill="#E9A800"/>
    </svg>
    """);
Console.WriteLine($"Wrote PrinterShare.ico, logo-512.png, logo.svg, installer-welcome.bmp, installer-header.bmp to {outDir}");

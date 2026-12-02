using System.Net;
using PrinterShare.Agent.Api;
using PrinterShare.Agent.Pdf;
using PrinterShare.Agent.Printing;
using PrinterShare.Agent.Security;
using PrinterShare.Agent.Util;
using SkiaSharp;
using Xunit;

namespace PrinterShare.Agent.Tests;

public class PageRangeTests
{
    [Theory]
    [InlineData(null, 3, new[] { 0, 1, 2 })]
    [InlineData("", 3, new[] { 0, 1, 2 })]
    [InlineData("2", 3, new[] { 1 })]
    [InlineData("1-3", 5, new[] { 0, 1, 2 })]
    [InlineData(" 1 - 2 , 5 ", 5, new[] { 0, 1, 4 })]
    [InlineData("5,1-2", 5, new[] { 4, 0, 1 })] // order as written
    [InlineData("3-3", 3, new[] { 2 })]
    public void Parses_valid_ranges(string? text, int count, int[] expected) =>
        Assert.Equal(expected, PageRange.Parse(text, count));

    [Theory]
    [InlineData("0", 3, "start at 1")]
    [InlineData("4", 3, "doesn't exist")]
    [InlineData("2-9", 3, "doesn't exist")]
    [InlineData("3-1", 3, "backwards")]
    [InlineData("1,,2", 3, "empty item")]
    [InlineData("1-", 3, "not a valid range")]
    [InlineData("-2", 3, "not a valid range")]
    [InlineData("1-2-3", 3, "not a valid range")]
    [InlineData("a", 3, "not a valid page")]
    [InlineData("1.5", 3, "not a valid page")]
    [InlineData("1,2,1", 3, "more than once")]
    [InlineData("1-3,2", 3, "more than once")]
    [InlineData("99999999", 3, "too large")]
    public void Rejects_bad_ranges(string text, int count, string fragment)
    {
        var ex = Assert.Throws<PageRange.PageRangeException>(() => PageRange.Parse(text, count));
        Assert.Contains(fragment, ex.Message);
    }
}

public class LayoutTests
{
    private static readonly SizeD PortraitBox = new(800, 1050);

    [Fact]
    public void Portrait_page_fills_portrait_box_centered()
    {
        var p = LayoutCalculator.Place(PortraitBox, TestPdf.LetterPortrait, Orientation.Auto);
        Assert.False(p.Rotate90);
        Assert.Equal(800, p.Destination.Width, 3);
        Assert.Equal(800 * 792 / 612.0, p.Destination.Height, 3);
        Assert.Equal((1050 - p.Destination.Height) / 2, p.Destination.Y, 3);
        Assert.Equal(0, p.Destination.X, 3);
    }

    [Fact]
    public void Landscape_page_is_rotated_in_auto_mode()
    {
        var p = LayoutCalculator.Place(PortraitBox, TestPdf.LetterLandscape, Orientation.Auto);
        Assert.True(p.Rotate90);
        Assert.True(p.Destination.Height > p.Destination.Width); // occupies the box portrait-wise
        Assert.True(p.Destination.Width <= 800 && p.Destination.Height <= 1050);
    }

    [Fact]
    public void Explicit_orientation_never_rotates_and_still_fits()
    {
        var p = LayoutCalculator.Place(PortraitBox, TestPdf.LetterLandscape, Orientation.Portrait);
        Assert.False(p.Rotate90);
        Assert.Equal(800, p.Destination.Width, 3);
        Assert.True(p.Destination.Height < 1050);
        Assert.True(LayoutCalculator.PaperLandscape(Orientation.Landscape));
        Assert.False(LayoutCalculator.PaperLandscape(Orientation.Auto));
    }

    [Fact]
    public void Small_pages_are_scaled_up_to_fit()
    {
        var p = LayoutCalculator.Place(PortraitBox, new SizeD(200, 300), Orientation.Auto);
        Assert.Equal(PortraitBox.Height, p.Destination.Height, 3); // height-limited: 300 * 3.5
        Assert.Equal(700, p.Destination.Width, 3);
        Assert.True(p.Scale > 1);
    }
}

public class PageSequenceTests
{
    [Fact]
    public void Collates_copies_and_pads_odd_duplex()
    {
        var seq = PageSequence.Build([0, 1, 2], copies: 2, duplex: true);
        Assert.Equal(new int?[] { 0, 1, 2, null, 0, 1, 2 }, seq.Select(s => s.PageIndex).ToArray());
    }

    [Fact]
    public void No_padding_for_simplex_or_even()
    {
        Assert.Equal(6, PageSequence.Build([0, 1, 2], 2, duplex: false).Count);
        Assert.Equal(4, PageSequence.Build([0, 1], 2, duplex: true).Count);
    }
}

public class PdfEngineTests
{
    [Fact]
    public void Inspects_page_count_and_sizes()
    {
        var path = TestPdf.WriteTemp(TestPdf.Create(TestPdf.LetterPortrait, TestPdf.LetterLandscape));
        var info = PdfEngine.Inspect(path, 500);
        Assert.True(info.Ok, info.Message);
        Assert.Equal(2, info.PageCount);
        Assert.Equal(612, info.PageSizesPt[0].Width, 0);
        Assert.Equal(792, info.PageSizesPt[0].Height, 0);
        Assert.True(info.PageSizesPt[1].IsLandscape);
    }

    [Fact]
    public void Rejects_non_pdf_truncated_encrypted_and_too_many_pages()
    {
        Assert.Equal(PdfProblem.NotPdf, PdfEngine.Inspect(TestPdf.WriteTemp("hello, this is not a pdf at all"u8.ToArray()), 500).Problem);

        var good = TestPdf.Create(TestPdf.LetterPortrait, TestPdf.LetterPortrait);
        var truncated = good[..(good.Length * 2 / 3)];
        Assert.Equal(PdfProblem.Truncated, PdfEngine.Inspect(TestPdf.WriteTemp(truncated), 500).Problem);

        var enc = PdfEngine.Inspect(TestPdf.Fixture("encrypted.pdf"), 500);
        Assert.Equal(PdfProblem.Encrypted, enc.Problem);
        Assert.Contains("password", enc.Message);

        Assert.Equal(PdfProblem.TooManyPages, PdfEngine.Inspect(TestPdf.WriteTemp(good), 1).Problem);

        // Valid header and EOF, garbage in between.
        var garbage = "%PDF-1.7\n garbage garbage garbage \n%%EOF\n"u8.ToArray();
        Assert.Equal(PdfProblem.Invalid, PdfEngine.Inspect(TestPdf.WriteTemp(garbage), 500).Problem);
    }

    [Fact]
    public void Renders_requested_size_and_rotates_top_to_the_left()
    {
        var path = TestPdf.WriteTemp(TestPdf.Create(TestPdf.LetterLandscape));
        using var plain = PdfEngine.RenderPage(path, 0, 396, 306, rotate90Ccw: false, grayscale: false);
        Assert.Equal((396, 306), (plain.Width, plain.Height));
        Assert.True(IsRed(plain.GetPixel(10, 10)), "red marker should be top-left before rotation");

        using var rotated = PdfEngine.RenderPage(path, 0, 396, 306, rotate90Ccw: true, grayscale: false);
        Assert.Equal((306, 396), (rotated.Width, rotated.Height));
        Assert.True(IsRed(rotated.GetPixel(10, rotated.Height - 10)), "top-left of the page should end up bottom-left");
        Assert.False(IsRed(rotated.GetPixel(10, 10)));
    }

    [Fact]
    public void Grayscale_render_has_no_color()
    {
        var path = TestPdf.WriteTemp(TestPdf.Create(TestPdf.LetterPortrait));
        using var gray = PdfEngine.RenderPage(path, 0, 306, 396, false, grayscale: true);
        var c = gray.GetPixel(10, 10);
        Assert.True(Math.Abs(c.Red - c.Green) < 8 && Math.Abs(c.Green - c.Blue) < 8, $"expected gray, got {c}");
    }

    private static bool IsRed(SKColor c) => c.Red > 200 && c.Green < 60 && c.Blue < 60;
}

public class PairingTests
{
    private string? _lastDir;

    private (PairingManager, ManualTime, ClientRegistry) Make()
    {
        var dir = _lastDir = Path.Combine(Path.GetTempPath(), "ps-pair-" + Guid.NewGuid().ToString("N"));
        var paths = new AgentPaths(dir);
        paths.EnsureCreated();
        var clients = new ClientRegistry(paths);
        var time = new ManualTime();
        return (new PairingManager(clients, time), time, clients);
    }

    private static readonly IPAddress Ip = IPAddress.Parse("192.168.1.20");

    [Fact]
    public void Code_is_single_use_and_issues_per_mac_tokens()
    {
        var (pm, _, clients) = Make();
        Assert.Equal(PairAttemptResult.NoActiveCode, pm.TryPair("123456", "Mac", Ip, out _));
        var code = pm.StartPairing().Code;
        Assert.Equal(PairAttemptResult.Success, pm.TryPair(code, "Mac A", Ip, out var a));
        Assert.Equal(PairAttemptResult.NoActiveCode, pm.TryPair(code, "Mac B", Ip, out _));
        var code2 = pm.StartPairing().Code;
        Assert.Equal(PairAttemptResult.Success, pm.TryPair(code2, "Mac B", Ip, out var b));
        Assert.NotEqual(a!.Value.Token, b!.Value.Token);
        Assert.NotNull(clients.Authenticate(a.Value.Token, Ip));
        // Revoking A leaves B working.
        clients.Revoke(a.Value.Client.ClientId);
        Assert.Null(clients.Authenticate(a.Value.Token, Ip));
        Assert.NotNull(clients.Authenticate(b.Value.Token, Ip));
        // Tokens are stored hashed only.
        var stored = File.ReadAllText(Path.Combine(_lastDir!, "clients.json"));
        Assert.DoesNotContain(b.Value.Token, stored);
        Assert.Contains(b.Value.Client.ClientId, stored);
    }

    [Fact]
    public void Code_expires()
    {
        var (pm, time, _) = Make();
        var code = pm.StartPairing().Code;
        time.Now += PairingManager.CodeLifetime + TimeSpan.FromSeconds(1);
        Assert.Equal(PairAttemptResult.NoActiveCode, pm.TryPair(code, "Mac", Ip, out _));
    }

    [Fact]
    public void Wrong_guesses_burn_the_code()
    {
        var (pm, _, _) = Make();
        var code = pm.StartPairing().Code;
        var wrong = code == "000000" ? "111111" : "000000";
        for (var i = 0; i < PairingManager.MaxWrongGuessesPerCode; i++)
            Assert.Equal(PairAttemptResult.WrongCode, pm.TryPair(wrong, "Mac", IPAddress.Parse($"10.0.0.{i + 1}"), out _));
        Assert.Equal(PairAttemptResult.NoActiveCode, pm.TryPair(code, "Mac", Ip, out _));
    }

    [Fact]
    public void Rate_limits_per_ip()
    {
        var (pm, time, _) = Make();
        for (var i = 0; i < PairingManager.MaxAttemptsPerIpWindow; i++)
        {
            pm.StartPairing(); // fresh code so the per-code limit doesn't kick in first
            pm.TryPair("bad", "Mac", Ip, out _);
        }
        var code = pm.StartPairing().Code;
        Assert.Equal(PairAttemptResult.RateLimited, pm.TryPair(code, "Mac", Ip, out _));
        time.Now += PairingManager.IpWindow + TimeSpan.FromSeconds(1);
        code = pm.StartPairing().Code;
        Assert.Equal(PairAttemptResult.Success, pm.TryPair(code, "Mac", Ip, out _));
    }

    [Fact]
    public void Fingerprint_format_is_16_groups_of_4()
    {
        var f = Fingerprint.Format(new byte[32]);
        Assert.Equal(16, f.Split(' ').Length);
        Assert.All(f.Split(' '), g => Assert.Equal(4, g.Length));
    }
}

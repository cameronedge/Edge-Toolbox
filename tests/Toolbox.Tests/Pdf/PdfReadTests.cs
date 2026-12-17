using Toolbox.Documents;
using Toolbox.Documents.Pdf;
using static Toolbox.Tests.Pdf.TestPdf;

namespace Toolbox.Tests.Pdf;

public class PageFrameTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void ToUser_and_FromUser_round_trip(int rot)
    {
        var f = PageFrame.Create(10, 20, 622, 812, rot);
        foreach (var (x, y) in new[] { (0.0, 0.0), (100.0, 50.0), (f.Width, f.Height), (33.3, 444.4) })
        {
            var u = f.ToUser(x, y);
            var back = f.FromUser(u.X, u.Y);
            Assert.Equal(x, back.X, 6);
            Assert.Equal(y, back.Y, 6);
            Assert.InRange(u.X, 10 - 1e-9, 622 + 1e-9);
            Assert.InRange(u.Y, 20 - 1e-9, 812 + 1e-9);
        }
    }

    [Fact]
    public void Unrotated_top_left_is_user_top_left()
    {
        var f = PageFrame.Create(0, 0, 612, 792, 0);
        Assert.Equal((0.0, 792.0), f.ToUser(0, 0));
        var r = f.ToUser(new RectPt(100, 50, 200, 100));
        Assert.Equal(new UserRect(100, 642, 300, 742), r);
    }

    [Fact]
    public void Rotated_90_swaps_display_size_and_maps_top_left_to_user_origin()
    {
        var f = PageFrame.Create(0, 0, 612, 792, 90);
        Assert.Equal(792, f.Width);
        Assert.Equal(612, f.Height);
        Assert.Equal((0.0, 0.0), f.ToUser(0, 0));
        Assert.Equal((0.0, 792.0), f.ToUser(792, 0)); // displayed right = user up
    }
}

public class SheetNumberFinderTests
{
    [Theory]
    [InlineData("A7.01", true)]
    [InlineData("A-701", true)]
    [InlineData("AD01.02", true)]
    [InlineData("ID-201", true)]
    [InlineData("G010", true)]
    [InlineData("A845A", true)]
    [InlineData("U-01A", true)]
    [InlineData("REV-1", false)]
    [InlineData("NO.3", false)]
    [InlineData("2026.12.15", false)]
    [InlineData("SCALE", false)]
    [InlineData("3'-0\"", false)]
    public void Pattern(string s, bool expected) => Assert.Equal(expected, SheetNumberFinder.LooksLikeSheetNumber(s));

    [Fact]
    public void Picks_largest_in_lower_right_and_ignores_references_elsewhere()
    {
        var words = new List<SizedWord>
        {
            new("A9.01", new RectPt(100, 100, 40, 10), 30),   // big, but top-left: a reference, not the title block
            new("A5.02", new RectPt(2800, 2000, 30, 8), 8),   // small reference inside the title block
            new("A7.01", new RectPt(2830, 2090, 120, 34), 47),
            new("SHEET", new RectPt(2830, 2060, 60, 10), 10),
        };
        Assert.Equal("A7.01", SheetNumberFinder.Find(words, 3024, 2160));
    }

    [Fact]
    public void Joins_split_tokens()
    {
        var words = new List<SizedWord>
        {
            new("A", new RectPt(2830, 2090, 30, 34), 47),
            new("7.01", new RectPt(2862, 2090, 90, 34), 47),
        };
        Assert.Equal("A7.01", SheetNumberFinder.Find(words, 3024, 2160));
    }
}

public class PdfFileDocumentTests
{
    [Fact]
    public void Words_are_top_left_points_for_plain_offset_and_rotated_pages()
    {
        var dir = TempDir();
        var path = Create(Path.Combine(dir, "w.pdf"),
            new PageSpec(Texts: [new("HELLO", 100, 700, 20)]),
            new PageSpec(OffsetX: 50, OffsetY: 50, Texts: [new("HELLO", 150, 750, 20)]),
            new PageSpec(Rotate: 90, Texts: [new("HELLO", 100, 700, 20)]));
        using var doc = new PdfService().OpenFile(path);
        Assert.Equal(3, doc.PageCount);

        foreach (var i in new[] { 0, 1 })
        {
            Assert.Equal((612.0, 792.0), doc.PageSize(i));
            var w = Assert.Single(doc.Words(i));
            Assert.Equal("HELLO", w.Text);
            Assert.Equal(i, w.Page);
            Assert.Equal(100, w.Box.X, 0);
            // Baseline at user y 700 => top-left y = 792 - 700 = 92 at the baseline; the box top is ~14 pt higher.
            Assert.InRange(w.Box.Y, 92 - 16, 92 - 10);
            Assert.InRange(w.Box.Y + w.Box.H, 90, 97);
        }

        // Rotate 90: displayed page is 792 x 612; user (100, 700) shows at displayed (700, 100).
        Assert.Equal((792.0, 612.0), doc.PageSize(2));
        Assert.Equal(90, doc.Frame(2).Rotate);
        var all = doc.Words(2);
        Assert.Contains("HELLO", string.Concat(all.Select(w => w.Text)));
        // The text runs downward on screen from (700, 100); glyph height grows to the right.
        Assert.InRange(all.Min(w => w.Box.X), 695, 705);
        Assert.InRange(all.Min(w => w.Box.Y), 95, 105);
        Assert.InRange(all.Max(w => w.Box.Y + w.Box.H), 155, 175);
    }

    [Fact]
    public async Task Render_full_page_and_region_sizes()
    {
        var dir = TempDir();
        var path = Create(Path.Combine(dir, "r.pdf"), new PageSpec(Texts: [new("X", 10, 10)]));
        using var doc = new PdfService().Open(path);
        var full = await doc.RenderPngAsync(0, 612);
        Assert.Equal((612, 792), PngSize(full));
        var part = await doc.RenderPngAsync(0, 1000, new RectPt(0, 0, 306, 396));
        Assert.Equal((1000, 1294), PngSize(part));
    }

    [Fact]
    public void SheetNumber_from_generated_title_block()
    {
        var dir = TempDir();
        var path = Create(Path.Combine(dir, "s.pdf"), new PageSpec(1728, 1296, Texts:
        [
            new("SEE", 100, 1200, 10), new("A9.01", 130, 1200, 10),
            new("SHEET", 1600, 120, 8),
            new("A7.01", 1600, 60, 36),
            new("A5.02", 1500, 60, 8),
        ]));
        using var doc = new PdfService().Open(path);
        Assert.Equal("A7.01", doc.SheetNumber(0));
    }

    [Fact]
    public async Task Extract_and_merge_keep_page_order()
    {
        var dir = TempDir();
        var src = Create(Path.Combine(dir, "src.pdf"), Enumerable.Range(0, 6).Select(i => new PageSpec(Texts: [new($"PAGE{i}", 72, 72)])).ToArray());
        var hash = Sha(src);
        var svc = new PdfService();
        var ex = Path.Combine(dir, "out", "ex.pdf");
        await svc.ExtractPagesAsync(src, [4, 1, 3], ex);
        using (var d = svc.Open(ex))
        {
            Assert.Equal(3, d.PageCount);
            Assert.Equal(["PAGE4", "PAGE1", "PAGE3"], Enumerable.Range(0, 3).Select(i => d.Words(i).Single().Text));
        }
        var merged = Path.Combine(dir, "out", "m.pdf");
        await svc.MergeAsync([ex, src], merged);
        using (var d = svc.Open(merged))
        {
            Assert.Equal(9, d.PageCount);
            Assert.Equal("PAGE4", d.Words(0).Single().Text);
            Assert.Equal("PAGE0", d.Words(3).Single().Text);
        }
        Assert.Equal(hash, Sha(src));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => svc.ExtractPagesAsync(src, [6], Path.Combine(dir, "bad.pdf")));
        await Assert.ThrowsAsync<ArgumentException>(() => svc.ExtractPagesAsync(src, [0], src));
    }
}

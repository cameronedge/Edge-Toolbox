using PdfSharp.Pdf;
using Toolbox.Documents;
using Toolbox.Documents.Pdf;
using static Toolbox.Tests.Pdf.TestPdf;

namespace Toolbox.Tests.Pdf;

public class PdfMarkupWriterTests
{
    private static readonly DateTimeOffset Clock = new(2026, 12, 17, 10, 30, 0, TimeSpan.FromHours(-7));

    private static async Task<(string Src, string Out, string Hash)> Write(IReadOnlyList<Markup> markups, int rotate = 0)
    {
        var dir = TempDir();
        var src = Create(Path.Combine(dir, "src.pdf"), new PageSpec(Rotate: rotate, Texts: [new("SHEET", 72, 72)]));
        var hash = Sha(src);
        var outp = Path.Combine(dir, "out.pdf");
        await new PdfMarkupWriter(() => Clock).WriteAsync(src, outp, markups);
        return (src, outp, hash);
    }

    [Fact]
    public async Task Every_kind_round_trips_with_bluebeam_keys()
    {
        var markups = new List<Markup>
        {
            new(MarkupKind.Cloud, 0, new RectPt(100, 100, 200, 100), "cloud"),
            new(MarkupKind.Callout, 0, new RectPt(350, 100, 150, 40), "callout text (with parens) & ampersand", LeaderTo: (300, 300)),
            new(MarkupKind.Arrow, 0, new RectPt(0, 0, 0, 0), "arrow", Vertices: [(50, 400), (150, 450)]),
            new(MarkupKind.Rectangle, 0, new RectPt(100, 50, 200, 100), "rect", Subject: "My Subject", Author: "Tester"),
            new(MarkupKind.Highlight, 0, new RectPt(60, 500, 100, 12), "hl"),
            new(MarkupKind.Text, 0, new RectPt(60, 600, 200, 20), "free text"),
        };
        var (src, outp, hash) = await Write(markups);
        Assert.Equal(hash, Sha(src)); // source untouched

        using var doc = OpenRead(outp);
        var a = Annots(doc, 0);
        Assert.Equal(6, a.Count);
        Assert.Equal(["/Polygon", "/FreeText", "/Line", "/Square", "/Highlight", "/FreeText"], a.Select(x => x.Elements.GetName("/Subtype")));
        Assert.Equal(6, a.Select(x => x.Elements.GetString("/NM")).Distinct().Count());
        foreach (var x in a)
        {
            Assert.Equal("/Annot", x.Elements.GetName("/Type"));
            Assert.Equal(4, x.Elements.GetInteger("/F"));
            Assert.Equal("D:20261217103000-07'00'", x.Elements.GetString("/M"));
            Assert.Equal("D:20261217103000-07'00'", x.Elements.GetString("/CreationDate"));
            Assert.Equal([1.0, 0, 0], Numbers(x.Elements.GetArray("/C")!));
            var n = x.Elements.GetDictionary("/AP")!.Elements.GetDictionary("/N")!;
            Assert.Equal("/Form", n.Elements.GetName("/Subtype"));
            Assert.NotEmpty(n.Stream.UnfilteredValue);
            Assert.Equal(Numbers(x.Elements.GetArray("/Rect")!), Numbers(n.Elements.GetArray("/BBox")!));
            Assert.False(string.IsNullOrEmpty(x.Elements.GetString("/Subj")));
            Assert.NotNull(x.Elements["/P"]);
        }
        Assert.Equal("Tester", a[3].Elements.GetString("/T"));
        Assert.Equal("My Subject", a[3].Elements.GetString("/Subj"));
        Assert.Equal("Toolbox", a[0].Elements.GetString("/T"));

        // Cloud: Bluebeam polygon cloud.
        Assert.Equal("/PolygonCloud", a[0].Elements.GetName("/IT"));
        Assert.Equal("/C", a[0].Elements.GetDictionary("/BE")!.Elements.GetName("/S"));
        Assert.Equal([100.0, 692, 300, 692, 300, 592, 100, 592], Numbers(a[0].Elements.GetArray("/Vertices")!));

        // Callout: /CL starts at the leader target, in user space.
        var co = a[1];
        Assert.Equal("/FreeTextCallout", co.Elements.GetName("/IT"));
        var cl = Numbers(co.Elements.GetArray("/CL")!);
        Assert.Equal(6, cl.Length);
        Assert.Equal(300, cl[0], 3);
        Assert.Equal(792 - 300, cl[1], 3);
        Assert.Equal(350, cl[4], 3); // starts on the box's left edge (target is to the left)
        Assert.StartsWith("1 0 0 rg /Helv", co.Elements.GetString("/DA"));
        Assert.Contains("font: Helvetica", co.Elements.GetString("/DS"));
        var rc = co.Elements.GetString("/RC");
        Assert.Contains("<p>callout text (with parens) &amp; ampersand</p>", rc);
        Assert.Equal(4, co.Elements.GetArray("/RD")!.Elements.Count);
        Assert.Equal("callout text (with parens) & ampersand", co.Elements.GetString("/Contents"));
        var helv = co.Elements.GetDictionary("/AP")!.Elements.GetDictionary("/N")!.Elements.GetDictionary("/Resources")!
            .Elements.GetDictionary("/Font")!.Elements.GetDictionary("/Helv")!;
        Assert.Equal("/Helvetica", helv.Elements.GetName("/BaseFont"));

        // Arrow
        Assert.Equal("/LineArrow", a[2].Elements.GetName("/IT"));
        Assert.Equal([50.0, 392, 150, 342], Numbers(a[2].Elements.GetArray("/L")!));
        // Rectangle: Rect is the box grown by half the line width.
        Assert.Equal([99.25, 641.25, 300.75, 742.75], Numbers(a[3].Elements.GetArray("/Rect")!));
        // Highlight quad points: TL, TR, BL, BR.
        Assert.Equal([60.0, 292, 160, 292, 60, 280, 160, 280], Numbers(a[4].Elements.GetArray("/QuadPoints")!));
        // Text: plain FreeText, no IT.
        Assert.False(a[5].Elements.ContainsKey("/IT"));
    }

    [Fact]
    public async Task PdfPig_also_reads_the_markups()
    {
        var (_, outp, _) = await Write([new(MarkupKind.Cloud, 0, new RectPt(100, 100, 50, 50), "c"), new(MarkupKind.Rectangle, 0, new RectPt(10, 10, 20, 20))]);
        using var pig = UglyToad.PdfPig.PdfDocument.Open(outp);
        var annots = pig.GetPage(1).GetAnnotations().ToList();
        Assert.Equal(2, annots.Count);
        Assert.Equal("c", annots[0].Content);
    }

    [Fact]
    public async Task Rotated_page_rectangle_lands_in_the_right_user_space_spot()
    {
        var (_, outp, _) = await Write([new(MarkupKind.Rectangle, 0, new RectPt(0, 0, 100, 50))], rotate: 90);
        using var doc = OpenRead(outp);
        var r = Numbers(Annots(doc, 0)[0].Elements.GetArray("/Rect")!);
        // Rotate 90: displayed (x,y) -> user (y, x); box 100 wide x 50 high -> user x 0..50, y 0..100.
        Assert.Equal([-0.75, -0.75, 50.75, 100.75], r);
    }

    [Fact]
    public async Task Long_callout_text_grows_the_box()
    {
        var text = string.Join(' ', Enumerable.Repeat("WORDS", 60));
        var (_, outp, _) = await Write([new(MarkupKind.Callout, 0, new RectPt(100, 100, 120, 10), text, LeaderTo: (50, 50))]);
        using var doc = OpenRead(outp);
        var a = Annots(doc, 0)[0];
        var rect = Numbers(a.Elements.GetArray("/Rect")!);
        Assert.True(rect[3] - rect[1] > 100, "box should have grown to fit the wrapped text");
    }

    [Fact]
    public async Task Bad_page_throws_and_same_path_is_refused()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Write([new(MarkupKind.Cloud, 3, new RectPt(0, 0, 10, 10))]));
        var dir = TempDir();
        var src = Create(Path.Combine(dir, "s.pdf"), new PageSpec());
        await Assert.ThrowsAsync<ArgumentException>(() => new PdfMarkupWriter().WriteAsync(src, src, []));
    }

    [Fact]
    public void Cloud_path_bulges_outward()
    {
        // CCW square in user space; every arc control point must lie outside the square.
        var pts = new List<(double X, double Y)> { (0, 0), (100, 0), (100, 100), (0, 100) };
        var path = PdfMarkupWriter.CloudPath(pts, 14, out var bulge);
        Assert.Equal(100.0 / 7 / 2, bulge, 6);
        var nums = path.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries).Where(t => double.TryParse(t, System.Globalization.CultureInfo.InvariantCulture, out _))
            .Select(t => double.Parse(t, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        var cps = new List<(double, double)>();
        for (int i = 2; i + 5 < nums.Length; i += 6) { cps.Add((nums[i], nums[i + 1])); cps.Add((nums[i + 2], nums[i + 3])); }
        Assert.All(cps, p => Assert.True(p.Item1 < 0 || p.Item1 > 100 || p.Item2 < 0 || p.Item2 > 100));
    }
}

public class PdfLinkWriterTests
{
    [Fact]
    public async Task Same_document_link_zooms_to_area()
    {
        var dir = TempDir();
        var src = Create(Path.Combine(dir, "a.pdf"), new PageSpec(), new PageSpec(1728, 1296));
        var outp = Path.Combine(dir, "a-linked.pdf");
        await new PdfLinkWriter().WriteAsync(src, outp, [new LinkSpec(0, new RectPt(10, 20, 30, 40), 1, new RectPt(100, 200, 300, 400), Tooltip: "go")]);

        using var doc = OpenRead(outp);
        var a = Annots(doc, 0);
        Assert.Equal(2, a.Count);
        var sq = a[0];
        Assert.Equal("/Square", sq.Elements.GetName("/Subtype"));
        Assert.Equal(128, sq.Elements.GetInteger("/F"));
        var link = a[1]; // link is on top of its highlight so it gets the click
        Assert.Equal("/Link", link.Elements.GetName("/Subtype"));
        Assert.Equal([10.0, 792 - 60, 40, 792 - 20], Numbers(link.Elements.GetArray("/Rect")!));
        Assert.Equal("go", link.Elements.GetString("/Contents"));
        var act = link.Elements.GetDictionary("/A")!;
        Assert.Equal("/GoTo", act.Elements.GetName("/S"));
        var d = act.Elements.GetArray("/D")!;
        Assert.Same(doc.Pages[1].Reference, d.Elements[0]);
        Assert.Equal("/FitR", ((PdfName)d.Elements[1]).Value);
        Assert.Equal([100.0, 1296 - 600, 400, 1296 - 200], Numbers(d).Skip(2).ToArray());
        var c = Numbers(link.Elements.GetArray("/C")!); // #2F80ED
        Assert.Equal(47 / 255.0, c[0], 3);
        Assert.Equal(128 / 255.0, c[1], 3);
        Assert.Equal(237 / 255.0, c[2], 3);
    }

    [Fact]
    public async Task Other_document_link_uses_GoToR_with_relative_file_and_page_index()
    {
        var dir = TempDir();
        var a = Create(Path.Combine(dir, "A.pdf"), new PageSpec());
        Create(Path.Combine(dir, "sub", "B.pdf"), new PageSpec(), new PageSpec(), new PageSpec(1000, 500));
        var outp = Path.Combine(dir, "A-linked.pdf");
        var hash = Sha(a);
        await new PdfLinkWriter { Style = LinkHighlightStyle.BorderOnly }.WriteAsync(a, outp,
            [new LinkSpec(0, new RectPt(10, 10, 20, 20), 2, new RectPt(0, 0, 500, 250), @"sub\B.pdf")]);
        Assert.Equal(hash, Sha(a));

        using var doc = OpenRead(outp);
        var link = Assert.Single(Annots(doc, 0));
        Assert.False(link.Elements.ContainsKey("/AP"));
        var act = link.Elements.GetDictionary("/A")!;
        Assert.Equal("/GoToR", act.Elements.GetName("/S"));
        Assert.False(act.Elements.GetBoolean("/NewWindow"));
        Assert.Equal("sub/B.pdf", act.Elements.GetDictionary("/F")!.Elements.GetString("/F"));
        var d = act.Elements.GetArray("/D")!;
        Assert.Equal(2, ((PdfInteger)d.Elements[0]).Value);
        Assert.Equal([0.0, 250, 500, 500], Numbers(d).Skip(2).ToArray());
    }

    [Fact]
    public async Task Missing_target_file_is_reported()
    {
        var dir = TempDir();
        var a = Create(Path.Combine(dir, "A.pdf"), new PageSpec());
        await Assert.ThrowsAsync<FileNotFoundException>(() => new PdfLinkWriter().WriteAsync(a, Path.Combine(dir, "o.pdf"),
            [new LinkSpec(0, new RectPt(1, 1, 5, 5), 0, new RectPt(0, 0, 5, 5), "nope.pdf")]));
    }
}

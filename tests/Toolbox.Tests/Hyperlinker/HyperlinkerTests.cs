using PdfSharp.Pdf;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Documents.Pdf;
using Toolbox.Tests.WoPackages;
using Toolbox.Tools;
using Toolbox.Tools.Hyperlinker;
using static Toolbox.Tests.Pdf.TestPdf;

namespace Toolbox.Tests.Hyperlinker;

public class RefDetectorTests
{
    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase) { "A501", "A-502", "A502", "A503", "A504" };

    private static List<DrawingRef> Detect(params Text[] texts)
    {
        var path = Create(Path.Combine(TempDir(), "refs.pdf"), new PageSpec(1224, 792, Texts:
            [.. texts, new("A101", 1050, 40, 40), new("GENERAL NOTES", 60, 760, 8)]));
        using var doc = new PdfFileDocument(path);
        var (w, h) = doc.PageSize(0);
        Assert.Equal("A101", doc.SheetNumber(0));
        return RefDetector.Detect(0, doc.SizedWords(0), w, h, doc.SheetNumber(0), s => Known.Contains(s));
    }

    [Fact]
    public void Stacked_bubble_number_over_sheet_is_a_detail_ref()
    {
        var refs = Detect(new("3", 200, 600, 10), new("A501", 190, 586, 10));
        var r = Assert.Single(refs);
        Assert.Equal(RefKind.DetailBubble, r.Kind);
        Assert.Equal("A501", r.Sheet);
        Assert.Equal(["3"], r.Details);
        Assert.True(r.Known);
        // The clickable box covers both words (roughly the bubble).
        Assert.True(r.Box.X <= 190 && r.Box.X + r.Box.W >= 214);
        Assert.True(r.Box.Y <= 792 - 607 && r.Box.Y + r.Box.H >= 792 - 586);
    }

    [Fact]
    public void Inline_see_and_refer_to_notes_and_lists()
    {
        var refs = Detect(
            new("SEE DETAIL 2/A-502 FOR TRIM", 400, 500, 9),
            new("REFER TO A503 FOR FINISHES", 400, 450, 9),
            new("RE: 1-4/A501", 400, 400, 9),
            new("SEE 7 / A504", 400, 350, 9));
        var inline = refs.Where(r => r.Kind == RefKind.Inline).OrderBy(r => r.Box.Y).ToList();
        Assert.Equal(3, inline.Count);
        Assert.Equal(("A-502", "2"), (inline[0].Sheet, inline[0].Details.Single()));
        Assert.Equal(["1", "4"], inline[1].Details);
        Assert.Equal("A501", inline[1].Sheet);
        Assert.Equal(("A504", "7"), (inline[2].Sheet, inline[2].Details.Single()));
        var sheet = Assert.Single(refs, r => r.Kind == RefKind.SheetOnly);
        Assert.Equal("A503", sheet.Sheet);
        Assert.False(sheet.HasDetail);
    }

    [Fact]
    public void Elevation_marker_collects_numbers_around_the_sheet()
    {
        var refs = Detect(new("A504", 700, 600, 8), new("1", 708, 584, 8), new("2", 736, 600, 8), new("4", 684, 600, 8),
            new("6.1", 760, 640, 8)); // a keynote, not an elevation number
        var r = Assert.Single(refs);
        Assert.Equal(RefKind.ElevationMarker, r.Kind);
        Assert.Equal("A504", r.Sheet);
        Assert.Equal(["1", "2", "4"], r.Details.Order());
        Assert.Equal(4, r.Parts.Count); // sheet + three numbers, each clickable
    }

    [Fact]
    public void View_title_bubble_on_its_own_sheet_and_unknown_sheets()
    {
        var refs = Detect(
            new("5", 120, 200, 10), new("A101", 110, 186, 10), new("ENLARGED PLAN", 150, 194, 16), // own view title
            new("4", 500, 200, 10), new("A999", 490, 186, 10),                                       // sheet not in the set
            new("A777 IS NOT HERE", 600, 300, 9));                                                  // plain unknown sheet: ignored
        var r = Assert.Single(refs);
        Assert.Equal("A999", r.Sheet);
        Assert.False(r.Known);
    }
}

public class ViewLocatorTests
{
    /// <summary>A501: views 3 (top left), 1 (bottom left) and 2 (bottom right), a viewport border at x = 630.</summary>
    internal static PageSpec DetailSheet(string sheet = "A501") => new(1224, 792, Texts:
    [
        new("3", 60, 450, 30), new("WALL ELEVATION", 90, 460, 14), new("1/2\" = 1'-0\"", 90, 448, 7),
        new("1", 60, 100, 30), new("FLOOR PLAN", 90, 110, 14), new("1/4\" = 1'-0\"", 90, 98, 7),
        new("2", 650, 100, 30), new("CASEWORK DETAIL", 680, 110, 14), new("3\" = 1'-0\"", 680, 98, 7),
        new("NOTE ONE", 200, 300, 7), new("NOTE TWO", 220, 600, 7), new("NOTE THREE", 800, 400, 7),
        new(sheet, 1100, 40, 40),
    ], Raw: "1 w 630 20 m 630 780 l S");

    [Fact]
    public void Views_are_found_from_titles_and_bounded_by_neighbours_and_borders()
    {
        var path = Create(Path.Combine(TempDir(), "views.pdf"), DetailSheet());
        using var doc = new PdfFileDocument(path);
        var (w, h) = doc.PageSize(0);
        Assert.Contains(doc.Lines(0), l => l.IsVertical && Math.Abs(l.X1 - 630) < 1 && Math.Abs(l.Y1 - 12) < 1 && Math.Abs(l.Y2 - 772) < 1);
        var views = ViewLocator.Find(doc.SizedWords(0), doc.Lines(0), w, h, doc.SheetNumber(0)).ToDictionary(v => v.Detail);
        Assert.Equal(["1", "2", "3"], views.Keys.Order());
        Assert.Equal("FLOOR PLAN", views["1"].Title);

        var v1 = views["1"].Area; var v2 = views["2"].Area; var v3 = views["3"].Area;
        // View 1: from its title (left) to the border before view 2, from below view 3's title down past its own title.
        Assert.InRange(v1.X, 45, 60);
        Assert.InRange(v1.X + v1.W, 620, 630);
        Assert.InRange(v1.Y, 792 - 450, 792 - 420);
        Assert.InRange(v1.Y + v1.H, 792 - 100, 792 - 80);
        // View 2 starts at the border, runs to the drawing area edge, and up to the top (nothing above it).
        Assert.InRange(v2.X, 629, 631);
        Assert.True(v2.X + v2.W > 1000);
        Assert.True(v2.Y < 30);
        // View 3 (top left) is stopped by the border line crossing its title row.
        Assert.InRange(v3.X + v3.W, 620, 630);
        Assert.True(v3.Y < 30);
        Assert.InRange(v3.Y + v3.H, 792 - 450, 792 - 420);
    }

    [Fact]
    public void A_number_inside_a_title_is_not_a_view()
    {
        var path = Create(Path.Combine(TempDir(), "v2.pdf"), new PageSpec(1224, 792, Texts:
        [
            new("1", 60, 100, 30), new("LEVEL", 90, 110, 14), new("2", 140, 110, 30), new("PLAN", 170, 110, 14),
            new("A101", 1100, 40, 40), new("SOME NOTE TEXT", 300, 500, 7), new("MORE NOTE TEXT HERE", 300, 400, 7),
        ]));
        using var doc = new PdfFileDocument(path);
        var (w, h) = doc.PageSize(0);
        var v = Assert.Single(ViewLocator.Find(doc.SizedWords(0), doc.Lines(0), w, h, "A101"));
        Assert.Equal("1", v.Detail);
    }

    [Fact]
    public void Bubble_view_titles_use_the_sheets_own_number()
    {
        var path = Create(Path.Combine(TempDir(), "v3.pdf"), new PageSpec(1224, 792, Texts:
        [
            new("4D", 100, 100, 10), new("A726", 92, 86, 10), new("G216 - RR - ELEV D", 135, 92, 16),
            new("4C", 600, 100, 10), new("A726", 592, 86, 10), new("G216 - RR - ELEV C", 635, 92, 16),
            new("A726", 1100, 40, 40),
        ]));
        using var doc = new PdfFileDocument(path);
        var (w, h) = doc.PageSize(0);
        var views = ViewLocator.Find(doc.SizedWords(0), doc.Lines(0), w, h, doc.SheetNumber(0));
        Assert.Equal(["4C", "4D"], views.Select(v => v.Detail).Order());
        var d = views.Single(v => v.Detail == "4D").Area;
        Assert.InRange(d.X + d.W, 560, 600); // stops before the next title in the row
    }
}

public class PdfIndexCacheTests
{
    [Fact]
    public async Task Cache_round_trip_restores_words_sheet_numbers_and_lines()
    {
        var dir = TempDir();
        var path = Create(Path.Combine(dir, "set.pdf"), ViewLocatorTests.DetailSheet("A501"), ViewLocatorTests.DetailSheet("A502"));
        var cache = Path.Combine(dir, "cache");
        using (var a = new PdfFileDocument(path))
            Assert.False(await PdfPageCache.LoadOrPrefetchAsync(a, cache));
        Assert.Single(Directory.GetFiles(cache, "*.idx"));
        using var fresh = new PdfFileDocument(path);
        using var b = new PdfFileDocument(path);
        Assert.True(await PdfPageCache.LoadOrPrefetchAsync(b, cache));
        Assert.True(b.IsParsed(1));
        Assert.Equal("A502", b.SheetNumber(1));
        Assert.Equal(fresh.Words(1).Select(x => x.Text), b.Words(1).Select(x => x.Text));
        Assert.Equal(fresh.Lines(0).Count, b.Lines(0).Count);
        Assert.Equal(fresh.Words(0)[0].Box.X, b.Words(0)[0].Box.X, 3);

        // A changed file (size/date) does not use the old cache.
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        using var c = new PdfFileDocument(path);
        Assert.Equal(0, PdfPageCache.TryLoad(c, cache));
    }
}

public class DrawingHyperlinkerToolTests
{
    private static (ToolRunContext Ctx, FakeHost Host, string Arch, string Shop) Setup(string answer, Action<ReviewTable>? edit = null,
        Dictionary<string, string>? options = null)
    {
        var root = Path.Combine(TempDir(), "Test Project");
        var project = new ProjectContext(root);
        project.EnsureStandardFolders();
        var arch = Create(Path.Combine(project.PathOf(FolderStandard.ArchPdfs), "ARCH SET.pdf"),
            new PageSpec(1224, 792, Texts:
            [
                new("2", 200, 600, 10), new("A501", 190, 586, 10),
                new("REFER TO A501 FOR CASEWORK", 400, 450, 9),
                new("FLOOR PLAN", 900, 110, 14), new("A101", 1100, 40, 40),
            ]),
            ViewLocatorTests.DetailSheet("A501"));
        var shop = Create(Path.Combine(project.PathOf(FolderStandard.ShopPdf), "SHOP.pdf"),
            new PageSpec(1224, 792, Texts: [new("SEE 2/A501 FOR BASE", 300, 400, 9), new("U-01A", 1100, 40, 40)]));
        var host = new FakeHost(answer, edit);
        var work = Path.Combine(TempDir(), "work");
        Directory.CreateDirectory(work);
        var ctx = new ToolRunContext
        {
            Project = project,
            Inputs = new Dictionary<string, string> { [DrawingHyperlinkerTool.InputArch] = arch, [DrawingHyperlinkerTool.InputShop] = shop },
            Host = host, Log = new FakeScope(), Writer = new SafeFileWriter(), WorkFolder = work,
            Options = options ?? [],
        };
        return (ctx, host, arch, shop);
    }

    private static List<PdfDictionary> Links(string path, int page)
    {
        using var doc = OpenRead(path);
        return Annots(doc, page).Where(a => a.Elements.GetName("/Subtype") == "/Link").ToList();
    }

    [Fact]
    public void Info_is_the_agreed_tool()
    {
        var t = new DrawingHyperlinkerTool();
        Assert.Equal("drawing-hyperlinker", t.Info.Id);
        Assert.Equal(Department.Engineering, t.Info.Department);
        Assert.False(t.Info.Inputs.Single(i => i.Key == DrawingHyperlinkerTool.InputShop).Required);
    }

    [Fact]
    public async Task Both_mode_links_within_and_across_files_and_archives_the_originals()
    {
        var (ctx, host, arch, shop) = Setup(DrawingHyperlinkerTool.AnswerBoth);
        var outcome = await new DrawingHyperlinkerTool().RunAsync(ctx);
        Assert.True(outcome.Ok, outcome.Summary);
        Assert.Equal("Link which set?", Assert.Single(host.Questions).Text);
        Assert.Equal(2, outcome.Outputs.Count);
        Assert.All(outcome.Outputs, o => Assert.True(File.Exists(o.ArchivedTo), "original archived"));
        Assert.Contains("same folders", outcome.Summary);

        // Review gate: one row per sheet with refs.
        var table = host.Reviewed[0];
        Assert.Equal(DrawingHyperlinkerTool.ReviewColumns, table.Columns);
        var archRow = table.Rows.Single(r => r["File"] == "Arch" && r["Page"] == "1");
        Assert.Equal("1", archRow["Linked precise"]);
        Assert.Equal("1", archRow["Sheet callouts"]);

        // Arch: the bubble zooms (GoTo /FitR) to view 2 on page 2, not the whole sheet.
        var links = Links(arch, 0);
        Assert.Equal(2, links.Count);
        var dests = links.Select(l => l.Elements.GetDictionary("/A")!).ToList();
        Assert.All(dests, a => Assert.Equal("/GoTo", a.Elements.GetName("/S")));
        var fitR = dests.Select(a => a.Elements.GetArray("/D")!).ToList();
        Assert.All(fitR, d => Assert.Equal("/FitR", d.Elements.GetName(1)));
        var areas = fitR.Select(d => Numbers(d).Skip(2).ToArray()).ToList();
        Assert.Contains(areas, a => a[0] > 600 && a[2] - a[0] < 700 && a[3] - a[1] < 792); // view 2 only
        Assert.Contains(areas, a => a[0] == 0 && a[2] == 1224);                             // sheet callout: whole sheet
        using (var d = OpenRead(arch))
            Assert.Contains(Annots(d, 0), a => a.Elements.GetName("/Subtype") == "/Square"); // companion-square default

        // Shop: cross-link to the arch file by relative path, zoomed to the view.
        var s = Assert.Single(Links(shop, 0));
        var act = s.Elements.GetDictionary("/A")!;
        Assert.Equal("/GoToR", act.Elements.GetName("/S"));
        var rel = act.Elements.GetDictionary("/F")!.Elements.GetString("/F");
        Assert.Equal("../0 Architecturals/PDFs/ARCH SET.pdf", rel);
        var sd = Numbers(act.Elements.GetArray("/D")!);
        Assert.Equal(1, sd[0]); // page index 1
        Assert.True(sd[2] > 600);

        // Running again replaces the earlier links instead of stacking them.
        var again = await new DrawingHyperlinkerTool().RunAsync(ctx);
        Assert.True(again.Ok, again.Summary);
        Assert.Equal(2, Links(arch, 0).Count);
        Assert.Single(Links(shop, 0));
    }

    [Fact]
    public async Task Arch_only_leaves_the_shop_set_alone_and_style_option_applies()
    {
        var (ctx, _, arch, shop) = Setup(DrawingHyperlinkerTool.AnswerArch, options: new() { [DrawingHyperlinkerTool.OptionStyle] = "border-only" });
        var before = Sha(shop);
        var outcome = await new DrawingHyperlinkerTool().RunAsync(ctx);
        Assert.True(outcome.Ok, outcome.Summary);
        Assert.Single(outcome.Outputs);
        Assert.Equal(before, Sha(shop));
        using var d = OpenRead(arch);
        Assert.DoesNotContain(Annots(d, 0), a => a.Elements.GetName("/Subtype") == "/Square");
        Assert.Equal(2, Annots(d, 0).Count);
    }

    [Fact]
    public async Task Excluded_sheets_get_no_links_and_cancel_writes_nothing()
    {
        var (ctx, _, arch, shop) = Setup(DrawingHyperlinkerTool.AnswerBoth, t =>
        {
            foreach (var r in t.Rows.Where(r => r.GetValueOrDefault("File") == "Arch")) r["Include"] = "No";
        });
        var outcome = await new DrawingHyperlinkerTool().RunAsync(ctx);
        Assert.True(outcome.Ok, outcome.Summary);
        Assert.Empty(Links(arch, 0));
        Assert.Single(Links(shop, 0));

        var (ctx2, _, arch2, _) = Setup(DrawingHyperlinkerTool.AnswerBoth);
        var before = Sha(arch2);
        var cancelled = await new DrawingHyperlinkerTool().RunAsync(new ToolRunContext
        {
            Project = ctx2.Project, Inputs = ctx2.Inputs, Host = new FakeHost(DrawingHyperlinkerTool.AnswerBoth, approve: false),
            Log = ctx2.Log, Writer = ctx2.Writer, WorkFolder = ctx2.WorkFolder,
        });
        Assert.False(cancelled.Ok);
        Assert.Equal(before, Sha(arch2));
    }
}

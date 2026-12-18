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
        Assert.InRange(v1.Y, 792 - 450, 792 - 310); // below view 3, above its content (NOTE ONE)
        Assert.InRange(v1.Y + v1.H, 792 - 100, 792 - 80);
        // View 2 starts at the border, runs to the drawing area edge, and up to just above its content (NOTE THREE):
        // the empty top of its frame is left out.
        Assert.InRange(v2.X, 629, 631);
        Assert.True(v2.X + v2.W > 1000);
        Assert.InRange(v2.Y, 30, 792 - 410);
        // View 3 (top left) is stopped by the border line crossing its title row.
        Assert.InRange(v3.X + v3.W, 620, 630);
        Assert.InRange(v3.Y, 12, 792 - 610); // includes NOTE TWO
        Assert.InRange(v3.Y + v3.H, 792 - 450, 792 - 420);
    }

    [Fact]
    public void A_number_inside_a_title_is_not_a_view()
    {
        var path = Create(Path.Combine(TempDir(), "v2.pdf"), new PageSpec(1224, 792, Texts:
        [
            new("1", 60, 100, 30), new("LEVEL", 90, 100, 30), new("2", 190, 100, 30), new("PLAN", 215, 100, 30),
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

public class TitleMatchTests
{
    [Fact]
    public void A_view_number_right_after_the_neighbours_title_is_still_a_view()
    {
        // "4  HEAD DETAIL 2  SILL DETAIL": the 2 follows the end of view 4's (half-size) title, as on Golden Hotel A10.00.
        var path = Create(Path.Combine(TempDir(), "t1.pdf"), new PageSpec(1224, 792, Texts:
        [
            new("4", 60, 100, 30), new("HEAD DETAIL", 90, 108, 14),
            new("2", 182, 100, 30), new("SILL DETAIL", 212, 108, 14),
            new("A101", 1100, 40, 40), new("SOME NOTE TEXT", 300, 500, 7), new("MORE NOTE TEXT HERE", 300, 400, 7),
        ]));
        using var doc = new PdfFileDocument(path);
        var (w, h) = doc.PageSize(0);
        Assert.Equal(["2", "4"], ViewLocator.Find(doc.SizedWords(0), doc.Lines(0), w, h, "A101").Select(v => v.Detail).Order());
    }

    private static ViewArea V(string detail, string title, double x) => new(detail, new RectPt(x, 500, 10, 10), new RectPt(x, 0, 100, 500), title);

    [Fact]
    public void Shop_view_titles_match_arch_view_titles_by_their_rare_words()
    {
        var cands = new List<ViewArea>
        {
            V("6", "TYPICAL INT. DOOR - JAMB DETAIL", 0), V("3", "COMMUNICATING DOOR - JAMB DETAIL", 100),
            V("7", "TYPICAL INT. DOOR - HEAD DETAIL", 200), V("5", "TYPICAL INT. DOOR - SILL DETAIL", 300),
            V("", "DOOR TYPES", 400), V("", "DOOR SCHEDULE (GUESTROOM LEVELS 2-4)", 500), V("", "GENERAL DOOR NOTES", 600),
        };
        Assert.Equal("DOOR TYPES", HyperlinkPlanner.MatchTitle("ELEVATION - UNIT DOORS (TYPE 1)", cands)!.Title);
        // JAMB beats the parenthesised "(TYPE 1)"; of the two jamb details the typical one wins.
        Assert.Equal("6", HyperlinkPlanner.MatchTitle("ELEVATION - UNIT DOORS JAMB (TYPE 1)", cands)!.Detail);
        Assert.Equal("7", HyperlinkPlanner.MatchTitle("HEAD DETAIL @ UNIT DOOR", cands)!.Detail);
        // Only common words in common: no match.
        Assert.Null(HyperlinkPlanner.MatchTitle("UNIT DOOR DETAIL", cands));
        Assert.Null(HyperlinkPlanner.MatchTitle("", cands));
    }

    [Fact]
    public void Schedule_tables_drawn_cell_by_cell_are_found_as_regions()
    {
        var path = Create(Path.Combine(TempDir(), "sched.pdf"), ScheduleSheet("A601"));
        using var doc = new PdfFileDocument(path);
        var (w, h) = doc.PageSize(0);
        var r = Assert.Single(ViewLocator.FindRegions(doc.SizedWords(0), doc.Lines(0), w, h), x => HyperlinkPlanner.IsSchedule(x.Title));
        Assert.InRange(r.Area.X, 245, 255);
        Assert.InRange(r.Area.X + r.Area.W, 895, 905);
        Assert.InRange(r.Area.Y, 792 - 715, 792 - 700);
        Assert.InRange(r.Area.Y + r.Area.H, 792 - 650, 792 - 640);
    }

    /// <summary>A sheet with a door schedule: title, then four row lines drawn as three cell segments each.</summary>
    internal static PageSpec ScheduleSheet(string sheet)
    {
        var raw = new System.Text.StringBuilder("0.5 w ");
        foreach (var y in new[] { 694, 680, 662, 648 })
            foreach (var (a, b) in new[] { (250, 450), (450, 700), (700, 900) })
                raw.Append($"{a} {y} m {b} {y} l S ");
        return new PageSpec(1224, 792, Texts:
        [
            new("DOOR SCHEDULE", 500, 700, 12),
            new("NUMBER", 260, 684, 7), new("TYPE", 460, 684, 7), new("HARDWARE", 710, 684, 7),
            new("101", 260, 666, 7), new("A", 460, 666, 7), new("#1", 710, 666, 7),
            new("102", 260, 652, 7), new("B", 460, 652, 7), new("#2", 710, 652, 7),
            new(sheet, 1100, 40, 40),
        ], Raw: raw.ToString());
    }
}

public class DrawingHyperlinkerToolTests
{
    /// <summary>
    /// Arch: A101 (plan), A501 (views 1, 2 "CASEWORK DETAIL", 3), A601 (door schedule).
    /// Shop U-01A: "SEE 2/A501", "CASEWORK DETAIL ... Arch Ref: A501", "ELEVATION - UNIT DOORS ... Arch Ref: A601",
    /// "REFER TO U-02A"; shop U-02A: "REFER TO U-01A".
    /// </summary>
    private static (ToolRunContext Ctx, FakeHost Host, string Arch, string Shop) Setup(Action<ReviewTable>? edit = null,
        Dictionary<string, string>? options = null, bool approve = true)
    {
        var root = Path.Combine(TempDir(), "Test Project");
        var project = new ProjectContext(root);
        project.EnsureStandardFolders();
        var arch = Create(Path.Combine(project.PathOf(FolderStandard.ArchPdfs), "ARCH SET.pdf"),
            new PageSpec(1224, 792, Texts: [new("FLOOR PLAN", 900, 110, 14), new("A101", 1100, 40, 40)]),
            ViewLocatorTests.DetailSheet("A501"),
            TitleMatchTests.ScheduleSheet("A601"));
        var shop = Create(Path.Combine(project.PathOf(FolderStandard.ShopPdf), "SHOP.pdf"),
            new PageSpec(1224, 792, Texts:
            [
                new("SEE 2/A501 FOR BASE", 300, 600, 9),
                new("CASEWORK DETAIL - BASE CABINET", 100, 400, 10), new("Scale: 1\" = 1'-0\" Arch Ref: A501", 100, 388, 6),
                new("ELEVATION - UNIT DOORS", 600, 400, 10), new("Scale: 1\" = 1'-0\" Arch Ref: A601", 600, 388, 6),
                new("REFER TO U-02A FOR TRIM", 300, 200, 9),
                new("U-01A", 1100, 40, 40),
            ]),
            new PageSpec(1224, 792, Texts: [new("REFER TO U-01A FOR CABINETS", 300, 300, 9), new("U-02A", 1100, 40, 40)]));
        var host = new FakeHost("", edit, approve);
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

    private static (string Hash, DateTime Mtime) Stamp(string path) => (Sha(path), File.GetLastWriteTimeUtc(path));

    [Fact]
    public void Info_is_the_agreed_tool_with_plain_labels()
    {
        var t = new DrawingHyperlinkerTool();
        Assert.Equal("drawing-hyperlinker", t.Info.Id);
        Assert.Equal(Department.Engineering, t.Info.Department);
        Assert.Equal(["Shop drawings", "Arch drawings"], t.Info.Inputs.Select(i => i.Label));
        Assert.All(t.Info.Inputs, i => Assert.True(i.Required));
        Assert.All(t.Info.Inputs, i => Assert.DoesNotContain("(", i.Label));
        Assert.Equal(@"C:\p\Units (U) - LINKED.pdf", DrawingHyperlinkerTool.OutputPathFor(@"C:\p\Units (U).pdf"));
        Assert.Equal(@"C:\p\Units (U) - LINKED.pdf", DrawingHyperlinkerTool.OutputPathFor(@"C:\p\Units (U) - LINKED.pdf"));
    }

    [Fact]
    public async Task Writes_a_linked_copy_of_the_shop_drawings_and_never_touches_the_inputs()
    {
        var (ctx, host, arch, shop) = Setup();
        var archBefore = Stamp(arch);
        var shopBefore = Stamp(shop);
        var outcome = await new DrawingHyperlinkerTool().RunAsync(ctx);
        Assert.True(outcome.Ok, outcome.Summary);
        Assert.Empty(host.Questions); // no "Link which set?" any more

        // The inputs are unchanged, byte for byte and by date; the arch set gets no links.
        Assert.Equal(archBefore, Stamp(arch));
        Assert.Equal(shopBefore, Stamp(shop));
        Assert.Empty(Links(arch, 0));

        var output = Assert.Single(outcome.Outputs);
        Assert.Equal(Path.Combine(Path.GetDirectoryName(shop)!, "SHOP - LINKED.pdf"), output.TargetPath);
        Assert.Null(output.ArchivedTo);
        Assert.Contains("keep their names", outcome.Summary);
        Assert.Contains("not changed", outcome.Summary);

        // Review gate: one row per shop sheet with refs, the agreed columns.
        var table = host.Reviewed[0];
        Assert.Equal(DrawingHyperlinkerTool.ReviewColumns, table.Columns);
        var row1 = table.Rows.Single(r => r["Page"] == "1");
        Assert.Equal("U-01A", row1["Sheet"]);
        Assert.Equal("4", row1["Refs found"]);
        Assert.Equal("3", row1["Linked precise"]);
        Assert.Equal("1", row1["Linked whole sheet"]);

        var links = Links(output.TargetPath, 0);
        Assert.Equal(4, links.Count);
        var acts = links.Select(l => (Tip: l.Elements.GetString("/Contents"), A: l.Elements.GetDictionary("/A")!)).ToList();
        var cross = acts.Where(a => a.A.Elements.GetName("/S") == "/GoToR").ToList();
        Assert.Equal(3, cross.Count);
        Assert.All(cross, a => Assert.Equal("../0 Architecturals/PDFs/ARCH SET.pdf", a.A.Elements.GetDictionary("/F")!.Elements.GetString("/F")));
        Assert.All(cross, a => Assert.Equal("/FitR", a.A.Elements.GetArray("/D")!.Elements.GetName(1)));
        double[] D((string Tip, PdfDictionary A) a) => Numbers(a.A.Elements.GetArray("/D")!);
        // "SEE 2/A501" and "CASEWORK DETAIL ... Arch Ref: A501" both zoom to view 2 on A501 (page index 1).
        var toView2 = cross.Where(a => D(a)[0] == 1).ToList();
        Assert.Equal(2, toView2.Count);
        Assert.All(toView2, a => Assert.True(D(a)[2] > 600, "view 2 only, right of the border"));
        Assert.Contains(toView2, a => a.Tip.Contains("CASEWORK DETAIL"));
        // "ELEVATION - UNIT DOORS ... Arch Ref: A601": no view title matches, so the door schedule table.
        var sched = Assert.Single(cross, a => D(a)[0] == 2);
        var s = D(sched);
        Assert.InRange(s[2], 230, 255);
        Assert.InRange(s[4], 895, 925);
        Assert.Contains("DOOR SCHEDULE", sched.Tip);
        Assert.DoesNotContain("(", sched.Tip);
        // "REFER TO U-02A": a link within the copy (GoTo), whole sheet.
        var inner = Assert.Single(acts, a => a.A.Elements.GetName("/S") == "/GoTo");
        Assert.Equal("/FitR", inner.A.Elements.GetArray("/D")!.Elements.GetName(1));
        using (var d = OpenRead(output.TargetPath))
            Assert.Contains(Annots(d, 0), a => a.Elements.GetName("/Subtype") == "/Square"); // companion-square default

        // Running again replaces the copy (the old copy is archived), without stacking links.
        var again = await new DrawingHyperlinkerTool().RunAsync(ctx);
        Assert.True(again.Ok, again.Summary);
        Assert.True(File.Exists(Assert.Single(again.Outputs).ArchivedTo));
        Assert.Equal(4, Links(output.TargetPath, 0).Count);
        Assert.Equal(archBefore, Stamp(arch));
        Assert.Equal(shopBefore, Stamp(shop));
    }

    [Fact]
    public async Task Style_option_applies()
    {
        var (ctx, _, _, _) = Setup(options: new() { [DrawingHyperlinkerTool.OptionStyle] = "border-only" });
        var outcome = await new DrawingHyperlinkerTool().RunAsync(ctx);
        Assert.True(outcome.Ok, outcome.Summary);
        using var d = OpenRead(outcome.Outputs[0].TargetPath);
        Assert.DoesNotContain(Annots(d, 0), a => a.Elements.GetName("/Subtype") == "/Square");
        Assert.Equal(4, Annots(d, 0).Count);
    }

    [Fact]
    public async Task Excluded_sheets_get_no_links_and_cancel_writes_nothing()
    {
        var (ctx, _, _, _) = Setup(t => { foreach (var r in t.Rows.Where(r => r["Page"] == "1")) r["Include"] = "No"; });
        var outcome = await new DrawingHyperlinkerTool().RunAsync(ctx);
        Assert.True(outcome.Ok, outcome.Summary);
        Assert.Empty(Links(outcome.Outputs[0].TargetPath, 0));
        Assert.Single(Links(outcome.Outputs[0].TargetPath, 1));

        var (ctx2, _, _, shop2) = Setup(approve: false);
        var cancelled = await new DrawingHyperlinkerTool().RunAsync(ctx2);
        Assert.False(cancelled.Ok);
        Assert.False(File.Exists(DrawingHyperlinkerTool.OutputPathFor(shop2)));
    }

    [Fact]
    public async Task Both_inputs_are_required()
    {
        var (ctx, _, _, shop) = Setup();
        var noArch = await new DrawingHyperlinkerTool().RunAsync(new ToolRunContext
        {
            Project = ctx.Project, Inputs = new Dictionary<string, string> { [DrawingHyperlinkerTool.InputShop] = shop },
            Host = ctx.Host, Log = ctx.Log, Writer = ctx.Writer, WorkFolder = ctx.WorkFolder,
        });
        Assert.False(noArch.Ok);
        Assert.False(File.Exists(DrawingHyperlinkerTool.OutputPathFor(shop)));
    }
}

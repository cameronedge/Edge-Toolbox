using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents.Excel;
using Toolbox.Documents.Pdf;
using Toolbox.Tools;
using Toolbox.Tools.ShopReview;
using Xunit.Abstractions;
using static Toolbox.Tests.Pdf.TestPdf;

namespace Toolbox.Tests.ShopReview;

/// <summary>
/// End to end on a copy of the Golden Hotel units shop set + guestroom CD set (fixtures read-only; outputs in
/// C:\dev\Toolbox-fixtures\_out\w2p2). Claude is faked with findings modelled on the 2026-12-15 redline (R-01..R-36).
/// Passes trivially when the fixtures are missing.
/// </summary>
public class GoldenHotelShopReviewTests(ITestOutputHelper output)
{
    private const string Fixtures = @"C:\dev\Toolbox-fixtures\GoldenHotel";
    private const string Out = @"C:\dev\Toolbox-fixtures\_out\w2p2";
    private static readonly string ShopSrc = Path.Combine(Fixtures, @"Drafting\2 Shop PDF Files\Archive\Golden Hotel Units (U).pdf");
    private static readonly string ArchSrc = Path.Combine(Fixtures, @"Drafting\0 Architecturals\PDFs\05_The Golden Hotel - Guestrooms Drawings (90_ CDs).pdf");

    private static readonly HashSet<string> Picked = ["C-01A", "F-02A", "U-01A", "U-06B", "U-06F"];

    private static string CopyIfChanged(string src, string dest)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        var s = new FileInfo(src);
        var d = new FileInfo(dest);
        if (!d.Exists || d.Length != s.Length) File.Copy(src, dest, true);
        return dest;
    }

    /// <summary>Findings in the categories of the Golden Hotel redline, anchored on real text of the set.</summary>
    private static string Answer(ClaudeRequest r) => r.PromptId switch
    {
        ShopReviewPrompts.PlanPairsId => Canned.Pairs(
            (1, "C-01A", "COVER / INDEX", ["A10.00", "A10.01"]),
            (6, "F-02A", "LEVEL 2", ["A01.02", "A10.00", "A99.99"]),
            (9, "U-01A", "CORRIDOR BASE", ["A09.00", "A10.01"]),
            (15, "U-06B", "UNIT DOORS (TYPE 2)", ["A10.00"]),
            (19, "U-06F", "UNIT DOORS (TYPE 6)", ["A10.00"])),
        _ => SrFakeClaude.SheetOf(r) switch
        {
            "C-01A" => Canned.Findings(
                new("sheet-index", "question", "INDEX DOES NOT MATCH THE SET",
                    "U-04 IS LISTED AS \"FLAT JAMB\" BUT FLAT JAMBS ARE ON U-05A; U-05 IS NOT LISTED. NARRATIVE U-04 = CASING AT NEW DOORS.",
                    "INDEX", X: 1320, Y: 60, W: 300, H: 200, ArchRefs: [], ScopeRefs: ["U-04 CASING"], Fix: "UPDATE INDEX"),
                new("sheet-index", "error", "TYPO", "\"CONSTUCTION\" S/B \"CONSTRUCTION\".", "CONSTUCTION", X: 130, Y: 620, W: 142, H: 13, ArchRefs: []),
                new("sheet-index", "error", "TYPO", "\"ACHITECTURE\" S/B \"ARCHITECTURE\".", "ACHITECTURE+,", X: 165, Y: 790, W: 151, H: 13, ArchRefs: [])),
            "F-02A" => Canned.Findings(
                new("door-schedule", "error", "203B DOOR WIDTH", "203B IS 2'-6\" WIDE PER A10.00 (A01.02 LEGEND: RHR x1 2'-6\").",
                    "203B", X: 1350, Y: 265, W: 20, H: 8, ArchRefs: ["A10.00", "A01.02"], Fix: "REVISE TO \"TYPE 3 - RHR\""),
                new("handing", "error", "212B HANDING", "A01.02 SHOWS THIS LEAF AS LH, NOT RHR (NO 3'-0\" RHR DOORS IN THE A01.02 LEGEND).",
                    "212B", X: 1350, Y: 318, W: 20, H: 8, Confidence: 0.6, ArchRefs: ["A01.02"], Fix: "VERIFY AND REVISE")),
            "U-01A" => Canned.Findings(
                new("material", "error", "B-101 MATERIAL", "A10.01 = FLAT PROFILE, STAIN GRADE WOOD, 6\"H (CORRIDORS). NARRATIVE = WHITE OAK OR EQUAL, TMAS, PREFINISHED. SHOP SAYS PAINT GRADE 4\" MDF METRIE MFP613.",
                    "(MFP613)", X: 1200, Y: 85, W: 240, H: 14, ArchRefs: ["A10.01"], ScopeRefs: ["CORRIDOR PREFINISHED TRIM"]),
                new("size", "question", "BASE HEIGHT / THICKNESS", "PROFILE DRAWN 5-1/4\"H x 1/2\"; ARCH = 6\"H FLAT, 1/2\" THICK (4/A09.00); NARRATIVE = 5-1/2\"H x 5/8 OR 3/4\".",
                    "4/A09.00", X: 650, Y: 920, W: 50, H: 25, ArchRefs: ["4/A09.00"], Fix: "CONFIRM WITH GC + ARCH")),
            "U-06B" => Canned.Findings(
                new("hardware", "error", "SET #2 IS A PRIVACY LATCH", "HARDWARE SET #2 IS A PRIVACY LATCH PER A10.00 (\"PRIVACY DOOR LATCH RV LEVER\"), NOT A PASSAGE LATCH.",
                    "PASSAGE", X: 1120, Y: 118, W: 40, H: 10, ArchRefs: ["A10.00"], Fix: "REVISE (ALSO TYPES 3 AND 5)"),
                new("material", "question", "WD-101 CASING", "NARRATIVE = MDF CASING, PRE-PRIMED. CONFIRM 11/16\" POPLAR WITH GC + ARCH.",
                    "WD-101", X: 1200, Y: 238, W: 30, H: 10, ArchRefs: [], ScopeRefs: ["U-04 MDF CASING"])),
            "U-06F" => Canned.Findings(
                new("assembly", "error", "223B IS A RATED PAIR IN A HM FRAME",
                    "A10.00: ROOM CONNECTOR WITH (2) 3'-0\" x 7'-0\" SCWD LEAVES, 20 MIN RATED, HOLLOW METAL FRAME (DETAILS 4,3,2/A10.00). SHEET SHOWS A SINGLE LEAF IN A WOOD JAMB.",
                    null, X: 300, Y: 300, W: 500, H: 400, ArchRefs: ["A10.00"], Fix: "SHOW HM FRAME, BOTH LEAVES, LABEL"),
                new("sheet-index", "note", "THRESHOLD TYPO", "\"SCEDULE\" S/B \"SCHEDULE\"; THRESHOLD IS STONE BY OTHERS PER FINISH SCHEDULE.",
                    "SCEDULE", X: 1305, Y: 172, W: 40, H: 10, ArchRefs: ["A10.01"])),
            _ => Canned.Findings(),
        },
    };

    [Fact]
    public async Task End_to_end_on_a_copy_of_golden_hotel()
    {
        if (!File.Exists(ShopSrc) || !File.Exists(ArchSrc)) return;
        var root = Path.Combine(Out, "project", "Golden Hotel");
        var project = new ProjectContext(root);
        Directory.CreateDirectory(Path.Combine(root, "Drafting"));
        project.EnsureStandardFolders();
        var shop = CopyIfChanged(ShopSrc, Path.Combine(project.PathOf(FolderStandard.ShopPdf), Path.GetFileName(ShopSrc)));
        var arch = CopyIfChanged(ArchSrc, Path.Combine(project.PathOf(FolderStandard.ArchPdfs), Path.GetFileName(ArchSrc)));

        var claude = new SrFakeClaude(Answer);
        var host = new SrHost((gate, t) =>
        {
            if (gate == ShopDrawingReviewTool.GateSheets)
                foreach (var row in t.Rows) row[ReviewTables.ColReview] = Picked.Contains(row[ReviewTables.ColSheet]) ? "Y" : "N";
            if (gate == ShopDrawingReviewTool.GateFindings)
                foreach (var row in t.Rows.Where(x => x[ReviewTables.ColTitle] == "THRESHOLD TYPO")) row[ReviewTables.ColInclude] = "N";
        });
        var log = new SrScope();
        var work = Path.Combine(Path.GetTempPath(), "w2p2-work", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var ctx = new ToolRunContext
        {
            Project = project,
            Inputs = new Dictionary<string, string> { [ShopDrawingReviewTool.InputShop] = shop, [ShopDrawingReviewTool.InputArch] = arch },
            Host = host, Log = log, Writer = new SafeFileWriter(), WorkFolder = work,
            Options = new Dictionary<string, string>
            {
                [ShopDrawingReviewTool.OptionScopeText] =
                    "U-01 CORRIDOR BASE - WHITE OAK OR EQUAL, TMAS, PREFINISHED, 5-1/2\"H x 5/8 OR 3/4\"\n" +
                    "U-04 CASING AT NEW DOORS - MDF CASING, PRE-PRIMED ONLY\nU-06 UNIT DOORS - SCWD, HARDWARE PER A10.00",
            },
        };
        var tool = new ShopDrawingReviewTool(claude, new PdfService(), new PdfMarkupWriter(), new ExcelService(), clock: () => new DateTime(2026, 12, 17));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var outcome = await tool.RunAsync(ctx);
        output.WriteLine($"{sw.Elapsed.TotalSeconds:0.0}s: {outcome.Summary}");
        Assert.True(outcome.Ok, outcome.Summary);

        var path = Assert.Single(outcome.Outputs).TargetPath;
        Assert.Equal(Path.Combine(root, @"Drafting\3 Internal Redlines\Golden Hotel Units (U) - REDLINE 2026-12-17.pdf"), path);
        const int included = 10; // 11 canned, 1 dropped at the gate

        // Pairing: the sheet gate sees every page; the review requests carry the right arch sheets.
        Assert.Equal(19, host.Reviewed.First(x => x.Gate == ShopDrawingReviewTool.GateSheets).Table.Rows.Count);
        var reviews = claude.Requests.Where(r => r.PromptId == ShopReviewPrompts.ReviewSheetId).ToList();
        Assert.Equal(Picked.OrderBy(x => x), reviews.Select(SrFakeClaude.SheetOf).OrderBy(x => x));
        string Paired(string sheet) => reviews.Single(r => SrFakeClaude.SheetOf(r) == sheet).Parts.OfType<TextPart>()
            .First(p => p.Text.StartsWith("ARCH SHEETS PAIRED")).Text;
        Assert.Contains("A09.00", Paired("U-01A"));   // printed 4/A09.00
        Assert.Contains("A01.02", Paired("F-02A"));   // Claude
        Assert.DoesNotContain("A99.99", Paired("F-02A"));
        Assert.Contains("A10.00", Paired("U-06B"));
        foreach (var r in reviews) Assert.True(r.Parts.OfType<ImagePart>().Count() <= ShopDrawingReviewTool.MaxImagesPerReview);

        using (var doc = OpenRead(path))
        {
            Assert.Equal(20, doc.PageCount); // comment log + 19 shop sheets
            var annots = Enumerable.Range(0, doc.PageCount).SelectMany(p => Annots(doc, p).Select(a => (p, a))).ToList();
            Assert.DoesNotContain(annots, x => x.p == 0 && x.a.Elements.GetName("/IT") is "/PolygonCloud" or "/FreeTextCallout");
            Assert.Equal(included, annots.Count(x => x.a.Elements.GetName("/IT") == "/PolygonCloud"));
            Assert.Equal(included, annots.Count(x => x.a.Elements.GetName("/IT") == "/FreeTextCallout"));
        }
        using (var pig = new PdfService().Open(path))
        {
            var logText = string.Join(" ", pig.Words(0).Select(w => w.Text));
            Assert.Contains("REDLINE COMMENT LOG", logText);
            Assert.Contains("R-10", logText);
            Assert.DoesNotContain("R-11", logText);
            Assert.Equal("C-01A", pig.SheetNumber(1));

            // Look at the log, F-02A (two callouts close together) and U-06F (big cloud).
            foreach (var (page, name) in new[] { (0, "log"), (6, "F-02A"), (19, "U-06F"), (9, "U-01A") })
                File.WriteAllBytes(Path.Combine(Out, $"redline-{name}.png"), await pig.RenderPngAsync(page, 2400));
        }
        File.Copy(path, Path.Combine(Out, Path.GetFileName(path)), true);

        var m = tool.LastPlacement!;
        output.WriteLine($"placement: ink {m.MeanInk:P1}, word area {m.WordAreaFraction:P1}, words hit {m.WordsHit}, callout overlaps {m.CalloutOverlaps}, cloud overlaps {m.CloudOverlaps}");
        Assert.Equal(0, m.CalloutOverlaps);
        Assert.Equal(0, m.CloudOverlaps);
        Assert.True(m.WordAreaFraction < 0.02, $"callouts cover {m.WordAreaFraction:P1} word area");
        Assert.True(m.MeanInk < 0.05, $"callouts cover {m.MeanInk:P1} ink");

        var logText2 = string.Join("\n", log.Entries.Where(e => !e.StartsWith("in ") && !e.StartsWith("out ")));
        foreach (var bad in new[] { "CONSTUCTION", "212B", "PRIVACY", "WD-101", "C-01A", "U-06F", "A10.00", "MDF" })
            Assert.DoesNotContain(bad, logText2);
    }
}

using Toolbox.Documents;
using Toolbox.Tools;
using Toolbox.Tools.Narrative;
using Toolbox.Tools.Prompts;
using Toolbox.Tools.ShopReview;

namespace Toolbox.Tests.ShopReview;

public class CalloutPlacerTests
{
    [Fact]
    public void Callouts_avoid_words_clouds_and_each_other_and_stay_on_the_page()
    {
        // A page whose left two thirds are dense text; the right third is clear.
        var words = new List<RectPt>();
        for (double y = 20; y < 770; y += 12)
            for (double x = 20; x < 780; x += 40) words.Add(new RectPt(x, y, 34, 8));
        var placer = new CalloutPlacer(1224, 792, words);
        var targets = Enumerable.Range(0, 6).Select(i => new CalloutRequest($"R-{i + 1:00}",
            new RectPt(600, 80 + i * 110, 60, 30), $"R-{i + 1:00}  DOOR 2{i}4B HANDING. A01.02 SHOWS THIS LEAF AS LH, NOT RHR. VERIFY AND REVISE.")).ToList();

        var placed = placer.Place(targets);

        Assert.Equal(6, placed.Count);
        var m = CalloutPlacer.Measure(placed, words, targets.Select(t => t.Target).ToList());
        Assert.Equal(0, m.CalloutOverlaps);
        Assert.Equal(0, m.CloudOverlaps);
        Assert.Equal(0, m.WordsHit);
        foreach (var p in placed)
        {
            Assert.True(p.Box.X >= 0 && p.Box.Y >= 0 && p.Box.X + p.Box.W <= 1224 && p.Box.Y + p.Box.H <= 792);
            Assert.True(p.Box.X >= 780, $"callout {p.Id} should be in the clear right third, was at x={p.Box.X:0}");
        }
    }

    [Fact]
    public void Callout_goes_near_its_cloud_on_an_empty_page_and_the_leader_ends_on_the_cloud_edge()
    {
        var placer = new CalloutPlacer(1728, 1296, []);
        var target = new RectPt(800, 600, 100, 50);
        var p = placer.Place([new CalloutRequest("R-01", target, "R-01  TYPO: \"SCEDULE\" S/B \"SCHEDULE\".")])[0];
        Assert.InRange(CalloutPlacer.Distance(p.Box, target), 12, 80);
        var (lx, ly) = p.LeaderTo;
        bool onEdge = (Math.Abs(lx - target.X) < 0.01 || Math.Abs(lx - (target.X + target.W)) < 0.01) && ly >= target.Y && ly <= target.Y + target.H
                   || (Math.Abs(ly - target.Y) < 0.01 || Math.Abs(ly - (target.Y + target.H)) < 0.01) && lx >= target.X && lx <= target.X + target.W;
        Assert.True(onEdge, $"leader end {lx:0},{ly:0} is not on the cloud edge");
    }

    [Fact]
    public void Box_height_fits_the_wrapped_text()
    {
        var placer = new CalloutPlacer(1728, 1296, []);
        var (w1, h1) = placer.SizeOf("R-01  SHORT.");
        var (w2, h2) = placer.SizeOf(string.Join(" ", Enumerable.Repeat("LONG TEXT THAT WRAPS", 30)));
        Assert.True(w1 < w2);
        Assert.True(h2 > h1 * 4);
        Assert.True(w2 <= placer.MaxWidth);
    }

    [Fact]
    public void Ink_map_measures_coverage()
    {
        var dark = new bool[100, 50];
        for (int x = 0; x < 50; x++) for (int y = 0; y < 50; y++) dark[x, y] = true;
        var ink = new InkMap(dark, 200, 100); // 0.5 px per pt
        Assert.Equal(1.0, ink.Coverage(new RectPt(0, 0, 100, 100)), 3);
        Assert.Equal(0.0, ink.Coverage(new RectPt(100, 0, 100, 100)), 3);
        Assert.Equal(0.5, ink.Coverage(new RectPt(50, 0, 100, 100)), 2);
    }
}

public class PairPlannerTests
{
    private static readonly IReadOnlyList<SheetEntry> Arch =
    [
        new(0, null, ""),
        new(1, "A01.02", "LEVEL 2 PLAN"),
        new(2, "A09.00", "DETAILS"),
        new(3, "A10.00", "DOOR SCHEDULE AND HARDWARE"),
        new(4, "A10.01", "INTERIOR SCHEDULES"),
        new(5, "E01.02", "LEVEL 2 - POWER PLAN"),
        new(6, "P00.02", "PLUMBING SCHEDULES"),
        new(7, "A07.00", "INTERIOR ELEVATIONS"),
    ];

    [Fact]
    public void Schedules_are_arch_A10_sheets_not_mep_schedules()
    {
        var s = new PairPlanner(Arch).Schedules().Select(x => x.Number).ToList();
        Assert.Equal(["A10.00", "A10.01"], s);
    }

    [Fact]
    public void Printed_refs_come_first_then_claude_then_schedules_and_unknown_sheets_are_dropped()
    {
        var shop = new SheetEntry(4, "U-05A", "");
        var refs = DrawingRefParser.Parse("FLAT JAMBS TYP. 10/A09.00\nArch Ref: A10.00").Refs;
        var claude = new ClaudePairs(4, "U-05A", "Flat jambs", [("A01.02", "level 2 plan"), ("A99.99", "made up"), ("A09.00", "detail")]);

        var pair = new PairPlanner(Arch).Plan(shop, refs, claude);

        Assert.Equal(["A09.00", "A10.00", "A01.02", "A10.01"], pair.Arch.Select(a => a.Sheet));
        Assert.Equal(PairReason.RefOnSheet, pair.Arch[0].Reason);
        Assert.Equal(["10"], pair.Arch[0].Details);
        Assert.Equal(PairReason.Claude, pair.Arch[2].Reason);
        Assert.Equal(PairReason.Schedule, pair.Arch[3].Reason);
        Assert.Equal("FLAT JAMBS", pair.Shop.Title); // title from Claude when the title block gave none
    }

    [Fact]
    public void Without_claude_a_sheet_still_gets_its_refs_and_the_schedules_and_the_cap_holds()
    {
        var refs = DrawingRefParser.Parse("SEE 1/A01.02, 2/A07.00, 4/A09.00 AND E01.02").Refs;
        var pair = new PairPlanner(Arch) { MaxLinked = 2 }.Plan(new SheetEntry(0, "U-02A", "CORRIDOR TRIM"), refs, null);
        Assert.Equal(["A01.02", "A07.00", "A10.00", "A10.01"], pair.Arch.Select(a => a.Sheet));
    }
}

public class FindingParseTests
{
    private static readonly SheetEntry Shop = new(5, "F-02A", "LEVEL 2");
    private static readonly IReadOnlyList<TextLine> Lines =
    [
        new("203B TYPE 3 - RH", new RectPt(1352, 267, 120, 6)),
        new("212B TYPE 1 - RHR", new RectPt(1352, 320, 120, 6)),
        new("224B", new RectPt(700, 500, 17, 6)),
        new("224B", new RectPt(200, 900, 17, 6)),
    ];

    [Fact]
    public void Low_confidence_errors_become_questions_and_boxes_snap_to_the_anchor()
    {
        var json = Canned.Findings(
            new("handing", "error", "212B HANDING", "A01.02 SHOWS LH.", "212B", X: 1340, Y: 310, Confidence: 0.55),
            new("door-schedule", "error", "DOOR NUMBER", "224A PER A10.00.", "224B", X: 190, Y: 880, W: 40, H: 40));
        var f = ShopReviewPrompts.ParseFindings(json, Shop, (1728, 1296), Lines);

        Assert.Equal(Severities.Question, f[0].Severity);
        Assert.Contains(f[0].Flags, x => x.Contains("low confidence"));
        Assert.InRange(f[0].Box.X, 1340, 1360);
        Assert.InRange(f[0].Box.Y, 300, 325);
        Assert.Equal(Severities.Error, f[1].Severity);
        Assert.InRange(f[1].Box.X, 180, 205); // the 224B nearest the model's box, not the first one
        Assert.Equal(5, f[1].ShopPage);
        Assert.Equal("F-02A", f[1].Sheet);
    }

    [Fact]
    public void Uncited_errors_are_questions_and_bad_boxes_are_moved_onto_the_page()
    {
        var json = Canned.Findings(
            new("material", "error", "PAINT GRADE", "SHOULD BE STAIN GRADE.", null, X: 5000, Y: 5000, ArchRefs: []),
            new("size", "note", "TINY", "BOX.", "NOT ON SHEET", X: 10, Y: 10, W: 2, H: 2));
        var f = ShopReviewPrompts.ParseFindings(json, Shop, (1728, 1296), Lines);
        Assert.Equal(Severities.Question, f[0].Severity);
        Assert.Contains(f[0].Flags, x => x.Contains("citation"));
        Assert.True(f[0].Box.X + f[0].Box.W <= 1728 && f[0].Box.Y + f[0].Box.H <= 1296);
        Assert.True(f[1].Box.W >= 16 && f[1].Box.H >= 16);
        Assert.Contains(f[1].Flags, x => x.Contains("anchor"));
    }
}

public class ShopReviewTablesTests
{
    private static List<Finding> Findings() =>
    [
        new() { ShopPage = 9, Sheet = "U-01A", Category = "material", Severity = "error", Title = "B-101", Detail = "STAIN GRADE.", Box = new RectPt(10, 500, 10, 10) },
        new() { ShopPage = 5, Sheet = "F-02A", Category = "handing", Severity = "question", Title = "212B", Detail = "LH.", SuggestedFix = "REVISE", Box = new RectPt(10, 10, 10, 10) },
        new() { ShopPage = 5, Sheet = "F-02A", Category = "other", Severity = "note", Title = "FALSE", Detail = "POSITIVE.", Box = new RectPt(10, 50, 10, 10) },
    ];

    [Fact]
    public void Dropped_rows_go_edits_stick_and_the_rest_are_numbered_by_page()
    {
        var f = Findings();
        var t = ReviewTables.Findings(f);
        Assert.Equal(ReviewTables.FindingColumns, t.Columns);
        t.Rows[2][ReviewTables.ColInclude] = "N";
        t.Rows[0][ReviewTables.ColTitle] = "B-101 MATERIAL IS WRONG";
        t.Rows[0][ReviewTables.ColSeverity] = "Question";
        t.Rows[0][ReviewTables.ColCategory] = "Sizes & thicknesses";
        var kept = ReviewTables.FindingsFromReview(f, t.Rows);
        Assert.Equal(2, kept.Count);
        Assert.Equal(["F-02A", "U-01A"], kept.Select(k => k.Sheet));
        Assert.Equal(["R-01", "R-02"], kept.Select(k => k.Number));
        Assert.Equal("B-101 MATERIAL IS WRONG", kept[1].Title);
        Assert.Equal("question", kept[1].Severity);
        Assert.Equal("size", kept[1].Category);
        Assert.Equal("REVISE", kept[0].SuggestedFix); // unchanged detail keeps the fix separate
    }

    [Fact]
    public void Sheet_gate_keeps_ticked_rows_with_edits()
    {
        IReadOnlyList<SheetEntry> shop = [new(0, "C-01A", "COVER"), new(1, null, ""), new(2, "U-06A", "")];
        var t = ReviewTables.Sheets("set.pdf", shop);
        Assert.Equal("N", t.Rows[1][ReviewTables.ColReview]);
        t.Rows[0][ReviewTables.ColReview] = "N";
        t.Rows[2][ReviewTables.ColTitle] = "UNIT DOORS (TYPE 1)";
        var s = ReviewTables.SheetsFromReview(shop, t.Rows);
        Assert.Single(s);
        Assert.Equal("UNIT DOORS (TYPE 1)", s[0].Title);
    }

    [Fact]
    public void Both_prompts_are_registered_with_the_agreed_tiers()
    {
        var pairs = PromptRegistry.Default.Get(ShopReviewPrompts.PlanPairsId, "1");
        var review = PromptRegistry.Default.Get(ShopReviewPrompts.ReviewSheetId, "1");
        var v2 = PromptRegistry.Default.Get(ShopReviewPrompts.ReviewSheetId, ShopReviewPrompts.ReviewSheetVersion);
        Assert.Equal("deep", review.Tier);
        Assert.True(review.CacheParts);
        Assert.Equal("deep", v2.Tier);
        Assert.False(v2.CacheParts); // live run: no cache reuse between sheets
        Assert.Contains("sheet the view is actually on", v2.System);
        Assert.Equal("standard", pairs.Tier);
    }
}

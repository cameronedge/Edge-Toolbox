using Toolbox.Tools.Narrative;
using Toolbox.Tools.WoPackages;

namespace Toolbox.Tests.WoPackages;

public class SheetKeyTests
{
    [Theory]
    [InlineData("A726", "A726", "A726")]
    [InlineData("A7.26", "A726", "A726")]
    [InlineData("A-726", "A726", "A726")]
    [InlineData("a 726", "A726", "A726")]
    [InlineData("A-7.26", "A726", "A726")]
    [InlineData("A726.1", "A726.1", "A726")]
    [InlineData("A726-1", "A726.1", "A726")]
    [InlineData("S100.1", "S100.1", "S100")]
    [InlineData("A10.00", "A1000", "A1000")]
    [InlineData("A1000", "A1000", "A1000")]
    [InlineData("A0.01", "A001", "A001")]
    [InlineData("A811A", "A811A", "A811")]
    [InlineData("A100B", "A100B", "A100")]
    [InlineData("A7.26A", "A726A", "A726")]
    [InlineData("AQ-001", "AQ001", "AQ001")]
    [InlineData("ID-201", "ID201", "ID201")]
    [InlineData("AS105", "AS105", "AS105")]
    [InlineData(" A726. ", "A726", "A726")]
    public void Normalizes(string text, string canonical, string @base)
    {
        var k = SheetKey.Parse(text);
        Assert.NotNull(k);
        Assert.Equal(canonical, k!.Canonical);
        Assert.Equal(@base, k.Base);
    }

    [Theory]
    [InlineData("A726", "A7.26")]
    [InlineData("A726", "A-726")]
    [InlineData("A10.00", "A1000")]
    [InlineData("a7.26", "A726")]
    public void Same_sheet_written_differently(string a, string b) =>
        Assert.Equal(SheetKey.Normalize(a), SheetKey.Normalize(b));

    [Theory]
    [InlineData("A726", "A726.1")]
    [InlineData("A105", "AS105")]
    [InlineData("A811", "A811A")]
    public void Different_sheets_stay_apart(string a, string b) =>
        Assert.NotEqual(SheetKey.Normalize(a), SheetKey.Normalize(b));

    [Theory]
    [InlineData("")]
    [InlineData("SEE SPEC")]
    [InlineData("1/A726")]
    [InlineData("A726.1.2")]
    [InlineData("726")]
    [InlineData("ABCD12")]
    public void Not_sheet_numbers(string text) => Assert.Null(SheetKey.Parse(text));
}

public class SheetIndexTests
{
    // p1 A710, p2 A7.30 (dotted on the sheet), p3 A811A, p4 A811B, p5 none, p6 A735, p7 A735 (duplicate), p8 A726.1, p9 A101
    private static SheetIndex Index() => new(["A710", "A7.30", "A811A", "A811B", null, "A735", "A735", "A726.1", "A101"],
        i => i == 8 ? "FLOOR PLAN - LEVEL 01 SHEET A101" : i == 0 ? "ENLARGED LOBBY PLAN EAST" : "");

    [Fact]
    public void Exact_match_tolerates_how_the_set_writes_it()
    {
        var m = Index().Resolve("A730");
        Assert.Equal(SheetMatchKind.Exact, m.Kind);
        Assert.Equal([1], m.Pages);
        Assert.Equal(SheetMatchKind.Exact, Index().Resolve("A-710").Kind);
    }

    [Fact]
    public void Plain_ref_takes_the_lettered_family_when_the_plain_sheet_is_missing()
    {
        var m = Index().Resolve("A811");
        Assert.Equal(SheetMatchKind.Family, m.Kind);
        Assert.Equal([2, 3], m.Pages);
        Assert.Equal(["A811A", "A811B"], m.Sheets);
        Assert.NotNull(m.Note);
    }

    [Fact]
    public void Suffixed_ref_falls_back_to_the_base_sheet()
    {
        var m = Index().Resolve("A710.2");
        Assert.Equal(SheetMatchKind.BaseSheet, m.Kind);
        Assert.Equal([0], m.Pages);
        // and a plain ref finds a sub-sheet family
        Assert.Equal([7], Index().Resolve("A726").Pages);
    }

    [Fact]
    public void Duplicate_sheet_uses_the_first_and_says_so()
    {
        var m = Index().Resolve("A735");
        Assert.Equal([5], m.Pages);
        Assert.Contains("p6, p7", m.Note);
    }

    [Theory]
    [InlineData("A757")]
    [InlineData("AS101")]
    [InlineData("hello")]
    [InlineData("p99")]
    public void Unresolved(string r) => Assert.False(Index().Resolve(r).Resolved);

    [Fact]
    public void Page_numbers_can_be_typed() => Assert.Equal([4], Index().Resolve("p5").Pages);

    [Theory]
    [InlineData("Level 1 FP", "1")]
    [InlineData("Level 01 FP", "1")]
    [InlineData("LEVEL 5 FLOOR PLAN", "5")]
    [InlineData("Level B1 FP", "B1")]
    [InlineData("L2 Floor Plan", "2")]
    [InlineData("Roof FP", "ROOF")]
    [InlineData("Lounge Bar", null)]
    public void Level_from_builder_description(string d, string? level) => Assert.Equal(level, SheetIndex.LevelOf(d));

    [Fact]
    public void Floor_plan_found_by_title()
    {
        Assert.Equal(8, Index().FindFloorPlan("1"));
        Assert.Null(Index().FindFloorPlan("2"));
    }
}

public class WoPlannerTests
{
    private static NarrativeLine Line(string fp, string el, string desc = "Paneling") =>
        new(10, "A-04", null, desc, null, fp, el, DrawingRefParser.Parse(fp).Refs, DrawingRefParser.Parse(el).Refs, [],
            "Edge", "Edge", "G100", "WD-1000 Wall Paneling", "SF", "770");

    private static WorkOrder Wo() => new("A-04", "Concierge - G100", "Lobby - East", 9, [],
        [Line("A710", "1-2-3-4/A730\n1/A757"), Line("A710", "4/A760\n2/A730")]);

    private static SheetIndex Index() => new(["A700", "A7.10", "A730", "A760"]);

    [Fact]
    public void Floor_plan_sheets_first_then_details_deduplicated()
    {
        var p = WoPlanner.Plan(Wo(), Index());
        Assert.Equal(["A710", "A730", "A760"], p.Sheets.Select(s => s.Sheet));
        Assert.Equal([1, 2, 3], p.Sheets.Select(s => s.SourcePage));
        Assert.Equal(["1", "2", "3", "4"], p.Sheets[1].Details);
        Assert.Single(p.Unresolved);
        Assert.StartsWith("1/A757", p.Unresolved[0]);
    }

    [Fact]
    public void Review_edits_are_applied_by_wo_number()
    {
        var idx = Index();
        var plans = new List<WoPlan> { WoPlanner.Plan(Wo(), idx) };
        var (rows, flags) = WoPlanner.ToRows(plans);
        Assert.Contains(0, flags.Keys);
        Assert.Equal("A710, A730, A760", rows[0][WoPlanner.ColSheets]);

        // Unchanged: plan kept as is.
        var same = WoPlanner.FromReview(plans, rows, idx);
        Assert.Same(plans[0], same[0]);

        // Edited: A760 removed, A700 added, junk token reported.
        rows[0][WoPlanner.ColSheets] = "A7.10; A730 A700, XYZ";
        rows[0][WoPlanner.ColDesc] = "Concierge Desk";
        var edited = WoPlanner.FromReview(plans, rows, idx).Single();
        Assert.Equal(["A710", "A730", "A700"], edited.Sheets.Select(s => s.Sheet));
        Assert.Equal(["1", "2", "3", "4"], edited.Sheets[1].Details); // details carried over
        Assert.Equal("Concierge Desk", edited.Description);
        Assert.Contains(edited.Unresolved, u => u.StartsWith("XYZ"));
        Assert.Contains(edited.Unresolved, u => u.StartsWith("1/A757")); // still unresolved

        // Excluded and deleted rows are not built.
        rows[0][WoPlanner.ColInclude] = "N";
        Assert.False(WoPlanner.FromReview(plans, rows, idx).Single().Include);
        Assert.Empty(WoPlanner.FromReview(plans, [], idx));
    }

    [Theory]
    [InlineData("A-04 - Concierge - G100", "A-04 - Concierge - G100")]
    [InlineData("A-21 - Women's G502 / Men's G503: Rest Rooms?", "A-21 - Women's G502 - Men's G503- Rest Rooms-")]
    [InlineData("A-01 - Lobby.  ", "A-01 - Lobby")]
    [InlineData("CON", "_CON")]
    [InlineData("  ", "WO")]
    public void Safe_file_names(string name, string expected) => Assert.Equal(expected, WoPlanner.SafeFileName(name));
}

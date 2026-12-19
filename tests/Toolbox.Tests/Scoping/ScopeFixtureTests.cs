using System.Text.Json;
using System.Text.RegularExpressions;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Documents.Excel;
using Toolbox.Documents.Pdf;
using Toolbox.Tests.Core;
using Toolbox.Tests.DoorSchedule;
using Toolbox.Tests.Materials;
using Toolbox.Tools;
using Toolbox.Tools.DoorSchedule;
using Toolbox.Tools.Materials;
using Toolbox.Tools.Scope;
using Xunit.Abstractions;

namespace Toolbox.Tests.Scoping;

internal static class ScopeFixtures
{
    public const string Root = @"C:\dev\Toolbox-fixtures";
    public static string GoldenNarrative => Path.Combine(Root, @"WoSetup\Golden Hotel Narrative - assigned.xlsx");
    public static string GoldenJson => Path.Combine(Root, @"GoldenHotel\DoorSchedule\golden-hotel.json");
    public static string AliyahNarrative => Path.Combine(Root, @"Aliyah\Drafting\8 Narratives\Aliyah Narrative.xlsx");
    public static string WaccNarrative => FinishHardwarePackageTests.Narrative;

    public static IReadOnlySet<string> TagsOf(string folder) =>
        Directory.Exists(folder)
            ? Directory.GetFiles(folder, "*.dwg").Select(Path.GetFileNameWithoutExtension).Select(n => n!.Split(' ')[0].ToUpperInvariant())
                .Where(t => !t.StartsWith('_')).ToHashSet()
            : new HashSet<string>();

    public static ProjectScope? Narrative(string path) => ScopeBuilder.FromNarrative(new ExcelService(), path, null);

    /// <summary>A confirmed scope saved in a temp project (the way the panel's Confirm saves it).</summary>
    public static async Task<IProjectContext> SavedAsync(TempDir tmp, ProjectScope scope, ScopeDomain domain, string name = "P")
    {
        var project = new ProjectContext(tmp.Combine(name));
        project.EnsureStandardFolders();
        scope.Confirm(domain, "tester");
        await ScopeStore.SaveAsync(project, new SafeFileWriter(), scope);
        return project;
    }

    public static readonly Dictionary<string, string> UseSaved = new() { [ScopeOptions.Key] = ScopeOptions.UseSaved };
}

public sealed class GoldenFixtureFactAttribute : FactAttribute
{
    public GoldenFixtureFactAttribute()
    {
        if (!File.Exists(GoldenPdfFactAttribute.ArchSet) || !File.Exists(ScopeFixtures.GoldenNarrative) || !File.Exists(ScopeFixtures.GoldenJson))
            Skip = "Golden Hotel fixtures not found.";
    }
}

/// <summary>Scope building, row bands and scoped estimates on the real fixtures (no Claude call anywhere).</summary>
public sealed class ScopeFixtureTests(ITestOutputHelper output)
{
    private static readonly PdfService Pdf = new();

    // ------------------------------------------------------------------ scope building

    [GoldenFixtureFact]
    public async Task Golden_narrative_and_schedule_give_the_reference_doors_and_sets()
    {
        var n = ScopeFixtures.Narrative(ScopeFixtures.GoldenNarrative)!;
        Assert.NotNull(n);
        Assert.Equal(["223B"], n.InScope(ScopeKind.Door).ToArray());                      // "New Assembly for Door 223B"
        Assert.Equal(["1", "2"], n.InScope(ScopeKind.HardwareSet).Order().ToArray());     // "hardware sets #1 and #2", "Hardware Set #2"
        Assert.Equal(32, n.CountOf(ScopeKind.Door));                                      // "(32) doors", "(32) Openings"

        var claude = new FakeClaude(_ => throw new InvalidOperationException("no Claude calls in a scope check"));
        var tool = new DoorScheduleTool(claude, Pdf, new ExcelService());
        var p = (await tool.ProposeScopeAsync(new CostEstimateContext
        {
            Inputs = new Dictionary<string, string> { [DoorScheduleTool.InputPdf] = GoldenPdfFactAttribute.ArchSet, [DoorScheduleTool.InputScope] = ScopeFixtures.GoldenNarrative },
        }))!;
        Assert.Empty(claude.Requests);

        using var golden = JsonDocument.Parse(File.ReadAllText(ScopeFixtures.GoldenJson));
        var refDoors = golden.RootElement.GetProperty("doors").EnumerateArray().Select(d => d.GetProperty("door").GetString()!).ToHashSet();
        var refSets = golden.RootElement.GetProperty("sets").EnumerateArray().Select(s => s.GetProperty("set").GetString()!.TrimStart('#')).ToHashSet();
        Assert.Equal(refDoors.Order(), p.Inventory.Doors.Keys.Order());                   // the vector text lists all 32, nothing else
        Assert.Equal(refSets.Order(), p.Inventory.Sets.Keys.Order());
        Assert.Equal(refDoors.Order(), p.Scope.InScope(ScopeKind.Door).Order());          // 32 openings carried = the 32 scheduled
        Assert.Equal(refSets.Order(), p.Scope.InScope(ScopeKind.HardwareSet).Order());    // #3 via door 223B's set
        Assert.Equal("3", p.Inventory.DoorSets["223B"]);
        Assert.Empty(p.OnScheduleNotInScope);
        Assert.Empty(p.InScopeNotOnSchedule);
        output.WriteLine($"Golden: doors {p.Scope.InScope(ScopeKind.Door).Count}/{refDoors.Count}, sets {p.Scope.InScope(ScopeKind.HardwareSet).Count}/{refSets.Count}");
    }

    [WaccFact]
    public async Task Wacc_narrative_tags_are_the_schedule_tags_the_team_carried()
    {
        var n = ScopeFixtures.Narrative(ScopeFixtures.WaccNarrative)!;
        var inScope = n.InScope(ScopeKind.Tag);
        var reference = ScopeFixtures.TagsOf(Path.Combine(FinishHardwarePackageTests.Fixture, @"Drafting\1 Shop CAD Files\_Assets\Finishes"));
        // every architectural finish tag the narrative names is one the team scheduled
        foreach (var t in new[] { "WD-1000", "WD-1002", "WD-1004", "MT-1000", "MT-1001", "MT-1003", "ML-1000", "UP-01", "CAB-01", "LQ-1000" })
            Assert.Contains(t, inScope);
        Assert.All(inScope.Where(t => !t.StartsWith("B-", StringComparison.Ordinal)), t => Assert.Contains(t, reference));
        // "WC-1005 Not Included on Doors", "WC-1007 Wall Covering Not Included"
        Assert.Equal(ScopeItemStatus.Excluded, n.Find(ScopeKind.Tag, "WC-1005")!.Status);
        Assert.Equal(ScopeItemStatus.Excluded, n.Find(ScopeKind.Tag, "WC-1007")!.Status);

        var tool = new FinishHardwarePackageTool(new FakeClaude(_ => throw new InvalidOperationException()), Pdf, new ExcelService(), new NoCadRunner(), new FixedRules());
        var p = (await tool.ProposeScopeAsync(new CostEstimateContext
        {
            Inputs = new Dictionary<string, string> { [FinishHardwarePackageTool.InputPdf] = FinishHardwarePackageTests.TakeoffPdf, [FinishHardwarePackageTool.InputNarrative] = ScopeFixtures.WaccNarrative },
        }))!;
        Assert.NotEmpty(p.Inventory.Tags);
        Assert.All(inScope.Where(p.Inventory.Tags.ContainsKey), t => Assert.True(p.Scope.Find(ScopeKind.Tag, t)!.InScope));
        // the schedule tags the narrative doesn't carry are listed, not dropped
        Assert.NotEmpty(p.OnScheduleNotInScope);
    }

    [Fact]
    public void Aliyah_narrative_reads_locally_and_names_no_doors()
    {
        if (!File.Exists(ScopeFixtures.AliyahNarrative)) return;
        var n = ScopeFixtures.Narrative(ScopeFixtures.AliyahNarrative);
        Assert.NotNull(n);
        Assert.Empty(n!.InScope(ScopeKind.Door));
        Assert.Empty(n.InScope(ScopeKind.HardwareSet));
        Assert.NotEmpty(n.InScope(ScopeKind.WorkOrder));
    }

    // ------------------------------------------------------------------ row bands: 100% coverage

    private static bool InsideAny(IReadOnlyList<RectPt> regions, RectPt b) => regions.Any(r =>
        b.X >= r.X - 0.5 && b.Y >= r.Y - 0.5 && b.X + b.W <= r.X + r.W + 0.5 && b.Y + b.H <= r.Y + r.H + 0.5);

    private static readonly string[] GoldenSubset = ["201A", "213B", "223B", "300A", "312B", "412B"];

    [GoldenPdfFact]
    public async Task Golden_door_row_bands_hold_every_word_of_each_in_scope_row_and_the_header()
    {
        using var doc = Pdf.Open(GoldenPdfFactAttribute.ArchSet);
        await doc.PrefetchAsync();
        var page = DoorSheetFinder.FindScheduleSheets(doc).First(c => c.Use).PageIndex;
        var area = ScheduleTiler.AreaFor(doc, page, ScheduleArea.Doors);
        var r = ScheduleRows.Bands(doc, page, area, ScheduleRows.IsDoorTag, GoldenSubset);
        Assert.True(r.Scoped, r.Reason);
        Assert.Empty(r.NotFound);

        var layout = ScheduleRows.Layout(doc, page, area, ScheduleRows.IsDoorTag);
        // the words the unscoped crop sends whole (a word the crop already clips is not the bands' to keep)
        var words = doc.Words(page).Where(w => w.Text.Trim().Length > 0 && InsideAny([area], w.Box)).ToList();
        int checkedWords = 0;
        foreach (var key in GoldenSubset)
        {
            var row = layout.Rows.Single(x => x.Key == key);
            // every word on the row's baseline, across the whole schedule width
            foreach (var w in words.Where(w => Math.Abs(w.Box.Y - row.KeyBox.Y) < 0.3 * layout.Pitch))
            {
                Assert.True(InsideAny(r.Regions, w.Box), $"{key}: '{w.Text}' at {w.Box} is outside the bands");
                checkedWords++;
            }
        }
        // the header: every word above the first row
        foreach (var w in words.Where(w => w.Box.Y + w.Box.H <= layout.HeaderBottom))
        {
            Assert.True(InsideAny(r.Regions, w.Box), $"header word '{w.Text}' is outside the bands");
            checkedWords++;
        }
        Assert.True(checkedWords > GoldenSubset.Length * 8, $"{checkedWords} words checked");
        // a row that is not in scope is not sent whole
        var outside = layout.Rows.Single(x => x.Key == "400A");
        Assert.False(InsideAny(r.Regions, outside.KeyBox));
        int before = ScheduleTiler.PixelSizes(doc, page, area).Count, after = ScheduleTiler.PixelSizes(doc, page, r.Regions).Count;
        output.WriteLine($"Golden door bands: {r.Reason}; tiles {before} -> {after}");
        Assert.True(after < before);
        Assert.True(ScheduleTiler.PixelSizes(doc, page, r.Regions).Sum(s => (long)s.W * s.H) < ScheduleTiler.PixelSizes(doc, page, area).Sum(s => (long)s.W * s.H) * 0.6);

        // the stacked render gives the planned tiles
        var tiles = await ScheduleTiler.RenderAreasAsync(doc, page, "A10.00", r.Regions, scoped: true);
        var planned = ScheduleTiler.PixelSizes(doc, page, r.Regions);
        Assert.Equal(planned.Count, tiles.Count);
        Assert.All(tiles, t => Assert.StartsWith("sheet A10.00 bands tile r", t.Label));
        for (int i = 0; i < tiles.Count; i++)
        {
            var (w, h) = (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(tiles[i].Png.AsSpan(16, 4)), System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(tiles[i].Png.AsSpan(20, 4)));
            Assert.Equal(planned[i].W, w);
            Assert.InRange(h, planned[i].H - 8, planned[i].H + 8);
        }
    }

    [GoldenPdfFact]
    public async Task Golden_in_scope_set_boxes_hold_every_line_of_those_sets()
    {
        using var doc = Pdf.Open(GoldenPdfFactAttribute.ArchSet);
        await doc.PrefetchAsync();
        var page = DoorSheetFinder.FindScheduleSheets(doc).First(c => c.Use).PageIndex;
        var area = ScheduleTiler.AreaFor(doc, page, ScheduleArea.HardwareSets);
        var boxes = ScheduleRows.SetBoxes(doc, page, area);
        Assert.Equal(["1", "2", "3"], boxes.Select(b => b.Number).Order().ToArray());
        var r = ScheduleRows.SetAreas(doc, page, area, ["1", "2"]);
        Assert.True(r.Scoped, r.Reason);

        // the same box rule the W2 crop test uses: heading + the lines in its column below it
        var heading = new Regex(@"^(HARDWARE|HDW|HW)\.?\s+SET\b", RegexOptions.IgnoreCase);
        var lines = FinishSheetFinder.Lines(doc.Words(page).Where(w => w.Text.Trim().Length > 0).ToList()).ToList();
        int n = 0;
        foreach (var h in lines.Where(l => heading.IsMatch(l.Text.Trim()) && Regex.IsMatch(l.Text, @"#\s*[12]\b")))
        {
            var box = new List<FinishSheetFinder.TextLine> { h };
            double y = h.Box.Y + h.Box.H;
            foreach (var l in lines.Where(l => Math.Abs(l.Box.X - h.Box.X) < 4 && l.Box.Y > h.Box.Y).OrderBy(l => l.Box.Y))
            {
                if (heading.IsMatch(l.Text.Trim()) || l.Box.Y - y > 3 * Math.Max(h.Height, 6)) break;
                box.Add(l);
                y = l.Box.Y + l.Box.H;
            }
            // and every word beside those lines (qty, catalog, finish, mfr columns)
            var words = doc.Words(page).Where(w => w.Box.Y >= h.Box.Y - 1 && w.Box.Y + w.Box.H <= y + 1 && w.Box.X >= h.Box.X - 2 &&
                                                   !lines.Any(o => o != h && heading.IsMatch(o.Text.Trim()) && o.Box.X > h.Box.X + 4 && w.Box.X >= o.Box.X - 2)).ToList();
            foreach (var l in box) { Assert.True(InsideAny(r.Regions, l.Box), $"'{l.Text}' of '{h.Text}' outside"); n++; }
            foreach (var w in words) { Assert.True(InsideAny(r.Regions, w.Box), $"'{w.Text}' beside '{h.Text}' outside"); n++; }
        }
        Assert.True(n >= 2 + 4 + 5, $"{n} lines checked");
        output.WriteLine($"Golden set boxes: {r.Reason}; {n} lines/words checked");
    }

    [WaccFact]
    public void Wacc_finish_bands_keep_every_line_of_an_in_scope_tag_or_send_the_whole_schedule()
    {
        using var doc = Pdf.Open(FinishHardwarePackageTests.TakeoffPdf);
        var allow = ScopeFixtures.Narrative(ScopeFixtures.WaccNarrative)!.InScope(ScopeKind.Tag);
        foreach (var s in FinishSheetFinder.FindScheduleSheets(doc).Where(c => c.Use))
        {
            var area = ScheduleTiler.AreaFor(doc, s.PageIndex, ScheduleArea.Finish);
            var r = ScheduleRows.Bands(doc, s.PageIndex, area, ScheduleRows.IsMark, allow);
            output.WriteLine($"{s.Sheet}: scoped={r.Scoped} {r.Reason}");
            if (!r.Scoped) { Assert.Equal([area], r.Regions); continue; }
            // every word of an in-scope row (from its lead-in to its last wrapped line) and of the header
            var layout = ScheduleRows.Layout(doc, s.PageIndex, area, ScheduleRows.IsMark);
            var words = doc.Words(s.PageIndex).Where(w => w.Text.Trim().Length > 0 && InsideAny([area], w.Box)).ToList();
            int n = 0;
            foreach (var row in layout.Rows.Where(x => allow.Contains(x.Key)))
                foreach (var w in words.Where(w => w.Box.Y + w.Box.H / 2 >= row.LeadTop && w.Box.Y + w.Box.H / 2 <= row.Bottom))
                { Assert.True(InsideAny(r.Regions, w.Box), $"{s.Sheet} {row.Key}: '{w.Text}' outside the bands"); n++; }
            foreach (var w in words.Where(w => w.Box.Y + w.Box.H <= layout.HeaderBottom))
            { Assert.True(InsideAny(r.Regions, w.Box), $"{s.Sheet} header: '{w.Text}' outside the bands"); n++; }
            Assert.True(n > 20, $"{n} words checked");
            output.WriteLine($"{s.Sheet}: {n} words checked; tiles {ScheduleTiler.PixelSizes(doc, s.PageIndex, area).Count} -> {ScheduleTiler.PixelSizes(doc, s.PageIndex, r.Regions).Count}");
        }
    }

    private static bool Center(RectPt r, RectPt b) =>
        b.X + b.W / 2 >= r.X && b.X + b.W / 2 <= r.X + r.W && b.Y + b.H / 2 >= r.Y && b.Y + b.H / 2 <= r.Y + r.H;

    // ------------------------------------------------------------------ estimates

    [GoldenPdfFact]
    public async Task Golden_estimate_drops_when_the_run_is_scoped_to_part_of_the_schedule()
    {
        using var tmp = new TempDir("scope-est");
        var scope = new ProjectScope();
        foreach (var d in GoldenSubset) scope.Set(new ScopeItem(ScopeKind.Door, d, ScopeItemStatus.InScope, ScopeSource.User));
        foreach (var s in new[] { "1", "2" }) scope.Set(new ScopeItem(ScopeKind.HardwareSet, s, ScopeItemStatus.InScope, ScopeSource.User));
        var project = await ScopeFixtures.SavedAsync(tmp, scope, ScopeDomain.Doors);
        var claude = new FakeClaude(_ => throw new InvalidOperationException("no Claude calls in an estimate"));
        var tool = new DoorScheduleTool(claude, Pdf, new ExcelService());
        var inputs = new Dictionary<string, string> { [DoorScheduleTool.InputPdf] = GoldenPdfFactAttribute.ArchSet };
        var full = (await ToolCostEstimates.EstimateAsync(tool, new CostEstimateContext { Project = project, Inputs = inputs }))!;
        var scoped = (await ToolCostEstimates.EstimateAsync(tool, new CostEstimateContext { Project = project, Inputs = inputs, Options = ScopeFixtures.UseSaved }))!;
        Assert.Empty(claude.Requests);
        Assert.False(full.Scoped);
        Assert.True(scoped.Scoped);
        Assert.StartsWith("Scoped: about $", scoped.Summary);
        Assert.DoesNotContain("(", scoped.Summary);
        Assert.True(scoped.HighUsd < full.HighUsd, $"{scoped.Summary} vs {full.Summary}");
        int Images(CostEstimate e, string step) => e.Steps.Where(s => s.Name == step).Sum(s => s.Images);
        output.WriteLine($"{full.Summary} -> {scoped.Summary}");
        foreach (var step in new[] { "Door schedule", "Hardware sets", "Scope check", "Door handing" })
            output.WriteLine($"  {step}: images {Images(full, step)} -> {Images(scoped, step)}");
        // stacked bands: fewer tiles than the whole schedule
        Assert.True(Images(scoped, "Door schedule") < Images(full, "Door schedule"));
    }

    // ------------------------------------------------------------------ measurements (printed for the report)

    private static string Steps(CostEstimate e) => string.Join("; ", e.Steps.Select(s => $"{s.Name} {s.Images} img"));

    /// <summary>Confirms the proposal unchanged (what the panel's Confirm does with no ticks changed) and estimates both ways.</summary>
    private async Task<(CostEstimate Full, CostEstimate Scoped)> MeasureAsync(TempDir tmp, Toolbox.Tools.ITool tool, IScopeAware sa, Dictionary<string, string> inputs, ScopeDomain domain)
    {
        var project = new ProjectContext(tmp.Combine("P"));
        project.EnsureStandardFolders();
        var p = (await sa.ProposeScopeAsync(new CostEstimateContext { Project = project, Inputs = inputs }))!;
        var scope = p.Scope.Clone();
        foreach (var k in p.Kinds)
            foreach (var key in p.Inventory.Of(k).Keys.Where(key => scope.Find(k, key) is null))
                scope.Set(new ScopeItem(k, key, ScopeItemStatus.Excluded, ScopeSource.Schedule));
        scope.Confirm(domain);
        await ScopeStore.SaveAsync(project, new SafeFileWriter(), scope);
        var full = (await ToolCostEstimates.EstimateAsync(tool, new CostEstimateContext { Project = project, Inputs = inputs }))!;
        var scoped = (await ToolCostEstimates.EstimateAsync(tool, new CostEstimateContext { Project = project, Inputs = inputs, Options = ScopeFixtures.UseSaved }))!;
        output.WriteLine($"in scope: {string.Join(", ", p.Kinds.Select(k => $"{k} {scope.InScope(k).Count}/{p.Inventory.Of(k).Count}"))}");
        output.WriteLine($"before: {full.Summary} | {Steps(full)}");
        output.WriteLine($"after:  {scoped.Summary} | {Steps(scoped)}");
        return (full, scoped);
    }

    [GoldenFixtureFact]
    public async Task Measure_Golden_with_the_narrative_scope()
    {
        using var tmp = new TempDir("measure-golden");
        var claude = new FakeClaude(_ => throw new InvalidOperationException("no Claude calls"));
        var tool = new DoorScheduleTool(claude, Pdf, new ExcelService());
        var (full, scoped) = await MeasureAsync(tmp, tool, tool, new Dictionary<string, string>
        {
            [DoorScheduleTool.InputPdf] = GoldenPdfFactAttribute.ArchSet, [DoorScheduleTool.InputScope] = ScopeFixtures.GoldenNarrative,
        }, ScopeDomain.Doors);
        Assert.Empty(claude.Requests);
        Assert.True(scoped.Scoped);
        // every scheduled door is Edge's here, so only the scope check goes (checked locally against the narrative)
        Assert.DoesNotContain(scoped.Steps, s => s.Name == "Scope check");
        Assert.True(scoped.HighUsd <= full.HighUsd);
    }

    [WaccFact]
    public async Task Measure_Wacc_with_the_narrative_scope()
    {
        using var tmp = new TempDir("measure-wacc");
        var claude = new FakeClaude(_ => throw new InvalidOperationException("no Claude calls"));
        var tool = new FinishHardwarePackageTool(claude, Pdf, new ExcelService(), new NoCadRunner(), new FixedRules());
        var (full, scoped) = await MeasureAsync(tmp, tool, tool, new Dictionary<string, string>
        {
            [FinishHardwarePackageTool.InputPdf] = FinishHardwarePackageTests.TakeoffPdf, [FinishHardwarePackageTool.InputNarrative] = ScopeFixtures.WaccNarrative,
        }, ScopeDomain.Finish);
        Assert.Empty(claude.Requests);
        Assert.True(scoped.Scoped);
        Assert.True(scoped.HighUsd < full.HighUsd, $"{scoped.Summary} vs {full.Summary}");
        Assert.True(scoped.Steps.Sum(s => s.Images) < full.Steps.Sum(s => s.Images));
    }
}

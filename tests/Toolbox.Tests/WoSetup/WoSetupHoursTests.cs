using Toolbox.App.ViewModels;
using Toolbox.Claude;
using Toolbox.Documents.Excel;
using Toolbox.Tests.Core;
using Toolbox.Tests.Tools;
using Toolbox.Tools;
using Toolbox.Tools.Narrative;
using Toolbox.Tools.Prompts;
using Toolbox.Tools.WoSetup;
using static Toolbox.Tests.WoSetup.WoFixtures;

namespace Toolbox.Tests.WoSetup;

/// <summary>Adj Eng Hours estimates (fake Claude) and the shop drawing budget column.</summary>
public class WoSetupHoursTests
{
    private const string Builder = "Drafting WO Builder";

    // ------------------------------------------------------------------ default formulas and the budget column

    [Fact]
    public void Default_formulas_use_only_the_shop_drawing_budget_column()
    {
        using var dir = new TempDir("wo");
        var src = Synthetic(dir.Path); // no builder rows to copy
        var dest = Path.Combine(dir.Path, "out.xlsx");
        var report = WoWorkbookWriter.Write(src, dest, new WoWritePlan([new("A-01", "Concierge", "Draft & Prod")],
            new Dictionary<int, string> { [16] = "A-01" }, "A", 14, ShopDrawingBudgetColumn: "AQ"));
        using (var wb = WoWorkbook.OpenRead(dest))
        {
            var b = wb.Sheet(Builder);
            Assert.Equal("SUMIF('Workbook Narrative'!$A$14:$A$350,'Drafting WO Builder'!B5,'Workbook Narrative'!$AQ$14:$AQ$350)", b.Formula(5, "D"));
            Assert.Equal("D5/$E$2", b.Formula(5, "E"));
            Assert.Equal("F5*$G$2", b.Formula(5, "G"));
            Assert.Equal("F5*$H$2", b.Formula(5, "H"));
            Assert.Equal("F5*$I$2", b.Formula(5, "I"));
            foreach (var col in new[] { "J", "K", "L", "M" }) Assert.False(b.HasContent(5, col), $"{col}5 should be empty"); // no AE/BC/T defaults
        }
        Assert.Contains(report.Warnings, w => w.Contains("Material Cost") && w.Contains("left empty"));

        var dest2 = Path.Combine(dir.Path, "out2.xlsx");
        var r2 = WoWorkbookWriter.Write(src, dest2, new WoWritePlan([new("A-01", "Concierge", "Draft & Prod")],
            new Dictionary<int, string> { [16] = "A-01" }, "A", 14));
        using (var wb = WoWorkbook.OpenRead(dest2)) Assert.False(wb.Sheet(Builder).HasContent(5, "D"));
        Assert.Contains(r2.Warnings, w => w.StartsWith("Eng Budget left empty"));
    }

    [Fact]
    public void Copied_rows_keep_their_own_formulas_whatever_the_budget_column()
    {
        using var dir = new TempDir("wo");
        var src = Synthetic(dir.Path, assigned: true);
        var dest = Path.Combine(dir.Path, "out.xlsx");
        WoWorkbookWriter.Write(src, dest, new WoWritePlan([new("A-01", "a", "Draft"), new("A-02", "b", "Draft"), new("A-03", "c", "Draft")],
            new Dictionary<int, string>(), "A", 14, ShopDrawingBudgetColumn: "ZZ"));
        using var wb = WoWorkbook.OpenRead(dest);
        var b = wb.Sheet(Builder);
        Assert.Contains("$AQ$", b.Formula(7, "D"));
        Assert.Contains("$AE$", b.Formula(7, "J")); // the template row's Material Cost formula is copied as it is
        Assert.Equal("L7/$M$2", b.Formula(7, "M"));
    }

    [Fact]
    public async Task Budget_column_is_found_by_title_or_the_user_picks_it()
    {
        using var dir = new TempDir("wo");
        static WoAssignment Assign(WoSetupSession s) => new([new("A-01", "Concierge", "Draft & Prod")],
            s.Lines.Where(l => l.NeedsAssignment).ToDictionary(l => l.Row, _ => "A-01"), true);

        // By title: no question.
        var host = new PanelHost(s => Task.FromResult<WoAssignment?>(Assign(s)));
        var res = await new WoSetupTool().RunAsync(Context(dir.Path, Synthetic(dir.Path), host).Ctx);
        Assert.True(res.Ok, res.Summary);
        Assert.Empty(host.Questions);
        Assert.Equal("AQ", WoSetupTool.ShopDrawingBudgetColumn(new NarrativeReader(new ExcelService()).Inspect(Synthetic(dir.Path)).Map));
        using (var wb = WoWorkbook.OpenRead(res.Outputs.Single().TargetPath)) Assert.Contains("$AQ$", wb.Sheet(Builder).Formula(5, "D"));

        // No such title: the user is asked, and the picked column is used.
        var odd = Synthetic(dir.Path, budgetTitle: "Engineering Allowance");
        var asked = new PanelHost(s => Task.FromResult<WoAssignment?>(Assign(s)), q => q.Options.First(o => o.StartsWith("AQ:")));
        res = await new WoSetupTool().RunAsync(Context(dir.Path, odd, asked).Ctx);
        Assert.True(res.Ok, res.Summary);
        var q = Assert.Single(asked.Questions);
        Assert.Equal(WoSetupTool.BudgetQuestionId, q.Id);
        Assert.Contains(WoSetupTool.NoBudgetOption, q.Options);
        using (var wb = WoWorkbook.OpenRead(res.Outputs.Single().TargetPath)) Assert.Contains("$AQ$", wb.Sheet(Builder).Formula(5, "D"));

        // The user can say none: Eng Budget stays empty.
        var none = new PanelHost(s => Task.FromResult<WoAssignment?>(Assign(s)), _ => WoSetupTool.NoBudgetOption);
        var odd2 = Synthetic(dir.Path, budgetTitle: "Engineering Allowance");
        res = await new WoSetupTool().RunAsync(Context(dir.Path, odd2, none).Ctx);
        Assert.True(res.Ok, res.Summary);
        using (var wb = WoWorkbook.OpenRead(res.Outputs.Single().TargetPath)) Assert.False(wb.Sheet(Builder).HasContent(5, "D"));

        // Rows to copy from: no question even without the title.
        var copy = new PanelHost(s => Task.FromResult<WoAssignment?>(Assign(s)));
        res = await new WoSetupTool().RunAsync(Context(dir.Path, Synthetic(dir.Path, assigned: true, budgetTitle: "Engineering Allowance"), copy).Ctx);
        Assert.True(res.Ok, res.Summary);
        Assert.Empty(copy.Questions);

        Assert.Equal("AQ", WoSetupTool.ParseColumn("aq: Edge- Submittals"));
        Assert.Null(WoSetupTool.ParseColumn(WoSetupTool.NoBudgetOption));
    }

    // ------------------------------------------------------------------ the estimate

    private const string EstimateJson =
        """{"estimates":[{"number":"A-01","hours":12.3,"basis":"Concierge desk: 3 elevations, sections and details"},{"number":"A-02","hours":4,"basis":"Front desk top, $500 allowance"}],"notes":[]}""";

    [Fact]
    public async Task Estimate_sends_scope_only_and_the_accepted_hours_are_written()
    {
        using var dir = new TempDir("wo");
        var src = Synthetic(dir.Path);
        var spy = new NarrativeMappingTests.SpyExcel(new ExcelService());
        var claude = new FakeClaude(_ => EstimateJson);
        var host = new PanelHost(async s =>
        {
            var a = s.Lines.Where(l => l.NeedsAssignment).ToDictionary(l => l.Row, l => l.Row == 20 ? "NA" : l.Row < 18 ? "A-01" : "A-02");
            List<WoSpec> wos = [new("A-01", "Concierge - G100", "Draft & Prod"), new("A-02", "Front Desk", "Draft & Prod")];
            var est = await s.Estimate!(wos, a, default);
            Assert.Equal(1, est.Calls);
            var (merged, filled) = WoSetupPrompts.Merge(wos, est.Estimates);
            Assert.Equal(2, filled);
            return new WoAssignment(merged, a, true);
        });
        var (ctx, log) = Context(dir.Path, src, host);
        var res = await new WoSetupTool(spy, claude).RunAsync(ctx);
        Assert.True(res.Ok, res.Summary);

        // The prompt: WO, description, type, section and room, then scope lines with code, unit, quantity and drawing refs.
        var req = Assert.Single(claude.Requests);
        var text = string.Join("\n", req.Parts.OfType<TextPart>().Select(p => p.Text));
        Assert.Contains("WO A-01 | Concierge - G100 | Draft & Prod | section: Concierge - G100 | room: Lobby - East", text);
        Assert.Contains("WD-1000 Wall Paneling | WD-1000 Wall Paneling | SF | 12 | A710 1/A730", text);
        Assert.DoesNotContain("$", text);                // the "$500 allowance" line is dropped
        Assert.DoesNotContain("987654", text);           // no pricing, budgets or rates
        Assert.DoesNotContain("Owner supplied vanity", text); // NA lines are not part of any WO
        foreach (var cols in spy.Requested)
            Assert.DoesNotContain(cols, c => c == "J" || NarrativeLayout.ColIndex(c) >= NarrativeLayout.ColIndex("O"));
        Assert.Contains(log.Entries, e => e.StartsWith("usage ")); // the cost reaches the usage meter

        using var wb = WoWorkbook.OpenRead(res.Outputs.Single().TargetPath);
        var b = wb.Sheet(Builder);
        Assert.Equal(12.5, b.Number(5, "F"));
        Assert.Equal(4, b.Number(6, "F"));
        Assert.Contains("Adj Eng Hours filled for every WO", res.Summary);
    }

    [Fact]
    public void Estimate_answers_are_checked_and_merged()
    {
        List<WoSpec> batch = [new("A-01", "a"), new("A-02", "b"), new("A-03", "c", AdjHours: 7)];
        var into = new Dictionary<string, WoEstimate>(StringComparer.OrdinalIgnoreCase);
        var notes = new List<string>();
        WoSetupPrompts.ApplyEstimates("""{"estimates":[{"number":"a-01","hours":3.2,"basis":"Trim $ run"},{"number":"A-09","hours":5,"basis":"x"},{"number":"A-02","hours":-4,"basis":"x"},{"number":"A-03","hours":9,"basis":"desk"}],"notes":["check A-02"]}""",
            batch, into, notes);
        Assert.Equal(3, into["A-01"].Hours); // rounded to the half hour
        Assert.DoesNotContain("$", into["A-01"].Basis);
        Assert.False(into.ContainsKey("A-09"));
        Assert.False(into.ContainsKey("A-02"));
        Assert.Contains(notes, n => n.Contains("A-09"));
        Assert.Contains(notes, n => n.Contains("A-02") && n.Contains("usable"));
        Assert.Contains(notes, n => n.Contains("1 WO(s) got no hours"));

        var (merged, filled) = WoSetupPrompts.Merge(batch, into);
        Assert.Equal(1, filled);
        Assert.Equal(3, merged[0].AdjHours);
        Assert.Null(merged[1].AdjHours);
        Assert.Equal(7, merged[2].AdjHours); // typed hours are kept
        Assert.Equal(9, WoSetupPrompts.Merge(batch, into, overwrite: true).Wos[2].AdjHours);

        WoSetupPrompts.ApplyEstimates("not json", batch, into, notes);
        Assert.Contains(notes, n => n.Contains("could not be read"));
        var def = PromptRegistry.Default.Get(WoSetupPrompts.EstimatePromptId, "1");
        Assert.NotNull(def);
    }

    [Fact]
    public void Estimates_are_batched_by_twenty()
    {
        var wos = Enumerable.Range(1, 45).Select(i => new WoSpec($"A-{i:00}", $"Room {i}")).ToList();
        var claude = new FakeClaude(_ => """{"estimates":[],"notes":[]}""");
        var r = WoSetupPrompts.EstimateAsync(claude, PromptRegistry.Default, new Scope(), [], wos, new Dictionary<int, string>()).GetAwaiter().GetResult();
        Assert.Equal(3, r.Calls);
    }

    [Fact]
    public void Typed_hours_are_kept_unless_the_user_changes_them()
    {
        using var dir = new TempDir("wo");
        var src = Synthetic(dir.Path, assigned: true); // A-01 4.5 and A-02 6 typed
        using (var wb = WoWorkbook.OpenRead(src))
            Assert.Equal([4.5, 6], WoTemplates.ReadBuilder(wb).Rows.Select(r => r.AdjHours!.Value));
        var dest = Path.Combine(dir.Path, "out.xlsx");
        WoWorkbookWriter.Write(src, dest, new WoWritePlan(
            [new("A-01", "a", "Draft", AdjHours: 4.5), new("A-02", "b", "Draft", AdjHours: 8), new("A-03", "c", "Draft", AdjHours: 3), new("A-04", "d", "Draft")],
            new Dictionary<int, string>(), "A", 14));
        using var a = WoWorkbook.OpenRead(src);
        using var o = WoWorkbook.OpenRead(dest);
        Assert.Equal(a.Sheet(Builder).Cell(5, "F")!.ToString(), o.Sheet(Builder).Cell(5, "F")!.ToString()); // untouched
        Assert.Equal(8, o.Sheet(Builder).Number(6, "F"));
        Assert.Equal(3, o.Sheet(Builder).Number(7, "F"));
        Assert.False(o.Sheet(Builder).HasContent(8, "F"));

        // Clearing an existing WO's hours clears the cell.
        var dest2 = Path.Combine(dir.Path, "out2.xlsx");
        WoWorkbookWriter.Write(src, dest2, new WoWritePlan([new("A-01", "a", "Draft"), new("A-02", "b", "Draft", AdjHours: 6)],
            new Dictionary<int, string>(), "A", 14));
        using var o2 = WoWorkbook.OpenRead(dest2);
        Assert.False(o2.Sheet(Builder).HasContent(5, "F"));
        Assert.Equal(6, o2.Sheet(Builder).Number(6, "F"));
    }

    [Fact]
    public void Number_reads_are_allowed_only_in_adj_eng_hours()
    {
        using var dir = new TempDir("wo");
        using var wb = WoWorkbook.OpenRead(Synthetic(dir.Path, assigned: true));
        var tpl = WoTemplates.ReadBuilder(wb);
        var b = wb.Sheet(Builder);
        Assert.Throws<InvalidOperationException>(() => b.Number(5, "D"));
        Assert.Throws<InvalidOperationException>(() => b.Number(2, "F"));
        Assert.Equal(4.5, b.Number(5, tpl.Col(BuilderField.AdjEngHours)!));
    }

    // ------------------------------------------------------------------ the editable column

    [Fact]
    public async Task Panel_shows_estimates_editable_and_keeps_typed_hours()
    {
        var lines = new List<WoLine> { WoSetupTests.Line(14, false, "a"), WoSetupTests.Line(15, false, "b"), WoSetupTests.Line(16, false, "c") };
        IReadOnlyList<WoSpec>? asked = null;
        var session = new WoSetupSession
        {
            NarrativeName = "n.xlsx",
            Lines = lines,
            WorkOrders = [new("A-01", "a", "Draft", AdjHours: 4.5), new("A-02", "b", "Draft"), new("A-03", "c", "Draft")],
            Assignments = new Dictionary<int, string> { [14] = "A-01", [15] = "A-02", [16] = "A-03" },
            Estimate = (wos, _, _) =>
            {
                asked = wos;
                var e = wos.ToDictionary(w => w.Number, w => new WoEstimate(w.Number, w.Number == "A-02" ? 10 : 2, "basis " + w.Number), StringComparer.OrdinalIgnoreCase);
                return Task.FromResult(new WoEstimateResult(e, [], 0, 1));
            },
        };
        var vm = new WoSetupViewModel(session);
        Assert.True(vm.CanEstimate);
        Assert.Equal(4.5, vm.WorkOrders[0].AdjHours);

        await vm.EstimateHoursAsync();
        Assert.Equal(["A-02", "A-03"], asked!.Select(w => w.Number)); // typed hours are not re-estimated
        Assert.Equal(4.5, vm.WorkOrders[0].AdjHours);
        Assert.Equal(10, vm.WorkOrders[1].AdjHours);
        Assert.True(vm.WorkOrders[1].IsEstimate);
        Assert.StartsWith("Estimate: basis A-02", vm.WorkOrders[1].HoursTip);

        vm.WorkOrders[2].AdjHours = 5; // the user edits
        Assert.False(vm.WorkOrders[2].IsEstimate);
        Assert.StartsWith("Edited", vm.WorkOrders[2].HoursTip);

        await vm.EstimateHoursAsync();
        Assert.Equal(["A-02"], asked!.Select(w => w.Number)); // only the unedited estimate is refreshed

        vm.ClearEstimates();
        Assert.Null(vm.WorkOrders[1].AdjHours);
        Assert.Equal(5, vm.WorkOrders[2].AdjHours);
        vm.WorkOrders[0].AdjHours = null; // clearing a typed value is allowed too

        vm.Write();
        var result = await vm.Result;
        Assert.Equal(new double?[] { null, null, 5 }, result!.WorkOrders.Select(w => w.AdjHours));

        var noClaude = new WoSetupViewModel(new WoSetupSession { NarrativeName = "n", Lines = lines, WorkOrders = [], Assignments = new Dictionary<int, string>() });
        Assert.False(noClaude.CanEstimate);
    }
}

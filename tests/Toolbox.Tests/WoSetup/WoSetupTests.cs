using DocumentFormat.OpenXml.Packaging;
using Toolbox.Documents.Excel;
using Toolbox.Tests.Core;
using Toolbox.Tests.Tools;
using Toolbox.Tools;
using Toolbox.Tools.Narrative;
using Toolbox.Tools.Prompts;
using Toolbox.Tools.WoSetup;
using static Toolbox.Tests.WoSetup.WoFixtures;

namespace Toolbox.Tests.WoSetup;

public class WoSetupTests
{
    // ------------------------------------------------------------------ formula references

    [Theory]
    [InlineData("D5/$E$2", 3, "D8/$E$2")]
    [InlineData("SUMIF('Workbook Narrative'!$A$14:$A$350,'Drafting WO Builder'!B5,'Workbook Narrative'!$AQ$14:$AQ$350)", 1,
        "SUMIF('Workbook Narrative'!$A$14:$A$350,'Drafting WO Builder'!B6,'Workbook Narrative'!$AQ$14:$AQ$350)")]
    [InlineData("'Drafting WO Builder'!B5 & \" - A5 \" & 'Drafting WO Builder'!C5", 2, "'Drafting WO Builder'!B7 & \" - A5 \" & 'Drafting WO Builder'!C7")]
    [InlineData("SUM(D5:D177)", 1, "SUM(D6:D178)")]
    [InlineData("LOG10(A1)+Sheet2!B$3", 1, "LOG10(A2)+Sheet2!B$3")]
    [InlineData("SUMIF(X!$A$1:$A$9,'Drafting WO Builder'!#REF!,X!B1)", 1, "SUMIF(X!$A$1:$A$9,'Drafting WO Builder'!#REF!,X!B2)")]
    public void Formulas_shift_like_an_excel_copy(string formula, int dRow, string expected) =>
        Assert.Equal(expected, FormulaRefs.Shift(formula, dRow));

    [Fact]
    public void Formula_refs_know_their_sheet_and_ranges_inherit_it()
    {
        var refs = FormulaRefs.Refs("SUMIF('Workbook Narrative'!$A$14:$A$350,'Drafting WO Builder'!B5,C5)");
        Assert.Equal(["Workbook Narrative", "Workbook Narrative", "Drafting WO Builder", null], refs.Select(r => r.Sheet));
        Assert.True(FormulaRefs.HasRefError("SUMIF(A1,'X'!#REF!,B1)"));
        Assert.Equal("#REF!+A1", FormulaRefs.Shift("A1+A2", -1));
    }

    // ------------------------------------------------------------------ template detection

    [Theory]
    [InlineData(false, "current", "B", 5)]
    [InlineData(true, "legacy", "A", 6)]
    public void Builder_template_is_found_by_titles(bool legacy, string version, string dwgCol, int dataStart)
    {
        using var dir = new TempDir("wo");
        var path = Synthetic(dir.Path, legacy, assigned: true);
        using var wb = WoWorkbook.OpenRead(path);
        var t = WoTemplates.ReadBuilder(wb);
        Assert.Equal(version, t.Version);
        Assert.Equal(3, t.HeaderRow);
        Assert.Equal(2, t.ConstantsRow);
        Assert.Equal(4, t.TotalsRow);
        Assert.Equal(dwgCol, t.Col(BuilderField.DwgNo));
        Assert.Equal(dataStart, t.DataStartRow);
        Assert.Equal(["A-01", "A-02"], t.Rows.Select(r => r.Number));
        Assert.Equal(legacy ? "" : "Draft & Prod", t.Rows[0].Type);
        var w = WoTemplates.ReadWorkOrders(wb)!;
        Assert.Equal("Table2", w.TableName);
        Assert.Equal("B", w.Col(WorkOrdersField.WoName));
        Assert.Equal([dataStart, dataStart + 1], w.Rows.Select(r => r.BuilderRow!.Value));
    }

    [Fact]
    public void Real_templates_are_detected()
    {
        if (!Have) return;
        foreach (var (path, version, rows) in new[] { (GoldenAssigned, "current", 28), (WaccAssigned, "legacy", 27) })
        {
            using var wb = WoWorkbook.OpenRead(path);
            var t = WoTemplates.ReadBuilder(wb);
            Assert.Equal(version, t.Version);
            Assert.Equal(rows, t.Rows.Count);
            Assert.NotNull(WoTemplates.ReadWorkOrders(wb));
        }
        using (var wb = WoWorkbook.OpenRead(Golden))
            Assert.Empty(WoTemplates.ReadBuilder(wb).Rows);
    }

    // ------------------------------------------------------------------ reading lines

    [Fact]
    public void Lines_are_read_with_headings_and_stop_at_the_notes()
    {
        using var dir = new TempDir("wo");
        var path = Synthetic(dir.Path, assigned: true);
        var excel = new ExcelService();
        var map = new NarrativeReader(excel).Inspect(path).Map;
        var (lines, _) = WoLineReader.Read(excel, path, map);
        Assert.Equal([14, 15, 16, 17, 18, 19, 20], lines.Select(l => l.Row));
        Assert.Equal([true, true, false, false, true, false, false], lines.Select(l => l.IsHeading));
        Assert.Equal("Concierge - G100", lines.Single(l => l.Row == 16).Section);
        Assert.Equal("Lobby - East", lines.Single(l => l.Row == 16).Region);
        Assert.Equal("NA", lines.Single(l => l.Row == 20).ExistingWo);
    }

    // ------------------------------------------------------------------ gate rules

    [Fact]
    public void Writing_is_blocked_until_every_line_is_assigned_and_numbers_are_unique()
    {
        var lines = new List<WoLine>
        {
            Line(10, heading: true, "Lobby"), Line(11, false, "Paneling"), Line(12, false, "Base"), Line(13, false, "Vanity install"),
        };
        var wos = new List<WoSpec> { new("A-01", "Lobby"), new("A-01", "Again"), new("A-02", "") };
        var a = new Dictionary<int, string> { [11] = "A-01" };
        var v = WoSetupRules.Validate(lines, wos, a);
        Assert.False(v.CanWrite);
        Assert.Equal([12, 13], v.Unassigned);
        Assert.Equal(["A-01"], v.Duplicates);
        Assert.Equal(["A-02"], v.MissingDescriptions);

        wos = [new("A-01", "Lobby"), new("F-01", "Level 1 FP", FloorPlan: true)];
        a = new() { [11] = "A-01", [12] = "A-01", [13] = "NA" };
        v = WoSetupRules.Validate(lines, wos, a);
        Assert.True(v.CanWrite, string.Join(" ", v.Problems()));
        Assert.Empty(v.EmptyWorkOrders); // a floor-plan WO needs no lines

        a[13] = "A-09";
        Assert.Equal(["A-09"], WoSetupRules.Validate(lines, wos, a).UnknownNumbers);
    }

    [Fact]
    public void Headings_get_the_wo_only_when_every_line_under_them_shares_it()
    {
        var lines = new List<WoLine>
        {
            Line(14, true, "Lobby - East"), Line(15, true, "Concierge"), Line(16, false, "a"), Line(17, false, "b"),
            Line(18, true, "Front Desk"), Line(19, false, "c"), Line(20, false, "d"),
        };
        var a = new Dictionary<int, string> { [16] = "A-01", [17] = "A-01", [19] = "A-02", [20] = "NA" };
        var col = WoSetupRules.ColumnA(lines, a, numberHeadings: true);
        Assert.Equal("A-01", col[15]);
        Assert.False(col.ContainsKey(14)); // a region heading has no lines of its own
        Assert.False(col.ContainsKey(18)); // mixed with NA
        Assert.False(WoSetupRules.ColumnA(lines, a, numberHeadings: false).ContainsKey(15));
    }

    [Fact]
    public void Numbering_quick_fill_and_floor_plans()
    {
        Assert.Equal("A-03", WoSetupRules.Next("A", ["A-01", "A-02", "U-01"]));
        Assert.Equal("U-22", WoSetupRules.Next("U", ["U-21", "U-01"], level: 2));
        var lines = new List<WoLine> { Line(14, true, "Concierge - G100"), Line(15, false, "a") with { Section = "Concierge - G100" }, Line(16, true, "Level 2 - Amenity"), Line(17, true, "Fitness"), Line(18, false, "b") with { Section = "Fitness" } };
        var (added, a) = WoSetupRules.OnePerSection(lines, [], new Dictionary<int, string>(), "A", WoTypes.DraftAndProd);
        Assert.Equal(["A-01 Concierge - G100", "A-02 Fitness"], added.Select(w => w.Number + " " + w.Description));
        Assert.Equal("A-02", a[18]);
        Assert.Equal([2], WoSetupRules.FindLevels(lines));
        var fp = WoSetupRules.FloorPlanWos(WoSetupRules.ParseLevels("1-3, 5"), [], WoTypes.Draft);
        Assert.Equal(["F-01 Level 1 FP", "F-02 Level 2 FP", "F-03 Level 3 FP", "F-04 Level 5 FP"], fp.Select(w => w.Number + " " + w.Description));
        var renum = WoSetupRules.Renumber("A", [new("A-05", "x"), new("A-02", "y")], new Dictionary<int, string> { [20] = "A-05", [30] = "A-02" });
        Assert.Equal("A-01", renum["A-05"]);
        Assert.Equal("A-02", renum["A-02"]);
        var sorted = WoSetupRules.SortForBuilder([new("U-01", "u"), new("A-02", "a2"), new("F-01", "f", FloorPlan: true), new("A-01", "a1")]);
        Assert.Equal(["F-01", "A-01", "A-02", "U-01"], sorted.Select(w => w.Number));
    }

    // ------------------------------------------------------------------ writing

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Writes_n_wos_with_copied_formulas_table_and_totals(bool legacy)
    {
        using var dir = new TempDir("wo");
        var src = Synthetic(dir.Path, legacy, assigned: true, refError: true, templateRows: 2);
        // A-01/A-02 exist with typed hours 4.5/6 (passed through unchanged, as the panel does).
        var wos = Enumerable.Range(1, 12).Select(i => new WoSpec($"A-{i:00}", $"Room {i}", legacy ? "" : "Draft & Prod",
            AdjHours: i == 1 ? 4.5 : i == 2 ? 6 : null)).ToList();
        var plan = new WoWritePlan(wos, new Dictionary<int, string> { [16] = "A-01", [17] = "A-01", [19] = "A-02", [20] = "NA" }, "A", 14);
        var dest = Path.Combine(dir.Path, "out.xlsx");
        var report = WoWorkbookWriter.Write(src, dest, plan);

        int start = legacy ? 6 : 5;
        string b = legacy ? "A" : "B", d = legacy ? "C" : "D", e = legacy ? "D" : "E";
        Assert.Equal(12, report.BuilderRows);
        Assert.Contains($"Drafting WO Builder!{d}{start + 1}", report.RefErrorsReplaced);
        using var wb = WoWorkbook.OpenRead(dest);
        var sh = wb.Sheet("Drafting WO Builder");
        for (int i = 0; i < 12; i++)
        {
            int r = start + i;
            Assert.Equal($"A-{i + 1:00}", sh.Text(r, b));
            Assert.Equal($"SUMIF('Workbook Narrative'!$A$14:$A$350,'Drafting WO Builder'!{b}{r},'Workbook Narrative'!$AQ$14:$AQ$350)", sh.Formula(r, d));
            Assert.Equal($"{d}{r}/${e}$2", sh.Formula(r, e));
        }
        // Totals grew to cover the 12 rows (SUM(..5:..12) before).
        Assert.Equal($"SUM({d}5:{d}{start + 11})", sh.Formula(4, d));
        // Adj Eng Hours: kept on the existing rows, blank on new ones.
        string adj = legacy ? "E" : "F";
        Assert.True(sh.HasContent(start, adj));
        Assert.False(sh.HasContent(start + 5, adj));

        var w = wb.Sheet("WorkOrders");
        for (int i = 0; i < 12; i++)
        {
            int r = 2 + i, br = start + i;
            Assert.Equal($"'Drafting WO Builder'!{b}{br} & \" - \" & 'Drafting WO Builder'!{(legacy ? "B" : "C")}{br}", w.Formula(r, "B"));
            Assert.Equal("Test Project", w.Text(r, "A"));
            Assert.Equal("Open", w.Text(r, "C"));
        }
        Assert.True(w.HasContent(2, "E")); // the existing WO's cost stays
        Assert.False(w.HasContent(5, "E")); // new rows: cost and revenue left blank
        var table = WoWorkbook.Load(wb.Tables("WorkOrders").Single()).Root!;
        Assert.Equal("B1:K13", (string?)table.Attribute("ref"));

        using var doc = SpreadsheetDocument.Open(dest, false);
        Assert.True(doc.WorkbookPart!.Workbook.CalculationProperties?.FullCalculationOnLoad?.Value);
    }

    [Fact]
    public void Wos_that_move_take_their_typed_hours_and_cost_cells_along()
    {
        using var dir = new TempDir("wo");
        var src = Synthetic(dir.Path, assigned: true);
        var wos = new List<WoSpec> { new("A-00", "New first", "Draft"), new("A-01", "Concierge - G100", "Draft & Prod", AdjHours: 4.5), new("A-02", "Front Desk", "Draft & Prod", AdjHours: 6) };
        var dest = Path.Combine(dir.Path, "out.xlsx");
        WoWorkbookWriter.Write(src, dest, new WoWritePlan(wos, new Dictionary<int, string>(), "A", 14));
        using var a = WoWorkbook.OpenRead(src);
        using var o = WoWorkbook.OpenRead(dest);
        // A-01 moved from builder row 5 to 6: its Adj Eng Hours cell and its WorkOrders cost cell came with it, untouched.
        Assert.Equal(a.Sheet("Drafting WO Builder").Cell(5, "F")!.ToString(), o.Sheet("Drafting WO Builder").Cell(6, "F")!.ToString().Replace("F6", "F5"));
        Assert.False(o.Sheet("Drafting WO Builder").HasContent(5, "F"));
        Assert.True(o.Sheet("WorkOrders").HasContent(3, "E"));
        Assert.False(o.Sheet("WorkOrders").HasContent(2, "E"));
    }

    [Fact]
    public void Original_is_untouched_and_only_the_edited_parts_change()
    {
        using var dir = new TempDir("wo");
        var src = Synthetic(dir.Path);
        var before = Hash(src);
        var dest = Path.Combine(dir.Path, "out.xlsx");
        WoWorkbookWriter.Write(src, dest, new WoWritePlan([new("A-01", "Concierge - G100", "Draft & Prod")],
            new Dictionary<int, string> { [15] = "A-01", [16] = "A-01" }, "A", 14));
        Assert.Equal(before, Hash(src));
        AssertFidelity(src, dest);
    }

    private static void AssertFidelity(string original, string output)
    {
        var a = Parts(original);
        var b = Parts(output);
        var editable = EditableParts(original);
        Assert.Equal(a.Keys.OrderBy(k => k), b.Keys.OrderBy(k => k));
        foreach (var (name, bytes) in a)
            if (!editable.Contains(name)) Assert.True(bytes.AsSpan().SequenceEqual(b[name]), $"{name} changed");
        Assert.Contains(a.Keys, k => k.StartsWith("xl/media/", StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------ pricing guard

    [Fact]
    public async Task Pricing_is_never_read_and_nothing_with_dollar_goes_to_claude()
    {
        using var dir = new TempDir("wo");
        var src = Synthetic(dir.Path, assigned: true);
        var spy = new NarrativeMappingTests.SpyExcel(new ExcelService());
        var claude = new FakeClaude(_ => """{"work_orders":[{"number":"A-01","description":"Concierge","wo_type":"Draft & Prod","rows":[16,17]}],"na_rows":[19,20],"notes":[]}""");
        var host = new PanelHost(async s =>
        {
            var sug = await s.Suggest!(WoGroupingStyle.ByRoom, [], new Dictionary<int, string>(), default);
            return new WoAssignment([new("A-01", "Concierge - G100", "Draft & Prod")], sug.Assignments, true);
        });
        var (ctx, _) = Context(dir.Path, src, host);
        var res = await new WoSetupTool(spy, claude).RunAsync(ctx);
        Assert.True(res.Ok, res.Summary);

        foreach (var cols in spy.Requested)
            foreach (var c in cols)
                Assert.False(c == "J" || NarrativeLayout.ColIndex(c) >= NarrativeLayout.ColIndex("O"), $"column {c} was requested");
        // The scope line read itself skips the furnished/installed columns (Golden keeps "$100/ea" text there).
        Assert.Contains(spy.Requested, cols => cols.Contains("L") && cols.Contains("A") && !cols.Contains("H") && !cols.Contains("I"));
        Assert.DoesNotContain(spy.Returned.SelectMany(r => r.Values), v => v.Contains("987654"));
        var prompt = string.Join("\n", claude.Requests.SelectMany(r => r.Parts).OfType<Toolbox.Claude.TextPart>().Select(p => p.Text));
        Assert.DoesNotContain("$", prompt);
        Assert.Contains("WD-1000 Wall Paneling", prompt);

        // The writer's own reads: never the builder constants row, never WorkOrders cost/revenue, never narrative J/O+.
        var audit = new List<CellAccess>();
        WoWorkbookWriter.Write(src, Path.Combine(dir.Path, "audit.xlsx"),
            new WoWritePlan([new("A-01", "x", "Draft")], new Dictionary<int, string> { [16] = "A-01" }, "A", 14), audit.Add);
        Assert.NotEmpty(audit);
        Assert.DoesNotContain(audit, x => x.Sheet == "Drafting WO Builder" && x.Row == 2);
        Assert.DoesNotContain(audit, x => x.Sheet == "WorkOrders" && x.Row > 1 && x.Col is "E" or "F");
        Assert.DoesNotContain(audit, x => x.Sheet == "Workbook Narrative" && (x.Col == "J" || NarrativeLayout.ColIndex(x.Col) >= 15));
        Assert.DoesNotContain(audit, x => x.Sheet == "JobDetails" && x.Row > 1 && x.Col != "A"); // row 1 is titles only
    }

    [Fact]
    public void Suggestion_answers_are_checked()
    {
        var chunk = new List<WoLine> { Line(16, false, "a"), Line(17, false, "b"), Line(18, false, "c") };
        var known = new List<WoSpec> { new("A-01", "Existing") };
        var result = new Dictionary<int, string>();
        var notes = new List<string>();
        WoSetupPrompts.Apply("""{"work_orders":[{"number":"a-1","description":"Again","wo_type":"Draft","rows":[16,99]},{"number":"bad no","description":"x","wo_type":"Draft","rows":[17]},{"number":"A-02","description":"New $ desk","wo_type":"Draft","rows":[17]}],"na_rows":[],"notes":[]}""",
            chunk, known, result, notes);
        Assert.Equal("A-01", result[16]);           // reused, normalized
        Assert.Equal("A-02", result[17]);
        Assert.False(result.ContainsKey(99));
        Assert.Equal("Existing", known[0].Description); // an existing WO is not renamed
        Assert.DoesNotContain("$", known[1].Description);
        Assert.Contains(notes, n => n.Contains("bad no"));
        Assert.Contains(notes, n => n.Contains("1 line"));
        Assert.NotNull(PromptRegistry.Default.Get(WoSetupPrompts.PromptId, "1"));
    }

    // ------------------------------------------------------------------ the tool

    [Fact]
    public async Task Tool_saves_a_built_out_copy_and_archives_the_previous_one()
    {
        using var dir = new TempDir("wo");
        var narrDir = Path.Combine(dir.Path, "Project", "Drafting", "8 Narratives");
        Directory.CreateDirectory(narrDir);
        var src = Synthetic(narrDir);
        var before = Hash(src);
        var host = new PanelHost(s =>
        {
            Assert.All(s.Lines.Where(l => l.NeedsAssignment), l => Assert.Equal("", l.ExistingWo));
            var a = s.Lines.Where(l => l.NeedsAssignment).ToDictionary(l => l.Row, l => l.Row == 20 ? "NA" : l.Row < 18 ? "A-01" : "A-02");
            return Task.FromResult<WoAssignment?>(new WoAssignment([new("A-01", "Concierge - G100", "Draft & Prod"), new("A-02", "Front Desk", "Draft & Prod")], a, true));
        });
        var (ctx, log) = Context(dir.Path, src, host);
        var res = await new WoSetupTool().RunAsync(ctx);
        Assert.True(res.Ok, res.Summary);
        var target = Path.Combine(narrDir, Path.GetFileNameWithoutExtension(src) + " - Built Out.xlsx");
        Assert.Equal(target, res.Outputs.Single().TargetPath);
        Assert.Equal(before, Hash(src));
        using (var wb = WoWorkbook.OpenRead(target))
        {
            var n = wb.Sheet("Workbook Narrative");
            Assert.Equal("A-01", n.Text(15, "A")); // heading numbered (room style)
            Assert.Equal("A-01", n.Text(16, "A"));
            Assert.Equal("NA", n.Text(20, "A"));
            Assert.Null(n.Text(14, "A"));
        }
        AssertFidelity(src, target);

        var again = await new WoSetupTool().RunAsync(Context(dir.Path, src, host).Ctx);
        Assert.True(again.Ok);
        Assert.NotNull(again.Outputs.Single().ArchivedTo);
    }

    [Fact]
    public async Task Tool_without_the_panel_blocks_unassigned_lines_through_the_review_tables()
    {
        using var dir = new TempDir("wo");
        var src = Synthetic(dir.Path);
        var host = new TablesHost();
        var (ctx, _) = Context(dir.Path, src, host);
        var res = await new WoSetupTool().RunAsync(ctx);
        Assert.False(res.Ok);
        Assert.True(host.Rounds > 1);
        Assert.NotEmpty(host.LastFlags);
        Assert.Empty(ctx.Writer is null ? [] : Directory.GetFiles(dir.Path, "* - Built Out.xlsx", SearchOption.AllDirectories));
    }

    private sealed class TablesHost : IToolHost
    {
        public int Rounds;
        public Dictionary<int, string> LastFlags = [];
        public void Progress(string message, double? fraction = null) { }
        public Task<string> AskAsync(Question question, CancellationToken ct = default) => Task.FromResult(question.Options[0]);
        public Task<bool> ConfirmAsync(string message, CancellationToken ct = default) => Task.FromResult(true);
        public Task<ReviewResult> ReviewAsync(string gate, IReadOnlyList<ReviewTable> tables, CancellationToken ct = default)
        {
            Rounds++;
            LastFlags = tables[0].Flags;
            if (Rounds > 2) return Task.FromResult(new ReviewResult(false, tables));
            return Task.FromResult(new ReviewResult(true, tables)); // approves without assigning anything
        }
    }

    // ------------------------------------------------------------------ replaying the real assignments

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Replaying_the_real_assignment_reproduces_the_formulas(bool wacc)
    {
        if (!Have) return;
        using var dir = new TempDir("wo");
        var (assigned, unassigned) = wacc ? (WaccAssigned, Wacc) : (GoldenAssigned, Golden);
        var excel = new ExcelService();
        var map = new NarrativeReader(excel).Inspect(assigned).Map;
        var (lines, _) = WoLineReader.Read(excel, assigned, map);
        BuilderTemplate truth;
        WorkOrdersTemplate truthWo;
        using (var wb = WoWorkbook.OpenRead(assigned)) { truth = WoTemplates.ReadBuilder(wb); truthWo = WoTemplates.ReadWorkOrders(wb)!; }
        var wos = truth.Rows.Select(r => new WoSpec(r.Number, r.Description, r.Type, AdjHours: r.AdjHours)).ToList();
        var budget = WoSetupTool.ShopDrawingBudgetColumn(map);
        Assert.Equal("AQ", budget); // found by its title, not by position
        var colA = lines.Where(l => l.ExistingWo.Length > 0).ToDictionary(l => l.Row, l => l.ExistingWo);

        foreach (var (input, name) in new[] { (unassigned, "from-unassigned"), (assigned, "over-assigned") })
        {
            var dest = Path.Combine(dir.Path, name + ".xlsx");
            var report = WoWorkbookWriter.Write(input, dest, new WoWritePlan(wos, colA, map.Col(NarrativeRole.WorkOrder)!, map.DataStartRow, lines,
                ShopDrawingBudgetColumn: budget));
            Assert.Equal(wos.Count, report.BuilderRows);
            using var o = WoWorkbook.OpenRead(dest);
            using var t = WoWorkbook.OpenRead(assigned);
            var ob = WoTemplates.ReadBuilder(o);
            Assert.Equal(wos.Select(w => w.Number), ob.Rows.Select(r => r.Number));
            int brokenInOriginal = 0;
            var os = o.Sheet("Drafting WO Builder");
            var ts = t.Sheet("Drafting WO Builder");
            for (int i = 0; i < wos.Count; i++)
            {
                int tr = truth.Rows[i].Row, or = ob.Rows[i].Row;
                foreach (var f in BuilderTemplate.Computed.Where(truth.Columns.ContainsKey))
                {
                    var col = truth.Columns[f];
                    var want = ts.Formula(tr, col);
                    if (want is null || FormulaRefs.HasRefError(want)) continue;
                    if (name == "from-unassigned" && !Drafting.Contains(f))
                    {
                        Assert.False(os.HasContent(or, col), $"{col}{or} should be empty with no row to copy"); // no Material/Revenue/Install defaults
                        continue;
                    }
                    var got = os.Formula(or, col)!;
                    Assert.True(PointsAtOwnRow(got, or), $"{col}{or}: {got}");
                    if (!PointsAtOwnRow(want, tr)) { brokenInOriginal++; continue; } // a copy slip in the real file: the tool writes the right row
                    Assert.Equal(Norm(want, tr), Norm(got, or));
                }
            }
            // WorkOrders: one row per WO pointing at its builder row, same formulas as the original rows.
            var ow = WoTemplates.ReadWorkOrders(o)!;
            var oSheet = o.Sheet("WorkOrders");
            var tSheet = t.Sheet("WorkOrders");
            foreach (var tw in truthWo.Rows.Where(r => r.BuilderRow is not null && truth.Rows.Any(b => b.Row == r.BuilderRow)))
            {
                int idx = truth.Rows.ToList().FindIndex(b => b.Row == tw.BuilderRow);
                var mine = ow.Rows.Single(r => r.BuilderRow == ob.Rows[idx].Row);
                foreach (var f in new[] { WorkOrdersField.WoName, WorkOrdersField.EndDate, WorkOrdersField.Submittal, WorkOrdersField.Rework })
                {
                    if (truthWo.Col(f) is not { } col || tSheet.Formula(tw.Row, col) is not { } want || FormulaRefs.HasRefError(want)) continue;
                    Assert.Equal(NormWo(want, tw.Row, tw.BuilderRow!.Value), NormWo(oSheet.Formula(mine.Row, col)!, mine.Row, ob.Rows[idx].Row));
                }
            }
            Assert.Equal(wos.Count, ow.Rows.Count(r => r.BuilderRow is not null));
            using var od = WoWorkbook.OpenRead(dest);
            var narr = od.Sheet("Workbook Narrative");
            foreach (var (row, v) in colA) Assert.Equal(v, narr.Text(row, map.Col(NarrativeRole.WorkOrder)!)?.Trim());
            if (name == "from-unassigned") AssertFidelity(input, dest);
        }
    }

    private static readonly BuilderField[] Drafting =
        [BuilderField.EngBudget, BuilderField.BudEngHours, BuilderField.General, BuilderField.Submittal, BuilderField.Redline];

    private static bool PointsAtOwnRow(string f, int row) =>
        FormulaRefs.Refs(f).All(t => t.RowAbs || t.Row == row || (t.Sheet is not null && t.Sheet != "Drafting WO Builder"));

    private static string Norm(string f, int row) => FormulaRefs.Shift(f.Replace(" ", ""), 1000 - row);

    private static string NormWo(string f, int row, int builderRow) =>
        FormulaRefs.Rewrite(f.Replace(" ", ""), t => t.RowAbs ? t
            : string.Equals(t.Sheet, "Drafting WO Builder", StringComparison.OrdinalIgnoreCase) ? t with { Row = t.Row - builderRow + 1000 }
            : t with { Row = t.Row - row + 1000 });

    internal static WoLine Line(int row, bool heading, string desc) =>
        new(row, heading, desc, heading ? desc : "", "", "", heading ? "" : "CODE", heading ? "" : "EA", heading ? "" : "1", "", "", "");
}

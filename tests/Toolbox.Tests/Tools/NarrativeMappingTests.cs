using ClosedXML.Excel;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Documents.Excel;
using Toolbox.Tests.Core;
using Toolbox.Tools;
using Toolbox.Tools.Narrative;

namespace Toolbox.Tests.Tools;

/// <summary>Header-based narrative column mapping and its pricing guard.</summary>
public class NarrativeMappingTests
{
    private const string Wacc = @"C:\dev\Toolbox-fixtures\WACC\Drafting\8 Narratives\Waldorf Astoria Narrative.xlsx";
    private const string Aliyah = @"C:\dev\Toolbox-fixtures\Aliyah\Drafting\8 Narratives\Aliyah Narrative.xlsx";

    private const string SentinelText = "SENTINEL-PRICE";
    private const double SentinelNumber = 987654.32;
    private const string Accounting = "_(\"$\"* #,##0.00_);_(\"$\"* \\(#,##0.00\\);_(\"$\"* \"-\"??_);_(@_)";

    // ------------------------------------------------------------------ fixtures

    [Fact]
    public async Task Wacc_is_the_standard_layout_and_needs_no_gate()
    {
        if (!File.Exists(Wacc)) return;
        var ins = new NarrativeReader(new ExcelService()).Inspect(Wacc);
        Assert.True(ins.Map.IsStandard);
        Assert.Equal(NarrativeLayout.StandardColumns.OrderBy(kv => kv.Key), ins.Map.Columns.OrderBy(kv => kv.Key));
        Assert.Contains(ins.Map.Excluded, e => e.Column == "J" && e.Pricing);
        Assert.All(ins.Map.Excluded.Where(e => e.Column != "J"), e => Assert.True(NarrativeLayout.ColIndex(e.Column) >= NarrativeLayout.ColIndex("O")));
        // H ("Furnished with Tax @ Rate below") is kept: its cells carry an accounting style but hold text.
        Assert.Equal("H", ins.Map.Col(NarrativeRole.Furnished));

        using var tmp = new TempDir("narr-wacc");
        var (ctx, host, _) = Context(tmp.Path);
        var res = await NarrativeLoader.LoadAsync(ctx, new ExcelService(), Wacc);
        Assert.Empty(host.Gates);
        Assert.Equal(22, res.WorkOrders.Count);
        Assert.False(File.Exists(NarrativeLoader.MapPath(ctx)));
    }

    [Fact]
    public async Task Aliyah_is_mapped_by_title_confirmed_once_and_remembered()
    {
        if (!File.Exists(Aliyah)) return;
        var ins = new NarrativeReader(new ExcelService()).Inspect(Aliyah);
        var m = ins.Map;
        Assert.False(m.IsStandard);
        Assert.Empty(ins.Undecided);
        Assert.Equal("A", m.Col(NarrativeRole.WorkOrder));
        Assert.Equal("C", m.Col(NarrativeRole.Description));
        Assert.Equal("L", m.Col(NarrativeRole.ScopeCode));
        Assert.Equal("M", m.Col(NarrativeRole.UnitOfMeasure));
        Assert.Equal("N", m.Col(NarrativeRole.Quantity));
        Assert.Equal("H", m.Col(NarrativeRole.Furnished));
        Assert.Null(m.Col(NarrativeRole.Area));
        Assert.Contains(m.Excluded, e => e.Column == "K" && e.Pricing);   // "Contract Pricing" further down, $ cells
        Assert.Contains(m.Excluded, e => e.Column == "J" && e.Pricing);
        Assert.All(m.Excluded.Where(e => NarrativeLayout.ColIndex(e.Column) >= NarrativeLayout.ColIndex("O")), e => Assert.True(e.Pricing));
        Assert.True(m.Excluded.Count(e => NarrativeLayout.ColIndex(e.Column) >= NarrativeLayout.ColIndex("O")) >= 30);

        using var tmp = new TempDir("narr-aliyah");
        var (ctx, host, log) = Context(tmp.Path);
        var res = await NarrativeLoader.LoadAsync(ctx, new ExcelService(), Aliyah);
        Assert.Equal([NarrativeLoader.GateId], host.Gates);
        Assert.Equal(10, res.WorkOrders.Count);
        Assert.Contains(res.Warnings, w => w.Contains("no 'Area' column"));
        Assert.All(res.WorkOrders, w => Assert.NotEqual("", w.Description)); // from the WO builder sheet
        Assert.True(File.Exists(NarrativeLoader.MapPath(ctx)));

        // The gate showed the roles and the excluded list, with no pricing column offered as a role.
        var roles = host.Tables.First(t => t.Title == NarrativeLoader.RolesTitle);
        Assert.Equal("A", roles.Rows.First(r => r["Role"] == NarrativeLayout.Label(NarrativeRole.WorkOrder))["Column"]);
        var excl = host.Tables.First(t => t.Title == NarrativeLoader.ExcludedTitle);
        Assert.Contains(excl.Rows, r => r["Column"] == "K" && r["Reason"].StartsWith("pricing"));

        // Second run: same headers, the saved mapping is used without asking.
        var res2 = await NarrativeLoader.LoadAsync(ctx, new ExcelService(), Aliyah);
        Assert.Single(host.Gates);
        Assert.Contains(log.Entries, e => e == $"gate {NarrativeLoader.GateId}=saved mapping used");
        Assert.Equal(res.WorkOrders.Count, res2.WorkOrders.Count);
    }

    [Fact]
    public void Aliyah_pricing_columns_are_never_requested_or_returned()
    {
        if (!File.Exists(Aliyah)) return;
        var spy = new SpyExcel(new ExcelService());
        var reader = new NarrativeReader(spy);
        var ins = reader.Inspect(Aliyah);
        reader.Read(Aliyah, ins.Map);
        var pricing = ins.Map.Excluded.Where(e => e.Pricing).Select(e => e.Column).ToHashSet();
        Assert.All(spy.Requested, cols => Assert.Empty(cols.Where(pricing.Contains)));
        Assert.All(spy.Returned.Where(r => int.Parse(r["#"]) > ins.Map.TitleRow), row => Assert.Empty(row.Keys.Where(pricing.Contains)));
    }

    // ------------------------------------------------------------------ synthetic layouts

    [Fact]
    public void Columns_shifted_by_one_are_mapped_and_the_pricing_moves_with_them()
    {
        using var tmp = new TempDir("narr-shift");
        var path = Build(tmp.Path, shift: 1);
        var spy = new SpyExcel(new ExcelService());
        var reader = new NarrativeReader(spy);
        var ins = reader.Inspect(path);
        var m = ins.Map;
        Assert.False(m.IsStandard);
        Assert.Equal("B", m.Col(NarrativeRole.WorkOrder));
        Assert.Equal("D", m.Col(NarrativeRole.Description));
        Assert.Equal("G", m.Col(NarrativeRole.FloorPlan));
        Assert.Equal("L", m.Col(NarrativeRole.Area));
        Assert.Equal("O", m.Col(NarrativeRole.Quantity));
        Assert.Contains(m.Excluded, e => e.Column == "K" && e.Pricing);   // "Total All Bldgs" moved to K
        Assert.Null(m.Col(NarrativeRole.Installed));                     // J is never read, whatever it holds
        var res = reader.Read(path, m);
        Assert.Equal(["A-01", "A-02"], res.WorkOrders.Select(w => w.DwgNo));
        Assert.Equal("G100", res.WorkOrders[0].Lines[0].Area);
        Assert.Equal(12m, res.WorkOrders[0].Lines[0].Quantity);
        AssertNoSentinel(spy);
    }

    [Fact]
    public void Renamed_headers_are_mapped_by_meaning()
    {
        using var tmp = new TempDir("narr-rename");
        var path = Build(tmp.Path, titles: new()
        {
            ["A"] = "Drawing #", ["C"] = "Description", ["F"] = "Floor Plan Sheet", ["G"] = "Details / Sections", ["H"] = "Furnish",
            ["I"] = "Install", ["K"] = "Room", ["L"] = "Scope Codes", ["M"] = "UOM", ["N"] = "Qty",
        }, woHeaderRow: false);
        var spy = new SpyExcel(new ExcelService());
        var ins = new NarrativeReader(spy).Inspect(path);
        var m = ins.Map;
        Assert.Empty(ins.Undecided);
        Assert.Equal("A", m.Col(NarrativeRole.WorkOrder));
        Assert.Equal("C", m.Col(NarrativeRole.Description));
        Assert.Equal("K", m.Col(NarrativeRole.Area));
        Assert.Equal("N", m.Col(NarrativeRole.Quantity));
        Assert.True(m.IsStandard);
        var res = new NarrativeReader(spy).Read(path, m);
        Assert.Equal(2, res.WorkOrders.Count);
        AssertNoSentinel(spy);
    }

    [Fact]
    public void A_currency_formatted_column_in_a_text_position_is_excluded_and_never_read()
    {
        using var tmp = new TempDir("narr-currency");
        // K is titled "Area" but holds accounting-formatted numbers: a price column in disguise.
        var path = Build(tmp.Path, currencyArea: true);
        var spy = new SpyExcel(new ExcelService());
        var reader = new NarrativeReader(spy);
        var ins = reader.Inspect(path);
        Assert.Contains(ins.Map.Excluded, e => e.Column == "K" && e.Pricing && e.Reason.Contains("currency"));
        Assert.Null(ins.Map.Col(NarrativeRole.Area));
        Assert.Contains(ins.Warnings, w => w.Contains("Column K") && w.Contains("not read"));
        var res = reader.Read(path, ins.Map);
        Assert.All(res.WorkOrders.SelectMany(w => w.Lines), l => Assert.Equal("", l.Area));
        Assert.All(spy.Requested, cols => Assert.DoesNotContain("K", cols));
        AssertNoSentinel(spy);
    }

    [Fact]
    public void A_pricing_header_next_to_the_description_is_excluded()
    {
        using var tmp = new TempDir("narr-nextdesc");
        var path = Build(tmp.Path, titles: new() { ["D"] = "Unit Cost" }, priceInD: true);
        var spy = new SpyExcel(new ExcelService());
        var reader = new NarrativeReader(spy);
        var ins = reader.Inspect(path);
        Assert.Contains(ins.Map.Excluded, e => e.Column == "D" && e.Pricing);
        Assert.Equal("C", ins.Map.Col(NarrativeRole.Description));
        reader.Read(path, ins.Map);
        Assert.All(spy.Requested, cols => Assert.DoesNotContain("D", cols));
        AssertNoSentinel(spy);
    }

    [Fact]
    public void An_allowed_column_with_a_price_title_is_dropped_instead_of_read()
    {
        using var tmp = new TempDir("narr-hprice");
        var path = Build(tmp.Path, titles: new() { ["H"] = "Unit Price $" });
        var spy = new SpyExcel(new ExcelService());
        var res = new NarrativeReader(spy).Read(path);
        Assert.All(spy.Requested, cols => Assert.DoesNotContain("H", cols));
        Assert.Contains(res.Warnings, w => w.Contains("no 'Furnished' column"));
    }

    [Fact]
    public void Excluded_values_are_never_read_through_the_service()
    {
        using var tmp = new TempDir("narr-spy");
        var path = Build(tmp.Path);
        var spy = new SpyExcel(new ExcelService());
        var reader = new NarrativeReader(spy);
        var ins = reader.Inspect(path);
        reader.Read(path, ins.Map);
        Assert.NotEmpty(spy.Requested);
        AssertNoSentinel(spy);
        var pricing = ins.Map.Excluded.Where(e => e.Pricing).Select(e => e.Column).ToHashSet();
        Assert.Contains("J", pricing);
        Assert.Contains("O", pricing);
        Assert.All(spy.Requested, cols => Assert.Empty(cols.Where(pricing.Contains)));
    }

    [Fact]
    public void A_user_or_Claude_can_not_pick_a_pricing_column()
    {
        using var tmp = new TempDir("narr-apply");
        var path = Build(tmp.Path);
        var map = new NarrativeReader(new ExcelService()).Inspect(path).Map;
        var (applied, refused) = NarrativeLayout.Apply(map, new Dictionary<NarrativeRole, string?> { [NarrativeRole.Area] = "J", [NarrativeRole.Quantity] = "P" });
        Assert.Equal(2, refused.Count);
        Assert.Equal("K", applied.Col(NarrativeRole.Area));
        Assert.Throws<NarrativeLayoutException>(() => new NarrativeReader(new ExcelService()).Read(path, map with
        {
            Columns = new Dictionary<NarrativeRole, string>(map.Columns) { [NarrativeRole.Area] = "J" },
        }));
    }

    [Fact]
    public async Task Claude_sees_titles_only_and_its_pricing_pick_is_refused()
    {
        using var tmp = new TempDir("narr-claude");
        // No work order title and no WO-like numbers: the heuristics can't place the work order column.
        var path = Build(tmp.Path, woHeaderRow: false, woValues: ["Kitchen one", "Kitchen two"], titles: new() { ["C"] = "Description" });
        var ins = new NarrativeReader(new ExcelService()).Inspect(path);
        Assert.Contains(NarrativeRole.WorkOrder, ins.Undecided);

        string? prompt = null;
        var claude = new AnswerClaude(req =>
        {
            prompt = string.Concat(req.Parts.OfType<TextPart>().Select(p => p.Text));
            return """{"roles":[{"role":"work_order","column":"A"},{"role":"prod_no","column":"P"}],"notes":""}""";
        });
        var (ctx, host, log) = Context(tmp.Path);
        var res = await NarrativeLoader.LoadAsync(ctx, new ExcelService(), path, claude);
        Assert.NotNull(prompt);
        Assert.Contains("J | Total All Bldgs", prompt);
        Assert.DoesNotContain("Kitchen", prompt);           // no cell values
        Assert.DoesNotContain(SentinelText, prompt);
        Assert.DoesNotContain("987654", prompt);
        Assert.Equal(NarrativeLoader.PromptId, claude.Last!.PromptId);
        Assert.Equal("cheap", claude.Last.Tier);
        Assert.Single(host.Gates);
        Assert.Equal(["Kitchen one", "Kitchen two"], res.WorkOrders.Select(w => w.DwgNo));
        Assert.Contains(log.Entries, e => e.Contains("refused") && e.Contains("column P"));
    }

    [Fact]
    public async Task A_gate_pick_of_a_pricing_column_is_flagged_and_asked_again()
    {
        using var tmp = new TempDir("narr-gate");
        var path = Build(tmp.Path, shift: 1); // not standard: gate
        int round = 0;
        var (ctx, host, _) = Context(tmp.Path, edit: t =>
        {
            if (t.Title != NarrativeLoader.RolesTitle) return;
            round++;
            if (round == 1) t.Rows.First(r => r["Role"] == NarrativeLayout.Label(NarrativeRole.Installed))["Column"] = "K";
        });
        var res = await NarrativeLoader.LoadAsync(ctx, new ExcelService(), path);
        Assert.Equal(2, host.Gates.Count);
        Assert.Contains(host.Tables.Where(t => t.Title == NarrativeLoader.RolesTitle).Last().Flags.Values, f => f.Contains("pricing column"));
        Assert.Equal(2, res.WorkOrders.Count);
    }

    [Fact]
    public void Sheet_ranges_in_references_are_expanded()
    {
        var r = DrawingRefParser.Parse("A501 - A504");
        Assert.Equal(["A501", "A502", "A503", "A504"], r.Refs.Select(x => x.ToString()));
        Assert.Equal([false, true, true, false], r.Refs.Select(x => x.InsideRange)); // a missing sheet inside a range is not an error
        Assert.Empty(r.Unparsed);
        Assert.Equal(["ID134", "ID135", "ID136", "ID137", "3/ID136"],
            DrawingRefParser.Parse("ID134-ID137; 3/ID136").Refs.Select(x => x.ToString()).OrderBy(s => s.Contains('/')).ThenBy(s => s));
    }

    // ------------------------------------------------------------------ helpers

    private static void AssertNoSentinel(SpyExcel spy)
    {
        foreach (var row in spy.Returned.Concat(spy.TitleRows))
            foreach (var v in row.Values)
            {
                Assert.DoesNotContain(SentinelText, v);
                Assert.DoesNotContain("987654", v);
            }
    }

    /// <summary>
    /// A WACC-like narrative: title row 6, Dwg No row 13, two WOs. J and O..Q are pricing with sentinel values (numbers
    /// with an accounting format and sentinel text) on every data row. <paramref name="shift"/> inserts empty columns at A.
    /// </summary>
    private static string Build(string dir, int shift = 0, Dictionary<string, string>? titles = null, bool woHeaderRow = true,
        bool currencyArea = false, bool priceInD = false, string[]? woValues = null)
    {
        var t = new Dictionary<string, string>
        {
            ["C"] = "PROJECT", ["F"] = "Floor Plan Page", ["G"] = "Elevation, Detail, Section Plan", ["H"] = "Furnished with Tax @ Rate below",
            ["I"] = "Installed with accepted deliveries and stocking", ["J"] = "Total All Bldgs", ["K"] = "Area", ["L"] = "Edge Scope Codes",
            ["M"] = "EDGE -UNIT OF MEASURE", ["N"] = "TOTAL UNIT COUNT", ["O"] = "Unit labor Cost", ["P"] = "Install Labor", ["Q"] = "PROJECT TOTAL",
        };
        foreach (var (k, v) in titles ?? []) t[k] = v;
        string S(string col) => XLHelper.GetColumnLetterFromNumber(XLHelper.GetColumnNumberFromLetter(col) + shift);

        var path = Path.Combine(dir, $"narr-{Guid.NewGuid():N}.xlsx");
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet(NarrativeReader.NarrativeSheet);
        ws.Cell(2, S("C")).Value = "Edge Construction Specialties";
        foreach (var (c, v) in t) ws.Cell(6, S(c)).Value = v;
        if (woHeaderRow) { ws.Cell(13, S("A")).Value = "Dwg No"; ws.Cell(13, S("B")).Value = "Prod No"; }
        var wo = woValues ?? ["A-01", "A-02"];
        int row = 14;
        for (int w = 0; w < wo.Length; w++)
        {
            ws.Cell(row, S("A")).Value = wo[w]; ws.Cell(row, S("C")).Value = $"Room {w + 1}"; row++;
            for (int l = 0; l < 2; l++, row++)
            {
                ws.Cell(row, S("A")).Value = wo[w];
                ws.Cell(row, S("C")).Value = $"WD-100{l} paneling";
                ws.Cell(row, S("F")).Value = "A710";
                ws.Cell(row, S("G")).Value = "1/A730";
                ws.Cell(row, S("H")).Value = "YES";
                ws.Cell(row, S("I")).Value = "YES";
                if (currencyArea) { ws.Cell(row, S("K")).Value = SentinelNumber; ws.Cell(row, S("K")).Style.NumberFormat.Format = Accounting; }
                else ws.Cell(row, S("K")).Value = "G100";
                ws.Cell(row, S("L")).Value = "WD-1000 Wall Paneling";
                ws.Cell(row, S("M")).Value = "SF";
                ws.Cell(row, S("N")).Value = 12;
                foreach (var pc in new[] { "J", "O", "P", "Q" })
                {
                    ws.Cell(row, S(pc)).Value = SentinelNumber;
                    ws.Cell(row, S(pc)).Style.NumberFormat.Format = Accounting;
                }
                ws.Cell(row + 40, S("O")).Value = SentinelText; // text in a pricing column, far below
                if (priceInD) { ws.Cell(row, S("D")).Value = SentinelNumber; ws.Cell(row, S("D")).Style.NumberFormat.Format = Accounting; }
            }
        }
        // WACC styles whole text columns as accounting: that alone must not exclude them.
        ws.Range(14, XLHelper.GetColumnNumberFromLetter(S("L")), row, XLHelper.GetColumnNumberFromLetter(S("M"))).Style.NumberFormat.Format = Accounting;
        var b = wb.AddWorksheet(NarrativeReader.BuilderSheet);
        b.Cell("A1").Value = "Dwg No"; b.Cell("B1").Value = "Description";
        for (int w = 0; w < wo.Length; w++) { b.Cell(w + 2, 1).Value = wo[w]; b.Cell(w + 2, 2).Value = $"Room {w + 1}"; }
        wb.SaveAs(path);
        return path;
    }

    private static (ToolRunContext Ctx, GateHost Host, Scope Log) Context(string dir, Action<ReviewTable>? edit = null)
    {
        var project = new ProjectContext(Path.Combine(dir, "Project"));
        project.EnsureStandardFolders();
        var host = new GateHost(edit);
        var log = new Scope();
        var work = Path.Combine(dir, "work");
        Directory.CreateDirectory(work);
        return (new ToolRunContext
        {
            Project = project, Inputs = new Dictionary<string, string>(), Host = host, Log = log, Writer = new SafeFileWriter(), WorkFolder = work,
        }, host, log);
    }

    private sealed class GateHost(Action<ReviewTable>? edit) : IToolHost
    {
        public List<string> Gates { get; } = [];
        public List<ReviewTable> Tables { get; } = [];
        public void Progress(string message, double? fraction = null) { }
        public Task<string> AskAsync(Question question, CancellationToken ct = default) => Task.FromResult(question.Options[0]);
        public Task<ReviewResult> ReviewAsync(string gate, IReadOnlyList<ReviewTable> tables, CancellationToken ct = default)
        {
            Gates.Add(gate);
            Tables.AddRange(tables);
            foreach (var t in tables) edit?.Invoke(t);
            return Task.FromResult(new ReviewResult(true, tables));
        }
        public Task<bool> ConfirmAsync(string message, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class Scope : IRunScope
    {
        public string RunId => "test";
        public List<string> Entries { get; } = [];
        public void Input(string path) { }
        public void Output(WriteResult result) { }
        public void Gate(string gate, string decision) => Entries.Add($"gate {gate}={decision}");
        public void Warning(string message) => Entries.Add("warn " + message);
        public void Usage(string model, long inputTokens, long outputTokens, decimal costUsd) { }
        public void Complete() { }
        public void Fail(Exception ex) { }
        public void Dispose() { }
    }

    private sealed class AnswerClaude(Func<ClaudeRequest, string> answer) : IClaudeClient
    {
        public ClaudeRequest? Last { get; private set; }
        public Task<ClaudeResult> AskAsync(ClaudeRequest request, CancellationToken ct = default)
        {
            Last = request;
            return Task.FromResult(new ClaudeResult(answer(request), new ClaudeUsage("fake", 1, 1, 0m)));
        }
    }

    /// <summary>Records every request and every value handed back, through both the row reader and the layout probe.</summary>
    internal sealed class SpyExcel(ExcelService inner) : IExcelService, IExcelLayoutProbe
    {
        public List<IReadOnlyList<string>> Requested { get; } = [];
        public List<IReadOnlyDictionary<string, string>> Returned { get; } = [];
        /// <summary>Rows handed back by the title scan (titles only).</summary>
        public List<IReadOnlyDictionary<string, string>> TitleRows { get; } = [];
        public IReadOnlyList<IReadOnlyDictionary<string, string>> ReadRows(string path, string sheet, IReadOnlyList<string> allowedColumns, int firstRow = 1)
        {
            Requested.Add(allowedColumns);
            var rows = inner.ReadRows(path, sheet, allowedColumns, firstRow);
            Returned.AddRange(rows);
            return rows;
        }
        public IReadOnlyList<string> SheetNames(string path) => inner.SheetNames(path);
        public IReadOnlyList<IReadOnlyDictionary<string, string>> ReadTextRows(string path, string sheet, Func<int, bool> includeRow,
            Func<IReadOnlyDictionary<string, string>, bool>? stopAfter = null)
        {
            var rows = inner.ReadTextRows(path, sheet, includeRow, stopAfter);
            TitleRows.AddRange(rows);
            return rows;
        }
        public IReadOnlyDictionary<string, ColumnFormatStats> ColumnFormats(string path, string sheet, int fromRow, int toRow = int.MaxValue) =>
            inner.ColumnFormats(path, sheet, fromRow, toRow);
    }
}

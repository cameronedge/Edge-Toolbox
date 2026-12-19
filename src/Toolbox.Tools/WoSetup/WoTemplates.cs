using System.Text.RegularExpressions;

namespace Toolbox.Tools.WoSetup;

/// <summary>Columns of the Drafting WO Builder, found by their titles.</summary>
public enum BuilderField
{
    WoType, DwgNo, Description, EngBudget, BudEngHours, AdjEngHours, General, Submittal, Redline,
    MaterialCost, Revenue, InstallCost, InstallHours, SubmitDate, ShipDate,
}

/// <summary>Columns of the WorkOrders import sheet, found by their titles.</summary>
public enum WorkOrdersField { ProjectName, WoName, Status, WoType, Cost, Revenue, EndDate, Legacy, Submittal, Rework }

/// <summary>One existing builder row: only its WO number, description and type text are read.</summary>
/// <param name="AdjHours">The typed Adj Eng Hours number, when the cell holds one (a formula or text gives null).</param>
public sealed record BuilderRow(int Row, string Number, string Description, string Type, double? AdjHours = null);

/// <param name="ConstantsRow">The rate constants row (row 2): never read, never written.</param>
/// <param name="DataStartRow">Where WO rows start.</param>
/// <param name="Rows">Rows holding a WO number.</param>
/// <param name="LastRow">The last row holding a WO number or a formula in a builder column.</param>
public sealed record BuilderTemplate(
    string Sheet, int HeaderRow, int ConstantsRow, int? TotalsRow, int DataStartRow,
    IReadOnlyDictionary<BuilderField, string> Columns, IReadOnlyList<BuilderRow> Rows, int LastRow)
{
    public bool HasWoType => Columns.ContainsKey(BuilderField.WoType);
    /// <summary>"current" (Golden: WO Type column, dates) or "legacy" (WACC: no WO Type, shifted one left).</summary>
    public string Version => HasWoType ? "current" : "legacy";
    public string? Col(BuilderField f) => Columns.TryGetValue(f, out var c) ? c : null;

    /// <summary>Columns whose values come from pricing or rates; their values are never read.</summary>
    public static readonly IReadOnlySet<BuilderField> Computed = new HashSet<BuilderField>
    {
        BuilderField.EngBudget, BuilderField.BudEngHours, BuilderField.General, BuilderField.Submittal, BuilderField.Redline,
        BuilderField.MaterialCost, BuilderField.Revenue, BuilderField.InstallCost, BuilderField.InstallHours,
    };
}

/// <param name="BuilderRow">The builder row its formulas point at (from the Work Order Name formula), if any.</param>
public sealed record WorkOrdersRow(int Row, int? BuilderRow);

public sealed record WorkOrdersTemplate(
    string Sheet, int HeaderRow, IReadOnlyDictionary<WorkOrdersField, string> Columns,
    string? TableName, string? TableRef, int DataStartRow, IReadOnlyList<WorkOrdersRow> Rows, int LastRow)
{
    public string? Col(WorkOrdersField f) => Columns.TryGetValue(f, out var c) ? c : null;
    public static readonly IReadOnlySet<WorkOrdersField> Pricing = new HashSet<WorkOrdersField> { WorkOrdersField.Cost, WorkOrdersField.Revenue };
}

/// <summary>
/// Finds the layout of the Drafting WO Builder and WorkOrders sheets by their header titles (never by position). Only
/// text cells are decoded; the builder's rate constants row and the WorkOrders cost/revenue columns are never read.
/// </summary>
internal static partial class WoTemplates
{
    private static readonly (BuilderField Field, Regex Rx)[] BuilderTitles =
    [
        (BuilderField.WoType, new(@"^WOTYPE$")),
        (BuilderField.DwgNo, new(@"^(DWG|DRAWING)(NO|NUMBER|#)$|^WO(NO|NUMBER|#)$")),
        (BuilderField.Description, new(@"^DESCRIPTION$")),
        (BuilderField.EngBudget, new(@"^ENG(INEERING)?BUDGET$")),
        (BuilderField.BudEngHours, new(@"^BUD(GET)?ENG(INEERING)?HOURS$")),
        (BuilderField.AdjEngHours, new(@"^ADJ(USTED)?ENG(INEERING)?HOURS$")),
        (BuilderField.General, new(@"^GENERAL$")),
        (BuilderField.Submittal, new(@"^SUBMITTALS?$")),
        (BuilderField.Redline, new(@"^REDLINE")),
        (BuilderField.MaterialCost, new(@"^MATERIALCOST$")),
        (BuilderField.Revenue, new(@"^REVENUE$")),
        (BuilderField.InstallCost, new(@"^INSTALLCOST$")),
        (BuilderField.InstallHours, new(@"^INSTALLHOURS$")),
        (BuilderField.SubmitDate, new(@"^SUBMIT(TAL)?DATE$")),
        (BuilderField.ShipDate, new(@"^SHIPDATE$")),
    ];

    private static readonly (WorkOrdersField Field, Regex Rx)[] WorkOrdersTitles =
    [
        (WorkOrdersField.ProjectName, new(@"^OPPORTUNITY(PROJECT)?(NAME)?$|^PROJECTNAME$")),
        (WorkOrdersField.WoName, new(@"^WORKORDERNAME$")),
        (WorkOrdersField.Status, new(@"^WORKORDERSTATUS$")),
        (WorkOrdersField.WoType, new(@"^WORKORDERTYPE$")),
        (WorkOrdersField.Cost, new(@"^COST$")),
        (WorkOrdersField.Revenue, new(@"^REVENUE$")),
        (WorkOrdersField.EndDate, new(@"^ENDDATE$")),
        (WorkOrdersField.Legacy, new(@"^LEGACYWORKORDER")),
        (WorkOrdersField.Submittal, new(@"^SUBMITTALDRAFTING$")),
        (WorkOrdersField.Rework, new(@"^DRAFTINGREWORK$")),
    ];

    [GeneratedRegex(@"[^A-Z0-9#]")]
    private static partial Regex NonKeyRx();

    public static string Key(string? title) => NonKeyRx().Replace((title ?? "").ToUpperInvariant().Replace("/", ""), "");

    private static bool IsTextCell(System.Xml.Linq.XElement c) => (string?)c.Attribute("t") is "s" or "inlineStr" or "str";

    /// <summary>Text cells of a row (numbers are skipped without being decoded).</summary>
    private static Dictionary<string, string> TextCells(SheetXml sheet, int row)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (col, c) in sheet.Cells(row).ToList())
            if (IsTextCell(c) && sheet.Text(row, col) is { } t && t.Trim().Length > 0) d[col] = t.Trim();
        return d;
    }

    public static BuilderTemplate ReadBuilder(WoWorkbook wb, Action<CellAccess>? audit = null)
    {
        var sheet = wb.Sheet(WoWorkbook.BuilderSheet, audit: audit);
        // 1. Header row: the first of rows 1..15 naming Dwg No, Description and at least two more builder titles.
        Dictionary<BuilderField, string>? cols = null;
        int header = 0;
        foreach (var r in sheet.RowNumbers.Where(r => r <= 15))
        {
            var found = new Dictionary<BuilderField, string>();
            foreach (var (col, text) in TextCells(sheet, r))
            {
                var k = Key(text);
                foreach (var (f, rx) in BuilderTitles)
                    if (rx.IsMatch(k) && !found.ContainsKey(f)) { found[f] = col; break; }
            }
            if (found.ContainsKey(BuilderField.DwgNo) && found.ContainsKey(BuilderField.Description) && found.Count >= 4)
            {
                cols = found;
                header = r;
                break;
            }
        }
        if (cols is null)
            throw new WoSetupException($"'{WoWorkbook.BuilderSheet}' has no header row with 'Dwg No' and 'Description' titles in its first 15 rows.");
        int constants = header - 1;

        // 2. From here on: the constants row and the values of computed columns are off limits.
        var computedCols = cols.Where(kv => BuilderTemplate.Computed.Contains(kv.Key)).Select(kv => kv.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var adjCol = cols.GetValueOrDefault(BuilderField.AdjEngHours);
        sheet.Forbidden = (row, col, kind) => row == constants || (row > header && kind == "text" && computedCols.Contains(col))
                                              || (kind == "number" && !string.Equals(col, adjCol, StringComparison.OrdinalIgnoreCase));

        // 3. Totals row: SUM formulas right under the header.
        int? totals = null;
        int sumStart = 0;
        foreach (var r in new[] { header + 1, header + 2 })
        {
            foreach (var col in computedCols)
            {
                var f = sheet.Formula(r, col);
                if (f is null || !f.TrimStart().StartsWith("SUM(", StringComparison.OrdinalIgnoreCase)) continue;
                totals = r;
                var refs = FormulaRefs.Refs(f);
                if (refs.Count > 0) sumStart = refs[0].Row;
                break;
            }
            if (totals is not null) break;
        }

        // 4. WO rows and template formula rows.
        int after = totals ?? header;
        var rows = new List<BuilderRow>();
        int first = 0, last = after;
        var dwg = cols[BuilderField.DwgNo];
        foreach (var r in sheet.RowNumbers.Where(r => r > after))
        {
            var no = sheet.Text(r, dwg)?.Trim() ?? "";
            bool formulas = computedCols.Any(c => sheet.HasContent(r, c) && sheet.Cell(r, c)!.Element(SheetXml.Ns + "f") is not null);
            if (no.Length == 0 && !formulas) continue;
            if (first == 0) first = r;
            last = r;
            if (no.Length == 0) continue;
            var desc = cols.TryGetValue(BuilderField.Description, out var dc) ? sheet.Text(r, dc)?.Trim() ?? "" : "";
            var type = cols.TryGetValue(BuilderField.WoType, out var tc) ? sheet.Text(r, tc)?.Trim() ?? "" : "";
            rows.Add(new BuilderRow(r, no, desc, type, adjCol is null ? null : sheet.Number(r, adjCol)));
        }
        int dataStart = first > 0 ? first : sumStart > after ? sumStart : after + 1;
        return new BuilderTemplate(sheet.Name, header, constants, totals, dataStart, cols, rows, last);
    }

    public static WorkOrdersTemplate? ReadWorkOrders(WoWorkbook wb, Action<CellAccess>? audit = null)
    {
        if (!wb.HasSheet(WoWorkbook.WorkOrdersSheet)) return null;
        var sheet = wb.Sheet(WoWorkbook.WorkOrdersSheet, audit: audit);
        Dictionary<WorkOrdersField, string>? cols = null;
        int header = 0;
        foreach (var r in sheet.RowNumbers.Where(r => r <= 5))
        {
            var found = new Dictionary<WorkOrdersField, string>();
            foreach (var (col, text) in TextCells(sheet, r))
            {
                var k = Key(text);
                foreach (var (f, rx) in WorkOrdersTitles)
                    if (rx.IsMatch(k) && !found.ContainsKey(f)) { found[f] = col; break; }
            }
            if (found.ContainsKey(WorkOrdersField.WoName) && found.Count >= 3) { cols = found; header = r; break; }
        }
        if (cols is null) throw new WoSetupException($"'{WoWorkbook.WorkOrdersSheet}' has no header row with a 'Work Order Name' title.");
        var pricing = cols.Where(kv => WorkOrdersTemplate.Pricing.Contains(kv.Key)).Select(kv => kv.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        sheet.Forbidden = (row, col, _) => row > header && pricing.Contains(col);

        string? tableName = null, tableRef = null;
        foreach (var t in wb.Tables(WoWorkbook.WorkOrdersSheet))
        {
            var x = WoWorkbook.Load(t).Root!;
            var rf = (string?)x.Attribute("ref");
            if (rf is null) continue;
            var (_, r1) = A1.Split(rf.Split(':')[0]);
            if (r1 != header) continue;
            tableName = (string?)x.Attribute("displayName") ?? (string?)x.Attribute("name");
            tableRef = rf;
            break;
        }

        var builder = WoWorkbook.BuilderSheet;
        var rows = new List<WorkOrdersRow>();
        int dataStart = 0, last = header;
        var formulaCols = cols.Where(kv => !pricing.Contains(kv.Value)).Select(kv => kv.Value).ToList();
        foreach (var r in sheet.RowNumbers.Where(r => r > header))
        {
            int? b = null;
            bool any = false;
            foreach (var col in formulaCols)
            {
                var f = sheet.Formula(r, col);
                if (f is null) continue;
                any = true;
                var br = FormulaRefs.Refs(f).FirstOrDefault(x => string.Equals(x.Sheet, builder, StringComparison.OrdinalIgnoreCase));
                if (br.Sheet is not null && col == cols[WorkOrdersField.WoName]) b = br.Row;
                else if (br.Sheet is not null) b ??= br.Row;
            }
            if (!any) continue;
            if (dataStart == 0 && b is not null) dataStart = r;
            last = r;
            rows.Add(new WorkOrdersRow(r, b));
        }
        return new WorkOrdersTemplate(sheet.Name, header, cols, tableName, tableRef, dataStart > 0 ? dataStart : header + 1, rows, last);
    }

    /// <summary>JobDetails 'Opportunity/Project Name' of the first job row (text only; nothing else is read).</summary>
    public static string? ProjectName(WoWorkbook wb, Action<CellAccess>? audit = null)
    {
        if (!wb.HasSheet(WoWorkbook.JobDetailsSheet)) return null;
        var sheet = wb.Sheet(WoWorkbook.JobDetailsSheet, audit: audit);
        foreach (var r in sheet.RowNumbers.Where(r => r <= 5))
        {
            var col = TextCells(sheet, r).FirstOrDefault(kv => Key(kv.Value) is "OPPORTUNITYPROJECTNAME" or "PROJECTNAME").Key;
            if (col is null) continue;
            var name = sheet.Text(r + 1, col)?.Trim();
            return string.IsNullOrEmpty(name) ? null : name;
        }
        return null;
    }
}

/// <summary>The workbook can't be set up (missing sheet, unknown layout); the message says what to fix.</summary>
public sealed class WoSetupException(string message) : Exception(message);

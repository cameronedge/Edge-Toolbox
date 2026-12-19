using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Toolbox.Tools.WoSetup;

// ---------------------------------------------------------------- Adj Eng Hours extension point

/// <summary>A value for a new builder row's Adj Eng Hours cell.</summary>
public abstract record AdjHoursValue;
public sealed record AdjHoursNumber(double Hours) : AdjHoursValue;
/// <summary>A formula, e.g. "=E5" to start from Bud Eng Hours.</summary>
public sealed record AdjHoursFormula(string Formula) : AdjHoursValue;

/// <param name="Row">The builder row being written.</param>
/// <param name="BudEngHoursCell">The same row's Bud Eng Hours cell (e.g. "E5"), when the sheet has that column.</param>
/// <param name="Lines">The narrative lines assigned to the WO (no pricing).</param>
public sealed record AdjHoursContext(int Row, string? BudEngHoursCell, IReadOnlyList<WoLine> Lines);

/// <summary>
/// How Adj Eng Hours is filled for a builder row: every new WO, and an existing WO whose hours the user changed. An
/// existing WO whose hours were left as they were keeps its cell untouched. The default is <see cref="AiScopeEstimate"/>.
/// A strategy must never read pricing; Bud Eng Hours may only be referenced by formula.
/// </summary>
public interface IAdjHoursStrategy
{
    string Name { get; }
    AdjHoursValue? ValueFor(WoSpec wo, AdjHoursContext context);
}

/// <summary>The default: Adj Eng Hours stays empty for the engineer to type.</summary>
public sealed class LeaveAdjHoursBlank : IAdjHoursStrategy
{
    public static readonly LeaveAdjHoursBlank Instance = new();
    public string Name => "Leave blank";
    public AdjHoursValue? ValueFor(WoSpec wo, AdjHoursContext context) => null;
}

/// <summary>
/// The default: the hours shown in the WO list are written as typed numbers. They come from the "Estimate hours" step
/// (Claude, prompt wo-setup.estimate-hours) and whatever the user accepted, edited or cleared; an empty value leaves
/// the cell blank.
/// </summary>
public sealed class AiScopeEstimate : IAdjHoursStrategy
{
    public static readonly AiScopeEstimate Instance = new();
    public string Name => "AI scope estimate";
    public AdjHoursValue? ValueFor(WoSpec wo, AdjHoursContext context) =>
        wo.AdjHours is { } h && double.IsFinite(h) && h >= 0 ? new AdjHoursNumber(Math.Round(h, 1)) : null;
}

// ---------------------------------------------------------------- plan and report

/// <param name="WorkOrders">Builder order.</param>
/// <param name="ColumnA">Narrative row â†’ value for the work order column (WO number or NA).</param>
/// <param name="WorkOrderColumn">The narrative's work order column (A in the template).</param>
/// <param name="NarrativeDataStart">First narrative scope row (14 in the template), for the SUMIF ranges when no builder row exists to copy.</param>
/// <param name="ShopDrawingBudgetColumn">
/// The narrative column holding the shop drawing budget (titled "...Submittals and Shop Drawings..."), found by title or
/// picked by the user. Only used in the Eng Budget SUMIF when no builder row can be copied; never read.
/// </param>
public sealed record WoWritePlan(
    IReadOnlyList<WoSpec> WorkOrders,
    IReadOnlyDictionary<int, string> ColumnA,
    string WorkOrderColumn,
    int NarrativeDataStart,
    IReadOnlyList<WoLine>? Lines = null,
    IAdjHoursStrategy? AdjHours = null,
    string? ProjectName = null,
    string? ShopDrawingBudgetColumn = null);

public sealed record WoWriteReport(
    int NarrativeCells,
    int BuilderRows,
    int WorkOrdersRows,
    string BuilderVersion,
    IReadOnlyList<string> RefErrorsReplaced,
    IReadOnlyList<string> RefErrorsRemaining,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Writes the built-out narrative into a COPY of the workbook. Only these cells change: the narrative's work order
/// column for assigned rows, the Drafting WO Builder WO rows (and totals ranges when they must grow), the WorkOrders
/// rows and its table range. Every new row's formulas are copied from an existing row of the same sheet (moved like
/// Excel's R1C1 copy), or built from the column titles when no usable row exists. Pricing columns, the rate constants
/// row and WorkOrders cost/revenue are never read; cost/revenue cells only move with their own WO. The workbook is set
/// to recalculate on open, and edited formula cells carry no cached value.
/// </summary>
public static partial class WoWorkbookWriter
{
    private const int SumifLastRow = 350;

    [GeneratedRegex(@"^\s*SUM\(\s*(\$?)([A-Z]{1,3})(\$?)(\d+)\s*:\s*(\$?)([A-Z]{1,3})(\$?)(\d+)\s*\)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SumRangeRx();

    public static string BuiltOutName(string originalPath) =>
        Path.Combine(Path.GetDirectoryName(originalPath) ?? "", Path.GetFileNameWithoutExtension(originalPath) + " - Built Out" + Path.GetExtension(originalPath));

    /// <summary>Copies <paramref name="source"/> to <paramref name="destination"/> (a new work-folder file) and builds it out there.</summary>
    public static WoWriteReport Write(string source, string destination, WoWritePlan plan, Action<CellAccess>? audit = null)
    {
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write))
            input.CopyTo(output);
        using var wb = WoWorkbook.OpenEdit(destination);
        var report = Build(wb, plan, audit);
        wb.Commit();
        return report;
    }

    private static string Quote(string sheet) => "'" + sheet.Replace("'", "''") + "'";

    private static WoWriteReport Build(WoWorkbook wb, WoWritePlan plan, Action<CellAccess>? audit)
    {
        foreach (var s in new[] { WoWorkbook.NarrativeSheet, WoWorkbook.BuilderSheet })
            if (!wb.HasSheet(s)) throw new WoSetupException($"The workbook has no '{s}' sheet.");
        var warnings = new List<string>();
        var refFixed = new List<string>();
        var refLeft = new List<string>();
        var adj = plan.AdjHours ?? AiScopeEstimate.Instance;

        // ---------------- templates (read before any edit)
        var tpl = WoTemplates.ReadBuilder(wb, audit);
        var wo = WoTemplates.ReadWorkOrders(wb, audit);
        var project = plan.ProjectName ?? WoTemplates.ProjectName(wb, audit);
        var builder = wb.Sheet(WoWorkbook.BuilderSheet);
        var bName = builder.Name;

        // ---------------- narrative work order column
        var narrative = wb.Sheet(WoWorkbook.NarrativeSheet, (_, col, _) => col == "J" || A1.ColIndex(col) >= A1.ColIndex("O"), audit);
        int narrCells = 0;
        var waCol = plan.WorkOrderColumn;
        if (waCol == "J" || A1.ColIndex(waCol) >= A1.ColIndex("O")) throw new WoSetupException($"Column {waCol} is a pricing column.");
        foreach (var (row, value) in plan.ColumnA.OrderBy(kv => kv.Key))
        {
            var old = narrative.Text(row, waCol)?.Trim() ?? "";
            if (string.Equals(old, value, StringComparison.Ordinal)) continue;
            narrative.SetText(row, waCol, value, narrative.StyleOf(row, waCol));
            narrCells++;
        }

        // ---------------- Drafting WO Builder
        var wos = plan.WorkOrders;
        int start = tpl.DataStartRow, n = wos.Count, newLast = start + n - 1;
        int oldLast = Math.Max(tpl.LastRow, tpl.Rows.Count == 0 ? 0 : tpl.Rows.Max(r => r.Row));
        var fieldCols = tpl.Columns.ToDictionary(kv => kv.Value, kv => kv.Key, StringComparer.OrdinalIgnoreCase);
        var formulaFields = tpl.Columns.Keys.Where(BuilderTemplate.Computed.Contains).ToList();

        var pattern = Patterns(tpl, builder);
        var fallback = formulaFields.Where(f => !pattern.ContainsKey(f)).ToList();
        var standard = fallback.Where(f => f is BuilderField.EngBudget or BuilderField.BudEngHours or BuilderField.General or BuilderField.Submittal or BuilderField.Redline).ToList();
        var empty = fallback.Except(standard).ToList();
        if (standard.Count > 0)
            warnings.Add($"No usable '{bName}' row to copy for {string.Join(", ", standard.Select(f => Title(tpl, f)))}; the standard drafting formulas were written.");
        if (empty.Count > 0)
            warnings.Add($"{string.Join(", ", empty.Select(f => Title(tpl, f)))} left empty: no '{bName}' row to copy them from.");
        if (fallback.Contains(BuilderField.EngBudget) && plan.ShopDrawingBudgetColumn is null)
            warnings.Add("Eng Budget left empty: no shop drawing budget column was given.");

        string? BuilderFormula(BuilderField f, int r)
        {
            if (pattern.TryGetValue(f, out var p)) return FormulaRefs.Shift(p.F, r - p.Row);
            return Standard(tpl, f, r, plan);
        }

        int styleRow = tpl.Rows.FirstOrDefault()?.Row ?? start;
        var styleRowEl = builder.Row(styleRow);
        string? StyleFor(int r, string col) => builder.StyleOf(r, col) ?? builder.StyleOf(styleRow, col);

        // Typed cells of existing WOs move with their WO (copied as they are, never decoded).
        BuilderField[] carried = [BuilderField.AdjEngHours, BuilderField.SubmitDate, BuilderField.ShipDate];
        var carry = new Dictionary<string, Dictionary<string, XElement>>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in tpl.Rows)
        {
            if (carry.ContainsKey(r.Number)) { warnings.Add($"'{bName}' lists {r.Number} twice; the first row's typed values were kept."); continue; }
            var d = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in carried)
                if (tpl.Col(f) is { } c && builder.Cell(r.Row, c) is { } el && builder.HasContent(r.Row, c)) d[c] = new XElement(el);
            carry[r.Number] = d;
        }
        var oldAdj = tpl.Rows.GroupBy(r => r.Number, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().AdjHours, StringComparer.OrdinalIgnoreCase);
        var oldRowOf = tpl.Rows.GroupBy(r => r.Number, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Row, StringComparer.OrdinalIgnoreCase);

        int clearTo = Math.Max(newLast, tpl.Rows.Count == 0 ? 0 : tpl.Rows.Max(r => r.Row));
        var touch = new List<string>();
        for (int r = start; r <= Math.Max(clearTo, newLast); r++) touch.AddRange(tpl.Columns.Values.Select(c => c + r));
        if (tpl.TotalsRow is { } tr) touch.AddRange(tpl.Columns.Values.Select(c => c + tr));
        builder.UnshareGroupsTouching(touch);

        var linesByWo = (plan.Lines ?? []).Where(l => !l.IsHeading)
            .GroupBy(l => plan.ColumnA.TryGetValue(l.Row, out var a) ? a : "", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<WoLine>)g.ToList(), StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < n; i++)
        {
            var w = wos[i];
            int r = start + i;
            builder.GetOrCreateRow(r, styleRowEl);
            if (tpl.Col(BuilderField.WoType) is { } tc)
            {
                if (w.Type.Trim().Length > 0) builder.SetText(r, tc, w.Type.Trim(), StyleFor(r, tc));
                else builder.Clear(r, tc);
            }
            builder.SetText(r, tpl.Columns[BuilderField.DwgNo], w.Number.Trim(), StyleFor(r, tpl.Columns[BuilderField.DwgNo]));
            builder.SetText(r, tpl.Columns[BuilderField.Description], w.Description.Trim(), StyleFor(r, tpl.Columns[BuilderField.Description]));
            foreach (var f in formulaFields)
            {
                var col = tpl.Columns[f];
                var old = builder.Formula(r, col);
                var formula = BuilderFormula(f, r);
                if (formula is null) continue;
                if (FormulaRefs.HasRefError(old)) refFixed.Add($"{bName}!{col}{r}");
                builder.SetFormula(r, col, formula, StyleFor(r, col));
            }
            bool existed = carry.TryGetValue(w.Number.Trim(), out var cells);
            bool sameRow = existed && oldRowOf[w.Number.Trim()] == r;
            // An existing WO whose hours the user changed (or cleared) gets the new value; unchanged hours keep the cell.
            bool adjChanged = existed && !Same(w.AdjHours, oldAdj.GetValueOrDefault(w.Number.Trim()));
            foreach (var f in carried)
            {
                if (tpl.Col(f) is not { } col) continue;
                if (existed && !(f == BuilderField.AdjEngHours && adjChanged))
                {
                    if (sameRow) continue;
                    if (cells!.TryGetValue(col, out var el)) builder.PutCopy(r, col, el);
                    else builder.Clear(r, col);
                    continue;
                }
                if (f == BuilderField.AdjEngHours)
                {
                    var ctxAdj = new AdjHoursContext(r, tpl.Col(BuilderField.BudEngHours) is { } bc ? bc + r : null,
                        linesByWo.TryGetValue(w.Number.Trim(), out var ls) ? ls : []);
                    switch (adj.ValueFor(w, ctxAdj))
                    {
                        case AdjHoursNumber num: builder.SetNumber(r, col, num.Hours, StyleFor(r, col)); break;
                        case AdjHoursFormula fo: builder.SetFormula(r, col, fo.Formula, StyleFor(r, col)); break;
                        default: builder.Clear(r, col); break;
                    }
                }
                else builder.Clear(r, col);
            }
            builder.Cover(r, tpl.Columns.Values.OrderBy(A1.ColIndex).Last());
        }
        // Rows that held a WO before and are past the new list: typed values cleared, template formulas left.
        BuilderField[] typed = [BuilderField.WoType, BuilderField.DwgNo, BuilderField.Description, .. carried];
        for (int r = newLast + 1; r <= clearTo; r++)
            foreach (var f in typed)
                if (tpl.Col(f) is { } col) builder.Clear(r, col);
        for (int r = newLast + 1; r <= tpl.LastRow; r++)
            foreach (var f in formulaFields)
                if (FormulaRefs.HasRefError(builder.Formula(r, tpl.Columns[f]))) refLeft.Add($"{bName}!{tpl.Columns[f]}{r}");

        // Totals: SUM ranges must cover every WO row.
        if (tpl.TotalsRow is { } totals)
            foreach (var col in tpl.Columns.Values)
            {
                var f = builder.Formula(totals, col);
                var m = f is null ? null : SumRangeRx().Match(f);
                if (m is null || !m.Success) continue;
                int a = int.Parse(m.Groups[4].Value), b = int.Parse(m.Groups[8].Value);
                if (a <= start && b >= newLast) continue;
                int na = Math.Min(a, start), nb = Math.Max(b, newLast);
                builder.SetFormula(totals, col, $"SUM({m.Groups[1].Value}{m.Groups[2].Value}{m.Groups[3].Value}{na}:{m.Groups[5].Value}{m.Groups[6].Value}{m.Groups[7].Value}{nb})", builder.StyleOf(totals, col));
            }

        // Narrative rows beyond the SUMIF ranges would not be counted.
        int lastAssigned = plan.ColumnA.Count == 0 ? 0 : plan.ColumnA.Keys.Max();
        int sumifEnd = 0;
        foreach (var f in formulaFields)
            if (BuilderFormula(f, start) is { } t)
                foreach (var rf in FormulaRefs.Refs(t).Where(x => string.Equals(x.Sheet, narrative.Name, StringComparison.OrdinalIgnoreCase)))
                    sumifEnd = Math.Max(sumifEnd, rf.Row);
        if (sumifEnd > 0 && lastAssigned > sumifEnd)
            warnings.Add($"Narrative rows below {sumifEnd} are outside the builder's SUMIF ranges and won't be totalled (last assigned row: {lastAssigned}).");

        // ---------------- WorkOrders
        int woRows = 0;
        if (wo is not null)
        {
            woRows = WriteWorkOrders(wb, wo, tpl, wos, project, warnings, refFixed);
            wb.SaveSheet(WoWorkbook.WorkOrdersSheet);
        }
        else warnings.Add($"The workbook has no '{WoWorkbook.WorkOrdersSheet}' sheet; only the builder was filled in.");

        // ---------------- save
        wb.SaveSheet(WoWorkbook.NarrativeSheet);
        wb.SaveSheet(WoWorkbook.BuilderSheet);
        var removed = new Dictionary<uint, HashSet<string>>();
        foreach (var s in new[] { WoWorkbook.NarrativeSheet, WoWorkbook.BuilderSheet, WoWorkbook.WorkOrdersSheet })
        {
            if (!wb.HasSheet(s)) continue;
            var sh = wb.Sheet(s);
            if (sh.FormulasRemoved.Count > 0) removed[wb.SheetId(s)] = sh.FormulasRemoved;
        }
        wb.PruneCalcChain(removed);
        wb.SetFullCalcOnLoad();
        return new WoWriteReport(narrCells, n, woRows, tpl.Version, refFixed, refLeft, warnings);
    }

    private static bool Same(double? a, double? b) => a is null ? b is null : b is not null && Math.Abs(a.Value - b.Value) < 0.05;

    /// <summary>Per builder column, the first row (WO rows first) whose formula is free of #REF! and points at its own row.</summary>
    private static Dictionary<BuilderField, (string F, int Row)> Patterns(BuilderTemplate tpl, SheetXml builder)
    {
        int start = tpl.DataStartRow;
        var candidates = tpl.Rows.Select(r => r.Row).Concat(Enumerable.Range(start, Math.Max(0, tpl.LastRow - start + 1))).Distinct().ToList();
        var pattern = new Dictionary<BuilderField, (string F, int Row)>();
        foreach (var f in tpl.Columns.Keys.Where(BuilderTemplate.Computed.Contains))
        {
            var col = tpl.Columns[f];
            foreach (var p in candidates)
            {
                var text = builder.Formula(p, col);
                if (text is null || FormulaRefs.HasRefError(text)) continue;
                if (!PointsAtRow(FormulaRefs.Shift(text, 1), p + 1, builder.Name, null)) continue;
                pattern[f] = (text, p);
                break;
            }
        }
        return pattern;
    }

    /// <summary>
    /// True when the builder has an Eng Budget column but no row to copy its formula from, so the default SUMIF needs
    /// the narrative's shop drawing budget column.
    /// </summary>
    public static bool NeedsShopDrawingBudget(string path)
    {
        using var wb = WoWorkbook.OpenRead(path);
        var tpl = WoTemplates.ReadBuilder(wb);
        return tpl.Col(BuilderField.EngBudget) is not null && !Patterns(tpl, wb.Sheet(WoWorkbook.BuilderSheet)).ContainsKey(BuilderField.EngBudget);
    }

    private static string Title(BuilderTemplate tpl, BuilderField f) => f switch
    {
        BuilderField.EngBudget => "Eng Budget", BuilderField.BudEngHours => "Bud Eng Hours", BuilderField.General => "General",
        BuilderField.Submittal => "Submittal", BuilderField.Redline => "Redline/FD", BuilderField.MaterialCost => "Material Cost",
        BuilderField.Revenue => "Revenue", BuilderField.InstallCost => "Install Cost", BuilderField.InstallHours => "Install Hours",
        _ => f.ToString(),
    };

    /// <summary>True when every relative row of the formula's own-sheet (or <paramref name="sheet"/>) references is <paramref name="row"/>.</summary>
    private static bool PointsAtRow(string formula, int row, string sheet, string? ownSheetAlias)
    {
        foreach (var t in FormulaRefs.Refs(formula))
        {
            bool own = t.Sheet is null || string.Equals(t.Sheet, sheet, StringComparison.OrdinalIgnoreCase) || string.Equals(t.Sheet, ownSheetAlias, StringComparison.OrdinalIgnoreCase);
            if (own && !t.RowAbs && t.Row != row) return false;
        }
        return true;
    }

    /// <summary>
    /// The default formula for a drafting column when no row can be copied: Eng Budget = SUMIF of the shop drawing budget
    /// column, Bud Eng Hours = Eng Budget / its rate, General/Submittal/Redline = Adj Eng Hours x their rates. Material
    /// Cost, Revenue, Install Cost and Install Hours get nothing (null).
    /// </summary>
    private static string? Standard(BuilderTemplate tpl, BuilderField f, int r, WoWritePlan plan)
    {
        string B = Quote(tpl.Sheet), N = Quote(WoWorkbook.NarrativeSheet), a = plan.WorkOrderColumn;
        int s = plan.NarrativeDataStart, e = Math.Max(SumifLastRow, plan.ColumnA.Count == 0 ? 0 : plan.ColumnA.Keys.Max());
        int k = tpl.ConstantsRow;
        string? C(BuilderField x) => tpl.Col(x);
        string? Sumif(string src) => C(BuilderField.DwgNo) is { } d ? $"SUMIF({N}!${a}${s}:${a}${e},{B}!{d}{r},{N}!${src}${s}:${src}${e})" : null;
        string? Rate(BuilderField from, BuilderField own, bool divide) =>
            C(from) is { } fc && C(own) is { } oc && k >= 1 ? $"{fc}{r}{(divide ? "/" : "*")}${oc}${k}" : null;
        return f switch
        {
            BuilderField.EngBudget => plan.ShopDrawingBudgetColumn is { } sd ? Sumif(sd) : null,
            BuilderField.BudEngHours => Rate(BuilderField.EngBudget, BuilderField.BudEngHours, true),
            BuilderField.General or BuilderField.Submittal or BuilderField.Redline => Rate(BuilderField.AdjEngHours, f, false),
            _ => null,
        };
    }

    private static int WriteWorkOrders(WoWorkbook wb, WorkOrdersTemplate wo, BuilderTemplate tpl, IReadOnlyList<WoSpec> wos, string? project,
        List<string> warnings, List<string> refFixed)
    {
        var sheet = wb.Sheet(WoWorkbook.WorkOrdersSheet);
        string bName = tpl.Sheet, B = Quote(bName);
        int start = wo.DataStartRow, n = wos.Count, bStart = tpl.DataStartRow;
        var pricingCols = wo.Columns.Where(kv => WorkOrdersTemplate.Pricing.Contains(kv.Key)).Select(kv => kv.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Pattern row: the first row whose formulas point at a builder row.
        var p = wo.Rows.FirstOrDefault(r => r.BuilderRow is not null);
        WorkOrdersField[] formulaFields = [WorkOrdersField.WoName, WorkOrdersField.EndDate, WorkOrdersField.Submittal, WorkOrdersField.Rework, WorkOrdersField.Legacy];
        var patterns = new Dictionary<WorkOrdersField, (string F, int Row, int BRow)>();
        if (p is not null)
            foreach (var f in formulaFields)
            {
                if (wo.Col(f) is not { } col) continue;
                var text = sheet.Formula(p.Row, col);
                if (text is null || FormulaRefs.HasRefError(text)) continue;
                var br = FormulaRefs.Refs(text).FirstOrDefault(t => string.Equals(t.Sheet, bName, StringComparison.OrdinalIgnoreCase));
                int bRow = br.Sheet is not null ? br.Row : p.BuilderRow!.Value;
                patterns[f] = (text, p.Row, bRow);
            }
        string? Text(WorkOrdersField f) => p is not null && wo.Col(f) is { } c ? sheet.Text(p.Row, c)?.Trim() : null;
        var status = Text(WorkOrdersField.Status) is { Length: > 0 } st ? st : "Open";
        var type = Text(WorkOrdersField.WoType) is { Length: > 0 } ty ? ty : "Drafting";
        var name = project is { Length: > 0 } ? project : Text(WorkOrdersField.ProjectName);

        string? Formula(WorkOrdersField f, int w, int b)
        {
            if (patterns.TryGetValue(f, out var pt))
            {
                var moved = FormulaRefs.Rewrite(pt.F, t =>
                    string.Equals(t.Sheet, bName, StringComparison.OrdinalIgnoreCase) ? (t.RowAbs ? t : t with { Row = t.Row + b - pt.BRow })
                    : t.Sheet is null && !t.RowAbs ? t with { Row = t.Row + w - pt.Row } : t);
                if (FormulaRefs.Refs(moved).All(t => t.RowAbs
                        || (string.Equals(t.Sheet, bName, StringComparison.OrdinalIgnoreCase) ? t.Row == b : t.Sheet is not null || t.Row == w)))
                    return moved;
            }
            string? Bc(BuilderField x) => tpl.Col(x);
            return f switch
            {
                WorkOrdersField.WoName when Bc(BuilderField.DwgNo) is { } d && Bc(BuilderField.Description) is { } ds => $"{B}!{d}{b} & \" - \" & {B}!{ds}{b}",
                WorkOrdersField.EndDate when Bc(BuilderField.SubmitDate) is { } sd => $"{B}!{sd}{b}",
                WorkOrdersField.Submittal when Bc(BuilderField.Submittal) is { } sb => $"{B}!{sb}{b}",
                WorkOrdersField.Rework when Bc(BuilderField.Redline) is { } rl => $"{B}!{rl}{b}",
                _ => null,
            };
        }

        // Which WorkOrders row belonged to which WO before (through its builder row's WO number).
        var builderNo = tpl.Rows.ToDictionary(r => r.Row, r => r.Number);
        var oldRowOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in wo.Rows)
            if (r.BuilderRow is { } br && builderNo.TryGetValue(br, out var no)) oldRowOf.TryAdd(no, r.Row);

        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (wo.Col(WorkOrdersField.ProjectName) is { } pc) written.Add(pc);
        foreach (var f in new[] { WorkOrdersField.Status, WorkOrdersField.WoType }) if (wo.Col(f) is { } c) written.Add(c);
        foreach (var f in formulaFields) if (wo.Col(f) is { } c && (patterns.ContainsKey(f) || Formula(f, start, bStart) is not null)) written.Add(c);

        // The columns this tool doesn't write (cost, revenue, labor columns) move with their WO, copied untouched.
        var snapshot = new Dictionary<int, List<(string Col, XElement Cell)>>();
        foreach (var r in oldRowOf.Values.Distinct())
            snapshot[r] = sheet.Cells(r).Where(x => !written.Contains(x.Col)).Select(x => (x.Col, new XElement(x.Cell))).ToList();

        var (tc1, tc2, top, oldEnd) = TableBounds(wo);
        int lastCol = Math.Max(A1.ColIndex(tc2), wo.Columns.Values.Max(A1.ColIndex));
        var touch = new List<string>();
        int oldLastRow = Math.Max(wo.LastRow, oldEnd);
        for (int r = start; r <= Math.Max(oldLastRow, start + n - 1); r++)
            for (int c = 1; c <= lastCol; c++) touch.Add(A1.ColName(c) + r);
        sheet.UnshareGroupsTouching(touch);

        var styleRowEl = sheet.Row(p?.Row ?? start);
        int styleRow = p?.Row ?? start;
        string? StyleFor(int r, string col) => sheet.StyleOf(r, col) ?? sheet.StyleOf(styleRow, col);
        for (int i = 0; i < n; i++)
        {
            int w = start + i, b = bStart + i;
            var spec = wos[i];
            sheet.GetOrCreateRow(w, styleRowEl);
            if (wo.Col(WorkOrdersField.ProjectName) is { } pcol && name is { Length: > 0 }) sheet.SetText(w, pcol, name, StyleFor(w, pcol));
            if (wo.Col(WorkOrdersField.Status) is { } scol) sheet.SetText(w, scol, status, StyleFor(w, scol));
            if (wo.Col(WorkOrdersField.WoType) is { } tcol) sheet.SetText(w, tcol, type, StyleFor(w, tcol));
            foreach (var f in formulaFields)
            {
                if (wo.Col(f) is not { } col || !written.Contains(col)) continue;
                var formula = Formula(f, w, b);
                if (formula is null) { sheet.Clear(w, col); continue; }
                if (FormulaRefs.HasRefError(sheet.Formula(w, col))) refFixed.Add($"{sheet.Name}!{col}{w}");
                sheet.SetFormula(w, col, formula, StyleFor(w, col));
            }
            // Untouched columns: keep when the WO stays on its row, else bring its own cells (or clear a stranger's).
            bool existed = oldRowOf.TryGetValue(spec.Number.Trim(), out var oldRow);
            if (existed && oldRow == w) continue;
            var mine = existed && snapshot.TryGetValue(oldRow, out var cells) ? cells : [];
            var cols = sheet.Cells(w).Select(x => x.Col).Where(c => !written.Contains(c)).Concat(mine.Select(m => m.Col)).Distinct().ToList();
            foreach (var col in cols)
            {
                var el = mine.FirstOrDefault(m => m.Col == col).Cell;
                if (el is not null) sheet.PutCopy(w, col, el);
                else sheet.Clear(w, col);
            }
        }
        // Rows past the list (old WOs, template junk): cleared inside the table width.
        int cleared = 0;
        for (int r = start + n; r <= oldLastRow; r++)
        {
            bool priced = pricingCols.Any(c => sheet.HasContent(r, c));
            bool any = false;
            for (int c = 1; c <= lastCol; c++)
            {
                var col = A1.ColName(c);
                if (!sheet.HasContent(r, col)) continue;
                sheet.Clear(r, col);
                any = true;
            }
            if (any && priced) cleared++;
        }
        if (cleared > 0) warnings.Add($"{cleared} WorkOrders row(s) with cost/revenue were cleared because their WO is no longer in the list.");

        // Table: resize to the WO rows; calculated columns follow the written formulas.
        int end = Math.Max(top + 1, start + n - 1);
        foreach (var t in wb.Tables(WoWorkbook.WorkOrdersSheet))
        {
            var x = WoWorkbook.Load(t);
            var root = x.Root!;
            if ((string?)root.Attribute("ref") != wo.TableRef) continue;
            var newRef = $"{tc1}{top}:{tc2}{end}";
            root.SetAttributeValue("ref", newRef);
            root.Element(SheetXml.Ns + "autoFilter")?.SetAttributeValue("ref", newRef);
            int idx = A1.ColIndex(tc1);
            foreach (var tcEl in root.Element(SheetXml.Ns + "tableColumns")?.Elements(SheetXml.Ns + "tableColumn") ?? [])
            {
                var col = A1.ColName(idx++);
                var fld = wo.Columns.FirstOrDefault(kv => kv.Value == col);
                var calc = tcEl.Element(SheetXml.Ns + "calculatedColumnFormula");
                if (calc is null || fld.Value is null || !formulaFields.Contains(fld.Key) || !written.Contains(col)) continue;
                var first = Formula(fld.Key, top + 1, bStart + (top + 1 - start));
                if (first is not null) calc.Value = first;
            }
            WoWorkbook.Save(t, x);
        }
        sheet.Cover(start + n - 1, A1.ColName(lastCol));
        return n;
    }

    private static (string C1, string C2, int Top, int End) TableBounds(WorkOrdersTemplate wo)
    {
        if (wo.TableRef is { } rf && rf.Split(':') is { Length: 2 } parts)
        {
            var (c1, r1) = A1.Split(parts[0]);
            var (c2, r2) = A1.Split(parts[1]);
            return (c1, c2, r1, r2);
        }
        var cols = wo.Columns.Values.OrderBy(A1.ColIndex).ToList();
        return (cols[0], cols[^1], wo.HeaderRow, wo.LastRow);
    }
}

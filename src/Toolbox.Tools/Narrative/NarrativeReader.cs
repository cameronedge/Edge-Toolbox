using System.Globalization;
using System.Text.RegularExpressions;
using Toolbox.Documents;

namespace Toolbox.Tools.Narrative;

/// <summary>One scope line of a work order. No pricing field exists on purpose.</summary>
public sealed record NarrativeLine(
    int Row,
    string DwgNo,
    string? ProdNo,
    string Description,
    string? Section,
    string FloorPlanText,
    string ElevationText,
    IReadOnlyList<DrawingRef> FloorPlanRefs,
    IReadOnlyList<DrawingRef> ElevationRefs,
    IReadOnlyList<string> Unparsed,
    string Furnished,
    string Installed,
    string Area,
    string ScopeCode,
    string UnitOfMeasure,
    string QuantityText)
{
    public decimal? Quantity => decimal.TryParse(QuantityText, NumberStyles.Number, CultureInfo.InvariantCulture, out var q) ? q : null;
    public IEnumerable<DrawingRef> AllRefs => FloorPlanRefs.Concat(ElevationRefs);
}

/// <summary>A work order = all narrative lines with the same Dwg No (e.g. "A-04 | Concierge - G100").</summary>
public sealed record WorkOrder(
    string DwgNo,
    string Description,
    string? Region,
    int HeaderRow,
    IReadOnlyList<string> Sections,
    IReadOnlyList<NarrativeLine> Lines)
{
    /// <summary>Every distinct reference of the WO, floor plan refs first.</summary>
    public IReadOnlyList<DrawingRef> Refs =>
        Lines.SelectMany(l => l.FloorPlanRefs).Concat(Lines.SelectMany(l => l.ElevationRefs))
             .GroupBy(r => (r.Detail, r.Sheet)).Select(g => g.First()).ToList();

    public IReadOnlyList<string> Sheets => Refs.Select(r => r.Sheet).Distinct().ToList();

    public IReadOnlyList<string> Unparsed => Lines.SelectMany(l => l.Unparsed).Distinct().ToList();
}

public sealed record WoBuilderEntry(int Row, string DwgNo, string Description);

public sealed record NarrativeReadResult(
    IReadOnlyList<WorkOrder> WorkOrders,
    IReadOnlyList<WoBuilderEntry> BuilderList,
    IReadOnlyList<string> Warnings)
{
    public int RefCount => WorkOrders.Sum(w => w.Lines.Sum(l => l.FloorPlanRefs.Count + l.ElevationRefs.Count));
    public int UnparsedCount => WorkOrders.Sum(w => w.Lines.Sum(l => l.Unparsed.Count));
}

/// <summary>The narrative layout does not match what the reader expects; nothing was read past the check.</summary>
public sealed class NarrativeLayoutException(string message) : Exception(message);

/// <summary>
/// Reads the scope narrative workbook through a COLUMN MAP found from the column titles (see <see cref="NarrativeLayout"/>).
/// Standard (WACC) layout: "Workbook Narrative" A Dwg No, B Prod No, C description, F floor plan page,
/// G elevation/detail/section, H furnished, I installed, K area, L Edge scope code, M unit of measure,
/// N total unit count; J ("Total All Bldgs") and O onwards are PRICING and are never requested.
/// Other layouts are mapped by title meaning; the pricing guard (money titles, currency-formatted numbers, column J,
/// the pricing block) runs on titles and number formats before any value is read, and only mapped, non-excluded
/// columns are ever requested.
/// "Drafting WO Builder": A Dwg No, B Description.
/// </summary>
public sealed partial class NarrativeReader(IExcelService excel)
{
    public const string NarrativeSheet = "Workbook Narrative";
    public const string BuilderSheet = "Drafting WO Builder";

    /// <summary>The standard layout's columns (J and O+ are pricing and never requested).</summary>
    public static readonly IReadOnlyList<string> NarrativeColumns = ["A", "B", "C", "F", "G", "H", "I", "K", "L", "M", "N"];
    public static readonly IReadOnlyList<string> BuilderColumns = ["A", "B"];

    /// <summary>Looks at the titles and proposes a column map (nothing past the guard is read).</summary>
    public NarrativeInspection Inspect(string path)
    {
        var sheets = excel.SheetNames(path);
        var sheet = sheets.FirstOrDefault(s => s.Equals(NarrativeSheet, StringComparison.OrdinalIgnoreCase))
            ?? throw new NarrativeLayoutException(
                $"The workbook has no '{NarrativeSheet}' sheet. Pick the scope narrative workbook (8 Narratives), or rename its scope sheet to '{NarrativeSheet}'.");
        return NarrativeLayout.Inspect(excel, path, sheet);
    }

    /// <summary>Reads with the map found from the titles. Throws when a required column (Dwg No, description) can't be found.</summary>
    public NarrativeReadResult Read(string path)
    {
        var ins = Inspect(path);
        if (ins.Undecided.Count > 0) throw new NarrativeLayoutException(MissingMessage(ins.Undecided));
        var res = Read(path, ins.Map);
        return res with { Warnings = ins.Warnings.Concat(res.Warnings).ToList() };
    }

    public static string MissingMessage(IReadOnlyList<NarrativeRole> missing) =>
        "The narrative has no " + string.Join(" and no ", missing.Select(r => r switch
        {
            NarrativeRole.WorkOrder => "work order number column (titled 'Dwg No', holding numbers like A-04)",
            NarrativeRole.Description => "description column (titled 'Description' or 'PROJECT')",
            _ => $"'{NarrativeLayout.Label(r)}' column",
        })) + ". Add the title above that column in the narrative, or pick the column when the Toolbox asks.";

    /// <summary>Reads the work orders with a confirmed map. Only the map's columns are requested, and never a pricing one.</summary>
    public NarrativeReadResult Read(string path, NarrativeColumnMap map)
    {
        foreach (var r in NarrativeLayout.Required)
            if (map.Col(r) is null) throw new NarrativeLayoutException(MissingMessage([r]));
        foreach (var (role, col) in map.Columns)
            if (map.IsExcludedForPricing(col))
                throw new NarrativeLayoutException($"Column {col} is a pricing column and can't be read as '{NarrativeLayout.Label(role)}'.");

        var warnings = new List<string>();
        var sheets = excel.SheetNames(path);
        var sheet = sheets.FirstOrDefault(s => s.Equals(NarrativeSheet, StringComparison.OrdinalIgnoreCase))
            ?? throw new NarrativeLayoutException($"The workbook has no '{NarrativeSheet}' sheet.");
        foreach (var role in Enum.GetValues<NarrativeRole>().Where(r => map.Col(r) is null && r is not NarrativeRole.ProdNo))
            warnings.Add($"The narrative has no '{NarrativeLayout.Label(role)}' column; that field is left blank.");

        var cols = map.Columns.Values.Distinct().ToList();
        var rows = excel.ReadRows(path, sheet, cols, map.DataStartRow);
        var blank = map.BlankCells.ToDictionary(kv => kv.Key, kv => kv.Value.Select(x => x.ToString()).ToHashSet(), StringComparer.Ordinal);
        string V(IReadOnlyDictionary<string, string> r, NarrativeRole role) =>
            map.Col(role) is { } c && r.TryGetValue(c, out var v)
            && !(blank.TryGetValue(c, out var b) && b.Contains(r.GetValueOrDefault("#") ?? "")) ? v.Trim() : "";

        var wos = new List<WorkOrder>();
        string? region = null;
        string? currentDwg = null, woDesc = null, section = null, woRegion = null;
        int woRow = 0, placeholderRows = 0;
        var sections = new List<string>();
        var lines = new List<NarrativeLine>();

        void Flush()
        {
            if (currentDwg != null)
                wos.Add(new WorkOrder(currentDwg, woDesc ?? "", woRegion, woRow, sections.ToList(), lines.ToList()));
            sections.Clear();
            lines.Clear();
        }

        NarrativeRole[] dataRoles = [NarrativeRole.FloorPlan, NarrativeRole.Elevation, NarrativeRole.Furnished, NarrativeRole.Installed,
            NarrativeRole.Area, NarrativeRole.ScopeCode, NarrativeRole.UnitOfMeasure, NarrativeRole.Quantity];
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            var a = V(r, NarrativeRole.WorkOrder);
            var c = V(r, NarrativeRole.Description);
            bool dataEmpty = dataRoles.All(role => V(r, role).Length == 0);
            int rowNo = int.TryParse(r.GetValueOrDefault("#"), out var rn) ? rn : map.DataStartRow + i;

            // Repeated title rows (a second section header) and the Dwg No row itself are not scope.
            if (NarrativeLayout.IsWoHeader(a) || NarrativeLayout.RoleOf(V(r, NarrativeRole.FloorPlan)) == NarrativeRole.FloorPlan)
            {
                if (c.Length > 0 && NarrativeLayout.RoleOf(c) is null) region = c;
                continue;
            }
            if (NarrativeLayout.IsNoWorkOrder(a)) { placeholderRows++; continue; }

            if (a.Length == 0)
            {
                // Region heading ("Lobby - East") between WOs; anything else without a Dwg No is not WO scope.
                if (c.Length > 0 && dataEmpty && V(r, NarrativeRole.ProdNo).Length == 0) region = c;
                continue;
            }

            if (a != currentDwg)
            {
                if (wos.Any(w => w.DwgNo == a)) warnings.Add($"Row {rowNo}: Dwg No {a} appears again after other work orders; lines were merged.");
                Flush();
                currentDwg = a;
                woDesc = null;
                woRegion = region;
                woRow = rowNo;
                section = null;
                var prior = wos.FirstOrDefault(w => w.DwgNo == a);
                if (prior != null)
                {
                    wos.Remove(prior);
                    woDesc = prior.Description.Length > 0 ? prior.Description : null;
                    woRow = prior.HeaderRow;
                    woRegion = prior.Region;
                    sections.AddRange(prior.Sections);
                    lines.AddRange(prior.Lines);
                }
            }

            if (c.Length > 0 && dataEmpty)
            {
                // Only Dwg No and description filled: the WO title (first time) or a section heading inside the WO.
                if (woDesc == null) woDesc = c;
                else sections.Add(c);
                section = c;
                continue;
            }
            if (c.Length == 0 && dataEmpty) continue;

            var fpText = V(r, NarrativeRole.FloorPlan);
            var elText = V(r, NarrativeRole.Elevation);
            var fp = DrawingRefParser.Parse(fpText);
            var el = DrawingRefParser.Parse(elText);
            lines.Add(new NarrativeLine(
                rowNo, a, NullIfEmpty(V(r, NarrativeRole.ProdNo)), c, section,
                fpText, elText, fp.Refs, el.Refs, fp.Unparsed.Concat(el.Unparsed).ToList(),
                V(r, NarrativeRole.Furnished), V(r, NarrativeRole.Installed), V(r, NarrativeRole.Area),
                V(r, NarrativeRole.ScopeCode), V(r, NarrativeRole.UnitOfMeasure), V(r, NarrativeRole.Quantity)));
        }
        Flush();
        if (placeholderRows > 0)
            warnings.Add($"{placeholderRows} row(s) have no work order yet (Dwg No 'NA'); they were skipped.");

        var builder = ReadBuilder(path, sheets, warnings);

        // A WO without a title row takes its description from the WO builder sheet.
        var byNo = builder.GroupBy(b => b.DwgNo, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Description, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < wos.Count; i++)
            if (wos[i].Description.Length == 0 && byNo.TryGetValue(wos[i].DwgNo, out var bd) && bd.Length > 0)
                wos[i] = wos[i] with { Description = bd };

        foreach (var w in wos.Where(w => w.Description.Length == 0))
            warnings.Add($"{w.DwgNo}: no title row (a row with only Dwg No and description) and not in '{BuilderSheet}'.");
        foreach (var w in wos)
            foreach (var u in w.Unparsed)
                warnings.Add($"{w.DwgNo}: reference text not understood: \"{u}\"");

        CrossCheck(wos, builder, warnings);
        return new NarrativeReadResult(wos, builder, warnings);
    }

    private IReadOnlyList<WoBuilderEntry> ReadBuilder(string path, IReadOnlyList<string> sheets, List<string> warnings)
    {
        if (!sheets.Contains(BuilderSheet, StringComparer.OrdinalIgnoreCase))
        {
            warnings.Add($"Sheet '{BuilderSheet}' not found; work orders were not cross-checked.");
            return [];
        }
        var rows = excel.ReadRows(path, BuilderSheet, BuilderColumns);
        var list = new List<WoBuilderEntry>();
        bool afterHeader = false;
        foreach (var r in rows)
        {
            var a = r.TryGetValue("A", out var av) ? av.Trim() : "";
            var b = r.TryGetValue("B", out var bv) ? bv.Trim() : "";
            if (!afterHeader) { afterHeader = string.Equals(a, "Dwg No", StringComparison.OrdinalIgnoreCase); continue; }
            if (a.Length == 0) continue;
            list.Add(new WoBuilderEntry(int.TryParse(r.GetValueOrDefault("#"), out var n) ? n : 0, a, b));
        }
        if (!afterHeader) warnings.Add($"'{BuilderSheet}' has no 'Dwg No' header; work orders were not cross-checked.");
        return list;
    }

    private static void CrossCheck(IReadOnlyList<WorkOrder> wos, IReadOnlyList<WoBuilderEntry> builder, List<string> warnings)
    {
        if (builder.Count == 0) return;
        var byNo = builder.GroupBy(b => b.DwgNo, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var w in wos)
        {
            if (!byNo.TryGetValue(w.DwgNo, out var b)) { warnings.Add($"{w.DwgNo}: in the narrative but not in '{BuilderSheet}'."); continue; }
            if (Normalize(b.Description) != Normalize(w.Description))
                warnings.Add($"{w.DwgNo}: description differs: narrative \"{w.Description}\" vs WO builder \"{b.Description}\".");
        }
        var narrativeNos = new HashSet<string>(wos.Select(w => w.DwgNo), StringComparer.OrdinalIgnoreCase);
        foreach (var b in builder.Where(b => !narrativeNos.Contains(b.DwgNo)))
            warnings.Add($"{b.DwgNo}: in '{BuilderSheet}' (\"{b.Description}\") but has no narrative lines.");
    }

    /// <summary>Loose compare: letters and digits only, "AND" dropped ("Speak Easy" == "Speakeasy").</summary>
    internal static string Normalize(string s) =>
        Regex.Replace(Regex.Replace(s.ToUpperInvariant(), @"\bAND\b", ""), @"[^A-Z0-9]", "");

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;
}

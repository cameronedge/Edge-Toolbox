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
/// Reads the scope narrative workbook (WACC layout) through a COLUMN ALLOW-LIST.
/// "Workbook Narrative": A Dwg No, B Prod No, C description, F floor plan page,
/// G elevation/detail/section, H furnished, I installed, K area, L Edge scope code,
/// M unit of measure, N total unit count. Column J ("Total All Bldgs") is PRICING and is
/// never requested; D/E are not needed and are not requested either.
/// "Drafting WO Builder": A Dwg No, B Description.
/// Before using any row, the reader checks the column titles; if a requested column's title
/// looks like money (or the layout moved), it stops instead of reading on.
/// </summary>
public sealed partial class NarrativeReader(IExcelService excel)
{
    public const string NarrativeSheet = "Workbook Narrative";
    public const string BuilderSheet = "Drafting WO Builder";

    public static readonly IReadOnlyList<string> NarrativeColumns = ["A", "B", "C", "F", "G", "H", "I", "K", "L", "M", "N"];
    public static readonly IReadOnlyList<string> BuilderColumns = ["A", "B"];

    /// <summary>Expected title fragments (row above the data, WACC row 6). Checked case-insensitively.</summary>
    private static readonly (string Col, string Contains)[] ExpectedTitles =
    [
        ("F", "FLOOR PLAN"),
        ("G", "ELEVATION"),
        ("K", "AREA"),
        ("L", "SCOPE"),
        ("M", "UNIT OF MEASURE"),
        ("N", "UNIT COUNT"),
    ];

    [GeneratedRegex(@"\$|PRICE|PRICING|COST|AMOUNT|TOTAL ALL|SELL|MARGIN|BID", RegexOptions.IgnoreCase)]
    private static partial Regex MoneyTitleRx();

    public NarrativeReadResult Read(string path)
    {
        var warnings = new List<string>();
        var sheets = excel.SheetNames(path);
        if (!sheets.Contains(NarrativeSheet, StringComparer.OrdinalIgnoreCase))
            throw new NarrativeLayoutException($"Sheet '{NarrativeSheet}' not found.");

        var rows = excel.ReadRows(path, NarrativeSheet, NarrativeColumns);
        string V(IReadOnlyDictionary<string, string> r, string c) => r.TryGetValue(c, out var v) ? v.Trim() : "";

        int headerIdx = -1;
        for (int i = 0; i < rows.Count; i++)
            if (string.Equals(V(rows[i], "A"), "Dwg No", StringComparison.OrdinalIgnoreCase)) { headerIdx = i; break; }
        if (headerIdx < 0) throw new NarrativeLayoutException("No header row with 'Dwg No' in column A.");

        CheckTitles(rows, headerIdx, V);

        var wos = new List<WorkOrder>();
        string? region = null;
        string? currentDwg = null, woDesc = null, section = null, woRegion = null;
        int woRow = 0;
        var sections = new List<string>();
        var lines = new List<NarrativeLine>();

        void Flush()
        {
            if (currentDwg != null)
                wos.Add(new WorkOrder(currentDwg, woDesc ?? "", woRegion, woRow, sections.ToList(), lines.ToList()));
            sections.Clear();
            lines.Clear();
        }

        string[] dataCols = ["F", "G", "H", "I", "K", "L", "M", "N"];
        for (int i = headerIdx + 1; i < rows.Count; i++)
        {
            var r = rows[i];
            var a = V(r, "A");
            var c = V(r, "C");
            bool dataEmpty = dataCols.All(col => V(r, col).Length == 0);
            int rowNo = int.TryParse(V(r, "#"), out var rn) ? rn : i + 1;

            if (a.Length == 0)
            {
                // Region heading ("Lobby - East") between WOs; anything else without a Dwg No is not WO scope.
                if (c.Length > 0 && dataEmpty && V(r, "B").Length == 0) region = c;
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
                    woDesc = prior.Description;
                    woRow = prior.HeaderRow;
                    woRegion = prior.Region;
                    sections.AddRange(prior.Sections);
                    lines.AddRange(prior.Lines);
                }
            }

            if (c.Length > 0 && dataEmpty)
            {
                // Only A and C filled: the WO title (first time) or a section heading inside the WO.
                if (woDesc == null) woDesc = c;
                else sections.Add(c);
                section = c;
                continue;
            }
            if (c.Length == 0 && dataEmpty) continue;

            var fp = DrawingRefParser.Parse(V(r, "F"));
            var el = DrawingRefParser.Parse(V(r, "G"));
            lines.Add(new NarrativeLine(
                rowNo, a, NullIfEmpty(V(r, "B")), c, section,
                V(r, "F"), V(r, "G"), fp.Refs, el.Refs, fp.Unparsed.Concat(el.Unparsed).ToList(),
                V(r, "H"), V(r, "I"), V(r, "K"), V(r, "L"), V(r, "M"), V(r, "N")));
        }
        Flush();

        foreach (var w in wos.Where(w => w.Description.Length == 0))
            warnings.Add($"{w.DwgNo}: no title row (a row with only Dwg No and description).");
        foreach (var w in wos)
            foreach (var u in w.Unparsed)
                warnings.Add($"{w.DwgNo}: reference text not understood: \"{u}\"");

        var builder = ReadBuilder(path, sheets, warnings);
        CrossCheck(wos, builder, warnings);
        return new NarrativeReadResult(wos, builder, warnings);
    }

    private static void CheckTitles(IReadOnlyList<IReadOnlyDictionary<string, string>> rows, int headerIdx,
        Func<IReadOnlyDictionary<string, string>, string, string> v)
    {
        IReadOnlyDictionary<string, string>? titles = null;
        for (int i = headerIdx - 1; i >= 0; i--)
            if (v(rows[i], "F").Contains("FLOOR PLAN", StringComparison.OrdinalIgnoreCase)) { titles = rows[i]; break; }
        if (titles == null) throw new NarrativeLayoutException("Column title row (with 'Floor Plan Page' in F) not found above the Dwg No header.");

        foreach (var (col, contains) in ExpectedTitles)
            if (!v(titles, col).Contains(contains, StringComparison.OrdinalIgnoreCase))
                throw new NarrativeLayoutException($"Column {col} title is not '{contains}...'; the narrative layout changed, so it is not read.");
        foreach (var col in NarrativeColumns.Where(c => c is not "A" and not "B" and not "C"))
        {
            var title = v(titles, col);
            if (MoneyTitleRx().IsMatch(title))
                throw new NarrativeLayoutException($"Column {col} looks like a pricing column; the narrative is not read.");
        }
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

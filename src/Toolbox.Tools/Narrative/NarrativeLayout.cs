using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Toolbox.Documents;
using Toolbox.Documents.Excel;

namespace Toolbox.Tools.Narrative;

/// <summary>What a narrative column is used for. There is deliberately no pricing role.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<NarrativeRole>))]
public enum NarrativeRole { WorkOrder, ProdNo, Description, FloorPlan, Elevation, Furnished, Installed, Area, ScopeCode, UnitOfMeasure, Quantity }

/// <summary>A column that is never read, and why.</summary>
public sealed record ExcludedColumn(string Column, string Title, string Reason, bool Pricing);

/// <summary>Which column holds each role, where the data starts, and which columns are off limits.</summary>
public sealed record NarrativeColumnMap(
    int TitleRow,
    int DataStartRow,
    IReadOnlyDictionary<NarrativeRole, string> Columns,
    IReadOnlyDictionary<string, string> Titles,
    IReadOnlyList<ExcludedColumn> Excluded,
    string HeaderHash)
{
    public string? Col(NarrativeRole role) => Columns.TryGetValue(role, out var c) ? c : null;

    public bool IsExcludedForPricing(string col) => Excluded.Any(e => e.Pricing && e.Column.Equals(col, StringComparison.OrdinalIgnoreCase));

    /// <summary>The standard (WACC) layout: A Dwg No, (B Prod No), C description, F..N as before, J and O+ never read.</summary>
    public bool IsStandard =>
        NarrativeLayout.StandardColumns.Where(kv => kv.Key != NarrativeRole.ProdNo).All(kv => Col(kv.Key) == kv.Value)
        && Columns.All(kv => NarrativeLayout.StandardColumns[kv.Key] == kv.Value);

    public string Title(string col) => Titles.TryGetValue(col, out var t) ? t : "";

    /// <summary>Rows of stray currency-formatted numbers in readable columns: blanked by the reader, never used.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<int>> BlankCells { get; init; } = new Dictionary<string, IReadOnlyList<int>>();
}

/// <summary>The result of looking at the narrative's headers: a proposed map, plus what could not be decided.</summary>
public sealed record NarrativeInspection(NarrativeColumnMap Map, IReadOnlyList<NarrativeRole> Undecided, IReadOnlyList<string> Warnings);

/// <summary>
/// Maps narrative columns by the meaning of their titles. The pricing guard runs before any data cell is read:
/// a column is excluded when its title has money words, when it holds currency/accounting-formatted numbers,
/// when it is column J, or when it sits in the pricing block (O+ in the standard layout; right of the first money
/// title past the mapped columns otherwise). Excluded columns are never requested from the workbook.
/// </summary>
public static partial class NarrativeLayout
{
    public static readonly IReadOnlyDictionary<NarrativeRole, string> StandardColumns = new Dictionary<NarrativeRole, string>
    {
        [NarrativeRole.WorkOrder] = "A", [NarrativeRole.ProdNo] = "B", [NarrativeRole.Description] = "C",
        [NarrativeRole.FloorPlan] = "F", [NarrativeRole.Elevation] = "G", [NarrativeRole.Furnished] = "H",
        [NarrativeRole.Installed] = "I", [NarrativeRole.Area] = "K", [NarrativeRole.ScopeCode] = "L",
        [NarrativeRole.UnitOfMeasure] = "M", [NarrativeRole.Quantity] = "N",
    };

    public static readonly IReadOnlyList<NarrativeRole> Required = [NarrativeRole.WorkOrder, NarrativeRole.Description];

    public static string Label(NarrativeRole r) => r switch
    {
        NarrativeRole.WorkOrder => "Work order (Dwg No)",
        NarrativeRole.ProdNo => "Prod No",
        NarrativeRole.Description => "Description",
        NarrativeRole.FloorPlan => "Floor plan page",
        NarrativeRole.Elevation => "Elevation / detail / section",
        NarrativeRole.Furnished => "Furnished",
        NarrativeRole.Installed => "Installed",
        NarrativeRole.Area => "Area",
        NarrativeRole.ScopeCode => "Scope code",
        NarrativeRole.UnitOfMeasure => "Unit of measure",
        NarrativeRole.Quantity => "Quantity (unit count)",
        _ => r.ToString(),
    };

    public static bool TryParseLabel(string text, out NarrativeRole role)
    {
        foreach (var r in Enum.GetValues<NarrativeRole>())
            if (Label(r).Equals(text.Trim(), StringComparison.OrdinalIgnoreCase) || r.ToString().Equals(text.Trim(), StringComparison.OrdinalIgnoreCase))
            { role = r; return true; }
        role = default;
        return false;
    }

    // ---------------------------------------------------------------- title matching

    private static readonly (NarrativeRole Role, Regex Rx)[] Synonyms =
    [
        (NarrativeRole.WorkOrder, new(@"\bDWG\.?\s*(NO|#|NUM|NUMBER)(?!\w)|\bDRAWING\s*(NO|#|NUMBER)(?!\w)|^W\.?O\.?\s*(NO|#|NUMBER)?\.?$|\bWORK\s*ORDER", RegexOptions.IgnoreCase)),
        (NarrativeRole.ProdNo, new(@"\bPROD(UCTION)?\.?\s*(NO|#|NUMBER)(?!\w)", RegexOptions.IgnoreCase)),
        (NarrativeRole.ScopeCode, new(@"\bSCOPE\s*CODES?\b", RegexOptions.IgnoreCase)),
        (NarrativeRole.UnitOfMeasure, new(@"\bUNIT\s*OF\s*MEASURE|\bUOM\b|\bU/M\b", RegexOptions.IgnoreCase)),
        (NarrativeRole.Quantity, new(@"\bUNIT\s*COUNT\b|\bQTY\b|\bQUANTITY\b|^COUNT$", RegexOptions.IgnoreCase)),
        (NarrativeRole.FloorPlan, new(@"\bFLOOR\s*PLAN", RegexOptions.IgnoreCase)),
        (NarrativeRole.Elevation, new(@"\bELEVATION|\bDETAIL|\bSECTION", RegexOptions.IgnoreCase)),
        (NarrativeRole.Furnished, new(@"\bFURNISH", RegexOptions.IgnoreCase)),
        (NarrativeRole.Installed, new(@"\bINSTALL", RegexOptions.IgnoreCase)),
        (NarrativeRole.Area, new(@"^AREAS?\b|\bAREA$|^ROOMS?\b|^LOCATION", RegexOptions.IgnoreCase)),
        (NarrativeRole.Description, new(@"\bDESCRIPTION\b|^PROJECT$|^ITEMS?$|\bSCOPE\s*OF\s*WORK\b|^SCOPE$", RegexOptions.IgnoreCase)),
    ];

    /// <summary>Money words. A title with any of them is pricing, apart from the two allowed F/I and unit-count titles.</summary>
    [GeneratedRegex(@"\$|\bCOSTS?\b|\bPRICES?\b|\bPRICING\b|\bTOTALS?\b|\bLABOU?R\b|\bPROFIT|\bOVERHEAD|\bCONTINGENC|\bALLOWANCES?\b|\bESCALATION|\bCOGS\b|\bSUPPLY\b|\bMATERIAL\s*COST|\bGL\s*CODE|\bTAX\b|\bRATES?\b|\bSUBTOTAL|\bDESIGN\s*ASSIST|\bSTORAGE\b|\bPAYROLL|\bSUPERVISION|\bAMOUNT|\bSELL|\bMARGIN|\bBID\b|\bMARK\s*-?\s*UP|\bFEES?\b|\bDOLLARS?\b|\bBUDGET", RegexOptions.IgnoreCase)]
    private static partial Regex MoneyRx();

    /// <summary>Money words that a known non-pricing title is allowed to carry ("TOTAL UNIT COUNT", "Furnished with Tax @ Rate below").</summary>
    [GeneratedRegex(@"^TOTAL\s+UNIT\s+COUNT$|^FURNISHED\s+WITH\s+TAX\s*@?\s*RATE\s+BELOW$", RegexOptions.IgnoreCase)]
    private static partial Regex AllowedMoneyTitleRx();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpaceRx();

    /// <summary>A work order number such as A-04, F-01, U-12, AB-101A.</summary>
    [GeneratedRegex(@"^[A-Z]{1,3}-?\d{1,3}[A-Z]?$", RegexOptions.IgnoreCase)]
    public static partial Regex WoIdRx();

    public static string Clean(string? title) => SpaceRx().Replace(title ?? "", " ").Trim();

    public static bool IsMoneyTitle(string title)
    {
        var t = Clean(title);
        return t.Length > 0 && MoneyRx().IsMatch(t) && !AllowedMoneyTitleRx().IsMatch(t);
    }

    public static NarrativeRole? RoleOf(string title)
    {
        var t = Clean(title);
        if (t.Length == 0) return null;
        foreach (var (role, rx) in Synonyms)
            if (rx.IsMatch(t)) return role;
        return null;
    }

    public static bool IsWoHeader(string text) => RoleOf(text) == NarrativeRole.WorkOrder;

    /// <summary>Placeholders in the work order column that mean "no work order yet".</summary>
    public static bool IsNoWorkOrder(string text) =>
        Clean(text).ToUpperInvariant() is "NA" or "N/A" or "N.A." or "TBD" or "-" or "--" or "NONE" or "X";

    // ---------------------------------------------------------------- inspection

    private const int MaxTitleScanRows = 40;

    private static readonly IReadOnlyDictionary<string, List<string>> NoExtra = new Dictionary<string, List<string>>();

    /// <summary>
    /// Looks at the narrative sheet's headers and proposes a column map. Order: title texts and number formats first
    /// (no values), the pricing guard, then values of non-excluded columns only (to find the Dwg No row or the work
    /// order column by its numbers).
    /// </summary>
    public static NarrativeInspection Inspect(IExcelService excel, string path, string sheet)
    {
        var warnings = new List<string>();
        if (excel is not IExcelLayoutProbe probe) return InspectWithoutProbe(excel, path, sheet);

        // 1. Title row: the first row (within the first 40) that names three or more roles. Rows below are not decoded.
        var head = probe.ReadTextRows(path, sheet, r => r <= MaxTitleScanRows, row => ScoreTitles(row) >= 3);
        var titleRowCells = head.LastOrDefault(r => ScoreTitles(r) >= 3)
            ?? throw new NarrativeLayoutException(
                $"No column title row was found in the first {MaxTitleScanRows} rows of '{sheet}' (a row with titles such as 'Floor Plan Page', 'Edge Scope Code', 'Unit of Measure'). " +
                "Check that this is the scope narrative workbook and that its column titles are in place.");
        int titleRow = int.Parse(titleRowCells[ExcelService.RowKey]);
        var titles = titleRowCells.Where(kv => kv.Key != ExcelService.RowKey).ToDictionary(kv => kv.Key, kv => Clean(kv.Value), StringComparer.Ordinal);

        // 2. Number formats of everything below the title row (types and styles only).
        var formats = probe.ColumnFormats(path, sheet, titleRow + 1);

        // 3. Title-based roles, then the pricing guard.
        var extraTitles = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var (roles, excluded) = Classify(titles, extraTitles, formats, warnings);

        // 4. Repeated title rows further down (a second section header): their titles join the guard. Found through the
        //    floor plan column only, which has already passed the guard.
        if (roles.TryGetValue(NarrativeRole.FloorPlan, out var fpCol))
        {
            var fp = excel.ReadRows(path, sheet, [fpCol], titleRow + 1);
            var repeat = fp.Where(r => RoleOf(r.GetValueOrDefault(fpCol) ?? "") == NarrativeRole.FloorPlan)
                           .Select(r => int.Parse(r[ExcelService.RowKey])).ToHashSet();
            if (repeat.Count > 0)
            {
                foreach (var r in probe.ReadTextRows(path, sheet, repeat.Contains))
                    foreach (var (col, text) in r.Where(kv => kv.Key != ExcelService.RowKey))
                        (extraTitles.TryGetValue(col, out var l) ? l : extraTitles[col] = []).Add(Clean(text));
                (roles, excluded) = Classify(titles, extraTitles, formats, warnings);
            }
        }

        // 5. The Dwg No row (WACC row 13) below the titles, or else the work order column by its numbers.
        int dataStart = titleRow + 1;
        var readable = ReadableColumns(titles, formats, excluded, roles);
        var values = excel.ReadRows(path, sheet, readable, titleRow + 1);
        var woRow = values.Take(30).FirstOrDefault(r => readable.Any(c => IsWoHeader(r.GetValueOrDefault(c) ?? "")));
        if (woRow != null)
        {
            dataStart = int.Parse(woRow[ExcelService.RowKey]) + 1;
            foreach (var c in readable)
            {
                var t = Clean(woRow.GetValueOrDefault(c));
                var role = RoleOf(t);
                if (role is NarrativeRole.WorkOrder or NarrativeRole.ProdNo && !roles.ContainsKey(role.Value) && !roles.ContainsValue(c))
                {
                    roles[role.Value] = c;
                    titles[c] = titles.TryGetValue(c, out var old) && old.Length > 0 ? old + " / " + t : t;
                }
            }
        }
        if (!roles.ContainsKey(NarrativeRole.WorkOrder))
        {
            var descIdx = roles.TryGetValue(NarrativeRole.Description, out var d) ? ColIndex(d) : 4;
            var best = readable.Where(c => ColIndex(c) <= descIdx && !roles.ContainsValue(c))
                .Select(c => (Col: c, Hits: values.Count(r => WoIdRx().IsMatch((r.GetValueOrDefault(c) ?? "").Trim()))))
                .Where(x => x.Hits >= 2).OrderByDescending(x => x.Hits).ThenBy(x => ColIndex(x.Col)).FirstOrDefault();
            if (best.Col != null)
            {
                roles[NarrativeRole.WorkOrder] = best.Col;
                warnings.Add($"The work order column has no 'Dwg No' title; column {best.Col} was picked because it holds work order numbers ({best.Hits} rows).");
            }
        }

        // No description title: the column between the work order and the floor plan columns that holds the most text.
        if (!roles.ContainsKey(NarrativeRole.Description) && roles.TryGetValue(NarrativeRole.WorkOrder, out var woCol))
        {
            int lo = ColIndex(woCol), hi = roles.TryGetValue(NarrativeRole.FloorPlan, out var fpc) ? ColIndex(fpc) : int.MaxValue;
            var best = formats.Values.Where(f => ColIndex(f.Column) > lo && ColIndex(f.Column) < hi && f.Text > 0
                                                 && !roles.ContainsValue(f.Column) && excluded.All(e => e.Column != f.Column))
                              .OrderByDescending(f => f.Text).ThenBy(f => ColIndex(f.Column)).FirstOrDefault();
            if (best != null)
            {
                roles[NarrativeRole.Description] = best.Column;
                warnings.Add($"The description column has no title; column {best.Column} was picked because it holds the most text.");
            }
        }

        // Standard layout: O and beyond are pricing by position too.
        var map = Build(titleRow, dataStart, roles, titles, extraTitles, excluded) with
        {
            BlankCells = formats.Values.Where(f => f.CurrencyRows.Count > 0 && excluded.All(e => e.Column != f.Column))
                                .ToDictionary(f => f.Column, f => f.CurrencyRows, StringComparer.Ordinal),
        };
        if (map.IsStandard)
            map = map with { Excluded = WithStandardBlock(map.Excluded, titles) };

        var undecided = Required.Where(r => !roles.ContainsKey(r)).ToList();
        return new NarrativeInspection(map, undecided, warnings.Distinct().ToList());
    }

    /// <summary>For excel services that can't look at titles alone (test fakes): the standard columns only, titles checked.</summary>
    private static NarrativeInspection InspectWithoutProbe(IExcelService excel, string path, string sheet)
    {
        var cols = StandardColumns.Values.ToList();
        var rows = excel.ReadRows(path, sheet, cols);
        var titleRow = rows.FirstOrDefault(r => ScoreTitles(r) >= 3)
            ?? throw new NarrativeLayoutException($"No column title row was found in '{sheet}'.");
        var titles = cols.ToDictionary(c => c, c => Clean(titleRow.GetValueOrDefault(c)), StringComparer.Ordinal);
        var warnings = new List<string>();
        var (roles, excluded) = Classify(titles, NoExtra, new Dictionary<string, ColumnFormatStats>(), warnings);
        int tr = int.Parse(titleRow[ExcelService.RowKey]);
        var wo = rows.FirstOrDefault(r => int.Parse(r[ExcelService.RowKey]) > tr && IsWoHeader(r.GetValueOrDefault("A") ?? ""));
        int dataStart = wo != null ? int.Parse(wo[ExcelService.RowKey]) + 1 : tr + 1;
        if (wo != null)
        {
            if (!roles.ContainsKey(NarrativeRole.WorkOrder)) roles[NarrativeRole.WorkOrder] = "A";
            if (!roles.ContainsKey(NarrativeRole.ProdNo) && RoleOf(wo.GetValueOrDefault("B") ?? "") == NarrativeRole.ProdNo) roles[NarrativeRole.ProdNo] = "B";
        }
        var map = Build(tr, dataStart, roles, titles, NoExtra, excluded);
        map = map with { Excluded = WithStandardBlock(map.Excluded, titles) };
        return new NarrativeInspection(map, Required.Where(r => !roles.ContainsKey(r)).ToList(), warnings);
    }

    private static int ScoreTitles(IReadOnlyDictionary<string, string> row) =>
        row.Where(kv => kv.Key != ExcelService.RowKey).Select(kv => RoleOf(kv.Value))
           .Where(r => r is not null and not NarrativeRole.Description).Distinct().Count();

    /// <summary>Roles from titles (first claim wins, left to right) and the pricing guard over titles and formats.</summary>
    private static (Dictionary<NarrativeRole, string> Roles, List<ExcludedColumn> Excluded) Classify(
        IReadOnlyDictionary<string, string> titles, IReadOnlyDictionary<string, List<string>> extraTitles,
        IReadOnlyDictionary<string, ColumnFormatStats> formats, List<string> warnings)
    {
        var excluded = new List<ExcludedColumn>();
        var allCols = titles.Keys.Concat(extraTitles.Keys).Concat(formats.Keys).Distinct().OrderBy(ColIndex).ToList();

        foreach (var col in allCols)
        {
            var title = titles.GetValueOrDefault(col) ?? "";
            var others = extraTitles.TryGetValue(col, out var l) ? l : [];
            var money = new[] { title }.Concat(others).FirstOrDefault(IsMoneyTitle);
            if (col == "J") excluded.Add(new(col, title, "column J is pricing in the narrative template", true));
            else if (money != null) excluded.Add(new(col, title, $"pricing title \"{money}\"", true));
            else if (formats.TryGetValue(col, out var f) && IsCurrencyColumn(f))
                excluded.Add(new(col, title, $"holds currency/accounting-formatted numbers ({f.NumericCurrency} of {f.NonEmpty} cells)", true));
        }

        // Pricing block: from the first two neighbouring money-titled columns (J aside) to the end of the sheet.
        var moneyIdx = titles.Where(kv => kv.Key != "J" && IsMoneyTitle(kv.Value)).Select(kv => ColIndex(kv.Key)).ToHashSet();
        int blockStart = moneyIdx.Where(i => moneyIdx.Contains(i + 1)).DefaultIfEmpty(int.MaxValue).Min();
        foreach (var col in allCols.Where(c => ColIndex(c) > blockStart && excluded.All(e => e.Column != c)))
            excluded.Add(new(col, titles.GetValueOrDefault(col) ?? "", "in the pricing block (right of the first pricing columns)", true));

        var roles = new Dictionary<NarrativeRole, string>();
        foreach (var col in titles.Keys.OrderBy(ColIndex))
        {
            if (excluded.Any(e => e.Column == col)) continue;
            var role = RoleOf(titles[col]);
            if (role is null) continue;
            if (roles.TryGetValue(role.Value, out var first))
            {
                warnings.Add($"Columns {first} and {col} both look like '{Label(role.Value)}'; {first} is used.");
                continue;
            }
            roles[role.Value] = col;
        }

        // Excluded columns whose titles name a needed role get a plain warning (once).
        foreach (var e in excluded.Where(e => ColIndex(e.Column) < blockStart && RoleOf(e.Title) is { } r && r != NarrativeRole.Description && !roles.ContainsKey(r)))
        {
            var msg = $"Column {e.Column} (\"{e.Title}\") looks like '{Label(RoleOf(e.Title)!.Value)}' but is not read: {e.Reason}.";
            if (!warnings.Contains(msg)) warnings.Add(msg);
        }
        return (roles, excluded);
    }

    /// <summary>
    /// A pricing column by format: at least a quarter of its filled cells are currency/accounting-formatted numbers.
    /// (Narratives format whole text columns as accounting, and a stray number can sit in a text column; those cells
    /// are blanked instead, see <see cref="NarrativeColumnMap.BlankCells"/>.)
    /// </summary>
    public static bool IsCurrencyColumn(ColumnFormatStats f) => f.NumericCurrency > 0 && f.NumericCurrency * 4 >= f.NonEmpty;

    private static List<ExcludedColumn> WithStandardBlock(IReadOnlyList<ExcludedColumn> excluded, IReadOnlyDictionary<string, string> titles)
    {
        var list = excluded.ToList();
        foreach (var col in titles.Keys.Where(c => ColIndex(c) >= ColIndex("O") && list.All(e => e.Column != c)))
            list.Add(new(col, titles[col], "column O and beyond are pricing in the standard narrative", true));
        return list.OrderBy(e => ColIndex(e.Column)).ToList();
    }

    /// <summary>Columns that may be read for values: titled or holding something, not excluded, up to the last mapped column.</summary>
    private static List<string> ReadableColumns(IReadOnlyDictionary<string, string> titles, IReadOnlyDictionary<string, ColumnFormatStats> formats,
        IReadOnlyList<ExcludedColumn> excluded, IReadOnlyDictionary<NarrativeRole, string> roles)
    {
        int last = Math.Max(roles.Count == 0 ? 0 : roles.Values.Max(ColIndex), ColIndex("C"));
        var cols = titles.Keys.Concat(formats.Keys).Concat(["A", "B", "C"]).Distinct()
            .Where(c => ColIndex(c) <= last && excluded.All(e => e.Column != c)).OrderBy(ColIndex).ToList();
        return cols;
    }

    private static NarrativeColumnMap Build(int titleRow, int dataStart, IReadOnlyDictionary<NarrativeRole, string> roles,
        IReadOnlyDictionary<string, string> titles, IReadOnlyDictionary<string, List<string>> extraTitles, IReadOnlyList<ExcludedColumn> excluded) =>
        new(titleRow, dataStart, new Dictionary<NarrativeRole, string>(roles), new Dictionary<string, string>(titles, StringComparer.Ordinal),
            excluded.OrderBy(e => ColIndex(e.Column)).ToList(), Hash(titles, extraTitles));

    /// <summary>Hash of every title (title row, Dwg No row, repeated title rows): a saved mapping is reused only while it matches.</summary>
    public static string Hash(IReadOnlyDictionary<string, string> titles, IReadOnlyDictionary<string, List<string>>? extraTitles = null)
    {
        var sb = new StringBuilder();
        foreach (var (c, t) in titles.OrderBy(kv => ColIndex(kv.Key))) sb.Append(c).Append('=').Append(t.ToUpperInvariant()).Append('|');
        foreach (var (c, l) in (extraTitles ?? NoExtra).OrderBy(kv => ColIndex(kv.Key))) sb.Append(c).Append("+=").Append(string.Join(";", l).ToUpperInvariant()).Append('|');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..16];
    }

    public static int ColIndex(string col) => col.ToUpperInvariant().Aggregate(0, (n, ch) => n * 26 + (ch - 'A' + 1));

    /// <summary>
    /// Applies role → column choices (user edits, a saved map or Claude's answer) on top of a map. A pricing-excluded
    /// column is never accepted; the returned messages say which choices were refused.
    /// </summary>
    public static (NarrativeColumnMap Map, List<string> Refused) Apply(NarrativeColumnMap map, IReadOnlyDictionary<NarrativeRole, string?> choices)
    {
        var cols = new Dictionary<NarrativeRole, string>(map.Columns);
        var refused = new List<string>();
        foreach (var (role, raw) in choices)
        {
            var col = (raw ?? "").Trim().ToUpperInvariant();
            if (col.Length == 0) { cols.Remove(role); continue; }
            if (col.Length > 3 || !col.All(ch => ch is >= 'A' and <= 'Z')) { refused.Add($"{Label(role)}: '{raw}' is not a column letter."); continue; }
            if (map.IsExcludedForPricing(col)) { refused.Add($"{Label(role)}: column {col} is a pricing column and can't be used."); continue; }
            var clash = cols.FirstOrDefault(kv => kv.Key != role && kv.Value == col);
            if (clash.Value != null) { refused.Add($"{Label(role)}: column {col} is already used for {Label(clash.Key)}."); continue; }
            cols[role] = col;
        }
        return (map with { Columns = cols }, refused);
    }
}

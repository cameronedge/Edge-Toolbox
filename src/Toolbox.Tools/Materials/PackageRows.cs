using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Documents.Cad;
using Toolbox.Documents.Excel;

namespace Toolbox.Tools.Materials;

public enum PackageKind { Material, Hardware }

/// <summary>
/// One row of the materials list as the pipeline carries it. Qty and MatlNo are the user's own columns:
/// never filled by the tool, only carried over from an existing workbook so a revision keeps them.
/// </summary>
public sealed record PackageRow(PackageKind Kind, string Tag, string Desc, string Um = "", string Qty = "", string MatlNo = "")
{
    public List<string> Flags { get; init; } = [];

    public string Key => $"{Kind}|{Tag.Trim().ToUpperInvariant()}";

    /// <summary>What the entry DWG shows; a change here means the entry is rebuilt.</summary>
    public bool SameEntryAs(PackageRow o) =>
        Kind == o.Kind && Norm(Desc) == Norm(o.Desc) && Norm(Um) == Norm(o.Um) && Norm(MatlNo) == Norm(o.MatlNo);

    private static string Norm(string? s) => Regex.Replace(s ?? "", @"\s+", " ").Trim().ToUpperInvariant();

    public ScheduleEntryRow ToEntryRow() => Kind == PackageKind.Material
        ? new ScheduleEntryRow(Tag.Trim(), Desc.Trim())
        : new ScheduleEntryRow(Tag.Trim(), Desc.Trim(), Um.Trim(), string.IsNullOrWhiteSpace(MatlNo) ? null : MatlNo.Trim());

    public static ScheduleKind ScheduleKindOf(PackageKind k) => k == PackageKind.Material ? ScheduleKind.Finish : ScheduleKind.Hardware;
}

/// <summary>Port of millwork-materials-list\scripts\add-typicals.ps1 (typicals.json is embedded).</summary>
public static class Typicals
{
    public sealed record TypicalMaterial(
        [property: JsonPropertyName("tag")] string Tag,
        [property: JsonPropertyName("standard")] bool Standard,
        [property: JsonPropertyName("desc")] string Desc);

    public sealed record TypicalHardware(
        [property: JsonPropertyName("tag")] string Tag,
        [property: JsonPropertyName("um")] string Um,
        [property: JsonPropertyName("desc")] string Desc);

    public sealed record TypicalsFile(
        [property: JsonPropertyName("materials")] IReadOnlyList<TypicalMaterial> Materials,
        [property: JsonPropertyName("hardware")] IReadOnlyList<TypicalHardware> Hardware);

    public const string Standard = "Standard";
    public const string All = "All";

    private static readonly Lazy<TypicalsFile> Embedded = new(() =>
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Toolbox.Tools.Materials.typicals.json")
                      ?? throw new InvalidOperationException("typicals.json resource is missing.");
        return JsonSerializer.Deserialize<TypicalsFile>(s, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
               ?? throw new InvalidDataException("typicals.json is empty.");
    });

    public static TypicalsFile Load() => Embedded.Value;

    /// <summary>
    /// Appends the typicals below the arch rows of each kind. Standard: shop-standard materials + all hardware.
    /// All: every material too (the sample finishes). Tags already present are skipped.
    /// </summary>
    public static (List<PackageRow> Rows, int MaterialsAdded, int HardwareAdded) Add(IReadOnlyList<PackageRow> rows, string? mode = Standard,
        TypicalsFile? source = null)
    {
        var t = source ?? Load();
        bool all = string.Equals(mode, All, StringComparison.OrdinalIgnoreCase);
        var mats = rows.Where(r => r.Kind == PackageKind.Material).ToList();
        var hws = rows.Where(r => r.Kind == PackageKind.Hardware).ToList();
        var haveM = new HashSet<string>(mats.Select(r => r.Tag.Trim()), StringComparer.OrdinalIgnoreCase);
        var haveH = new HashSet<string>(hws.Select(r => r.Tag.Trim()), StringComparer.OrdinalIgnoreCase);
        int addedM = 0, addedH = 0;
        foreach (var m in t.Materials)
            if ((all || m.Standard) && haveM.Add(m.Tag)) { mats.Add(new PackageRow(PackageKind.Material, m.Tag, m.Desc)); addedM++; }
        foreach (var h in t.Hardware)
            if (haveH.Add(h.Tag)) { hws.Add(new PackageRow(PackageKind.Hardware, h.Tag, h.Desc, h.Um)); addedH++; }
        return ([.. mats, .. hws], addedM, addedH);
    }
}

/// <summary>Review-gate tables for the list, and reading the approved tables back.</summary>
public static class MaterialsReview
{
    public const string MaterialsTitle = "Materials";
    public const string HardwareTitle = "Hardware";
    public static readonly string[] MaterialColumns = ["TAG", "DESC"];
    public static readonly string[] HardwareColumns = ["TAG", "QTY", "U/M", "DESC", "MAT'L #"];

    private static readonly Dictionary<string, string> FlagText = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PLEASE_SPECIFY"] = "PLEASE SPECIFY: needs a product",
        ["OAK_SPECIES_UNKNOWN"] = "oak species unknown (WHITE or RED)",
        ["SCOPE_CONFLICT"] = "takeoff vs arch scope conflict",
        ["LOW_CONFIDENCE"] = "low confidence read: check against the schedule",
        ["DUPLICATE_MARK"] = "listed twice on the schedule",
        ["VE_APPLIED"] = "VE substitution applied",
        ["RULE_CHECK"] = "house rule check",
    };

    public static IReadOnlyList<ReviewTable> ToTables(IReadOnlyList<PackageRow> rows, HouseRules rules)
    {
        var mats = rows.Where(r => r.Kind == PackageKind.Material).ToList();
        var hws = rows.Where(r => r.Kind == PackageKind.Hardware).ToList();
        var warnings = MaterialsHouseRuleChecker.Check(ToList(rows), rules);

        var mt = new ReviewTable
        {
            Title = MaterialsTitle,
            Columns = MaterialColumns,
            Rows = mats.Select(r => new Dictionary<string, string> { ["TAG"] = r.Tag, ["DESC"] = r.Desc }).ToList(),
        };
        var ht = new ReviewTable
        {
            Title = HardwareTitle,
            Columns = HardwareColumns,
            ReadOnlyColumns = ["QTY", "MAT'L #"],
            Rows = hws.Select(r => new Dictionary<string, string>
            {
                ["TAG"] = r.Tag, ["QTY"] = r.Qty, ["U/M"] = r.Um, ["DESC"] = r.Desc, ["MAT'L #"] = r.MatlNo,
            }).ToList(),
        };
        AddFlags(mt, mats, warnings.Where(w => w.Sheet == MaterialsWorkbookWriter.MaterialsSheet), rules);
        AddFlags(ht, hws, warnings.Where(w => w.Sheet == MaterialsWorkbookWriter.HardwareSheet), rules);
        return [mt, ht];
    }

    private static void AddFlags(ReviewTable t, List<PackageRow> rows, IEnumerable<HouseRuleWarning> warnings, HouseRules rules)
    {
        var byTag = warnings.GroupBy(w => w.Tag.Trim(), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Select(w => w.Message).ToList(), StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < rows.Count; i++)
        {
            var msgs = new List<string>();
            foreach (var f in rows[i].Flags) msgs.Add(FlagText.TryGetValue(f, out var txt) ? txt : f);
            if (!rows[i].Flags.Any(f => f.Equals("PLEASE_SPECIFY", StringComparison.OrdinalIgnoreCase)) &&
                (rows[i].Desc.Contains(rules.UnknownValue, StringComparison.OrdinalIgnoreCase) || rows[i].Um.Contains(rules.UnknownValue, StringComparison.OrdinalIgnoreCase)))
                msgs.Add(FlagText["PLEASE_SPECIFY"]);
            if (byTag.TryGetValue(rows[i].Tag.Trim(), out var w)) msgs.AddRange(w.Select(m => "house rule: " + m));
            var distinct = msgs.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (distinct.Count > 0) t.Flags[i] = string.Join("; ", distinct);
        }
    }

    /// <summary>The approved tables back to rows (rows without a TAG are dropped). QTY / MAT'L # come from <paramref name="before"/>, never from edits.</summary>
    public static List<PackageRow> FromTables(IReadOnlyList<ReviewTable> tables, IReadOnlyList<PackageRow> before)
    {
        var prior = before.GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.First());
        string V(Dictionary<string, string> d, string k) => d.TryGetValue(k, out var v) ? (v ?? "").Trim() : "";
        var rows = new List<PackageRow>();
        var mt = tables.FirstOrDefault(t => t.Title == MaterialsTitle);
        var ht = tables.FirstOrDefault(t => t.Title == HardwareTitle);
        if (mt is not null)
            foreach (var r in mt.Rows.Where(r => V(r, "TAG").Length > 0))
            {
                var row = new PackageRow(PackageKind.Material, V(r, "TAG").ToUpperInvariant(), V(r, "DESC"));
                rows.Add(prior.TryGetValue(row.Key, out var p) ? row with { Flags = p.Flags } : row);
            }
        if (ht is not null)
            foreach (var r in ht.Rows.Where(r => V(r, "TAG").Length > 0))
            {
                var row = new PackageRow(PackageKind.Hardware, V(r, "TAG").ToUpperInvariant(), V(r, "DESC"), V(r, "U/M"));
                rows.Add(prior.TryGetValue(row.Key, out var p) ? row with { Qty = p.Qty, MatlNo = p.MatlNo, Flags = p.Flags } : row);
            }
        return rows;
    }

    public static MaterialsList ToList(IEnumerable<PackageRow> rows) => new(
        rows.Where(r => r.Kind == PackageKind.Material).Select(r => new MaterialRow(r.Tag, r.Desc)).ToList(),
        rows.Where(r => r.Kind == PackageKind.Hardware).Select(r => new HardwareRow(r.Tag, r.Um, r.Desc)).ToList());

    public static List<PackageRow> FromRuled(HouseRulesResult r) =>
    [
        .. r.Materials.Select(m => new PackageRow(PackageKind.Material, m.Tag.Trim().ToUpperInvariant(), m.Desc) { Flags = [.. m.Flags] }),
        .. r.Hardware.Select(h => new PackageRow(PackageKind.Hardware, h.Tag.Trim().ToUpperInvariant(), h.Desc, h.Um) { Flags = [.. h.Flags] }),
    ];
}

public sealed record ListDiff(
    IReadOnlyList<PackageRow> Added,
    IReadOnlyList<(PackageRow Old, PackageRow New)> Changed,
    IReadOnlyList<PackageRow> Removed,
    IReadOnlyList<PackageRow> Unchanged)
{
    public bool Any => Added.Count + Changed.Count + Removed.Count > 0;
    public override string ToString() => $"{Added.Count} added, {Changed.Count} changed, {Removed.Count} removed, {Unchanged.Count} unchanged";
}

public static class MaterialsDiff
{
    /// <summary>Compares two lists by kind + tag.</summary>
    public static ListDiff Compare(IReadOnlyList<PackageRow> before, IReadOnlyList<PackageRow> after)
    {
        var old = before.GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.First());
        var now = after.GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.First());
        var added = new List<PackageRow>();
        var changed = new List<(PackageRow, PackageRow)>();
        var unchanged = new List<PackageRow>();
        foreach (var (k, r) in now)
        {
            if (!old.TryGetValue(k, out var o)) added.Add(r);
            else if (!o.SameEntryAs(r)) changed.Add((o, r));
            else unchanged.Add(r);
        }
        var removed = old.Where(kv => !now.ContainsKey(kv.Key)).Select(kv => kv.Value).ToList();
        return new ListDiff(added, changed, removed, unchanged);
    }
}

/// <summary>Reads an existing "&lt;Project&gt; Millwork Materials.xlsx" (both tabs, template layout).</summary>
public static class MaterialsWorkbookReader
{
    public static List<PackageRow> Read(IExcelService excel, string path)
    {
        var rows = new List<PackageRow>();
        string V(IReadOnlyDictionary<string, string> d, string c) => d.TryGetValue(c, out var v) ? (v ?? "").Trim() : "";
        var sheets = excel.SheetNames(path);
        if (sheets.Contains(MaterialsWorkbookWriter.MaterialsSheet, StringComparer.OrdinalIgnoreCase))
            foreach (var r in excel.ReadRows(path, MaterialsWorkbookWriter.MaterialsSheet, ["A", "B"], firstRow: 2))
                if (V(r, "A").Length > 0) rows.Add(new PackageRow(PackageKind.Material, V(r, "A").ToUpperInvariant(), V(r, "B")));
        if (sheets.Contains(MaterialsWorkbookWriter.HardwareSheet, StringComparer.OrdinalIgnoreCase))
            foreach (var r in excel.ReadRows(path, MaterialsWorkbookWriter.HardwareSheet, ["A", "B", "C", "D", "E"], firstRow: 2))
                if (V(r, "A").Length > 0)
                    rows.Add(new PackageRow(PackageKind.Hardware, V(r, "A").ToUpperInvariant(), V(r, "D"), V(r, "C"), V(r, "B"), V(r, "E")));
        return rows;
    }

    /// <summary>
    /// MaterialsWorkbookWriter never writes QTY (col B) or MAT'L # (col E). On a revision the user's own values are
    /// put back into the new temp workbook (a work-folder file) so they survive the rewrite.
    /// </summary>
    public static int RestoreUserColumns(string tempWorkbook, IReadOnlyList<PackageRow> rows)
    {
        var keep = rows.Where(r => r.Kind == PackageKind.Hardware && (r.Qty.Length > 0 || r.MatlNo.Length > 0))
            .GroupBy(r => r.Tag.Trim(), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        if (keep.Count == 0) return 0;
        int n = 0;
        using var wb = new ClosedXML.Excel.XLWorkbook(tempWorkbook);
        var ws = wb.Worksheet(MaterialsWorkbookWriter.HardwareSheet);
        int last = ws.LastRowUsed()?.RowNumber() ?? 1;
        for (int i = 2; i <= last; i++)
        {
            if (!keep.TryGetValue(ws.Cell(i, 1).GetString().Trim(), out var r)) continue;
            if (r.Qty.Length > 0) ws.Cell(i, 2).SetValue(r.Qty);
            if (r.MatlNo.Length > 0) ws.Cell(i, 5).SetValue(r.MatlNo);
            n++;
        }
        wb.Save();
        return n;
    }
}

/// <summary>Cut sheet rows from the list (cut-sheet-finder SKILL.md, step 2).</summary>
public static partial class CutSheetItems
{
    public const string ShopMfr = "EDGE CONSTRUCTION SPECIALTIES";

    [GeneratedRegex(@"\b(SINK|FAUCET|DRAIN|P-TRAP|LAVATORY|BAR SINK|DISPOSER|DISPOSAL)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Plumbing();

    [GeneratedRegex(@"\b(HYGROMETER|THERMOMETER|REFRIGERATOR|FRIDGE|FREEZER|DISHWASHER|MICROWAVE|OVEN|COOKTOP|RANGE HOOD|ICE MAKER|WINE COOLER|BEVERAGE COOLER|COFFEE|WARMING DRAWER|OUTLET|USB|POWER MODULE|CHARGER|LED|LIGHT(ING)?|FAN|MOTOR|ELECTRIC|POWERED|APPLIANCE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Powered();

    public static string CategoryOf(PackageRow r) =>
        r.Kind == PackageKind.Material ? "Material"
        : Plumbing().IsMatch(r.Desc) ? "Plumbing"
        : Powered().IsMatch(r.Desc) ? "Appliance"
        : "Hardware";

    /// <summary>
    /// Splits "MFR MODEL TITLE - FINISH": the finish is the last " - " part (when there are 2+), the model is the first
    /// token with a digit (after at least one maker word), the maker is the words before it. No model: a shop item.
    /// </summary>
    public static (string Title, string Mfr, string Model, string Finish) Split(string desc)
    {
        var parts = desc.Split(" - ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        string head = parts.Length > 0 ? parts[0] : desc.Trim();
        string finish = parts.Length > 1 ? parts[^1] : "";
        var tokens = head.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int modelAt = -1;
        for (int i = 1; i < tokens.Length; i++)
            if (tokens[i].Any(char.IsDigit) && !tokens[i].Contains('"') && !Regex.IsMatch(tokens[i], @"^\d+(MM|LB|QT|IN)$", RegexOptions.IgnoreCase)) { modelAt = i; break; }
        if (modelAt < 0) return (head, ShopMfr, "", finish);
        var title = string.Join(' ', tokens.Skip(modelAt + 1));
        if (parts.Length > 2) title = string.Join(" - ", new[] { title }.Concat(parts.Skip(1).Take(parts.Length - 2)).Where(s => s.Length > 0));
        return (title.Length > 0 ? title : head, string.Join(' ', tokens.Take(modelAt)), tokens[modelAt], finish);
    }

    public static IReadOnlyList<CutSheets.CutSheetItem> Build(IReadOnlyList<(PackageRow Row, string EntryName)> rows) =>
        rows.Select(x =>
        {
            var (title, mfr, model, finish) = Split(x.Row.Desc);
            return new CutSheets.CutSheetItem(x.Row.Tag, CategoryOf(x.Row), title, mfr, model, finish, x.EntryName);
        }).ToList();
}

/// <summary>
/// Optional capability: move a project file to its Archive\ folder without writing a replacement (for entry DWGs whose
/// row was removed). Proposed for ISafeFileWriter; until then the tool uses it only when the writer offers it.
/// </summary>
public interface IArchiveOnlyWriter
{
    Task<WriteResult> ArchiveAsync(string path, CancellationToken ct = default);
}

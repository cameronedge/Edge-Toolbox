using System.Text.RegularExpressions;
using Toolbox.Tools.Narrative;

namespace Toolbox.Tools.WoPackages;

/// <summary>One sheet of a package: the sheet, its page in the arch set, and the narrative refs that pointed to it.</summary>
public sealed record PackageSheet(string Sheet, int SourcePage, IReadOnlyList<string> Details, string? Note);

/// <summary>The plan for one WO package, before and after the review gate.</summary>
public sealed class WoPlan
{
    public required string DwgNo { get; init; }
    public required string Description { get; set; }
    public WorkOrder? WorkOrder { get; init; }
    /// <summary>True for builder-only WOs (F-01..F-05) planned from their description alone.</summary>
    public bool FromBuilderOnly { get; init; }
    public List<PackageSheet> Sheets { get; } = [];
    /// <summary>References that did not resolve to a page ("1/A757 (sheet A757 is not in the set)").</summary>
    public List<string> Unresolved { get; } = [];
    /// <summary>Notes about loose matches (family / base sheet / duplicates).</summary>
    public List<string> Notes { get; } = [];
    public bool Include { get; set; } = true;

    public string SheetListText => string.Join(", ", Sheets.Select(s => s.Sheet));
}

/// <summary>Turns narrative work orders into package plans against a sheet index, and back from the edited review table.</summary>
public static partial class WoPlanner
{
    public const string ColWo = "WO", ColDesc = "Description", ColSheets = "Sheets", ColPages = "Arch pages",
        ColUnresolved = "Unresolved refs", ColInclude = "Include";

    public static readonly IReadOnlyList<string> Columns = [ColWo, ColDesc, ColSheets, ColPages, ColUnresolved, ColInclude];
    public static readonly IReadOnlyList<string> ReadOnlyColumns = [ColPages, ColUnresolved];

    /// <summary>
    /// Plans a narrative WO: sheets in reference order (floor plan column first, then elevations/details/sections),
    /// de-duplicated; each sheet keeps the detail numbers that pointed at it.
    /// </summary>
    public static WoPlan Plan(WorkOrder wo, SheetIndex index)
    {
        var plan = new WoPlan { DwgNo = wo.DwgNo, Description = wo.Description, WorkOrder = wo };
        // Refs in order: floor plan column (F) of every line, then elevation/detail/section column (G).
        // Text the narrative parser could not read is re-checked here: a bare dotted sheet ("A7.10") is a
        // whole-sheet ref; anything else is reported as not a reference.
        var ordered = new List<DrawingRef>();
        var notRefs = new List<string>();
        foreach (var fromF in new[] { true, false })
            foreach (var line in wo.Lines)
            {
                ordered.AddRange(fromF ? line.FloorPlanRefs : line.ElevationRefs);
                var cell = fromF ? line.FloorPlanText : line.ElevationText;
                foreach (var u in line.Unparsed.Where(u => cell.Contains(u, StringComparison.Ordinal)))
                {
                    var toks = SplitRx().Split(u).Where(t => t.Length > 0).ToList();
                    if (toks.Count > 0 && toks.All(t => SheetKey.Parse(t) is not null))
                        ordered.AddRange(toks.Select(t => new DrawingRef(null, SheetKey.Normalize(t), u)));
                    else if (!notRefs.Contains(u)) notRefs.Add(u);
                }
            }
        // Group refs by sheet in first-seen order.
        var bySheet = new List<(string Sheet, List<DrawingRef> Refs)>();
        foreach (var r in ordered.DistinctBy(r => (r.Detail, SheetKey.Normalize(r.Sheet))))
        {
            var norm = SheetKey.Normalize(r.Sheet);
            var g = bySheet.FirstOrDefault(x => x.Sheet == norm);
            if (g.Refs is null) bySheet.Add((norm, [r]));
            else g.Refs.Add(r);
        }
        foreach (var (sheet, refs) in bySheet)
        {
            var details = refs.Where(r => r.Detail is not null).Select(r => r.Detail!).Distinct().ToList();
            var m = index.Resolve(sheet);
            if (!m.Resolved)
            {
                plan.Unresolved.AddRange(refs.Where(r => !r.InsideRange).Select(r => $"{r} ({m.Note})")); // gaps inside a sheet range are normal
                continue;
            }
            if (m.Note is not null) plan.Notes.Add(m.Note);
            AddPages(plan, m, details);
        }
        foreach (var u in notRefs) plan.Unresolved.Add($"\"{u}\" (not a reference)");
        return plan;
    }

    /// <summary>Plans a builder-only WO (no narrative lines) from its description: "Level 1 FP" -> the level 1 floor plan.</summary>
    public static WoPlan PlanFromDescription(WoBuilderEntry entry, SheetIndex index)
    {
        var plan = new WoPlan { DwgNo = entry.DwgNo, Description = entry.Description, FromBuilderOnly = true };
        var level = SheetIndex.LevelOf(entry.Description);
        int? page = level is null ? null : index.FindFloorPlan(level);
        if (page is int p)
        {
            var sheet = index.SheetNumbers[p] ?? $"p{p + 1}";
            plan.Sheets.Add(new PackageSheet(SheetKey.Normalize(sheet), p, [], $"floor plan for level {level}"));
            plan.Notes.Add($"\"{entry.Description}\" -> {SheetKey.Normalize(sheet)} (from the sheet title)");
        }
        else
        {
            plan.Unresolved.Add(level is null
                ? $"\"{entry.Description}\" (no level in the description)"
                : $"\"{entry.Description}\" (no floor plan sheet titled for level {level})");
            plan.Include = false;
        }
        return plan;
    }

    private static void AddPages(WoPlan plan, SheetMatch m, IReadOnlyList<string> details)
    {
        for (int i = 0; i < m.Pages.Count; i++)
        {
            var sheet = m.Sheets[Math.Min(i, m.Sheets.Count - 1)];
            if (plan.Sheets.Any(s => s.SourcePage == m.Pages[i])) continue;
            plan.Sheets.Add(new PackageSheet(sheet, m.Pages[i], details, m.Note));
        }
    }

    /// <summary>The review table: one row per WO.</summary>
    public static (List<Dictionary<string, string>> Rows, Dictionary<int, string> Flags) ToRows(IReadOnlyList<WoPlan> plans)
    {
        var rows = new List<Dictionary<string, string>>();
        var flags = new Dictionary<int, string>();
        foreach (var p in plans)
        {
            rows.Add(new Dictionary<string, string>
            {
                [ColWo] = p.DwgNo,
                [ColDesc] = p.Description,
                [ColSheets] = p.SheetListText,
                [ColPages] = string.Join(", ", p.Sheets.Select(s => $"{s.Sheet}=p{s.SourcePage + 1}")),
                [ColUnresolved] = string.Join("; ", p.Unresolved),
                [ColInclude] = p.Include ? "Y" : "N",
            });
            var flag = new List<string>();
            if (p.FromBuilderOnly) flag.Add("No narrative lines; planned from the WO builder description" + (p.Sheets.Count == 0 ? " (no sheet found, not included)" : ""));
            if (p.Unresolved.Count > 0) flag.Add($"{p.Unresolved.Count} unresolved reference(s)");
            if (p.Sheets.Count == 0 && !p.FromBuilderOnly) flag.Add("no pages");
            if (p.Notes.Count > 0) flag.Add(string.Join("; ", p.Notes));
            if (flag.Count > 0) flags[rows.Count - 1] = string.Join(". ", flag);
        }
        return (rows, flags);
    }

    [GeneratedRegex(@"[,;\s]+")]
    private static partial Regex SplitRx();

    /// <summary>
    /// Applies the approved review table. Rows are matched by WO number (rows can be deleted or added).
    /// An edited sheet list is re-resolved; an unchanged one keeps its plan. Rows with Include other than
    /// Y/YES are skipped. Returns the plans to build, in table order.
    /// </summary>
    public static List<WoPlan> FromReview(IReadOnlyList<WoPlan> planned, IEnumerable<IReadOnlyDictionary<string, string>> rows, SheetIndex index)
    {
        var byNo = planned.ToDictionary(p => p.DwgNo, StringComparer.OrdinalIgnoreCase);
        var result = new List<WoPlan>();
        foreach (var r in rows)
        {
            string Get(string c) => r.TryGetValue(c, out var v) ? (v ?? "").Trim() : "";
            var no = Get(ColWo);
            if (no.Length == 0) continue;
            var include = Get(ColInclude).ToUpperInvariant() is "Y" or "YES" or "TRUE" or "X" or "1";
            byNo.TryGetValue(no, out var old);
            var desc = Get(ColDesc);
            var sheetsText = Get(ColSheets);

            WoPlan plan;
            if (old is not null && Same(sheetsText, old.SheetListText))
            {
                plan = old;
            }
            else
            {
                plan = new WoPlan
                {
                    DwgNo = no, Description = desc.Length > 0 ? desc : old?.Description ?? "",
                    WorkOrder = old?.WorkOrder, FromBuilderOnly = old?.FromBuilderOnly ?? false,
                };
                var oldDetails = old?.Sheets.GroupBy(s => s.Sheet).ToDictionary(g => g.Key, g => g.First().Details) ?? [];
                foreach (var tok in SplitRx().Split(sheetsText).Where(t => t.Length > 0))
                {
                    var m = index.Resolve(tok);
                    if (!m.Resolved) { plan.Unresolved.Add($"{tok} ({m.Note})"); continue; }
                    if (m.Note is not null) plan.Notes.Add(m.Note);
                    AddPages(plan, m, oldDetails.GetValueOrDefault(SheetKey.Normalize(tok)) ?? []);
                }
                // Old unresolved refs stay listed unless the edited list now holds their sheet.
                if (old is not null)
                    foreach (var u in old.Unresolved)
                    {
                        var refText = u.Split(" (", 2)[0];
                        var sheet = SheetKey.Normalize(refText[(refText.LastIndexOf('/') + 1)..]);
                        if (!plan.Sheets.Any(s => s.Sheet == sheet)) plan.Unresolved.Add(u);
                    }
            }
            if (desc.Length > 0) plan.Description = desc;
            plan.Include = include;
            result.Add(plan);
        }
        return result;
    }

    private static bool Same(string a, string b) =>
        string.Equals(Canon(a), Canon(b), StringComparison.OrdinalIgnoreCase);

    private static string Canon(string s) => string.Join(",", SplitRx().Split(s).Where(t => t.Length > 0).Select(SheetKey.Normalize));

    /// <summary>Windows-safe file name: invalid characters become "-", runs of spaces collapse, no trailing dots/spaces.</summary>
    public static string SafeFileName(string name, int maxLength = 120)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['/', '\\', ':', '*', '?', '"', '<', '>', '|']).ToHashSet();
        var chars = (name ?? "").Select(c => invalid.Contains(c) || char.IsControl(c) ? '-' : c).ToArray();
        var s = Regex.Replace(new string(chars), @"\s+", " ").Trim().TrimEnd('.', ' ');
        if (s.Length > maxLength) s = s[..maxLength].TrimEnd('.', ' ');
        if (s.Length == 0) s = "WO";
        if (Regex.IsMatch(s, @"^(CON|PRN|AUX|NUL|COM\d|LPT\d)(\..*)?$", RegexOptions.IgnoreCase)) s = "_" + s;
        return s;
    }
}

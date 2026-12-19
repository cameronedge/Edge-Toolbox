using System.Text.RegularExpressions;
using Toolbox.Tools.Narrative;

namespace Toolbox.Tools.WoSetup;

/// <summary>
/// One row of the narrative's scope area as the WO setup sees it. No pricing field exists, and columns J, O+ and the
/// furnished/installed columns are never read.
/// </summary>
/// <param name="IsHeading">A section/room heading: description only (no scope code, unit, quantity or drawing refs).</param>
/// <param name="Section">The nearest heading above (for a heading: itself).</param>
/// <param name="Region">The heading above <see cref="Section"/> when two headings follow each other ("Lobby - East").</param>
/// <param name="ExistingWo">What column A holds now (a WO number, "NA", or "").</param>
public sealed record WoLine(
    int Row,
    bool IsHeading,
    string Description,
    string Section,
    string Region,
    string Area,
    string ScopeCode,
    string Uom,
    string Quantity,
    string FloorPlan,
    string Elevation,
    string ExistingWo)
{
    public bool NeedsAssignment => !IsHeading;
}

/// <summary>A work order for the Drafting WO Builder. <see cref="Type"/> is the WO Type text ('Draft &amp; Prod' / 'Draft'), empty when the sheet has no such column.</summary>
/// <param name="AdjHours">
/// Adj Eng Hours to write as a typed number (an accepted estimate or the user's own). For a WO already in the builder
/// this starts as the typed value there; when it is unchanged the cell is kept exactly as it is.
/// </param>
/// <param name="AdjBasis">One line on how the estimate was reached (shown as a tooltip; not written).</param>
public sealed record WoSpec(string Number, string Description, string Type = "", bool FloorPlan = false, double? AdjHours = null, string AdjBasis = "");

public static class WoTypes
{
    public const string DraftAndProd = "Draft & Prod";
    public const string Draft = "Draft";
    public static readonly IReadOnlyList<string> All = [DraftAndProd, Draft];
}

/// <summary>How suggestions group lines (house style).</summary>
public enum WoGroupingStyle
{
    /// <summary>One WO per room/area heading, numbered A-01.. in narrative order (WACC).</summary>
    ByRoom,
    /// <summary>"&lt;Element&gt; @ &lt;Room or Level&gt;"; one element type across rooms of a level can share one WO (Golden).</summary>
    ByElement,
}

/// <summary>The user's decisions from the assignment gate.</summary>
/// <param name="Assignments">Narrative row → WO number or "NA", for every non-heading line.</param>
/// <param name="NumberHeadings">Also write the WO number on a heading row when every line under it has that WO.</param>
public sealed record WoAssignment(
    IReadOnlyList<WoSpec> WorkOrders,
    IReadOnlyDictionary<int, string> Assignments,
    bool NumberHeadings);

/// <summary>Result of checking an assignment before anything is written.</summary>
public sealed record WoValidation(
    IReadOnlyList<int> Unassigned,
    IReadOnlyList<string> Duplicates,
    IReadOnlyList<string> UnknownNumbers,
    IReadOnlyList<string> BadNumbers,
    IReadOnlyList<string> MissingDescriptions,
    IReadOnlyList<string> EmptyWorkOrders)
{
    /// <summary>Writing is blocked until every line is assigned or NA, numbers are unique and well formed, and each WO has a description.</summary>
    public bool CanWrite => Unassigned.Count == 0 && Duplicates.Count == 0 && UnknownNumbers.Count == 0 && BadNumbers.Count == 0 && MissingDescriptions.Count == 0;

    public IEnumerable<string> Problems()
    {
        if (Unassigned.Count > 0) yield return $"{Unassigned.Count} line(s) have no WO and are not marked NA.";
        foreach (var d in Duplicates) yield return $"WO number {d} is used more than once.";
        foreach (var u in UnknownNumbers) yield return $"Lines are assigned to {u}, which is not in the WO list.";
        foreach (var b in BadNumbers) yield return $"\"{b}\" is not a WO number like A-01.";
        foreach (var m in MissingDescriptions) yield return $"{m} needs a description.";
    }
}

public static partial class WoSetupRules
{
    public const string NoWo = "NA";

    /// <summary>"NA" in column A: no drafting (install only).</summary>
    public static bool IsNa(string? s) => (s ?? "").Trim().ToUpperInvariant() is "NA" or "N/A" or "N.A.";

    public static WoValidation Validate(IReadOnlyList<WoLine> lines, IReadOnlyList<WoSpec> wos, IReadOnlyDictionary<int, string> assignments)
    {
        var numbers = wos.Select(w => w.Number.Trim()).ToList();
        var dupes = numbers.Where(n => n.Length > 0).GroupBy(n => n, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        var bad = numbers.Where(n => !NarrativeLayout.WoIdRx().IsMatch(n)).Select(n => n.Length == 0 ? "a blank number" : n).Distinct().ToList();
        var known = new HashSet<string>(numbers, StringComparer.OrdinalIgnoreCase);
        var unassigned = new List<int>();
        var unknown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in lines.Where(l => l.NeedsAssignment))
        {
            var a = assignments.TryGetValue(l.Row, out var v) ? v.Trim() : "";
            if (a.Length == 0) { unassigned.Add(l.Row); continue; }
            if (IsNa(a)) continue;
            used.Add(a);
            if (!known.Contains(a)) unknown.Add(a);
        }
        var missing = wos.Where(w => w.Description.Trim().Length == 0 && w.Number.Trim().Length > 0).Select(w => w.Number).ToList();
        var empty = wos.Where(w => !w.FloorPlan && !used.Contains(w.Number.Trim())).Select(w => w.Number).ToList();
        return new WoValidation(unassigned, dupes, unknown.OrderBy(x => x).ToList(), bad, missing, empty);
    }

    /// <summary>
    /// What column A gets for every row: each line's WO or NA, and (when <paramref name="numberHeadings"/>) a heading's
    /// WO when every line under it, up to the next heading, has that same WO. A heading that already holds a WO keeps it.
    /// </summary>
    public static Dictionary<int, string> ColumnA(IReadOnlyList<WoLine> lines, IReadOnlyDictionary<int, string> assignments, bool numberHeadings)
    {
        var map = new Dictionary<int, string>();
        for (int i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            if (!l.IsHeading)
            {
                if (assignments.TryGetValue(l.Row, out var a) && a.Trim().Length > 0) map[l.Row] = IsNa(a) ? NoWo : a.Trim();
                continue;
            }
            if (!numberHeadings) continue;
            var under = new List<string>();
            for (int j = i + 1; j < lines.Count && !lines[j].IsHeading; j++)
                under.Add(assignments.TryGetValue(lines[j].Row, out var a) ? a.Trim() : "");
            if (under.Count > 0 && under.All(u => u.Length > 0 && !IsNa(u)) && under.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
                map[l.Row] = under[0];
        }
        return map;
    }

    // ------------------------------------------------------------------ numbering

    [GeneratedRegex(@"^([A-Z]{1,3})-?(\d{1,3})([A-Z]?)$", RegexOptions.IgnoreCase)]
    private static partial Regex NumberRx();

    public static (string Prefix, int Seq)? Parse(string number)
    {
        var m = NumberRx().Match(number.Trim());
        return m.Success ? (m.Groups[1].Value.ToUpperInvariant(), int.Parse(m.Groups[2].Value)) : null;
    }

    public static string Format(string prefix, int seq) => $"{prefix.ToUpperInvariant()}-{seq:00}";

    /// <summary>The next free number for a prefix (A-01, A-02…). With a level, the level run style: U-21, U-22… for level 2.</summary>
    public static string Next(string prefix, IEnumerable<string> existing, int? level = null)
    {
        var taken = existing.Select(Parse).Where(p => p is not null && p.Value.Prefix == prefix.ToUpperInvariant()).Select(p => p!.Value.Seq).ToHashSet();
        int start = level is { } lv ? lv * 10 + 1 : 1;
        int end = level is { } l2 ? l2 * 10 + 9 : 999;
        for (int s = start; s <= end; s++)
            if (!taken.Contains(s)) return Format(prefix, s);
        return Format(prefix, (taken.Count == 0 ? 0 : taken.Max()) + 1);
    }

    /// <summary>
    /// New numbers for every WO of <paramref name="prefix"/> in narrative order (the first row assigned to it), floor-plan
    /// WOs first. Level-run numbers (U-21 style, two digits with a level) keep their level digit. Returns old → new.
    /// </summary>
    public static Dictionary<string, string> Renumber(string prefix, IReadOnlyList<WoSpec> wos, IReadOnlyDictionary<int, string> assignments)
    {
        var first = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (row, wo) in assignments.OrderBy(kv => kv.Key))
            if (!first.ContainsKey(wo.Trim())) first[wo.Trim()] = row;
        var mine = wos.Where(w => Parse(w.Number)?.Prefix == prefix.ToUpperInvariant()).ToList();
        var plain = mine.Where(w => !IsLevelRun(w.Number)).OrderBy(w => w.FloorPlan ? 0 : 1)
            .ThenBy(w => first.TryGetValue(w.Number.Trim(), out var r) ? r : int.MaxValue).ToList();
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int seq = 1;
        var levelTaken = mine.Where(w => IsLevelRun(w.Number)).Select(w => Parse(w.Number)!.Value.Seq).ToHashSet();
        foreach (var w in plain)
        {
            while (levelTaken.Contains(seq)) seq++;
            result[w.Number] = Format(prefix, seq++);
        }
        foreach (var w in mine.Where(w => IsLevelRun(w.Number))) result[w.Number] = w.Number.Trim().ToUpperInvariant();
        return result;
    }

    /// <summary>U-21..U-49 style numbers with a level digit (two digits, second digit 1..9, first digit ≥ 2).</summary>
    public static bool IsLevelRun(string number) => Parse(number) is { Seq: >= 21 and <= 99 } p && p.Seq % 10 != 0 && number.Trim().Length <= 5;

    /// <summary>Floor plans first, then by prefix and number (the order the builder sheets use).</summary>
    public static IReadOnlyList<WoSpec> SortForBuilder(IEnumerable<WoSpec> wos) =>
        wos.OrderBy(w => w.FloorPlan || Parse(w.Number)?.Prefix == "F" ? 0 : 1)
           .ThenBy(w => Parse(w.Number)?.Prefix ?? "~")
           .ThenBy(w => Parse(w.Number)?.Seq ?? int.MaxValue)
           .ThenBy(w => w.Number, StringComparer.OrdinalIgnoreCase)
           .ToList();

    // ------------------------------------------------------------------ quick fills

    /// <summary>
    /// One WO per section/room heading for every line that has none yet (existing assignments are kept). The WO
    /// takes the heading's text as its description. Returns the WOs to add and the new assignments.
    /// </summary>
    public static (List<WoSpec> Added, Dictionary<int, string> Assignments) OnePerSection(
        IReadOnlyList<WoLine> lines, IReadOnlyList<WoSpec> existing, IReadOnlyDictionary<int, string> assignments, string prefix, string type)
    {
        var result = new Dictionary<int, string>(assignments);
        var added = new List<WoSpec>();
        var numbers = existing.Select(w => w.Number).ToList();
        var bySection = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in lines.Where(l => l.NeedsAssignment))
        {
            if (result.TryGetValue(l.Row, out var a) && a.Trim().Length > 0) continue;
            var key = l.Section.Trim().Length > 0 ? l.Section.Trim() : "Unsectioned";
            if (!bySection.TryGetValue(key, out var wo))
            {
                var same = existing.Concat(added).FirstOrDefault(w => w.Description.Trim().Equals(key, StringComparison.OrdinalIgnoreCase));
                if (same is not null) wo = same.Number;
                else
                {
                    wo = Next(prefix, numbers);
                    numbers.Add(wo);
                    added.Add(new WoSpec(wo, key, type));
                }
                bySection[key] = wo;
            }
            result[l.Row] = wo;
        }
        return (added, result);
    }

    [GeneratedRegex(@"\bLEVEL\s*(\d{1,2})\b|\bL(\d{1,2})\b|\bFLOOR\s*(\d{1,2})\b", RegexOptions.IgnoreCase)]
    private static partial Regex LevelRx();

    /// <summary>Levels named in headings and descriptions ("Level 2 - Amenity", "@ Level 3").</summary>
    public static IReadOnlyList<int> FindLevels(IEnumerable<WoLine> lines, IEnumerable<WoSpec>? wos = null)
    {
        var texts = lines.SelectMany(l => new[] { l.Description, l.Section, l.Region }).Concat(wos?.Select(w => w.Description) ?? []);
        var set = new SortedSet<int>();
        foreach (var t in texts)
            foreach (Match m in LevelRx().Matches(t ?? ""))
            {
                var g = m.Groups[1].Success ? m.Groups[1] : m.Groups[2].Success ? m.Groups[2] : m.Groups[3];
                if (int.TryParse(g.Value, out var n) && n is > 0 and < 100) set.Add(n);
            }
        return set.ToList();
    }

    /// <summary>F-01.. "Level N FP" for each level, skipping levels that already have one.</summary>
    public static List<WoSpec> FloorPlanWos(IEnumerable<int> levels, IReadOnlyList<WoSpec> existing, string type)
    {
        var numbers = existing.Select(w => w.Number).ToList();
        var list = new List<WoSpec>();
        foreach (var lv in levels.Distinct().OrderBy(x => x))
        {
            var desc = $"Level {lv} FP";
            if (existing.Any(w => w.Description.Trim().Equals(desc, StringComparison.OrdinalIgnoreCase))) continue;
            var no = Next("F", numbers);
            numbers.Add(no);
            list.Add(new WoSpec(no, desc, type, FloorPlan: true));
        }
        return list;
    }

    /// <summary>Parses a level list typed by the user: "1-5", "1,2,3", "B, 1, 2".</summary>
    public static IReadOnlyList<int> ParseLevels(string text)
    {
        var set = new SortedSet<int>();
        foreach (var part in (text ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            var r = part.Split('-', 2);
            if (r.Length == 2 && int.TryParse(r[0], out var a) && int.TryParse(r[1], out var b) && a <= b && b - a < 100)
                for (int i = a; i <= b; i++) set.Add(i);
            else if (int.TryParse(part, out var n)) set.Add(n);
        }
        return set.Where(n => n > 0).ToList();
    }
}

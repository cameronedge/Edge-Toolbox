using System.Globalization;
using System.Text.RegularExpressions;
using Toolbox.Tools.Narrative;

namespace Toolbox.Tools.Scope;

/// <summary>
/// Scope items from the narrative's scope lines, by local parsing only (no Claude): door numbers after "Door",
/// hardware set numbers, material / hardware tags, opening counts ("(32) doors"), rooms / areas and work orders. A tag
/// in a clause that says "not included", "excluded", "by others" or "NIC" is excluded. The lines come from
/// <see cref="NarrativeLoader"/>, so pricing columns were never read; '$' amounts in a description are masked in the
/// evidence kept with an item, and nothing here is sent to Claude.
/// </summary>
public static partial class NarrativeScope
{
    // "WD-1004", "AHD-01", "MT-1001Brass" -> MT-1001 (a suffix letter only when a word ends there)
    [GeneratedRegex(@"\b([A-Z]{1,4})-(\d{1,4})(?:([A-Z])(?![A-Za-z]))?(?![0-9])")]
    private static partial Regex TagRx();

    // "MT-1001/1003": the second tag shares the prefix
    [GeneratedRegex(@"\b([A-Z]{1,4})-(\d{1,4})/(\d{2,4})\b")]
    private static partial Regex TagPairRx();

    [GeneratedRegex(@"\b(?:HARDWARE|HDW|HW)\.?\s+SETS?\s*(?:NO\.?\s*)?#?\s*(\d{1,3}[A-Z]?)\b((?:\s*(?:,|&|\bAND\b|/)\s*#?\s*\d{1,3}[A-Z]?\b)*)", RegexOptions.IgnoreCase)]
    private static partial Regex SetRx();

    [GeneratedRegex(@"\bDOORS?\s*(?:NO\.?|NUMBERS?|#)?\s*([A-Z]?\d{2,4}[A-Z]{0,2})\b(?!\s*(?:MIN|MINUTE|EA|EACH|'|""))((?:\s*(?:,|&|\bAND\b|/)\s*[A-Z]?\d{2,4}[A-Z]{0,2}\b)*)", RegexOptions.IgnoreCase)]
    private static partial Regex DoorRx();

    [GeneratedRegex(@"\((\d{1,4})\)\s*(?:EACH\s+)?(?:(?!DOORS\b|OPENINGS\b)[A-Z]+(?:-[A-Z]+)?\s+){0,2}(?:DOORS|OPENINGS)\b|\b(\d{1,4})\s+(?:EACH\s+)?(?:DOORS|OPENINGS)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CountRx();

    [GeneratedRegex(@"\bNOT\s+INCLUDED\b|\bEXCLUDED\b|\bEXCLUDES?\b|\bBY\s+OTHERS\b|\bN\.?I\.?C\.?\b|\bNOT\s+IN\s+CONTRACT\b|\bOMIT(TED)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex ExclusionRx();

    [GeneratedRegex(@"\bBY\s+OTHERS\b", RegexOptions.IgnoreCase)]
    private static partial Regex ByOthersRx();

    [GeneratedRegex(@"\bVE\b|\bVALUE\s+ENGINEER", RegexOptions.IgnoreCase)]
    private static partial Regex VeRx();

    [GeneratedRegex(@"\$\s*[\d,]+(\.\d+)?")]
    private static partial Regex MoneyRx();

    [GeneratedRegex(@"^[A-Z]?\d{2,4}[A-Z]?$")]
    private static partial Regex RoomRx();

    [GeneratedRegex(@"[,;]|\s-\s")]
    private static partial Regex ClauseRx();

    /// <summary>Prefixes that look like tags but are change / VE numbers.</summary>
    private static readonly HashSet<string> NotTags = new(StringComparer.OrdinalIgnoreCase) { "VE", "ASI", "RFI", "ADD", "CO", "PCO", "PR", "RFP", "SK", "CCD" };

    public static ProjectScope Build(NarrativeReadResult narrative, string? sourceName = null)
    {
        var scope = new ProjectScope();
        if (sourceName is not null) scope.Sources.Add(sourceName);
        var workOrders = narrative.WorkOrders.Select(w => w.DwgNo.Trim().ToUpperInvariant()).ToHashSet();
        foreach (var wo in narrative.WorkOrders)
        {
            if (wo.DwgNo.Trim().Length > 0)
                scope.Set(new ScopeItem(ScopeKind.WorkOrder, wo.DwgNo, ScopeItemStatus.InScope, ScopeSource.Narrative, Clip(wo.Description)));
            foreach (var l in wo.Lines) AddLine(scope, l, workOrders);
        }
        return scope;
    }

    /// <summary>The items one scope line names (exposed for tests).</summary>
    public static void AddLine(ProjectScope scope, NarrativeLine l, IReadOnlySet<string>? workOrders = null)
    {
        var text = l.Description ?? "";
        var evidence = $"{l.DwgNo}: {Clip(text)}";
        var clauses = Clauses(text);

        foreach (var (clause, excluded) in clauses)
        {
            var status = !excluded ? ScopeItemStatus.InScope
                : ByOthersRx().IsMatch(clause) ? ScopeItemStatus.ByOthers
                : VeRx().IsMatch(clause) ? ScopeItemStatus.VeRemoved : ScopeItemStatus.Excluded;
            foreach (var tag in Tags(clause))
            {
                if (workOrders?.Contains(tag) == true) continue;
                Add(scope, ScopeKind.Tag, tag, status, evidence);
            }
            foreach (Match m in SetRx().Matches(clause))
                foreach (var n in Numbers(m.Groups[1].Value + m.Groups[2].Value, @"#?\s*(\d{1,3}[A-Z]?)"))
                    Add(scope, ScopeKind.HardwareSet, n, status, evidence);
            foreach (Match m in DoorRx().Matches(clause))
                foreach (var d in Numbers(m.Groups[1].Value + m.Groups[2].Value, @"([A-Z]?\d{2,4}[A-Z]{0,2})"))
                    if (d.Any(char.IsDigit)) Add(scope, ScopeKind.Door, d, status, evidence);
            if (!excluded)
                foreach (Match m in CountRx().Matches(clause))
                {
                    var q = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                    if (int.TryParse(q, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0)
                        scope.Counts.Add(new ScopeCount(ScopeKind.Door, n, evidence));
                }
        }

        foreach (var area in (l.Area ?? "").Split('/', ',', ';'))
        {
            var a = area.Trim();
            if (RoomRx().IsMatch(a.ToUpperInvariant())) Add(scope, ScopeKind.Room, a, ScopeItemStatus.InScope, evidence);
        }
    }

    /// <summary>
    /// The description split into clauses (commas, semicolons, " - ", brackets), each with whether it states an exclusion.
    /// "WD-1004 Shaker Base Cabinets, WC-1005 Not Included on Doors": WD-1004 in scope, WC-1005 excluded.
    /// </summary>
    public static IReadOnlyList<(string Clause, bool Excluded)> Clauses(string text) =>
        ClauseRx().Split(BracketRx().Replace(text, ";$1;"))
            .Select(c => c.Trim()).Where(c => c.Length > 0).Select(c => (c, ExclusionRx().IsMatch(c))).ToList();

    /// <summary>A bracketed remark of two or more words is a clause of its own; "(32)" stays in its clause.</summary>
    [GeneratedRegex(@"\(([^()]*\s[^()]*)\)")]
    private static partial Regex BracketRx();

    /// <summary>The tags in a piece of text ("MT-1001/1003" gives both).</summary>
    public static IEnumerable<string> Tags(string text)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in TagRx().Matches(text))
        {
            if (NotTags.Contains(m.Groups[1].Value)) continue;
            var t = $"{m.Groups[1].Value}-{m.Groups[2].Value}{m.Groups[3].Value}".ToUpperInvariant();
            if (seen.Add(t)) yield return t;
        }
        foreach (Match m in TagPairRx().Matches(text))
        {
            if (NotTags.Contains(m.Groups[1].Value)) continue;
            var t = $"{m.Groups[1].Value}-{m.Groups[3].Value}".ToUpperInvariant();
            if (seen.Add(t)) yield return t;
        }
    }

    private static IEnumerable<string> Numbers(string list, string pattern) =>
        Regex.Matches(list, pattern, RegexOptions.IgnoreCase).Select(m => m.Groups[1].Value.Trim().ToUpperInvariant()).Where(s => s.Length > 0).Distinct();

    /// <summary>
    /// An item: in scope wins over a weaker statement elsewhere (a tag listed in scope on one line and "not included"
    /// on another stays in scope, with both lines in the evidence), so the narrative never silently removes scope.
    /// </summary>
    private static void Add(ProjectScope scope, ScopeKind kind, string key, ScopeItemStatus status, string evidence)
    {
        var prev = scope.Find(kind, key);
        if (prev is null) { scope.Set(new ScopeItem(kind, key, status, ScopeSource.Narrative, evidence)); return; }
        if (prev.Status == status || prev.InScope) return;
        if (status == ScopeItemStatus.InScope) scope.Set(prev with { Status = status, Evidence = evidence });
    }

    /// <summary>Evidence text kept with an item: short, prices masked.</summary>
    public static string Clip(string text)
    {
        var t = MoneyRx().Replace(text ?? "", "[price]").Replace('\n', ' ').Trim();
        return t.Length > 90 ? t[..87] + "..." : t;
    }
}

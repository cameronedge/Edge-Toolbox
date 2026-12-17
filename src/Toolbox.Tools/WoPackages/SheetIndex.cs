using System.Text.RegularExpressions;
using Toolbox.Documents;

namespace Toolbox.Tools.WoPackages;

public enum SheetMatchKind
{
    /// <summary>Same sheet number (after normalizing "A7.26" / "A-726" / "A726").</summary>
    Exact,
    /// <summary>The ref has no suffix and the set holds only lettered/sub sheets of it (A811 -> A811A, A811B).</summary>
    Family,
    /// <summary>The ref has a suffix the set lacks; the base sheet was used (A726.1 -> A726).</summary>
    BaseSheet,
    /// <summary>Typed as a page number ("p12").</summary>
    PageNumber,
    None,
}

/// <summary>Where a sheet reference landed in the arch set.</summary>
public sealed record SheetMatch(string Ref, SheetMatchKind Kind, IReadOnlyList<int> Pages, IReadOnlyList<string> Sheets, string? Note)
{
    public bool Resolved => Pages.Count > 0;
}

/// <summary>Page -> sheet number map of an arch set, with lookups that tolerate how sheet numbers are written.</summary>
public sealed partial class SheetIndex
{
    private readonly Dictionary<string, List<int>> _byCanonical = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<int>> _byBase = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<int, string>? _titleOf;

    public int PageCount { get; }
    /// <summary>Sheet number as found on each page (null = none found).</summary>
    public IReadOnlyList<string?> SheetNumbers { get; }
    public IReadOnlyList<SheetKey?> Keys { get; }

    public SheetIndex(IReadOnlyList<string?> sheetNumbers, Func<int, string>? titleOf = null)
    {
        PageCount = sheetNumbers.Count;
        SheetNumbers = sheetNumbers;
        _titleOf = titleOf;
        var keys = new List<SheetKey?>(sheetNumbers.Count);
        for (int i = 0; i < sheetNumbers.Count; i++)
        {
            var k = SheetKey.Parse(sheetNumbers[i]);
            keys.Add(k);
            if (k is null) continue;
            Add(_byCanonical, k.Canonical, i);
            Add(_byBase, k.Base, i);
        }
        Keys = keys;
    }

    /// <summary>Reads every page's sheet number (prefetching the set first, in parallel).</summary>
    public static async Task<SheetIndex> BuildAsync(IPdfDocument doc, CancellationToken ct = default)
    {
        await doc.PrefetchAsync(ct).ConfigureAwait(false);
        var nums = Enumerable.Range(0, doc.PageCount).Select(doc.SheetNumber).ToList();
        return new SheetIndex(nums, i => TitleBlockText(doc, i));
    }

    private static void Add(Dictionary<string, List<int>> d, string key, int page)
    {
        if (!d.TryGetValue(key, out var l)) d[key] = l = [];
        l.Add(page);
    }

    /// <summary>All pages carrying this exact (normalized) sheet number.</summary>
    public IReadOnlyList<int> PagesOf(string sheet) =>
        SheetKey.Parse(sheet) is { } k && _byCanonical.TryGetValue(k.Canonical, out var l) ? l : [];

    /// <summary>Resolves a sheet reference ("A7.26", "A726", "p12") to pages of the set.</summary>
    public SheetMatch Resolve(string sheetRef)
    {
        var raw = (sheetRef ?? "").Trim();
        var pm = PageNoRx().Match(raw);
        if (pm.Success)
        {
            int p = int.Parse(pm.Groups["n"].Value) - 1;
            return p >= 0 && p < PageCount
                ? new SheetMatch(raw, SheetMatchKind.PageNumber, [p], [SheetNumbers[p] is { } sn ? SheetKey.Normalize(sn) : $"p{p + 1}"], null)
                : new SheetMatch(raw, SheetMatchKind.None, [], [], $"page {p + 1} is outside the set (1-{PageCount})");
        }

        var key = SheetKey.Parse(raw);
        if (key is null) return new SheetMatch(raw, SheetMatchKind.None, [], [], "not a sheet number");

        if (_byCanonical.TryGetValue(key.Canonical, out var exact))
        {
            var note = exact.Count > 1 ? $"{key} is on {exact.Count} pages ({string.Join(", ", exact.Select(p => $"p{p + 1}"))}); the first is used" : null;
            return new SheetMatch(raw, SheetMatchKind.Exact, [exact[0]], [key.Canonical], note);
        }

        if (_byBase.TryGetValue(key.Base, out var family))
        {
            if (key.IsPlain)
            {
                // A811 asked for, only A811A / A811B (or A811.1 / A811.2) in the set: take them all, in set order.
                var sheets = family.Select(p => Keys[p]!.Canonical).Distinct().ToList();
                var pages = sheets.Select(s => _byCanonical[s][0]).ToList();
                return new SheetMatch(raw, SheetMatchKind.Family, pages, sheets, $"{key} not in the set; used {string.Join(", ", sheets)}");
            }
            var plain = family.FirstOrDefault(p => Keys[p]!.IsPlain, -1);
            if (plain >= 0)
                return new SheetMatch(raw, SheetMatchKind.BaseSheet, [plain], [key.Base], $"{key} not in the set; used {key.Base}");
        }
        return new SheetMatch(raw, SheetMatchKind.None, [], [], $"sheet {key} is not in the set");
    }

    [GeneratedRegex(@"^(?:P|PG|PAGE|#)\s*\.?\s*(?<n>\d{1,4})$", RegexOptions.IgnoreCase)]
    private static partial Regex PageNoRx();

    // ---------------- Floor plans by level ----------------

    /// <summary>Level named in a WO builder description: "Level 1 FP" -> "1", "Level B1" -> "B1", "L2 Floor Plan" -> "2", "Roof FP" -> "ROOF".</summary>
    public static string? LevelOf(string description)
    {
        var d = (description ?? "").ToUpperInvariant();
        var m = LevelRx().Match(d);
        if (m.Success) return NormLevel(m.Groups["l"].Value);
        if (Regex.IsMatch(d, @"\bROOF\b")) return "ROOF";
        return null;
    }

    [GeneratedRegex(@"\b(?:LEVEL|LVL|FLOOR|L)\s*-?\s*(?<l>B?\d{1,2}|[A-Z]?\d{1,2})\b")]
    private static partial Regex LevelRx();

    private static string NormLevel(string l)
    {
        var m = Regex.Match(l, @"^(?<p>[A-Z]?)0*(?<n>\d+)$");
        return m.Success ? m.Groups["p"].Value + m.Groups["n"].Value : l;
    }

    /// <summary>
    /// The floor plan sheet for a level, found from the title block text ("FLOOR PLAN - LEVEL 01",
    /// "LEVEL 2 - FLOOR PLAN"). Reflected ceiling, enlarged, finish and furniture plans are skipped;
    /// among the rest, the lowest sheet number without a suffix wins. Null if none is found.
    /// </summary>
    public int? FindFloorPlan(string level)
    {
        if (_titleOf is null) return null;
        var want = NormLevel(level.ToUpperInvariant());
        var hits = new List<int>();
        for (int i = 0; i < PageCount; i++)
        {
            var title = _titleOf(i);
            if (title.Length == 0 || !title.Contains("FLOOR PLAN")) continue;
            if (Regex.IsMatch(title, @"REFLECTED|CEILING|ENLARGED|FINISH|FURNITURE|DEMO|POWER|LIGHTING|SIGNAGE|LIFE SAFETY|EGRESS|KEY PLAN")) continue;
            bool match = want == "ROOF"
                ? Regex.IsMatch(title, @"FLOOR PLAN\s*-?\s*ROOF\b") && !title.Contains("UPPER ROOF")
                : TitleLevels(title).Contains(want);
            if (match) hits.Add(i);
        }
        if (hits.Count == 0) return null;
        return hits.OrderBy(p => Keys[p] is { IsPlain: true } ? 0 : 1)
                   .ThenBy(p => Keys[p]?.Prefix == "A" ? 0 : 1)
                   .ThenBy(p => p).First();
    }

    private static HashSet<string> TitleLevels(string title)
    {
        var set = new HashSet<string>();
        foreach (Match m in Regex.Matches(title, @"\bLEVEL\s*-?\s*(?<l>B?\d{1,2})\b")) set.Add(NormLevel(m.Groups["l"].Value));
        return set;
    }

    /// <summary>
    /// Upper-case text of the title block area (right 40% of the sheet, lower 20%, above nothing smaller
    /// than 8 pt), words ordered top-down then left-right. Empty for scanned sheets.
    /// </summary>
    public static string TitleBlockText(IPdfDocument doc, int page)
    {
        try
        {
            var (w, h) = doc.PageSize(page);
            var words = doc.Words(page)
                .Where(x => x.Box.X + x.Box.W / 2 > w * 0.6 && x.Box.Y + x.Box.H / 2 > h * 0.8 && x.Box.H >= 6)
                .OrderBy(x => Math.Round((x.Box.Y + x.Box.H) / 6)).ThenBy(x => x.Box.X)
                .Select(x => x.Text);
            return Regex.Replace(string.Join(" ", words).ToUpperInvariant(), @"\s+", " ");
        }
        catch (Exception)
        {
            return "";
        }
    }
}

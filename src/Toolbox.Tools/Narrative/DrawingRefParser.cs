using System.Text.RegularExpressions;

namespace Toolbox.Tools.Narrative;

/// <summary>
/// One drawing reference: detail/section/elevation number (null = whole sheet) on a sheet.
/// Raw is the text it came from. Inferred = built from a details-only line followed by a bare
/// sheet line (e.g. "2-3-4\nA750"), which a person should glance at. InsideRange = a sheet between the ends of a
/// sheet range ("A501 - A546"); a missing one is not an error (ranges skip numbers).
/// </summary>
public sealed record DrawingRef(string? Detail, string Sheet, string Raw, bool Inferred = false, bool InsideRange = false)
{
    public override string ToString() => Detail is null ? Sheet : $"{Detail}/{Sheet}";
}

public sealed record RefParseResult(IReadOnlyList<DrawingRef> Refs, IReadOnlyList<string> Unparsed);

/// <summary>
/// Parses narrative reference cells (cols F "Floor Plan Page" and G "Elevation, Detail, Section Plan"):
///   "1/A726"              -> (1, A726)
///   "1A to 1D/A726"       -> (1A, A726) (1B, A726) (1C, A726) (1D, A726)
///   "1-2-3-4/A730"        -> (1..4, A730)   dashes are LISTS on these drawings, not ranges
///   "13,14/A731"          -> (13, A731) (14, A731)
///   "A710"                -> (null, A710)
///   "A7.10"               -> (null, A7.10)
///   "A710 5/A758"         -> (null, A710) (5, A758)
///   multi-line cells, and "2-3-4\nA750" (details on one line, sheet on the next; Inferred)
/// Text that is not a reference is kept verbatim in Unparsed, never dropped.
/// </summary>
public static partial class DrawingRefParser
{
    private const string Detail = @"\d{1,3}[A-Z]?";
    private const string Sep = @"\s*(?:-|,|&|\s(?:TO|THRU)\s)\s*";
    private const string Sheet = @"[A-Z]{1,3}-?\d{1,4}(?:\.\d{1,3})?";

    [GeneratedRegex($@"(?<![A-Z0-9.])(?<d>{Detail}(?:{Sep}{Detail})*)\s*/\s*(?<s>{Sheet})\b", RegexOptions.IgnoreCase)]
    private static partial Regex RefRx();

    // A bare sheet needs 2+ digits ("A710") or a dotted number ("A7.10"), so words like "A1" are not taken as sheets.
    [GeneratedRegex($@"(?<![\w/.])(?<s>[A-Z]{{1,3}}-?(?:\d{{1,4}}\.\d{{1,3}}|\d{{2,4}}))(?![\w/]|\.\d)", RegexOptions.IgnoreCase)]
    private static partial Regex BareSheetRx();

    [GeneratedRegex(@"(?<![\w/.])(?<p>[A-Z]{1,3})(?<n1>\d{2,4})\s*(?:-|\sTO\s|\sTHRU\s)\s*\k<p>(?<n2>\d{2,4})(?![\w/.])", RegexOptions.IgnoreCase)]
    private static partial Regex SheetRangeRx();

    [GeneratedRegex($@"^\s*(?<d>{Detail}(?:{Sep}{Detail})*)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex DetailsOnlyRx();

    [GeneratedRegex($@"^\s*{Sheet}\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SheetOnlyRx();

    [GeneratedRegex(@"^(?<n>\d{1,3})(?<l>[A-Z]?)$", RegexOptions.IgnoreCase)]
    private static partial Regex DetailPartsRx();

    [GeneratedRegex(@"^[\s,;&+]*$")]
    private static partial Regex JunkRx();

    public static RefParseResult Parse(string? cell)
    {
        var refs = new List<DrawingRef>();
        var unparsed = new List<string>();
        if (string.IsNullOrWhiteSpace(cell)) return new(refs, unparsed);

        var lines = cell.Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            // "2-3-4-5" on one line and "A750" on the next.
            if (DetailsOnlyRx().IsMatch(line) && i + 1 < lines.Count && SheetOnlyRx().IsMatch(lines[i + 1]))
            {
                var sheet = NormalizeSheet(lines[i + 1]);
                foreach (var d in ExpandDetails(DetailsOnlyRx().Match(line).Groups["d"].Value))
                    refs.Add(new DrawingRef(d, sheet, $"{line}\n{lines[i + 1]}", Inferred: true));
                i++;
                continue;
            }

            var rest = line;
            foreach (Match m in RefRx().Matches(line))
            {
                var sheet = NormalizeSheet(m.Groups["s"].Value);
                foreach (var d in ExpandDetails(m.Groups["d"].Value))
                    refs.Add(new DrawingRef(d, sheet, m.Value.Trim()));
                rest = rest.Replace(m.Value, " ");
            }
            // Sheet ranges: "A501 - A546", "ID134-ID137" (every sheet in between, at most 100).
            foreach (Match m in SheetRangeRx().Matches(rest))
            {
                int n1 = int.Parse(m.Groups["n1"].Value), n2 = int.Parse(m.Groups["n2"].Value);
                if (n2 <= n1 || n2 - n1 > 100) continue;
                var prefix = m.Groups["p"].Value.ToUpperInvariant();
                int width = m.Groups["n1"].Value.Length;
                for (int n = n1; n <= n2; n++)
                    refs.Add(new DrawingRef(null, prefix + n.ToString().PadLeft(width, '0'), m.Value.Trim(), InsideRange: n != n1 && n != n2));
                rest = rest.Replace(m.Value, " ");
            }
            foreach (Match m in BareSheetRx().Matches(rest))
            {
                refs.Add(new DrawingRef(null, NormalizeSheet(m.Groups["s"].Value), m.Value.Trim()));
            }
            rest = BareSheetRx().Replace(rest, " ");
            if (!JunkRx().IsMatch(rest)) unparsed.Add(line);
        }
        return new(Distinct(refs), unparsed);
    }

    /// <summary>"1-2-3" -> 1,2,3; "1A to 1D" -> 1A..1D; "3 to 6" -> 3..6; "13,14" -> 13,14.</summary>
    public static IReadOnlyList<string> ExpandDetails(string details)
    {
        var result = new List<string>();
        // Split "x TO y" / "x THRU y" first, keeping them as range pairs.
        var tokens = Regex.Split(details.Trim(), @"\s*(-|,|&|\s(?:TO|THRU)\s)\s*", RegexOptions.IgnoreCase);
        // tokens alternate: value, sep, value, sep, ...
        for (int i = 0; i < tokens.Length; i += 2)
        {
            var value = tokens[i].Trim().ToUpperInvariant();
            if (value.Length == 0) continue;
            var sep = i + 1 < tokens.Length ? tokens[i + 1].Trim().ToUpperInvariant() : "";
            if ((sep == "TO" || sep == "THRU") && i + 2 < tokens.Length)
            {
                var end = tokens[i + 2].Trim().ToUpperInvariant();
                var range = ExpandRange(value, end);
                result.AddRange(range ?? [value, end]);
                i += 2; // consumed the end value; its following separator is handled by the loop
                continue;
            }
            result.Add(value);
        }
        return result.Distinct().ToList();
    }

    private static IReadOnlyList<string>? ExpandRange(string from, string to)
    {
        var a = DetailPartsRx().Match(from);
        var b = DetailPartsRx().Match(to);
        if (!a.Success || !b.Success) return null;
        int na = int.Parse(a.Groups["n"].Value), nb = int.Parse(b.Groups["n"].Value);
        string la = a.Groups["l"].Value, lb = b.Groups["l"].Value;
        if (la.Length == 1 && lb.Length == 1 && na == nb && la[0] <= lb[0])
            return Enumerable.Range(la[0], lb[0] - la[0] + 1).Select(c => $"{na}{(char)c}").ToList();
        if (la.Length == 0 && lb.Length == 0 && na <= nb && nb - na <= 50)
            return Enumerable.Range(na, nb - na + 1).Select(n => n.ToString()).ToList();
        return null;
    }

    private static string NormalizeSheet(string s) => s.Trim().ToUpperInvariant();

    private static List<DrawingRef> Distinct(List<DrawingRef> refs)
    {
        var seen = new HashSet<(string?, string)>();
        return refs.Where(r => seen.Add((r.Detail, r.Sheet))).ToList();
    }
}

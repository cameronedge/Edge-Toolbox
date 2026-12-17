using System.Text.RegularExpressions;

namespace Toolbox.Documents.Pdf;

/// <summary>A word plus the font size it was set in, for title-block heuristics.</summary>
public readonly record struct SizedWord(string Text, RectPt Box, double Size);

/// <summary>
/// Finds the sheet number in a title block: text shaped like A7.01 / A-701 / AD01.02 / ID-201 / G010,
/// in the lower-right part of the sheet, set in the largest font there.
/// </summary>
public static partial class SheetNumberFinder
{
    // 1-3 letter discipline prefix, optional separator, 1-4 digits, optional .xx/-xx part, optional suffix letter.
    [GeneratedRegex(@"^[A-Z]{1,3}[-.]?\d{1,4}(?:[.-]\d{1,3})?[A-Z]?$")]
    private static partial Regex Pattern();

    // Things that look like sheet numbers but are not (revision tags, sizes, dates, scales).
    [GeneratedRegex(@"^(?:NO|REV|R|SK|ASI|RFI|PR|CO|BL|SF|LF|EA|FT|IN|PSF|PLF|TYP)[-.]?\d")]
    private static partial Regex Excluded();

    public static bool LooksLikeSheetNumber(string s)
    {
        s = s.Trim().ToUpperInvariant();
        return s.Length is >= 2 and <= 12 && Pattern().IsMatch(s) && !Excluded().IsMatch(s);
    }

    /// <summary>Picks the sheet number from the words of one page (API frame, top-left points).</summary>
    public static string? Find(IReadOnlyList<SizedWord> words, double pageW, double pageH)
    {
        if (words.Count == 0 || pageW <= 0 || pageH <= 0) return null;
        var tokens = Candidates(words);
        foreach (var (minX, minY) in new[] { (0.75, 0.55), (0.5, 0.5), (0.0, 0.0) })
        {
            SizedWord? best = null;
            double bestScore = double.MinValue;
            foreach (var w in tokens)
            {
                double cx = (w.Box.X + w.Box.W / 2) / pageW, cy = (w.Box.Y + w.Box.H / 2) / pageH;
                if (cx < minX || cy < minY) continue;
                if (!LooksLikeSheetNumber(w.Text)) continue;
                // Size dominates; position toward the bottom-right breaks ties.
                double score = w.Size * 10 + cx + cy;
                if (score > bestScore) { bestScore = score; best = w; }
            }
            if (best is { } b) return Normalize(b.Text);
        }
        return null;
    }

    private static string Normalize(string s) => s.Trim().ToUpperInvariant();

    /// <summary>The words themselves plus runs of 2-3 tightly spaced words on one line, joined without spaces.</summary>
    private static List<SizedWord> Candidates(IReadOnlyList<SizedWord> words)
    {
        var list = new List<SizedWord>(words.Count);
        foreach (var w in words) list.Add(w with { Text = w.Text.Trim().TrimEnd(',', ';', ':') });
        var byLine = words.Where(w => w.Text.Length <= 8).OrderBy(w => Math.Round(w.Box.Y + w.Box.H, 0)).ThenBy(w => w.Box.X).ToList();
        for (int i = 0; i < byLine.Count; i++)
        {
            var acc = byLine[i];
            for (int j = i + 1; j < Math.Min(byLine.Count, i + 3); j++)
            {
                var n = byLine[j];
                double gap = n.Box.X - (acc.Box.X + acc.Box.W);
                double tol = Math.Max(acc.Size, n.Size) * 0.6;
                if (Math.Abs((n.Box.Y + n.Box.H) - (acc.Box.Y + acc.Box.H)) > tol * 0.5 || gap < -tol || gap > tol) break;
                acc = new SizedWord(acc.Text + n.Text,
                    new RectPt(acc.Box.X, Math.Min(acc.Box.Y, n.Box.Y), n.Box.X + n.Box.W - acc.Box.X, Math.Max(acc.Box.Y + acc.Box.H, n.Box.Y + n.Box.H) - Math.Min(acc.Box.Y, n.Box.Y)),
                    Math.Max(acc.Size, n.Size));
                list.Add(acc);
            }
        }
        return list;
    }
}

using System.Text.RegularExpressions;
using Toolbox.Documents;
using Toolbox.Tools.Narrative;
using Toolbox.Tools.WoPackages;

namespace Toolbox.Tools.ShopReview;

/// <summary>One line of page text and its box (page points, top-left origin).</summary>
public sealed record TextLine(string Text, RectPt Box);

/// <summary>Sheet numbers + titles of every page of a set, and text helpers for the review.</summary>
public static partial class SheetMapper
{
    public static async Task<IReadOnlyList<SheetEntry>> MapAsync(IPdfDocument doc, CancellationToken ct = default)
    {
        await doc.PrefetchAsync(ct).ConfigureAwait(false);
        var list = new List<SheetEntry>(doc.PageCount);
        for (int i = 0; i < doc.PageCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            var num = doc.SheetNumber(i);
            list.Add(new SheetEntry(i, num is null ? null : SheetKeyDisplay(num), TitleOf(doc, i)));
        }
        return list;
    }

    /// <summary>Sheet number as printed but upper case and trimmed ("A10.00", "U-06A").</summary>
    private static string SheetKeyDisplay(string s) => s.Trim().ToUpperInvariant();

    /// <summary>
    /// Title from the title block: the text between "SHEET TITLE" and "SHEET NUMBER" (arch title blocks),
    /// else a parenthesised view title near the title block ("UNIT DOORS (TYPE 1)"); empty if none.
    /// </summary>
    public static string TitleOf(IPdfDocument doc, int page)
    {
        try
        {
            var tb = SheetIndex.TitleBlockText(doc, page);
            var m = TitleRx().Match(tb);
            if (m.Success) return Clean(m.Groups["t"].Value);
            var (w, h) = doc.PageSize(page);
            var lines = Lines(doc.Words(page)).Where(l => l.Box.X > w * 0.6 && l.Box.Y > h * 0.6);
            var named = lines.Select(l => l.Text.ToUpperInvariant()).FirstOrDefault(t => ViewTitleRx().IsMatch(t));
            return named is null ? "" : Clean(named);
        }
        catch (Exception)
        {
            return "";
        }
    }

    private static string Clean(string s)
    {
        s = Regex.Replace(s, @"\s+", " ").Trim(' ', ':', '-');
        return s.Length > 80 ? s[..80].TrimEnd() : s;
    }

    [GeneratedRegex(@"SHEET TITLE:?\s*(?<t>.{3,120}?)\s*(?:SHEET NUMBER|SHEET NO\b|DRAWING NUMBER|$)")]
    private static partial Regex TitleRx();

    [GeneratedRegex(@"^[A-Z][A-Z &/\-]{3,40}\([A-Z0-9 \-]{1,20}\)$")]
    private static partial Regex ViewTitleRx();

    /// <summary>Groups words into reading-order lines (same baseline band, small gaps).</summary>
    public static IReadOnlyList<TextLine> Lines(IReadOnlyList<PdfWord> words)
    {
        var result = new List<TextLine>();
        var sorted = words.Where(w => w.Box.H > 0).OrderBy(w => w.Box.Y + w.Box.H).ThenBy(w => w.Box.X).ToList();
        var used = new bool[sorted.Count];
        for (int i = 0; i < sorted.Count; i++)
        {
            if (used[i]) continue;
            used[i] = true;
            var cur = new List<PdfWord> { sorted[i] };
            double bottom = sorted[i].Box.Y + sorted[i].Box.H, hgt = sorted[i].Box.H;
            for (int j = i + 1; j < sorted.Count; j++)
            {
                var w = sorted[j];
                if (w.Box.Y + w.Box.H - bottom > hgt * 0.5) break;
                if (used[j] || Math.Abs(w.Box.Y + w.Box.H - bottom) > hgt * 0.4 || Math.Abs(w.Box.H - hgt) > hgt * 0.5) continue;
                var last = cur[^1];
                double gap = w.Box.X - (last.Box.X + last.Box.W);
                if (gap < -hgt || gap > hgt * 1.5) continue;
                cur.Add(w); used[j] = true;
            }
            double x0 = cur.Min(c => c.Box.X), y0 = cur.Min(c => c.Box.Y);
            double x1 = cur.Max(c => c.Box.X + c.Box.W), y1 = cur.Max(c => c.Box.Y + c.Box.H);
            result.Add(new TextLine(string.Join(" ", cur.Select(c => c.Text)), new RectPt(x0, y0, x1 - x0, y1 - y0)));
        }
        return result.OrderBy(l => Math.Round(l.Box.Y / 4)).ThenBy(l => l.Box.X).ToList();
    }

    /// <summary>Arch references printed on a page: "10/A09.00", "Arch Ref: A10.00", bare sheet numbers in notes.</summary>
    public static IReadOnlyList<DrawingRef> RefsOn(IReadOnlyList<TextLine> lines) =>
        DrawingRefParser.Parse(string.Join("\n", lines.Select(l => l.Text))).Refs;
}

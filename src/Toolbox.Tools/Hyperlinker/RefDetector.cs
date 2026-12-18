using System.Text;
using System.Text.RegularExpressions;
using Toolbox.Documents;
using Toolbox.Documents.Pdf;

namespace Toolbox.Tools.Hyperlinker;

public enum RefKind
{
    /// <summary>Circle with the detail number over the sheet number ("3" above "A501").</summary>
    DetailBubble,
    /// <summary>"3/A501", "SEE 3/A-501", "RE: 1/A01.15", "1-2-3/A730".</summary>
    Inline,
    /// <summary>Sheet number in an elevation marker with 1-4 elevation numbers around it.</summary>
    ElevationMarker,
    /// <summary>A sheet number on its own ("REFER TO A501", sheet index, notes).</summary>
    SheetOnly,
}

/// <summary>One clickable part of a reference: a detail number (or "" for the whole ref) and its box.</summary>
public sealed record RefPart(string Detail, RectPt Box);

/// <summary>A reference found on a page. Boxes are API frame points (top-left).</summary>
public sealed record DrawingRef(
    int Page, RefKind Kind, string Sheet, IReadOnlyList<string> Details, RectPt Box,
    IReadOnlyList<RefPart> Parts, bool Known, string Text)
{
    public bool HasDetail => Details.Count > 0;
}

/// <summary>
/// Finds drawing references on a page from positioned words: detail/section bubbles (stacked or inline),
/// elevation markers, "SEE / REFER TO" notes and plain sheet callouts.
/// </summary>
public static partial class RefDetector
{
    [GeneratedRegex(@"^[A-Z]?\d{1,3}[A-Z]?$")]
    private static partial Regex DetailRx();

    private const string SheetPat = @"[A-Z]{1,3}[-.]?\d{1,4}(?:[.-]\d{1,3})?[A-Z]?";
    private const string DetPat = @"[A-Z]?\d{1,3}[A-Z]?";

    [GeneratedRegex(@"(?<![A-Z0-9/.])(?<d>" + DetPat + @"(?:\s*[,&]\s*" + DetPat + @"|-" + DetPat + @")*)\s*/\s*(?<s>" + SheetPat + @")(?![A-Z0-9])")]
    private static partial Regex InlineRx();

    [GeneratedRegex(@"\b(?:DETAIL|DTL|SECTION|SECT|ELEVATION|ELEV)\.?\s+(?<d>" + DetPat + @")\s+(?:ON|AT)\s+(?:SHEET\s+|SHT\.?\s+)?(?<s>" + SheetPat + @")(?![A-Z0-9])")]
    private static partial Regex OnSheetRx();

    /// <summary>Upper-case text with wrapping punctuation removed ("(A501)," -> "A501").</summary>
    public static string Clean(string t) => t.Trim().ToUpperInvariant().Trim('(', ')', '[', ']', ',', ';', ':', '"', '\'').TrimEnd('.');

    public static bool IsDetailNumber(string t) => DetailRx().IsMatch(Clean(t)) && Clean(t) != "0";

    public static bool IsSheetLike(string t)
    {
        var c = Clean(t);
        return c.Length >= 2 && SheetNumberFinder.LooksLikeSheetNumber(c) && c.Any(char.IsDigit) && char.IsLetter(c[0]);
    }

    /// <summary>
    /// References on one page. <paramref name="isKnownSheet"/> says whether a sheet text names a sheet of the
    /// target set(s); plain sheet callouts and elevation markers are only reported for known sheets, bubbles and
    /// inline refs are reported either way (unknown = unresolved).
    /// </summary>
    public static List<DrawingRef> Detect(int page, IReadOnlyList<SizedWord> words, double pageW, double pageH,
        string? ownSheet, Func<string, bool> isKnownSheet)
    {
        var refs = new List<DrawingRef>();
        var used = new bool[words.Count];
        string own = Norm(ownSheet);

        // 1. Inline refs on joined text lines ("3/A501", "3 / A-501", "DETAIL 3 ON A501").
        foreach (var line in Lines(words))
        {
            foreach (var rx in new[] { InlineRx(), OnSheetRx() })
            {
                foreach (Match m in rx.Matches(line.Text))
                {
                    var sheet = m.Groups["s"].Value;
                    if (!SheetNumberFinder.LooksLikeSheetNumber(sheet)) continue;
                    var idx = line.WordsIn(m.Index, m.Length);
                    if (idx.Count == 0 || idx.Any(i => used[i])) continue;
                    var details = SplitDetails(m.Groups["d"].Value);
                    if (details.Count == 0) continue;
                    foreach (var i in idx) used[i] = true;
                    var box = Union(idx.Select(i => words[i].Box));
                    var h = idx.Max(i => words[i].Box.H);
                    box = Inflate(box, h * 0.15);
                    refs.Add(new DrawingRef(page, RefKind.Inline, Clean(sheet), details, box, [new RefPart("", box)], isKnownSheet(Clean(sheet)), m.Value));
                }
            }
        }

        // 2. Sheet tokens: stacked bubbles, elevation markers, plain callouts.
        var sheetIdx = Enumerable.Range(0, words.Count).Where(i => !used[i] && IsSheetLike(words[i].Text)).ToList();
        var isSheetWord = new bool[words.Count];
        foreach (var i in sheetIdx) isSheetWord[i] = true;
        var numberIdx = Enumerable.Range(0, words.Count).Where(i => !isSheetWord[i] && IsDetailNumber(words[i].Text)).ToList();

        foreach (var si in sheetIdx.OrderBy(i => words[i].Box.Y).ThenBy(i => words[i].Box.X))
        {
            if (used[si]) continue;
            var s = words[si];
            var sheet = Clean(s.Text);
            bool known = isKnownSheet(sheet);
            bool self = Norm(sheet) == own && own.Length > 0;
            double sh = s.Box.H, scx = Cx(s.Box);

            // a. Stacked bubble: number right above the sheet, centred on it.
            int best = -1; double bestD = double.MaxValue;
            foreach (var ni in numberIdx)
            {
                if (used[ni]) continue;
                var n = words[ni];
                double gap = s.Box.Y - (n.Box.Y + n.Box.H);
                if (gap < -0.3 * sh || gap > 1.6 * Math.Max(sh, n.Box.H)) continue;
                if (Math.Abs(Cx(n.Box) - scx) > Math.Max(0.5 * s.Box.W, sh)) continue;
                if (n.Size > 1.6 * s.Size || n.Size < 0.5 * s.Size) continue;
                double d = Math.Abs(gap) + Math.Abs(Cx(n.Box) - scx);
                if (d < bestD) { bestD = d; best = ni; }
            }
            if (best >= 0)
            {
                var n = words[best];
                var union = Union([n.Box, s.Box]);
                if (self && HasTitleRight(words, union, s.Size)) { used[si] = used[best] = true; continue; } // a view title, not a ref
                if (!known && !LooksLikeBubbleSheet(sheet)) continue;
                used[si] = used[best] = true;
                var box = Bubble(union);
                refs.Add(new DrawingRef(page, RefKind.DetailBubble, sheet, [Clean(n.Text)], box, [new RefPart("", box)], known, $"{Clean(n.Text)}/{sheet}"));
                continue;
            }
            if (!known || self) continue;

            // Sheet number inside a sentence: a plain callout ("REFER TO A501 FOR ...").
            bool inSentence = Neighbours(words, si).Any(w => Clean(w.Text).Count(char.IsLetter) >= 2 && !IsSheetLike(w.Text));
            // Or inside a block of note text (markers stand alone in the drawing).
            if (!inSentence)
            {
                int wordy = 0;
                foreach (var w in words)
                {
                    if (Math.Abs(Cx(w.Box) - scx) > s.Box.W / 2 + 4 * sh || Math.Abs(Cy(w.Box) - Cy(s.Box)) > 3 * sh) continue;
                    var c = Clean(w.Text);
                    if (c.Count(char.IsLetter) >= 2 && !IsSheetLike(c) && c != "SIM" && c != "TYP") wordy++;
                }
                inSentence = wordy >= 2;
            }

            // b. Elevation marker: 1-4 elevation numbers around the sheet number.
            if (!inSentence)
            {
                var near = numberIdx.Where(ni => !used[ni])
                    .Select(ni => (ni, w: words[ni]))
                    .Where(x => x.w.Size <= 1.6 * s.Size && x.w.Size >= 0.5 * s.Size
                                && Math.Max(x.w.Box.W, x.w.Box.H) >= 0.75 * sh && x.w.Box.H >= 0.5 * x.w.Box.W // not a sliver of rotated dimension text
                                && Math.Abs(Cx(x.w.Box) - scx) <= s.Box.W / 2 + 4 * sh
                                && Math.Abs(Cy(x.w.Box) - Cy(s.Box)) <= 5 * sh)
                    .OrderBy(x => Dist(x.w.Box, s.Box)).Take(4).ToList();
                if (near.Count > 0)
                {
                    var parts = new List<RefPart>();
                    foreach (var (ni, w) in near)
                    {
                        used[ni] = true;
                        parts.Add(new RefPart(Clean(w.Text), Bubble(Inflate(w.Box, w.Box.H * 0.2))));
                    }
                    used[si] = true;
                    var sbox = Inflate(s.Box, sh * 0.25);
                    parts.Insert(0, new RefPart("", sbox));
                    var all = Union(parts.Select(p => p.Box));
                    refs.Add(new DrawingRef(page, RefKind.ElevationMarker, sheet, parts.Skip(1).Select(p => p.Detail).Distinct().ToList(), all, parts, true,
                        $"{sheet} ({string.Join(",", parts.Skip(1).Select(p => p.Detail))})"));
                    continue;
                }
            }

            // c. Plain sheet callout.
            used[si] = true;
            var b = Inflate(s.Box, sh * 0.2);
            refs.Add(new DrawingRef(page, RefKind.SheetOnly, sheet, [], b, [new RefPart("", b)], true, sheet));
        }
        return refs;
    }

    private static bool LooksLikeBubbleSheet(string sheet) => SheetNumberFinder.LooksLikeSheetNumber(sheet) && sheet.Count(char.IsDigit) >= 2;

    /// <summary>Title text right of a bubble (larger than the bubble text): the bubble is a view title.</summary>
    internal static bool HasTitleRight(IReadOnlyList<SizedWord> words, RectPt bubble, double bubbleSize)
    {
        double h = bubble.H;
        foreach (var w in words)
        {
            if (w.Box.X < bubble.X + bubble.W - 1 || w.Box.X > bubble.X + bubble.W + 1.5 * h) continue;
            if (Cy(w.Box) < bubble.Y - 0.2 * h || Cy(w.Box) > bubble.Y + bubble.H) continue;
            if (w.Size < 1.2 * bubbleSize) continue;
            if (Clean(w.Text).Any(char.IsLetter) || IsDetailNumber(w.Text)) return true;
        }
        return false;
    }

    private static IEnumerable<SizedWord> Neighbours(IReadOnlyList<SizedWord> words, int i)
    {
        var s = words[i];
        double h = s.Box.H;
        for (int k = 0; k < words.Count; k++)
        {
            if (k == i) continue;
            var w = words[k];
            if (Math.Abs(Cy(w.Box) - Cy(s.Box)) > 0.5 * h) continue;
            double gapL = s.Box.X - (w.Box.X + w.Box.W), gapR = w.Box.X - (s.Box.X + s.Box.W);
            if ((gapL >= -1 && gapL <= 1.5 * h) || (gapR >= -1 && gapR <= 1.5 * h)) yield return w;
        }
    }

    internal static List<string> SplitDetails(string d)
    {
        var parts = Regex.Split(d.Trim(), @"\s*[,&\-]\s*").Where(p => p.Length > 0).Select(Clean).ToList();
        return parts.All(p => DetailRx().IsMatch(p)) ? parts.Distinct().ToList() : [];
    }

    internal static string Norm(string? sheet) => Toolbox.Tools.WoPackages.SheetKey.Normalize(sheet);

    // ---------------- geometry ----------------

    internal static double Cx(RectPt r) => r.X + r.W / 2;
    internal static double Cy(RectPt r) => r.Y + r.H / 2;

    internal static RectPt Union(IEnumerable<RectPt> rs)
    {
        double l = double.MaxValue, t = double.MaxValue, r = double.MinValue, b = double.MinValue;
        foreach (var x in rs) { l = Math.Min(l, x.X); t = Math.Min(t, x.Y); r = Math.Max(r, x.X + x.W); b = Math.Max(b, x.Y + x.H); }
        return new RectPt(l, t, r - l, b - t);
    }

    internal static RectPt Inflate(RectPt r, double d) => new(r.X - d, r.Y - d, r.W + 2 * d, r.H + 2 * d);

    /// <summary>Square around a bubble's text (roughly the circle's bounding box).</summary>
    internal static RectPt Bubble(RectPt text)
    {
        double side = Math.Max(text.W, text.H) * 1.2;
        return new RectPt(Cx(text) - side / 2, Cy(text) - side / 2, side, side);
    }

    private static double Dist(RectPt a, RectPt b) => Math.Abs(Cx(a) - Cx(b)) + Math.Abs(Cy(a) - Cy(b));

    // ---------------- text lines ----------------

    internal sealed class TextLine
    {
        public required string Text { get; init; }
        public required List<(int Word, int Start, int End)> Spans { get; init; }
        public List<int> WordsIn(int start, int length) =>
            Spans.Where(s => s.End > start && s.Start < start + length).Select(s => s.Word).ToList();
    }

    /// <summary>Words grouped into text lines (left to right), joined with single spaces.</summary>
    internal static List<TextLine> Lines(IReadOnlyList<SizedWord> words)
    {
        var order = Enumerable.Range(0, words.Count).OrderBy(i => Cy(words[i].Box)).ThenBy(i => words[i].Box.X).ToList();
        var groups = new List<List<int>>();
        foreach (var i in order)
        {
            var w = words[i];
            List<int>? hit = null;
            for (int g = groups.Count - 1; g >= 0 && g >= groups.Count - 40; g--)
            {
                var last = words[groups[g][^1]];
                if (Math.Abs(Cy(last.Box) - Cy(w.Box)) <= 0.35 * Math.Min(last.Box.H, w.Box.H)
                    && Math.Max(last.Size, w.Size) <= 1.6 * Math.Max(0.1, Math.Min(last.Size, w.Size)))
                { hit = groups[g]; break; }
            }
            if (hit is null) groups.Add([i]); else hit.Add(i);
        }
        var lines = new List<TextLine>();
        foreach (var g in groups)
        {
            g.Sort((a, b) => words[a].Box.X.CompareTo(words[b].Box.X));
            var run = new List<int>();
            void Flush()
            {
                if (run.Count == 0) return;
                var sb = new StringBuilder();
                var spans = new List<(int, int, int)>();
                foreach (var k in run)
                {
                    if (sb.Length > 0) sb.Append(' ');
                    int st = sb.Length;
                    sb.Append(words[k].Text.ToUpperInvariant());
                    spans.Add((k, st, sb.Length));
                }
                lines.Add(new TextLine { Text = sb.ToString(), Spans = spans });
                run = [];
            }
            foreach (var k in g)
            {
                if (run.Count > 0)
                {
                    var p = words[run[^1]];
                    double gap = words[k].Box.X - (p.Box.X + p.Box.W);
                    if (gap > 1.5 * Math.Max(p.Box.H, words[k].Box.H)) Flush();
                }
                run.Add(k);
            }
            Flush();
        }
        return lines;
    }
}

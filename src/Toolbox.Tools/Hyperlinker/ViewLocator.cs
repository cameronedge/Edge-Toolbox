using Toolbox.Documents;
using Toolbox.Documents.Pdf;
using static Toolbox.Tools.Hyperlinker.RefDetector;

namespace Toolbox.Tools.Hyperlinker;

/// <summary>A drawing view on a sheet: its detail number, title anchor and estimated extent (API frame points).</summary>
public sealed record ViewArea(string Detail, RectPt Anchor, RectPt Area, string Title);

/// <summary>
/// Finds the views on a sheet from their titles, and estimates each view's extent.
/// A view title is either a large detail number with the title text right of it ("3  CSNK - ELEVATION G"),
/// or a bubble with the number over this sheet's number, title text right of it ("4D/A726  G216 - RR - ELEV D").
/// The view is the area above its title: left at the title (snapped to a viewport border), right at the next
/// title in the row (or the drawing area edge), top at the nearest title above (or the drawing area top).
/// </summary>
public static class ViewLocator
{
    private sealed class Anchor
    {
        public required string Detail { get; init; }
        public required RectPt Box { get; init; }
        public required double TitleRight { get; init; }
        public required string Title { get; init; }
        public double Left, Right, Top, Bottom;
        public double H => Box.H;
    }

    public static List<ViewArea> Find(IReadOnlyList<SizedWord> words, IReadOnlyList<PageLine> lines, double pageW, double pageH, string? ownSheet)
    {
        if (words.Count == 0) return [];
        var anchors = FindAnchors(words, pageW, pageH, ownSheet);
        if (anchors.Count == 0) return [];

        var vLines = lines.Where(l => l.IsVertical).ToList();
        var hLines = lines.Where(l => l.IsHorizontal).ToList();

        // Drawing area: right edge = first long vertical line right of every title (title block / notes border).
        double maxTitle = anchors.Max(a => a.TitleRight);
        double drawRight = vLines.Where(l => l.Length >= 0.5 * pageH && l.X1 > maxTitle + 2 && l.X1 < 0.985 * pageW)
                                 .Select(l => l.X1).DefaultIfEmpty(double.NaN).Min();
        bool edgeFromLine = !double.IsNaN(drawRight);
        if (!edgeFromLine) drawRight = Math.Max(maxTitle + 10, 0.86 * pageW);
        double drawTop = hLines.Where(l => l.Length >= 0.4 * pageW && l.Y1 < 0.05 * pageH).Select(l => l.Y1).DefaultIfEmpty(0.015 * pageH).Max();
        double drawLeft = vLines.Where(l => l.Length >= 0.5 * pageH && l.X1 < 0.12 * pageW && l.X1 < anchors.Min(a => a.Box.X))
                                .Select(l => l.X1).DefaultIfEmpty(0.015 * pageW).Max();

        // Left edges (snapped to a viewport border just left of the title, if any).
        foreach (var a in anchors)
        {
            a.Left = a.Box.X - 0.4 * a.H;
            var snap = vLines.Where(l => l.X1 <= a.Box.X && l.X1 >= a.Box.X - 3 * a.H && l.Y1 <= a.Box.Y + a.H && l.Y2 >= a.Box.Y - 2 * a.H)
                             .Select(l => l.X1).DefaultIfEmpty(double.NaN).Max();
            if (!double.IsNaN(snap)) a.Left = snap;
            a.Left = Math.Max(a.Left, drawLeft);
            a.Bottom = Math.Min(pageH, a.Box.Y + a.Box.H + 0.3 * a.H);
        }

        // Typical column spacing (for the last view of a row when there is no border line).
        var gaps = new List<double>();
        foreach (var a in anchors)
        {
            var next = anchors.Where(b => b != a && b.Box.X > a.Box.X + a.Box.W && Math.Abs(Cy(b.Box) - Cy(a.Box)) < 1.5 * a.H)
                              .OrderBy(b => b.Box.X).FirstOrDefault();
            if (next is not null) gaps.Add(next.Left - a.Left);
        }
        double spacing = gaps.Count > 0 ? gaps.OrderBy(g => g).ElementAt(gaps.Count / 2) : double.NaN;

        foreach (var a in anchors)
        {
            var next = anchors.Where(b => b != a && b.Box.X > a.Box.X + a.Box.W && Math.Abs(Cy(b.Box) - Cy(a.Box)) < 1.5 * a.H)
                              .OrderBy(b => b.Box.X).FirstOrDefault();
            if (next is not null) a.Right = next.Left - 2;
            else
            {
                // A viewport/notes border crossing the title row, else the drawing area edge.
                var border = vLines.Where(l => l.X1 > a.TitleRight + 2 && l.X1 < drawRight + 1 && l.Y1 <= a.Box.Y && l.Y2 >= a.Box.Y + a.H && l.Length >= 4 * a.H)
                                   .Select(l => l.X1).DefaultIfEmpty(drawRight).Min();
                a.Right = border - 2;
                if (!edgeFromLine && !double.IsNaN(spacing)) a.Right = Math.Min(a.Right, a.Left + spacing * 1.05);
            }
            a.Right = Math.Max(a.Right, a.TitleRight + 4);
        }

        foreach (var a in anchors)
        {
            // Top: the nearest title above that shares the columns of this view.
            double top = drawTop;
            foreach (var b in anchors)
            {
                if (b == a || b.Bottom > a.Box.Y - 0.5 * a.H) continue;
                double ov = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
                if (ov < 0.3 * Math.Min(a.Right - a.Left, b.Right - b.Left)) continue;
                top = Math.Max(top, b.Bottom + 1);
            }
            // Snap down to a viewport border just below that (a long line spanning most of the view's width).
            double width = a.Right - a.Left;
            // (a) just below the title above, spanning most of the width; (b) a viewport border across the whole width
            // (it starts at or left of the view's left edge and ends at or right of its right edge): the lowest one.
            var border = hLines.Where(l => l.Y1 > top && l.Y1 < top + 3 * a.H && l.Y1 < a.Box.Y - 2 * a.H
                                           && Math.Min(l.X2, a.Right) - Math.Max(l.X1, a.Left) >= 0.8 * width)
                               .Select(l => l.Y1).DefaultIfEmpty(double.NaN).Min();
            var cell = hLines.Where(l => l.Y1 > top && l.Y1 < a.Box.Y - 3 * a.H && l.X1 <= a.Left + 2 && l.X2 >= a.Right - 2)
                             .Select(l => l.Y1).DefaultIfEmpty(double.NaN).Max();
            if (!double.IsNaN(cell)) border = cell;
            a.Top = double.IsNaN(border) ? top : border;

            // A view to the right that starts below this row's top but above this title also limits the width.
            var beside = anchors.Where(b => b != a && b.Box.X > a.Box.X + a.Box.W && b.Box.Y > a.Top + 2 * b.H && b.Box.Y < a.Box.Y - a.H)
                                .Select(b => b.Left - 2).DefaultIfEmpty(double.NaN).Min();
            if (!double.IsNaN(beside) && beside > a.TitleRight) a.Right = Math.Min(a.Right, beside);
        }

        // Sparse viewports (a short elevation or a photo in a tall frame): start the area a little above the
        // view's content instead of at the frame top, when the top third or more of the frame is empty.
        foreach (var a in anchors)
        {
            double t0 = a.Top + 2, b0 = a.Box.Y - 0.5 * a.H;
            if (b0 <= t0) continue;
            double content = double.MaxValue;
            foreach (var w in words)
                if (w.Box.X >= a.Left && w.Box.X + w.Box.W <= a.Right && w.Box.Y > t0 && w.Box.Y < b0) content = Math.Min(content, w.Box.Y);
            foreach (var l in hLines)
                if (l.Y1 > t0 && l.Y1 < b0 && Math.Min(l.X2, a.Right) - Math.Max(l.X1, a.Left) > 0) content = Math.Min(content, l.Y1);
            foreach (var l in vLines)
                if (l.X1 > a.Left + 2 && l.X1 < a.Right - 2 && l.Y1 > t0 && l.Y1 < b0) content = Math.Min(content, l.Y1);
            double height = a.Bottom - a.Top;
            if (content == double.MaxValue || content - a.Top < 0.3 * height) continue;
            a.Top = Math.Max(a.Top, content - Math.Max(0.25 * (a.Bottom - content), 3 * a.H));
        }

        return anchors.Select(a => new ViewArea(a.Detail, a.Box,
                new RectPt(a.Left, a.Top, Math.Max(10, a.Right - a.Left), Math.Max(10, a.Bottom - a.Top)), a.Title))
            .ToList();
    }

    /// <summary>
    /// Named regions without a detail number: schedule tables ("DOOR SCHEDULE (GUESTROOM LEVELS 2-4)": the table
    /// below/around the title, from its row lines) and boxed panels titled at their top-left ("DOOR TYPES").
    /// Detail is "" for these; <see cref="ViewArea.Title"/> is the title text.
    /// </summary>
    public static List<ViewArea> FindRegions(IReadOnlyList<SizedWord> words, IReadOnlyList<PageLine> lines, double pageW, double pageH)
    {
        var res = new List<ViewArea>();
        if (words.Count == 0) return res;
        var sizes = words.Select(w => w.Size).Where(s => s > 0).OrderBy(s => s).ToList();
        double median = sizes.Count > 0 ? sizes[sizes.Count / 2] : 10;
        var hLines = lines.Where(l => l.IsHorizontal).ToList();
        var vLines = lines.Where(l => l.IsVertical).ToList();

        foreach (var tl in RefDetector.Lines(words))
        {
            var ws = tl.Spans.Select(s => words[s.Word]).ToList();
            if (ws.Count == 0 || ws.Count > 8) continue;
            if (ws.Any(w => w.Text.Any(char.IsLower)) || tl.Text.Contains(':') || tl.Text.Count(char.IsLetter) < 4) continue;
            var box = Union(ws.Select(w => w.Box));
            double h = box.H;
            if (ws.Max(w => w.Size) < median) continue;
            double cx = Cx(box);
            RectPt? area = null;
            if (System.Text.RegularExpressions.Regex.IsMatch(tl.Text, @"\bSCHEDULE\b"))
            {
                // Row lines crossing the title's centre, starting at (or just below) the title, at row spacing.
                var rows = hLines.Where(l => l.X1 <= cx && l.X2 >= cx && l.Length >= 2 * box.W && l.Y1 >= box.Y - 2 * h)
                                 .OrderBy(l => l.Y1).ToList();
                var table = new List<PageLine>();
                foreach (var l in rows)
                {
                    if (table.Count == 0) { if (l.Y1 > box.Y + box.H + 3 * h) break; table.Add(l); continue; }
                    if (l.Y1 - table[^1].Y1 > Math.Max(8 * h, 60)) break;
                    table.Add(l);
                }
                if (table.Count >= 3)
                {
                    double x1 = table.Min(l => Math.Min(l.X1, l.X2)), x2 = table.Max(l => Math.Max(l.X1, l.X2));
                    double top = Math.Min(box.Y, table[0].Y1), bottom = table[^1].Y1;
                    area = new RectPt(Math.Min(x1, box.X), top, Math.Max(x2, box.X + box.W) - Math.Min(x1, box.X), bottom - top);
                }
            }
            else
            {
                // A panel: border lines just above and left of the title, then the box's right and bottom sides.
                bool Spans(PageLine l, double y0, double y1) => Math.Min(l.Y1, l.Y2) <= y0 && Math.Max(l.Y1, l.Y2) >= y1;
                bool SpansX(PageLine l, double x0, double x1) => Math.Min(l.X1, l.X2) <= x0 && Math.Max(l.X1, l.X2) >= x1;
                var top = hLines.Where(l => l.Y1 <= box.Y && box.Y - l.Y1 <= 4 * h && SpansX(l, box.X, box.X + box.W)).Select(l => l.Y1).DefaultIfEmpty(double.NaN).Max();
                var leftLine = vLines.Where(l => l.X1 <= box.X && box.X - l.X1 <= 6 * h && Spans(l, box.Y, box.Y + box.H)).OrderByDescending(l => l.X1).FirstOrDefault();
                if (double.IsNaN(top) || leftLine.Length == 0) continue;
                var rightLine = vLines.Where(l => l.X1 >= box.X + box.W && Spans(l, box.Y, box.Y + box.H)).OrderBy(l => l.X1).FirstOrDefault();
                if (rightLine.Length == 0) continue;
                double left = leftLine.X1, right = rightLine.X1, width = right - left;
                // Bottom: a line across the whole box, or where its sides end (a line drawn inside the panel, such
                // as the floor line of a door elevation, does not close it).
                double sides = Math.Min(Math.Max(leftLine.Y1, leftLine.Y2), Math.Max(rightLine.Y1, rightLine.Y2));
                var bottom = hLines.Where(l => l.Y1 > box.Y + box.H + 4 * h && SpansX(l, left + 0.02 * width, right - 0.02 * width))
                                   .Select(l => l.Y1).DefaultIfEmpty(double.NaN).Min();
                if (sides > box.Y + box.H + 4 * h && (double.IsNaN(bottom) || sides < bottom)) bottom = sides;
                if (double.IsNaN(bottom) || width < box.W + 2 * h) continue;
                // A panel title has at least two words and is the first text in its box (not a line of the notes in it).
                if (ws.Count < 2 || ws.Max(w => w.Size) < 1.2 * median) continue;
                double l0 = left, t0 = top, r0 = right;
                if (words.Any(w => w.Box.Y + w.Box.H < box.Y + 0.2 * h && w.Box.Y > t0 && w.Box.X >= l0 && w.Box.X + w.Box.W <= r0)) continue;
                area = new RectPt(left, top, width, bottom - top);
            }
            if (area is not { } a || a.W * a.H > 0.5 * pageW * pageH || a.W < 10 || a.H < 10) continue;
            if (res.Any(r => Math.Abs(r.Area.X - a.X) < 2 && Math.Abs(r.Area.Y - a.Y) < 2 && Math.Abs(r.Area.W - a.W) < 2)) continue;
            res.Add(new ViewArea("", box, a, string.Join(" ", ws.Select(w => w.Text))));
        }
        return res;
    }

    private static List<Anchor> FindAnchors(IReadOnlyList<SizedWord> words, double pageW, double pageH, string? ownSheet)
    {
        var sizes = words.Select(w => w.Size).Where(s => s > 0).OrderBy(s => s).ToList();
        double median = sizes.Count > 0 ? sizes[sizes.Count / 2] : 10;
        string own = Norm(ownSheet);
        var list = new List<Anchor>();

        // a. Large view numbers with title text to the right.
        foreach (var n in words)
        {
            if (!IsDetailNumber(n.Text) || n.Size < 1.5 * median || n.Box.X > 0.9 * pageW) continue;
            if (HasWordLeft(words, n)) continue; // "LEVEL 2 - ..." inside a title, not a view number
            var title = TitleRightOf(words, n.Box, n.Box.H, minSize: 0.3 * n.Size, maxSize: n.Size * 1.05);
            if (title is null) continue;
            list.Add(new Anchor { Detail = Clean(n.Text), Box = n.Box, TitleRight = title.Value.Right, Title = title.Value.Text });
        }

        // b. Bubble titles: number over this sheet's number, title text (larger) to the right.
        if (own.Length > 0)
        {
            foreach (var s in words)
            {
                if (!IsSheetLike(s.Text) || Norm(Clean(s.Text)) != own) continue;
                foreach (var n in words)
                {
                    if (!IsDetailNumber(n.Text)) continue;
                    double gap = s.Box.Y - (n.Box.Y + n.Box.H);
                    if (gap < -0.3 * s.Box.H || gap > 1.6 * Math.Max(s.Box.H, n.Box.H)) continue;
                    if (Math.Abs(Cx(n.Box) - Cx(s.Box)) > Math.Max(0.5 * s.Box.W, s.Box.H)) continue;
                    var bubble = Bubble(Union([n.Box, s.Box]));
                    var title = TitleRightOf(words, bubble, bubble.H, minSize: 1.2 * s.Size, maxSize: double.MaxValue);
                    if (title is null) continue;
                    list.Add(new Anchor { Detail = Clean(n.Text), Box = bubble, TitleRight = title.Value.Right, Title = title.Value.Text });
                    break;
                }
            }
        }

        // One anchor per detail number: the largest.
        return list.GroupBy(a => a.Detail).Select(g => g.OrderByDescending(a => a.Box.H).First()).ToList();
    }

    private static bool HasWordLeft(IReadOnlyList<SizedWord> words, SizedWord n)
    {
        foreach (var w in words)
        {
            double gap = n.Box.X - (w.Box.X + w.Box.W);
            if (gap < -1 || gap > 1.2 * n.Box.H || w.Box.X >= n.Box.X) continue;
            // Only text of about the same size counts ("LEVEL 2"); the end of the title of the view to the left
            // (half the size of a view number) does not.
            if (w.Size < 0.75 * n.Size) continue;
            if (Math.Abs((w.Box.Y + w.Box.H) - (n.Box.Y + n.Box.H)) <= 0.5 * n.Box.H || Math.Abs(w.Box.Y - n.Box.Y) <= 0.3 * n.Box.H) return true;
        }
        return false;
    }

    /// <summary>Title text that starts just right of a number/bubble and is aligned with its top half.</summary>
    private static (double Right, string Text)? TitleRightOf(IReadOnlyList<SizedWord> words, RectPt box, double h, double minSize, double maxSize)
    {
        var first = words.Where(w => w.Box.X >= box.X + box.W - 1 && w.Box.X <= box.X + box.W + 1.5 * h
                                     && w.Box.Y >= box.Y - 0.35 * h && w.Box.Y <= box.Y + 0.6 * h
                                     && w.Size >= minSize && w.Size <= maxSize && Clean(w.Text).Count(char.IsLetter) >= 1)
                         .OrderBy(w => w.Box.X).FirstOrDefault();
        if (first.Text is null) return null;
        // Follow the title line to the right.
        double right = first.Box.X + first.Box.W;
        var text = new List<string> { first.Text };
        bool grew = true;
        while (grew && text.Count < 40)
        {
            grew = false;
            foreach (var w in words)
            {
                if (w.Box.X <= right - 1 || w.Box.X > right + 2.5 * first.Box.H) continue;
                if (Math.Abs(Cy(w.Box) - Cy(first.Box)) > 0.5 * first.Box.H || Math.Abs(w.Size - first.Size) > 0.25 * first.Size) continue;
                right = w.Box.X + w.Box.W;
                text.Add(w.Text);
                grew = true;
                break;
            }
        }
        // Must read like a title: at least 3 letters in all.
        var joined = string.Join(" ", text);
        if (joined.Count(char.IsLetter) < 3) return null;
        return (right, joined);
    }
}

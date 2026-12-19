using System.Windows;
using Toolbox.Documents;

namespace Toolbox.App.ViewModels.PdfViewer;

/// <summary>The markup tools of the in-app viewer.</summary>
public enum MarkupTool { Select, Pen, Text, Cloud, Highlight, Callout, Rectangle, Arrow, Line }

/// <summary>
/// One markup drawn in the viewer, in page points (origin top-left of the page as displayed, the same frame as
/// <see cref="Markup"/>). Immutable: edits replace the item, so undo is a swap back.
/// </summary>
/// <param name="Box">Rectangle, cloud, highlight, text box and callout box.</param>
/// <param name="Points">Pen stroke, or [start, end] for lines and arrows.</param>
/// <param name="Leader">Callout arrow tip.</param>
public sealed record MarkupItem(
    Guid Id, MarkupKind Kind, int Page, Rect Box, IReadOnlyList<Point> Points, Point? Leader,
    string Text, string ColorHex, double LineWidth, double FontSize)
{
    public const double CalloutKnee = 20; // as PdfMarkupWriter.CalloutKnee

    public static MarkupItem Create(MarkupKind kind, int page, string colorHex, double lineWidth, double fontSize,
        Rect box = default, IReadOnlyList<Point>? points = null, Point? leader = null, string text = "") =>
        new(Guid.NewGuid(), kind, page, box, points ?? [], leader, text, colorHex, lineWidth, fontSize);

    public bool IsTextKind => Kind is MarkupKind.Text or MarkupKind.Callout;
    public bool IsBoxKind => Kind is MarkupKind.Rectangle or MarkupKind.Cloud or MarkupKind.Highlight or MarkupKind.Text or MarkupKind.Callout;

    /// <summary>Everything the markup covers.</summary>
    public Rect Bounds
    {
        get
        {
            var r = Rect.Empty;
            if (IsBoxKind) r.Union(Box);
            foreach (var p in Points) r.Union(p);
            if (Leader is { } l) { r.Union(l); foreach (var p in CalloutLeader()) r.Union(p); }
            return r;
        }
    }

    public MarkupItem Offset(double dx, double dy) => this with
    {
        Box = IsBoxKind ? new Rect(Box.X + dx, Box.Y + dy, Box.Width, Box.Height) : Box,
        Points = Points.Select(p => new Point(p.X + dx, p.Y + dy)).ToList(),
        Leader = Leader is { } l ? new Point(l.X + dx, l.Y + dy) : null,
    };

    /// <summary>The callout leader as [box edge start, knee, tip], the same rule the PDF writer uses.</summary>
    public IReadOnlyList<Point> CalloutLeader()
    {
        if (Leader is not { } t) return [];
        var b = Box;
        double cx = b.X + b.Width / 2, cy = b.Y + b.Height / 2;
        Point start, knee;
        if (t.X > b.Right) { start = new(b.Right, cy); knee = new(b.Right + CalloutKnee, cy); }
        else if (t.X < b.X) { start = new(b.X, cy); knee = new(b.X - CalloutKnee, cy); }
        else if (t.Y < b.Y) { start = new(cx, b.Y); knee = new(cx, b.Y - CalloutKnee); }
        else { start = new(cx, b.Bottom); knee = new(cx, b.Bottom + CalloutKnee); }
        return [start, knee, t];
    }

    /// <summary>True when <paramref name="p"/> is on the markup (within <paramref name="tolerance"/> points).</summary>
    public bool HitTest(Point p, double tolerance)
    {
        double tol = tolerance + LineWidth / 2;
        switch (Kind)
        {
            case MarkupKind.Ink:
            case MarkupKind.Line:
            case MarkupKind.Arrow:
                return NearPolyline(Points, p, tol);
            case MarkupKind.Callout:
                return Inflate(Box, tol).Contains(p) || NearPolyline(CalloutLeader(), p, tol);
            default:
                return Inflate(Box, tol).Contains(p);
        }
    }

    private static Rect Inflate(Rect r, double d) => new(r.X - d, r.Y - d, r.Width + 2 * d, r.Height + 2 * d);

    private static bool NearPolyline(IReadOnlyList<Point> pts, Point p, double tol)
    {
        if (pts.Count == 1) return (pts[0] - p).Length <= tol;
        for (int i = 1; i < pts.Count; i++)
            if (DistanceToSegment(p, pts[i - 1], pts[i]) <= tol) return true;
        return false;
    }

    public static double DistanceToSegment(Point p, Point a, Point b)
    {
        var ab = b - a;
        double len2 = ab.LengthSquared;
        if (len2 < 1e-9) return (p - a).Length;
        double t = Math.Clamp(Vector.Multiply(p - a, ab) / len2, 0, 1);
        return (p - (a + t * ab)).Length;
    }

    /// <summary>The PDF annotation this markup becomes (see <see cref="Toolbox.Documents.Pdf.PdfMarkupWriter"/>).</summary>
    public Markup ToMarkup(string author)
    {
        var box = new RectPt(Box.X, Box.Y, Box.Width, Box.Height);
        var pts = Points.Select(p => (p.X, p.Y)).ToList();
        return Kind switch
        {
            MarkupKind.Ink or MarkupKind.Line or MarkupKind.Arrow =>
                new Markup(Kind, Page, ToRect(Bounds), Text, Author: author, ColorHex: ColorHex, Vertices: pts, LineWidth: LineWidth),
            MarkupKind.Callout =>
                new Markup(Kind, Page, box, Text, Author: author, ColorHex: ColorHex, LeaderTo: Leader is { } l ? (l.X, l.Y) : null,
                    FontSize: FontSize, LineWidth: LineWidth),
            MarkupKind.Text =>
                new Markup(Kind, Page, box, Text, Author: author, ColorHex: ColorHex, FontSize: FontSize),
            _ => new Markup(Kind, Page, box, Text, Author: author, ColorHex: ColorHex, LineWidth: LineWidth),
        };
    }

    private static RectPt ToRect(Rect r) => r.IsEmpty ? default : new RectPt(r.X, r.Y, r.Width, r.Height);
}

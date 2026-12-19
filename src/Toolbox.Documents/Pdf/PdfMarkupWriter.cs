using System.Text;
using PdfSharp.Pdf;
using static Toolbox.Documents.Pdf.PdfWriteHelpers;

namespace Toolbox.Documents.Pdf;

/// <summary>
/// Writes Bluebeam-editable markups. Dictionary shapes are copied from markups Bluebeam Revu itself
/// writes (Golden Hotel "JB" set, 2026-12-15): Polygon + /IT /PolygonCloud + /BE for clouds,
/// FreeText + /IT /FreeTextCallout + /CL + /RD + /RC + /DS for callouts, Line + /IT /LineArrow for arrows.
/// Every annotation carries /T, /Subj, a unique /NM, /M, /CreationDate and an /AP /N appearance
/// stream so other viewers show it too.
/// </summary>
public sealed class PdfMarkupWriter : IPdfMarkupWriter
{
    public const double FontSize = 9;
    public const double TextMargin = 3;
    public static double LineHeight => FontSize * 1.15;

    private readonly Func<DateTimeOffset> _clock;

    public PdfMarkupWriter() : this(() => DateTimeOffset.Now) { }
    public PdfMarkupWriter(Func<DateTimeOffset> clock) { _clock = clock; }

    public Task WriteAsync(string source, string destTemp, IReadOnlyList<Markup> markups, CancellationToken ct = default) =>
        Task.Run(() => WithReadableSources(map =>
        {
            CheckNotSame(source, destTemp);
            EnsureDestFolder(destTemp);
            using var doc = OpenModify(map(source));
            var ctx = new Ctx(doc, PdfDate(_clock()));
            foreach (var m in markups)
            {
                ct.ThrowIfCancellationRequested();
                if (m.Page < 0 || m.Page >= doc.PageCount)
                    throw new ArgumentOutOfRangeException(nameof(markups), $"Markup page {m.Page} is outside 0..{doc.PageCount - 1}.");
                var page = doc.Pages[m.Page];
                var annot = Build(ctx, Frame(page), m);
                AddAnnot(doc, page, annot);
            }
            doc.Save(destTemp);
        }), ct);

    private sealed class Ctx(PdfDocument doc, string date)
    {
        public PdfDocument Doc { get; } = doc;
        public string Date { get; } = date;
        private PdfDictionary? _helv;
        public PdfDictionary Helv => _helv ??= HelveticaFont(Doc);
    }

    private static PdfDictionary Build(Ctx c, PageFrame f, Markup m) => m.Kind switch
    {
        MarkupKind.Cloud => Cloud(c, f, m),
        MarkupKind.Callout => m.LeaderTo is null ? TextBox(c, f, m, border: true) : Callout(c, f, m),
        MarkupKind.Arrow => Arrow(c, f, m),
        MarkupKind.Rectangle => Rectangle(c, f, m),
        MarkupKind.Highlight => Highlight(c, f, m),
        MarkupKind.Text => TextBox(c, f, m, border: false),
        MarkupKind.Ink => Ink(c, f, m),
        MarkupKind.Line => Line(c, f, m),
        _ => throw new NotSupportedException(m.Kind.ToString()),
    };

    private static (double R, double G, double B) Color(Markup m) => ParseColor(m.ColorHex, (1, 0, 0));

    private static PdfDictionary Base(Ctx c, string subtype, string defaultSubject, Markup m, double lineWidth)
    {
        var d = new PdfDictionary(c.Doc);
        d.Elements.SetName("/Type", "/Annot");
        d.Elements.SetName("/Subtype", subtype);
        d.Elements.SetInteger("/F", 4);
        d.Elements["/T"] = Text(string.IsNullOrWhiteSpace(m.Author) ? "Toolbox" : m.Author);
        d.Elements["/Subj"] = Text(string.IsNullOrWhiteSpace(m.Subject) ? defaultSubject : m.Subject);
        d.Elements["/NM"] = new PdfString(NewName());
        d.Elements["/M"] = new PdfString(c.Date);
        d.Elements["/CreationDate"] = new PdfString(c.Date);
        d.Elements["/C"] = ColorArray(c.Doc, Color(m));
        if (!string.IsNullOrEmpty(m.Text)) d.Elements["/Contents"] = Text(m.Text);
        var bs = new PdfDictionary(c.Doc);
        bs.Elements["/W"] = new PdfReal(lineWidth);
        bs.Elements.SetName("/S", "/S");
        bs.Elements.SetName("/Type", "/Border");
        d.Elements["/BS"] = bs;
        return d;
    }

    // ---------------- Cloud ----------------

    public const double CloudChord = 14; // arc chord length for /BE /I 1, close to Bluebeam's own

    private static PdfDictionary Cloud(Ctx c, PageFrame f, Markup m)
    {
        double lw = Lw(m, 1.5);
        var api = m.Vertices is { Count: >= 3 } v
            ? v.ToList()
            : [(m.Box.X, m.Box.Y), (m.Box.X + m.Box.W, m.Box.Y), (m.Box.X + m.Box.W, m.Box.Y + m.Box.H), (m.Box.X, m.Box.Y + m.Box.H)];
        var pts = api.Select(p => f.ToUser(p.X, p.Y)).ToList();
        var path = CloudPath(pts, CloudChord, out double bulge);
        var rect = UserRect.Bounds(pts).Inflate(bulge + lw);

        var d = Base(c, "/Polygon", "Cloud", m, lw);
        d.Elements.SetName("/IT", "/PolygonCloud");
        var be = new PdfDictionary(c.Doc);
        be.Elements.SetName("/S", "/C");
        be.Elements.SetInteger("/I", 1);
        d.Elements["/BE"] = be;
        d.Elements["/Vertices"] = Numbers(c.Doc, pts.SelectMany(p => new[] { p.X, p.Y }).ToArray());
        d.Elements["/Rect"] = RectArray(c.Doc, rect);
        var col = Color(m);
        d.Elements["/AP"] = Appearance(c.Doc, rect, $"{Rgb(col)} RG {F(lw)} w 1 j 1 J\n{path}S\n");
        return d;
    }

    /// <summary>Scalloped path around a polygon in user space, arcs bulging outward.</summary>
    public static string CloudPath(IReadOnlyList<(double X, double Y)> pts, double chord, out double maxBulge)
    {
        double area = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            var a = pts[i]; var b = pts[(i + 1) % pts.Count];
            area += a.X * b.Y - b.X * a.Y;
        }
        double sign = area >= 0 ? 1 : -1; // CCW: outward normal is to the right of the edge
        var sb = new StringBuilder();
        sb.Append($"{F(pts[0].X)} {F(pts[0].Y)} m\n");
        maxBulge = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            var a = pts[i]; var b = pts[(i + 1) % pts.Count];
            double dx = b.X - a.X, dy = b.Y - a.Y, len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-6) continue;
            int n = Math.Max(1, (int)Math.Round(len / chord));
            double seg = len / n, r = seg / 2, k = 4.0 / 3.0 * r;
            maxBulge = Math.Max(maxBulge, r);
            double ux = dx / len, uy = dy / len, nx = sign * uy, ny = -sign * ux;
            for (int j = 0; j < n; j++)
            {
                double px = a.X + ux * seg * j, py = a.Y + uy * seg * j;
                double qx = px + ux * seg, qy = py + uy * seg;
                sb.Append($"{F(px + nx * k)} {F(py + ny * k)} {F(qx + nx * k)} {F(qy + ny * k)} {F(qx)} {F(qy)} c\n");
            }
        }
        return sb.ToString();
    }

    // ---------------- Text box / callout ----------------

    /// <summary>Wraps the text to the box width and grows the box downward if the text needs more room.</summary>
    /// <summary>The markup's font size (points), falling back to the default for bad values.</summary>
    public static double SizeOf(Markup m) => m.FontSize is > 0 and < 200 ? m.FontSize : FontSize;

    private static (RectPt Box, List<string> Lines) Layout(RectPt box, string text, double fs)
    {
        var lines = Helvetica.Wrap(text, fs, Math.Max(10, box.W - 2 * TextMargin));
        double need = lines.Count * fs * 1.15 + 2 * TextMargin;
        return (box with { H = Math.Max(box.H, need) }, lines);
    }

    private static string TextOps(PageFrame f, RectPt box, List<string> lines, (double R, double G, double B) col, double fs)
    {
        double a = f.TextAngle * Math.PI / 180, cos = Math.Round(Math.Cos(a), 6), sin = Math.Round(Math.Sin(a), 6);
        var sb = new StringBuilder();
        sb.Append($"BT {Rgb(col)} rg /Helv {F(fs)} Tf\n");
        for (int i = 0; i < lines.Count; i++)
        {
            double x = box.X + TextMargin, y = box.Y + TextMargin + Helvetica.Ascent * fs + i * fs * 1.15;
            var (ux, uy) = f.ToUser(x, y);
            sb.Append($"{F(cos)} {F(sin)} {F(-sin)} {F(cos)} {F(ux)} {F(uy)} Tm {ContentString(lines[i])} Tj\n");
        }
        return sb.Append("ET\n").ToString();
    }

    private static void TextKeys(Ctx c, PdfDictionary d, Markup m)
    {
        var hex = ColorHex(Color(m));
        double fs = SizeOf(m);
        var style = $"font: Helvetica {F(fs)}pt; text-align:left; margin:{F(TextMargin)}pt; line-height:{F(fs * 1.15)}pt; color:{hex}";
        d.Elements["/DA"] = new PdfString($"{Rgb(Color(m))} rg /Helv {F(fs)} Tf");
        d.Elements["/DS"] = new PdfString(style);
        var paras = (m.Text ?? "").Replace("\r\n", "\n").Split('\n').Select(p => $"<p>{XmlEscape(p)}</p>");
        var rc = "<?xml version=\"1.0\"?><body xmlns:xfa=\"http://www.xfa.org/schema/xfa-data/1.0/\" xfa:contentType=\"text/html\" " +
                 "xfa:APIVersion=\"BluebeamPDFRevu:2018\" xfa:spec=\"2.2.0\" style=\"" + style + "\" xmlns=\"http://www.w3.org/1999/xhtml\">" +
                 string.Concat(paras) + "</body>";
        d.Elements["/RC"] = Text(rc);
        if (string.IsNullOrEmpty(m.Text)) d.Elements["/Contents"] = new PdfString("");
    }

    private static PdfDictionary TextBox(Ctx c, PageFrame f, Markup m, bool border)
    {
        double lw = border ? Lw(m, 1) : 0;
        var (box, lines) = Layout(m.Box, m.Text, SizeOf(m));
        var rect = f.ToUser(box);
        var col = Color(m);
        var d = Base(c, "/FreeText", border ? "Text Box" : "Text", m, lw);
        d.Elements["/Rect"] = RectArray(c.Doc, rect);
        TextKeys(c, d, m);
        var ops = new StringBuilder();
        if (border)
        {
            var inner = rect.Inflate(-lw / 2);
            ops.Append($"1 1 1 rg {Rgb(col)} RG {F(lw)} w {F(inner.Left)} {F(inner.Bottom)} {F(inner.Width)} {F(inner.Height)} re B\n");
        }
        ops.Append(TextOps(f, box, lines, col, SizeOf(m)));
        d.Elements["/AP"] = Appearance(c.Doc, rect, ops.ToString(), FontResources(c.Doc, c.Helv));
        return d;
    }

    public const double CalloutKnee = 20;

    private static PdfDictionary Callout(Ctx c, PageFrame f, Markup m)
    {
        double lw = Lw(m, 1), margin = 5.5 + lw;
        var (box, lines) = Layout(m.Box, m.Text, SizeOf(m));
        var target = m.LeaderTo!.Value;

        // Leader start on the box edge facing the target, with a short straight knee (as Bluebeam draws it).
        (double X, double Y) start, knee;
        double cx = box.X + box.W / 2, cy = box.Y + box.H / 2;
        if (target.X > box.X + box.W) { start = (box.X + box.W, cy); knee = (start.X + CalloutKnee, cy); }
        else if (target.X < box.X) { start = (box.X, cy); knee = (start.X - CalloutKnee, cy); }
        else if (target.Y < box.Y) { start = (cx, box.Y); knee = (cx, box.Y - CalloutKnee); }
        else { start = (cx, box.Y + box.H); knee = (cx, box.Y + box.H + CalloutKnee); }

        var tb = f.ToUser(box);
        var uEnd = f.ToUser(target.X, target.Y);
        var uKnee = f.ToUser(knee.X, knee.Y);
        var uStart = f.ToUser(start.X, start.Y);
        var rect = tb.Union(UserRect.Bounds([uEnd, uKnee])).Inflate(margin);
        var col = Color(m);

        var d = Base(c, "/FreeText", "Callout", m, lw);
        d.Elements.SetName("/IT", "/FreeTextCallout");
        d.Elements["/Rect"] = RectArray(c.Doc, rect);
        // RD as Bluebeam writes it: left, bottom, right, top differences between /Rect and the text box.
        d.Elements["/RD"] = Numbers(c.Doc, tb.Left - rect.Left, tb.Bottom - rect.Bottom, rect.Right - tb.Right, rect.Top - tb.Top);
        d.Elements["/CL"] = Numbers(c.Doc, uEnd.X, uEnd.Y, uKnee.X, uKnee.Y, uStart.X, uStart.Y);
        d.Elements.SetName("/LE", "/OpenArrow");
        TextKeys(c, d, m);

        var ops = new StringBuilder();
        ops.Append($"{Rgb(col)} RG {F(lw)} w 1 j 1 J\n");
        ops.Append($"{F(uStart.X)} {F(uStart.Y)} m {F(uKnee.X)} {F(uKnee.Y)} l {F(uEnd.X)} {F(uEnd.Y)} l S\n");
        ops.Append(ArrowHead(uKnee, uEnd, 9));
        var inner = tb.Inflate(-lw / 2);
        ops.Append($"1 1 1 rg {F(inner.Left)} {F(inner.Bottom)} {F(inner.Width)} {F(inner.Height)} re B\n");
        ops.Append(TextOps(f, box, lines, col, SizeOf(m)));
        d.Elements["/AP"] = Appearance(c.Doc, rect, ops.ToString(), FontResources(c.Doc, c.Helv));
        return d;
    }

    /// <summary>Open arrowhead at <paramref name="tip"/>, pointing away from <paramref name="from"/>.</summary>
    private static string ArrowHead((double X, double Y) from, (double X, double Y) tip, double len)
    {
        double dx = tip.X - from.X, dy = tip.Y - from.Y, l = Math.Sqrt(dx * dx + dy * dy);
        if (l < 1e-6) return "";
        dx /= l; dy /= l;
        const double a = Math.PI / 6;
        double c = Math.Cos(a), s = Math.Sin(a);
        var w1 = (X: tip.X - len * (dx * c - dy * s), Y: tip.Y - len * (dy * c + dx * s));
        var w2 = (X: tip.X - len * (dx * c + dy * s), Y: tip.Y - len * (dy * c - dx * s));
        return $"{F(w1.X)} {F(w1.Y)} m {F(tip.X)} {F(tip.Y)} l {F(w2.X)} {F(w2.Y)} l S\n";
    }

    // ---------------- Arrow ----------------

    /// <summary>
    /// Arrow geometry: Vertices [start, end] if given; else from the Box centre to LeaderTo;
    /// else the Box diagonal from its top-left to its bottom-right. The head is at the end.
    /// </summary>
    public static ((double X, double Y) Start, (double X, double Y) End) ArrowPoints(Markup m)
    {
        if (m.Vertices is { Count: >= 2 } v) return (v[0], v[^1]);
        if (m.LeaderTo is { } t) return ((m.Box.X + m.Box.W / 2, m.Box.Y + m.Box.H / 2), t);
        return ((m.Box.X, m.Box.Y), (m.Box.X + m.Box.W, m.Box.Y + m.Box.H));
    }

    private static PdfDictionary Arrow(Ctx c, PageFrame f, Markup m)
    {
        double lw = Lw(m, 1.5), head = Math.Max(10, lw * 4);
        var (s, e) = ArrowPoints(m);
        var us = f.ToUser(s.X, s.Y);
        var ue = f.ToUser(e.X, e.Y);
        var rect = UserRect.Bounds([us, ue]).Inflate(head + lw);
        var col = Color(m);
        var d = Base(c, "/Line", "Arrow", m, lw);
        d.Elements.SetName("/IT", "/LineArrow");
        d.Elements["/L"] = Numbers(c.Doc, us.X, us.Y, ue.X, ue.Y);
        d.Elements["/LE"] = new PdfArray(c.Doc, new PdfName("/None"), new PdfName("/OpenArrow"));
        d.Elements["/Rect"] = RectArray(c.Doc, rect);
        var ops = $"{Rgb(col)} RG {F(lw)} w 1 j 1 J\n{F(us.X)} {F(us.Y)} m {F(ue.X)} {F(ue.Y)} l S\n" + ArrowHead(us, ue, head);
        d.Elements["/AP"] = Appearance(c.Doc, rect, ops);
        return d;
    }

    // ---------------- Rectangle ----------------

    private static PdfDictionary Rectangle(Ctx c, PageFrame f, Markup m)
    {
        double lw = Lw(m, 1.5);
        var inner = f.ToUser(m.Box);
        var rect = inner.Inflate(lw / 2);
        var d = Base(c, "/Square", "Rectangle", m, lw);
        d.Elements["/Rect"] = RectArray(c.Doc, rect);
        d.Elements["/RD"] = Numbers(c.Doc, lw / 2, lw / 2, lw / 2, lw / 2);
        var ops = $"{Rgb(Color(m))} RG {F(lw)} w 1 j\n{F(inner.Left)} {F(inner.Bottom)} {F(inner.Width)} {F(inner.Height)} re S\n";
        d.Elements["/AP"] = Appearance(c.Doc, rect, ops);
        return d;
    }

    /// <summary>The markup's line width, or the kind's default for 0 / bad values.</summary>
    public static double Lw(Markup m, double fallback) => m.LineWidth is > 0 and <= 72 ? m.LineWidth : fallback;

    // ---------------- Ink (pen) ----------------

    /// <summary>Freehand pen: /Ink with one /InkList stroke (Bluebeam "Pen").</summary>
    private static PdfDictionary Ink(Ctx c, PageFrame f, Markup m)
    {
        double lw = Lw(m, 1.5);
        if (m.Vertices is not { Count: >= 2 } v) throw new ArgumentException("An ink markup needs at least two points.", nameof(m));
        var pts = v.Select(p => f.ToUser(p.X, p.Y)).ToList();
        var rect = UserRect.Bounds(pts).Inflate(lw + 1);
        var d = Base(c, "/Ink", "Pen", m, lw);
        d.Elements["/Rect"] = RectArray(c.Doc, rect);
        var stroke = Numbers(c.Doc, pts.SelectMany(p => new[] { p.X, p.Y }).ToArray());
        d.Elements["/InkList"] = new PdfArray(c.Doc, stroke);
        var sb = new StringBuilder($"{Rgb(Color(m))} RG {F(lw)} w 1 j 1 J\n{F(pts[0].X)} {F(pts[0].Y)} m\n");
        for (int i = 1; i < pts.Count; i++) sb.Append($"{F(pts[i].X)} {F(pts[i].Y)} l\n");
        sb.Append("S\n");
        d.Elements["/AP"] = Appearance(c.Doc, rect, sb.ToString());
        return d;
    }

    // ---------------- Line ----------------

    /// <summary>A plain line: /Line with no line endings. Geometry as <see cref="ArrowPoints"/>.</summary>
    private static PdfDictionary Line(Ctx c, PageFrame f, Markup m)
    {
        double lw = Lw(m, 1.5);
        var (s, e) = ArrowPoints(m);
        var us = f.ToUser(s.X, s.Y);
        var ue = f.ToUser(e.X, e.Y);
        var rect = UserRect.Bounds([us, ue]).Inflate(lw + 1);
        var d = Base(c, "/Line", "Line", m, lw);
        d.Elements["/L"] = Numbers(c.Doc, us.X, us.Y, ue.X, ue.Y);
        d.Elements["/LE"] = new PdfArray(c.Doc, new PdfName("/None"), new PdfName("/None"));
        d.Elements["/Rect"] = RectArray(c.Doc, rect);
        d.Elements["/AP"] = Appearance(c.Doc, rect, $"{Rgb(Color(m))} RG {F(lw)} w 1 j 1 J\n{F(us.X)} {F(us.Y)} m {F(ue.X)} {F(ue.Y)} l S\n");
        return d;
    }

    // ---------------- Highlight ----------------

    private static PdfDictionary Highlight(Ctx c, PageFrame f, Markup m)
    {
        var b = m.Box;
        var tl = f.ToUser(b.X, b.Y); var tr = f.ToUser(b.X + b.W, b.Y);
        var bl = f.ToUser(b.X, b.Y + b.H); var br = f.ToUser(b.X + b.W, b.Y + b.H);
        var rect = UserRect.Bounds([tl, tr, bl, br]);
        var d = Base(c, "/Highlight", "Highlight", m, 1);
        d.Elements.Remove("/BS");
        d.Elements["/Rect"] = RectArray(c.Doc, rect);
        d.Elements["/QuadPoints"] = Numbers(c.Doc, tl.X, tl.Y, tr.X, tr.Y, bl.X, bl.Y, br.X, br.Y);
        var ops = $"/GS0 gs {Rgb(Color(m))} rg {F(tl.X)} {F(tl.Y)} m {F(tr.X)} {F(tr.Y)} l {F(br.X)} {F(br.Y)} l {F(bl.X)} {F(bl.Y)} l h f\n";
        d.Elements["/AP"] = Appearance(c.Doc, rect, ops, AlphaResources(c.Doc, 1, multiply: true));
        return d;
    }
}

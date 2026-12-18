using Toolbox.Documents;
using Toolbox.Documents.Pdf;

namespace Toolbox.Tools.ShopReview;

/// <summary>A callout to place: the cloud it points at and its text.</summary>
public sealed record CalloutRequest(string Id, RectPt Target, string Text, (double X, double Y)? Leader = null);

/// <summary>Where a callout went: its text box (height already fits the wrapped text) and the leader end point.</summary>
public sealed record CalloutPlacement(string Id, RectPt Box, (double X, double Y) LeaderTo, double Ink, double WordOverlap);

/// <summary>How much the placed callouts cover drawing content.</summary>
public sealed record PlacementMetrics(double MeanInk, double WordAreaFraction, int WordsHit, int CalloutOverlaps, int CloudOverlaps);

/// <summary>
/// Greedy clear-space placer for numbered callouts. Callouts are placed one at a time (top-left target first);
/// for each, every position on a grid over the page is scored by how much drawing it would cover
/// (ink from a low-res render, plus PdfPig word boxes), a hard penalty for touching an earlier callout or any
/// cloud, and a mild pull toward its own cloud. The cheapest position wins. Page points, top-left origin.
/// </summary>
public sealed class CalloutPlacer
{
    public double PageWidth { get; }
    public double PageHeight { get; }
    public double FontSize { get; }
    public double MaxWidth { get; }
    public double Margin { get; init; } = 12;
    /// <summary>Gap kept between a callout and any cloud or other callout.</summary>
    public double Gap { get; init; } = 6;
    public double Step { get; init; } = 12;

    private readonly IReadOnlyList<RectPt> _words;
    private readonly InkMap _ink;

    public CalloutPlacer(double pageW, double pageH, IReadOnlyList<RectPt> words, InkMap? ink = null, double? fontSize = null)
    {
        PageWidth = pageW;
        PageHeight = pageH;
        _words = words;
        _ink = ink ?? InkMap.Empty;
        FontSize = fontSize ?? Math.Clamp(Math.Min(pageW, pageH * 1.33) / 170, 7, 14);
        MaxWidth = Math.Clamp(pageW * 0.16, 150, 420);
    }

    /// <summary>Size of the text box the markup writer will draw for this text (it wraps at W - 2 margins).</summary>
    public (double W, double H) SizeOf(string text)
    {
        double pad = 2 * PdfMarkupWriter.TextMargin;
        double natural = (text ?? "").Replace("\r", "").Split('\n').Max(l => PdfComposer.Measure(l, FontSize)) + pad + 2;
        double w = Math.Clamp(natural, 60, MaxWidth);
        int lines = Math.Max(1, PdfComposer.Wrap(text ?? "", FontSize, w - pad).Count);
        return (w, lines * FontSize * 1.15 + pad);
    }

    public IReadOnlyList<CalloutPlacement> Place(IReadOnlyList<CalloutRequest> requests, CancellationToken ct = default)
    {
        var clouds = requests.Select(r => Inflate(r.Target, Gap)).ToList();
        var placed = new List<RectPt>();
        var result = new Dictionary<string, CalloutPlacement>();
        double diag = Math.Sqrt(PageWidth * PageWidth + PageHeight * PageHeight);

        foreach (var r in requests.OrderBy(r => r.Target.Y).ThenBy(r => r.Target.X))
        {
            ct.ThrowIfCancellationRequested();
            var (w, h) = SizeOf(r.Text);
            RectPt best = default;
            double bestCost = double.MaxValue, bestInk = 0, bestWords = 0;
            for (double y = Margin; y + h <= PageHeight - Margin; y += Step)
            {
                for (double x = Margin; x + w <= PageWidth - Margin; x += Step)
                {
                    var box = new RectPt(x, y, w, h);
                    double hard = 0;
                    foreach (var c in clouds) if (Intersects(box, c)) hard += 1;
                    foreach (var p in placed) if (Intersects(box, Inflate(p, Gap))) hard += 1;
                    double dist = Distance(box, r.Target);
                    // Too close and the knee + arrow head run into the box; too far and the leader gets long.
                    double near = dist < 24 ? (24 - dist) * 2 : 0;
                    double costNoContent = hard * 1e6 + near + dist / diag * 250;
                    if (costNoContent >= bestCost) continue;
                    double ink = _ink.Coverage(box);
                    double words = WordFraction(box);
                    double cost = costNoContent + ink * 1000 + words * 1500;
                    if (cost < bestCost) { bestCost = cost; best = box; bestInk = ink; bestWords = words; }
                }
            }
            if (bestCost == double.MaxValue)
            {
                // Page smaller than the callout: pin to the top-left margin.
                best = new RectPt(Margin, Margin, Math.Min(w, PageWidth - 2 * Margin), h);
            }
            placed.Add(best);
            result[r.Id] = new CalloutPlacement(r.Id, best, LeaderEnd(r, best), bestInk, bestWords);
        }
        return requests.Select(r => result[r.Id]).ToList();
    }

    /// <summary>The leader ends on the cloud edge nearest the callout (or at the requested point if it is inside the cloud).</summary>
    public static (double X, double Y) LeaderEnd(CalloutRequest r, RectPt callout)
    {
        var t = r.Target;
        if (r.Leader is { } l && l.X >= t.X && l.X <= t.X + t.W && l.Y >= t.Y && l.Y <= t.Y + t.H) return l;
        double cx = callout.X + callout.W / 2, cy = callout.Y + callout.H / 2;
        double px = Math.Clamp(cx, t.X, t.X + t.W), py = Math.Clamp(cy, t.Y, t.Y + t.H);
        bool inside = cx > t.X && cx < t.X + t.W && cy > t.Y && cy < t.Y + t.H;
        if (inside) return (t.X, t.Y + t.H / 2);
        // Clamp gives the nearest point of the rectangle; snap it to the edge it lies on.
        return (px, py);
    }

    private double WordFraction(RectPt box)
    {
        double a = 0;
        foreach (var wd in _words) a += OverlapArea(box, wd);
        return Math.Min(1, a / Math.Max(1, box.W * box.H));
    }

    public static PlacementMetrics Measure(IReadOnlyList<CalloutPlacement> placements, IReadOnlyList<RectPt> words,
        IReadOnlyList<RectPt> clouds)
    {
        if (placements.Count == 0) return new PlacementMetrics(0, 0, 0, 0, 0);
        double wordArea = 0, area = 0;
        int hit = 0;
        foreach (var w in words)
            if (placements.Any(p => OverlapArea(p.Box, w) > 0.25 * w.W * w.H)) hit++;
        foreach (var p in placements)
        {
            area += p.Box.W * p.Box.H;
            foreach (var w in words) wordArea += OverlapArea(p.Box, w);
        }
        int co = 0, cl = 0;
        for (int i = 0; i < placements.Count; i++)
        {
            for (int j = i + 1; j < placements.Count; j++)
                if (Intersects(placements[i].Box, placements[j].Box)) co++;
            foreach (var c in clouds) if (Intersects(placements[i].Box, c)) cl++;
        }
        return new PlacementMetrics(placements.Average(p => p.Ink), wordArea / Math.Max(1, area), hit, co, cl);
    }

    public static bool Intersects(RectPt a, RectPt b) =>
        a.X < b.X + b.W && b.X < a.X + a.W && a.Y < b.Y + b.H && b.Y < a.Y + a.H;

    public static double OverlapArea(RectPt a, RectPt b)
    {
        double w = Math.Min(a.X + a.W, b.X + b.W) - Math.Max(a.X, b.X);
        double h = Math.Min(a.Y + a.H, b.Y + b.H) - Math.Max(a.Y, b.Y);
        return w > 0 && h > 0 ? w * h : 0;
    }

    public static RectPt Inflate(RectPt r, double d) => new(r.X - d, r.Y - d, r.W + 2 * d, r.H + 2 * d);

    /// <summary>Gap between two rectangles (0 when they touch or overlap).</summary>
    public static double Distance(RectPt a, RectPt b)
    {
        double dx = Math.Max(0, Math.Max(b.X - (a.X + a.W), a.X - (b.X + b.W)));
        double dy = Math.Max(0, Math.Max(b.Y - (a.Y + a.H), a.Y - (b.Y + b.H)));
        return Math.Sqrt(dx * dx + dy * dy);
    }
}

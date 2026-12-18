using Toolbox.Documents;
using Toolbox.Documents.Pdf;
using Toolbox.Tools.WoPackages;

namespace Toolbox.Tools.Hyperlinker;

/// <summary>One PDF taking part in a hyperlink run.</summary>
public sealed class LinkSet
{
    public required string Name { get; init; }          // "Arch" / "Shop"
    public required string Path { get; init; }
    public required PdfFileDocument Doc { get; init; }
    public required SheetIndex Index { get; init; }
    /// <summary>Links are added to this set.</summary>
    public bool IsSource { get; init; } = true;
    /// <summary>Refs in this set may resolve to these other sets (cross-links).</summary>
    public List<LinkSet> CrossTargets { get; } = [];
}

public enum LinkPrecision { Precise, WholeSheet, Sheet }

/// <summary>A link to write: from a box on a page of <see cref="Source"/> to an area of a page of <see cref="Target"/>.</summary>
public sealed record PlannedLink(LinkSet Source, int SourcePage, RectPt SourceBox, LinkSet Target, int TargetPage, RectPt TargetArea,
    LinkPrecision Precision, DrawingRef Ref, string Tooltip)
{
    public bool IsCross => !ReferenceEquals(Source, Target);
}

/// <summary>Per source page counts for the review gate.</summary>
public sealed class PageStats
{
    public required LinkSet Set { get; init; }
    public required int Page { get; init; }
    public string Sheet => Set.Index.SheetNumbers[Page] ?? $"p{Page + 1}";
    public int Refs, Precise, WholeSheet, SheetLinks, Unresolved, Cross;
}

public sealed class LinkPlan
{
    public List<PlannedLink> Links { get; } = [];
    public List<PageStats> Pages { get; } = [];
    public List<(LinkSet Set, int Page, DrawingRef Ref)> Unresolved { get; } = [];
    public int Refs => Pages.Sum(p => p.Refs);
}

/// <summary>Finds the references in the source sets and turns them into zoom-to-area links.</summary>
public sealed class HyperlinkPlanner
{
    private readonly Dictionary<(LinkSet, int), List<ViewArea>> _views = [];
    private readonly object _gate = new();

    /// <summary>Views of a target page (cached).</summary>
    public List<ViewArea> ViewsOf(LinkSet set, int page)
    {
        lock (_gate) if (_views.TryGetValue((set, page), out var v)) return v;
        var (w, h) = set.Doc.PageSize(page);
        var views = ViewLocator.Find(set.Doc.SizedWords(page), set.Doc.Lines(page), w, h, set.Doc.SheetNumber(page));
        lock (_gate) _views[(set, page)] = views;
        return views;
    }

    /// <summary>Resolves a sheet text in the set itself first, then in its cross targets. Exact sheet or base sheet only.</summary>
    public static (LinkSet Set, int Page)? Resolve(LinkSet from, string sheet)
    {
        foreach (var s in new[] { from }.Concat(from.CrossTargets))
        {
            var m = s.Index.Resolve(sheet);
            if (m.Resolved && m.Kind is SheetMatchKind.Exact or SheetMatchKind.BaseSheet) return (s, m.Pages[0]);
        }
        return null;
    }

    public LinkPlan Plan(IReadOnlyList<LinkSet> sets, IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default)
    {
        var plan = new LinkPlan();
        var sources = sets.Where(s => s.IsSource).ToList();
        int total = sources.Sum(s => s.Doc.PageCount), done = 0;
        foreach (var set in sources)
        {
            var known = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            bool IsKnown(string sheet)
            {
                if (!known.TryGetValue(sheet, out var k)) known[sheet] = k = Resolve(set, sheet) is not null;
                return k;
            }
            var perPage = new (List<DrawingRef> Refs, PageStats Stats)[set.Doc.PageCount];
            Parallel.For(0, set.Doc.PageCount, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, p =>
            {
                var (w, h) = set.Doc.PageSize(p);
                var refs = RefDetector.Detect(p, set.Doc.SizedWords(p), w, h, set.Doc.SheetNumber(p), s => { lock (known) return IsKnown(s); });
                perPage[p] = (refs, new PageStats { Set = set, Page = p, Refs = refs.Count });
                Interlocked.Increment(ref done);
            });
            // Target views are computed on demand (cached), links built in page order.
            for (int p = 0; p < perPage.Length; p++)
            {
                ct.ThrowIfCancellationRequested();
                var (refs, stats) = perPage[p];
                foreach (var r in refs) AddLinks(plan, set, p, r, stats);
                plan.Pages.Add(stats);
                progress?.Report((done, total));
            }
        }
        return plan;
    }

    private void AddLinks(LinkPlan plan, LinkSet set, int page, DrawingRef r, PageStats stats)
    {
        var target = r.Known ? Resolve(set, r.Sheet) : null;
        if (target is null)
        {
            stats.Unresolved++;
            plan.Unresolved.Add((set, page, r));
            return;
        }
        var (tset, tpage) = target.Value;
        var (tw, th) = tset.Doc.PageSize(tpage);
        var whole = new RectPt(0, 0, tw, th);
        var tSheet = tset.Index.SheetNumbers[tpage] ?? r.Sheet;
        bool cross = !ReferenceEquals(tset, set);

        void Add(RectPt box, RectPt area, LinkPrecision prec, string tip)
        {
            plan.Links.Add(new PlannedLink(set, page, box, tset, tpage, area, prec, r, tip));
            switch (prec)
            {
                case LinkPrecision.Precise: stats.Precise++; break;
                case LinkPrecision.WholeSheet: stats.WholeSheet++; break;
                default: stats.SheetLinks++; break;
            }
            if (cross) stats.Cross++;
        }

        if (r.Kind == RefKind.SheetOnly)
        {
            Add(r.Box, whole, LinkPrecision.Sheet, $"Sheet {tSheet}" + (cross ? $" ({tset.Name})" : ""));
            return;
        }

        var views = ViewsOf(tset, tpage);
        ViewArea? Find(string d) => views.FirstOrDefault(v => SameDetail(v.Detail, d));

        if (r.Kind == RefKind.ElevationMarker)
        {
            var found = new List<ViewArea>();
            foreach (var part in r.Parts.Where(p => p.Detail.Length > 0))
            {
                var v = Find(part.Detail);
                if (v is not null) found.Add(v);
                Add(part.Box, v is null ? whole : Pad(v.Area, tw, th), v is null ? LinkPrecision.WholeSheet : LinkPrecision.Precise,
                    Tip(part.Detail, tSheet, v, cross ? tset.Name : null));
            }
            var sheetPart = r.Parts.First(p => p.Detail.Length == 0);
            Add(sheetPart.Box, found.Count > 0 ? Pad(RefDetector.Union(found.Select(f => f.Area)), tw, th) : whole,
                found.Count > 0 ? LinkPrecision.Precise : LinkPrecision.WholeSheet,
                $"{string.Join(",", r.Details)}/{tSheet}" + (cross ? $" ({tset.Name})" : ""));
            return;
        }

        // Bubble / inline: one box to the view(s) it names.
        var hits = r.Details.Select(Find).Where(v => v is not null).Cast<ViewArea>().ToList();
        if (hits.Count > 0)
            Add(r.Box, Pad(RefDetector.Union(hits.Select(v => v.Area)), tw, th), LinkPrecision.Precise,
                Tip(string.Join(",", r.Details), tSheet, hits.Count == 1 ? hits[0] : null, cross ? tset.Name : null));
        else
            Add(r.Box, whole, LinkPrecision.WholeSheet, Tip(string.Join(",", r.Details), tSheet, null, cross ? tset.Name : null));
    }

    /// <summary>"1" = "01" = "1"; "4A" = "4a".</summary>
    public static bool SameDetail(string a, string b) =>
        string.Equals(a.TrimStart('0'), b.TrimStart('0'), StringComparison.OrdinalIgnoreCase) && (a.Length > 0) == (b.Length > 0);

    private static string Tip(string detail, string sheet, ViewArea? v, string? crossName) =>
        $"{detail}/{sheet}" + (v is null ? "" : $" - {v.Title}") + (crossName is null ? "" : $" ({crossName})");

    /// <summary>A little air around the view, clamped to the page.</summary>
    internal static RectPt Pad(RectPt r, double w, double h)
    {
        double d = Math.Max(r.W, r.H) * 0.02;
        double x = Math.Max(0, r.X - d), y = Math.Max(0, r.Y - d);
        double r2 = Math.Min(w, r.X + r.W + d), b = Math.Min(h, r.Y + r.H + d);
        return new RectPt(x, y, r2 - x, b - y);
    }
}

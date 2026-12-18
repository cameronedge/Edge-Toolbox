using Toolbox.Documents;
using Toolbox.Documents.Pdf;
using Toolbox.Tools.WoPackages;
using static Toolbox.Tools.Hyperlinker.RefDetector;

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

/// <summary>A link to write: from a box on a page of <see cref="Source"/> to an area of a page of <see cref="Target"/>.
/// <see cref="Via"/> says how a precise target was found: "detail" (detail number), "title" (view title words) or "schedule" (schedule table).</summary>
public sealed record PlannedLink(LinkSet Source, int SourcePage, RectPt SourceBox, LinkSet Target, int TargetPage, RectPt TargetArea,
    LinkPrecision Precision, DrawingRef Ref, string Tooltip, string Via = "")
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
    private readonly Dictionary<(LinkSet, int), List<ViewArea>> _regions = [];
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

    /// <summary>Named regions of a target page (schedule tables, titled panels; cached).</summary>
    public List<ViewArea> RegionsOf(LinkSet set, int page)
    {
        lock (_gate) if (_regions.TryGetValue((set, page), out var v)) return v;
        var (w, h) = set.Doc.PageSize(page);
        var regions = ViewLocator.FindRegions(set.Doc.SizedWords(page), set.Doc.Lines(page), w, h);
        lock (_gate) _regions[(set, page)] = regions;
        return regions;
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

        void Add(RectPt box, RectPt area, LinkPrecision prec, string tip, string via = "detail")
        {
            plan.Links.Add(new PlannedLink(set, page, box, tset, tpage, area, prec, r, tip, prec == LinkPrecision.Precise ? via : ""));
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
            // Into the other set ("Arch Ref: A10.00" under a shop view title): the arch view whose title matches the
            // shop view's title, else the sheet's schedule table, else the whole sheet.
            if (cross)
            {
                var title = ContextTitle(set.Doc.SizedWords(page), r.Box);
                var candidates = ViewsOf(tset, tpage).Concat(RegionsOf(tset, tpage)).ToList();
                var m = MatchTitle(title, candidates);
                if (m is not null)
                {
                    Add(r.Box, Pad(m.Area, tw, th), LinkPrecision.Precise, $"{tset.Name}: {tSheet} - {m.Title}", "title");
                    return;
                }
                var schedule = RegionsOf(tset, tpage).Where(v => IsSchedule(v.Title))
                    .OrderByDescending(v => Score(QueryWeights(title), v.Title)).ThenByDescending(v => v.Area.W * v.Area.H).FirstOrDefault();
                if (schedule is not null)
                {
                    Add(r.Box, Pad(schedule.Area, tw, th), LinkPrecision.Precise, $"{tset.Name}: {tSheet} - {schedule.Title}", "schedule");
                    return;
                }
                Add(r.Box, whole, LinkPrecision.WholeSheet, $"{tset.Name}: sheet {tSheet}");
                return;
            }
            Add(r.Box, whole, LinkPrecision.Sheet, $"Sheet {tSheet}");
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
                (cross ? $"{tset.Name}: " : "") + $"{string.Join(",", r.Details)}/{tSheet}");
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

    // ---------------- title matching (sheet-only refs into the other set) ----------------

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "THE", "OF", "AT", "AND", "TO", "IN", "ON", "FOR", "WITH", "BY", "SCALE", "REF", "ARCH", "SEE", "RE", "REFER",
        "TYP", "NTS", "SIM", "PER", "AS", "OR",
    };

    /// <summary>Title words: upper case, plural "S" dropped ("DOORS" = "DOOR"), stop words and numbers left out.</summary>
    public static HashSet<string> Tokens(string? text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(text)) return set;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text.ToUpperInvariant(), "[A-Z]{2,}"))
        {
            var t = m.Value;
            if (t.Length > 4 && t.EndsWith('S') && !t.EndsWith("SS", StringComparison.Ordinal)) t = t[..^1];
            if (!StopWords.Contains(t)) set.Add(t);
        }
        return set;
    }

    private static double Score(Dictionary<string, double> q, string title) => Tokens(title).Where(q.ContainsKey).Sum(t => q[t]);

    /// <summary>Query words with weights: words in parentheses ("(TYPE 1)") count half; they qualify the title rather than name it.</summary>
    public static Dictionary<string, double> QueryWeights(string? title)
    {
        var all = Tokens(title);
        var main = Tokens(System.Text.RegularExpressions.Regex.Replace(title ?? "", @"\([^)]*\)?", " "));
        return all.ToDictionary(t => t, t => main.Contains(t) ? 1.0 : 0.5, StringComparer.Ordinal);
    }

    public static bool IsSchedule(string title) => Tokens(title).Contains("SCHEDULE");

    /// <summary>
    /// The title of the source view a sheet-only ref sits in: the nearest line of larger text just above the ref
    /// (shop title bars: "ELEVATION - UNIT DOORS (TYPE 1)" over "Scale: ... Arch Ref: A10.00").
    /// </summary>
    public static string ContextTitle(IReadOnlyList<SizedWord> words, RectPt refBox)
    {
        var refWord = words.Where(w => Cx(w.Box) >= refBox.X && Cx(w.Box) <= refBox.X + refBox.W && Cy(w.Box) >= refBox.Y && Cy(w.Box) <= refBox.Y + refBox.H)
                           .OrderByDescending(w => w.Box.W).FirstOrDefault();
        if (refWord.Text is null) return "";
        double h = refWord.Box.H, size = Math.Max(0.1, refWord.Size);
        var near = words.Where(w => w.Size >= 1.25 * size && w.Box.Y + w.Box.H <= refWord.Box.Y + 0.5 * h && refWord.Box.Y - w.Box.Y <= 8 * h
                                    && Math.Abs(Cx(w.Box) - Cx(refWord.Box)) < 600).ToList();
        if (near.Count == 0) return "";
        string best = "";
        double bestD = double.MaxValue;
        foreach (var line in RefDetector.Lines(near))
        {
            var ws = line.Spans.Select(s => near[s.Word]).ToList();
            double x0 = ws.Min(w => w.Box.X), x1 = ws.Max(w => w.Box.X + w.Box.W), y = ws.Max(w => w.Box.Y + w.Box.H);
            double dx = refWord.Box.X > x1 + 3 * h ? refWord.Box.X - x1 : refWord.Box.X + refWord.Box.W < x0 - 3 * h ? x0 - refWord.Box.X - refWord.Box.W : 0;
            double d = dx * 4 + Math.Abs(refWord.Box.Y - y);
            if (d < bestD && line.Text.Count(char.IsLetter) >= 3) { bestD = d; best = line.Text; }
        }
        return best;
    }

    /// <summary>
    /// The candidate (view or named region) whose title best matches <paramref name="title"/>: shared words weighted
    /// by rarity on the sheet; at least one shared word must be rare (in at most a third of the titles). Ties go to
    /// the "typical" view, then to the union of up to three views; otherwise no match.
    /// </summary>
    public static ViewArea? MatchTitle(string title, IReadOnlyList<ViewArea> candidates)
    {
        var q = QueryWeights(title);
        if (q.Count == 0 || candidates.Count == 0) return null;
        var toks = candidates.Select(c => Tokens(c.Title)).ToList();
        int n = candidates.Count;
        var df = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in toks) foreach (var w in t) df[w] = df.GetValueOrDefault(w) + 1;
        double rare = Math.Max(1, n / 3.0);
        var scored = new List<(ViewArea V, double S, bool Typ)>();
        for (int i = 0; i < n; i++)
        {
            var shared = toks[i].Where(q.ContainsKey).ToList();
            if (!shared.Any(w => df[w] <= rare)) continue;
            double s = shared.Sum(w => q[w] * Math.Log(1.0 + (double)n / df[w]));
            scored.Add((candidates[i], s, toks[i].Contains("TYPICAL") || toks[i].Contains("TYP")));
        }
        if (scored.Count == 0) return null;
        double top = scored.Max(x => x.S);
        var best = scored.Where(x => x.S >= top - 1e-9).ToList();
        if (best.Count > 1 && best.Count(x => x.Typ) >= 1 && best.Any(x => !x.Typ)) best = best.Where(x => x.Typ).ToList();
        if (best.Count == 1) return best[0].V;
        if (best.Count > 3) return null;
        return new ViewArea("", best[0].V.Anchor, RefDetector.Union(best.Select(x => x.V.Area)), string.Join(" / ", best.Select(x => x.V.Title)));
    }

    /// <summary>"1" = "01" = "1"; "4A" = "4a".</summary>
    public static bool SameDetail(string a, string b) =>
        string.Equals(a.TrimStart('0'), b.TrimStart('0'), StringComparison.OrdinalIgnoreCase) && (a.Length > 0) == (b.Length > 0);

    private static string Tip(string detail, string sheet, ViewArea? v, string? crossName) =>
        (crossName is null ? "" : $"{crossName}: ") + $"{detail}/{sheet}" + (v is null ? "" : $" - {v.Title}");

    /// <summary>A little air around the view, clamped to the page.</summary>
    internal static RectPt Pad(RectPt r, double w, double h)
    {
        double d = Math.Max(r.W, r.H) * 0.02;
        double x = Math.Max(0, r.X - d), y = Math.Max(0, r.Y - d);
        double r2 = Math.Min(w, r.X + r.W + d), b = Math.Min(h, r.Y + r.H + d);
        return new RectPt(x, y, r2 - x, b - y);
    }
}

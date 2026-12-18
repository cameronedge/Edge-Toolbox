using System.Collections.Concurrent;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;
using UglyToad.PdfPig.Tokens;
using Pig = UglyToad.PdfPig.Content;

namespace Toolbox.Documents.Pdf;

/// <summary>
/// An opened PDF. Opening only reads the cross-reference table (PdfPig); pages are parsed on first use
/// and cached. Rendering uses the Windows PDF engine, loaded on the first render.
/// Thread-safe.
/// </summary>
public sealed class PdfFileDocument : IPdfDocument
{
    private static readonly ParsingOptions Parsing = new() { UseLenientParsing = true, SkipMissingFonts = true, ClipPaths = false };

    private readonly object _lock = new();
    private readonly FileStream _stream;
    private readonly PdfDocument _pig;
    private readonly ConcurrentDictionary<int, PageData> _pages = new();
    private readonly Lazy<WinPdfRenderer> _renderer;
    private bool _disposed;

    private sealed record PageData(PageFrame Frame, IReadOnlyList<SizedWord> Words, string? SheetNumber, IReadOnlyList<PageLine> Lines);

    public PdfFileDocument(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
        _stream = OpenRead(Path);
        try { _pig = PdfDocument.Open(_stream, Parsing); }
        catch { _stream.Dispose(); throw; }
        PageCount = _pig.NumberOfPages;
        _renderer = new Lazy<WinPdfRenderer>(() => new WinPdfRenderer(Path), LazyThreadSafetyMode.ExecutionAndPublication);
        _frames = new Lazy<List<PageFrame>?>(ReadFramesFromPageTree, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string Path { get; }
    public int PageCount { get; }

    private static FileStream OpenRead(string p) =>
        new(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.RandomAccess);

    /// <summary>Displayed page size in points (CropBox, rotation applied). Cheap: does not parse page content.</summary>
    public (double Width, double Height) PageSize(int pageIndex)
    {
        var f = Frame(pageIndex);
        return (f.Width, f.Height);
    }

    /// <summary>The page's coordinate frame (for converting to PDF user space).</summary>
    public PageFrame Frame(int pageIndex)
    {
        CheckIndex(pageIndex);
        if (_pages.TryGetValue(pageIndex, out var d)) return d.Frame;
        var frames = _frames.Value;
        if (frames is not null && pageIndex < frames.Count) return frames[pageIndex];
        return Data(pageIndex).Frame;
    }

    private readonly Lazy<List<PageFrame>?> _frames;

    /// <summary>
    /// Page boxes read straight from the page tree (with inherited MediaBox/CropBox/Rotate), without
    /// parsing any page content: PdfPig's GetPage parses the whole content stream (~100 ms on an arch sheet).
    /// </summary>
    private List<PageFrame>? ReadFramesFromPageTree()
    {
        try
        {
            lock (_lock)
            {
                var list = new List<PageFrame>(PageCount);
                var cat = _pig.Structure.Catalog.CatalogDictionary;
                if (Resolve(cat.Data.GetValueOrDefault("Pages")) is not DictionaryToken root) return null;
                Walk(root, null, null, 0, list, 0);
                return list.Count == PageCount ? list : null;
            }
        }
        catch (Exception) { return null; }
    }

    private void Walk(DictionaryToken node, ArrayToken? media, ArrayToken? crop, int rotate, List<PageFrame> list, int depth)
    {
        if (depth > 64) return;
        if (Resolve(node.Data.GetValueOrDefault("MediaBox")) is ArrayToken m) media = m;
        if (Resolve(node.Data.GetValueOrDefault("CropBox")) is ArrayToken c) crop = c;
        if (Resolve(node.Data.GetValueOrDefault("Rotate")) is NumericToken r) rotate = r.Int;
        if (Resolve(node.Data.GetValueOrDefault("Kids")) is ArrayToken kids)
        {
            foreach (var k in kids.Data)
                if (Resolve(k) is DictionaryToken kd) Walk(kd, media, crop, rotate, list, depth + 1);
            return;
        }
        var mb = Box(media) ?? new UserRect(0, 0, 612, 792);
        var cb = Box(crop) ?? mb;
        double l = Math.Max(cb.Left, mb.Left), b = Math.Max(cb.Bottom, mb.Bottom), rr = Math.Min(cb.Right, mb.Right), t = Math.Min(cb.Top, mb.Top);
        if (rr <= l || t <= b) (l, b, rr, t) = (mb.Left, mb.Bottom, mb.Right, mb.Top);
        list.Add(PageFrame.Create(l, b, rr, t, rotate));
    }

    private UserRect? Box(ArrayToken? a)
    {
        if (a is null || a.Data.Count != 4) return null;
        var v = a.Data.Select(x => Resolve(x) is NumericToken n ? n.Double : double.NaN).ToArray();
        if (v.Any(double.IsNaN)) return null;
        return new UserRect(Math.Min(v[0], v[2]), Math.Min(v[1], v[3]), Math.Max(v[0], v[2]), Math.Max(v[1], v[3]));
    }

    private IToken? Resolve(IToken? t)
    {
        for (int i = 0; i < 8 && t is IndirectReferenceToken r; i++) t = _pig.Structure.GetObject(r.Data)?.Data;
        return t;
    }

    public Task<byte[]> RenderPngAsync(int pageIndex, int widthPx, RectPt? region = null, CancellationToken ct = default)
    {
        CheckIndex(pageIndex);
        var size = PageSize(pageIndex);
        return _renderer.Value.RenderPngAsync(pageIndex, widthPx, region, size, ct);
    }

    public IReadOnlyList<PdfWord> Words(int pageIndex) =>
        Data(pageIndex).Words.Select(w => new PdfWord(w.Text, pageIndex, w.Box)).ToList();

    /// <summary>Words with their font size (points).</summary>
    public IReadOnlyList<SizedWord> SizedWords(int pageIndex) => Data(pageIndex).Words;

    public string? SheetNumber(int pageIndex) => Data(pageIndex).SheetNumber;

    /// <summary>
    /// Long straight horizontal/vertical strokes of the page (API frame, top-left points): viewport borders,
    /// title block frames, grid lines. Only segments at least <see cref="LongLineFraction"/> of the shorter page side.
    /// Empty for rotated pages.
    /// </summary>
    public IReadOnlyList<PageLine> Lines(int pageIndex) => Data(pageIndex).Lines;

    public const double LongLineFraction = 0.12;

    /// <summary>True once the page has been parsed (or loaded from a cache).</summary>
    public bool IsParsed(int pageIndex) => _pages.ContainsKey(pageIndex);

    /// <summary>Parsed data of a page, for an index cache.</summary>
    public PageSnapshot Snapshot(int pageIndex)
    {
        var d = Data(pageIndex);
        return new PageSnapshot(d.Frame, d.Words, d.SheetNumber, d.Lines);
    }

    /// <summary>Loads parsed data from a cache (skips pages already parsed).</summary>
    public void Restore(int pageIndex, PageSnapshot s)
    {
        CheckIndex(pageIndex);
        _pages.TryAdd(pageIndex, new PageData(s.Frame, s.Words, s.SheetNumber, s.Lines));
    }

    /// <summary>Replaces a page's words (e.g. with OCR words for a scanned page). Sheet number is re-read.</summary>
    public void ReplaceWords(int pageIndex, IReadOnlyList<SizedWord> words)
    {
        var d = Data(pageIndex);
        _pages[pageIndex] = d with { Words = words, SheetNumber = d.SheetNumber ?? SheetNumberFinder.Find(words, d.Frame.Width, d.Frame.Height) };
    }

    /// <summary>
    /// Parses all pages (words + sheet numbers) in parallel, each worker with its own reader,
    /// so later Words/SheetNumber calls are instant. Safe to call more than once.
    /// </summary>
    Task IPdfDocument.PrefetchAsync(CancellationToken ct) => PrefetchAsync(0, null, ct);

    public Task PrefetchAsync(int degree = 0, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        if (degree <= 0) degree = Math.Clamp(Environment.ProcessorCount / 2, 1, 6);
        var todo = Enumerable.Range(0, PageCount).Where(i => !_pages.ContainsKey(i)).ToList();
        if (todo.Count == 0) return Task.CompletedTask;
        degree = Math.Min(degree, todo.Count);
        int done = 0;
        var workers = Enumerable.Range(0, degree).Select(w => Task.Run(() =>
        {
            using var fs = OpenRead(Path);
            using var pig = PdfDocument.Open(fs, Parsing);
            for (int k = w; k < todo.Count; k += degree)
            {
                ct.ThrowIfCancellationRequested();
                int i = todo[k];
                if (!_pages.ContainsKey(i)) _pages.TryAdd(i, Parse(pig.GetPage(i + 1)));
                progress?.Report(Interlocked.Increment(ref done));
            }
        }, ct)).ToArray();
        return Task.WhenAll(workers);
    }

    private PageData Data(int pageIndex)
    {
        CheckIndex(pageIndex);
        if (_pages.TryGetValue(pageIndex, out var d)) return d;
        lock (_lock)
        {
            if (_pages.TryGetValue(pageIndex, out d)) return d;
            d = Parse(_pig.GetPage(pageIndex + 1));
            _pages[pageIndex] = d;
            return d;
        }
    }

    private static PageData Parse(Pig.Page page)
    {
        var frame = FrameOf(page);
        // PdfPig gives positions in the displayed page (rotation applied, CropBox-relative), y up.
        double h = page.Height;
        IEnumerable<Pig.Word> words;
        try
        {
            words = page.Rotation.Value == 0 ? page.GetWords() : page.GetWords(NearestNeighbourWordExtractor.Instance);
        }
        catch (Exception)
        {
            words = [];
        }
        var list = new List<SizedWord>();
        foreach (var w in words)
        {
            if (string.IsNullOrWhiteSpace(w.Text)) continue;
            var b = w.BoundingBox;
            double left = Math.Min(b.Left, b.Right), right = Math.Max(b.Left, b.Right);
            double top = Math.Max(b.Top, b.Bottom), bottom = Math.Min(b.Top, b.Bottom);
            double size = 0;
            foreach (var l in w.Letters) size = Math.Max(size, l.PointSize);
            if (size <= 0) size = top - bottom;
            list.Add(new SizedWord(w.Text, new RectPt(left, h - top, right - left, top - bottom), size));
        }
        return new PageData(frame, list, SheetNumberFinder.Find(list, frame.Width, frame.Height), LongLines(page, h));
    }

    private static IReadOnlyList<PageLine> LongLines(Pig.Page page, double h)
    {
        if (page.Rotation.Value % 360 != 0) return [];
        try
        {
            double min = Math.Min(page.Width, page.Height) * LongLineFraction;
            // Axis-aligned segments (y' = h - y), merged when collinear and touching: table rows drawn cell by cell
            // become one row line. Only merged lines of at least `min` are kept.
            var hor = new List<(double Pos, double A, double B)>();
            var ver = new List<(double Pos, double A, double B)>();
            void Add(double x1, double y1, double x2, double y2)
            {
                bool isH = Math.Abs(y1 - y2) < 0.75, isV = Math.Abs(x1 - x2) < 0.75;
                if (!isH && !isV) return;
                if (Math.Abs(x1 - x2) + Math.Abs(y1 - y2) < 2) return;
                if (isH) hor.Add((h - y1, Math.Min(x1, x2), Math.Max(x1, x2)));
                else ver.Add((x1, h - Math.Max(y1, y2), h - Math.Min(y1, y2)));
            }
            foreach (var path in page.Paths)
            {
                if (path.IsClipping || !path.IsStroked && !path.IsFilled) continue;
                foreach (var sub in path)
                {
                    UglyToad.PdfPig.Core.PdfPoint? start = null, cur = null;
                    foreach (var c in sub.Commands)
                    {
                        switch (c)
                        {
                            case UglyToad.PdfPig.Core.PdfSubpath.Move m: start = cur = m.Location; break;
                            case UglyToad.PdfPig.Core.PdfSubpath.Line l:
                                Add(l.From.X, l.From.Y, l.To.X, l.To.Y);
                                cur = l.To; start ??= l.From; break;
                            case UglyToad.PdfPig.Core.PdfSubpath.Close:
                                if (start is { } s && cur is { } e) Add(e.X, e.Y, s.X, s.Y);
                                cur = start; break;
                            case UglyToad.PdfPig.Core.PdfSubpath.BezierCurve b: cur = b.EndPoint; break;
                        }
                    }
                }
            }
            var list = new List<PageLine>();
            foreach (var (pos, a, b) in Merge(hor, min)) list.Add(new PageLine(a, pos, b, pos));
            foreach (var (pos, a, b) in Merge(ver, min)) list.Add(new PageLine(pos, a, pos, b));
            return list;
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>Joins collinear segments (same position within 0.5 pt) that touch or overlap (gap up to 1 pt).</summary>
    private static IEnumerable<(double Pos, double A, double B)> Merge(List<(double Pos, double A, double B)> segs, double min)
    {
        foreach (var g in segs.GroupBy(s => Math.Round(s.Pos * 2)))
        {
            var run = g.OrderBy(s => s.A).ToList();
            double pos = run[0].Pos, a = run[0].A, b = run[0].B;
            for (int i = 1; i <= run.Count; i++)
            {
                if (i < run.Count && run[i].A <= b + 1.0) { b = Math.Max(b, run[i].B); continue; }
                if (b - a >= min) yield return (pos, a, b);
                if (i < run.Count) { pos = run[i].Pos; a = run[i].A; b = run[i].B; }
            }
        }
    }

    internal static PageFrame FrameOf(Pig.Page page)
    {
        var c = page.CropBox.Bounds;
        var m = page.MediaBox.Bounds;
        double l = Math.Max(Math.Min(c.Left, c.Right), Math.Min(m.Left, m.Right));
        double b = Math.Max(Math.Min(c.Bottom, c.Top), Math.Min(m.Bottom, m.Top));
        double r = Math.Min(Math.Max(c.Left, c.Right), Math.Max(m.Left, m.Right));
        double t = Math.Min(Math.Max(c.Bottom, c.Top), Math.Max(m.Bottom, m.Top));
        if (r <= l || t <= b) { l = c.Left; b = c.Bottom; r = c.Right; t = c.Top; }
        return PageFrame.Create(l, b, r, t, page.Rotation.Value);
    }

    private void CheckIndex(int pageIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (pageIndex < 0 || pageIndex >= PageCount)
            throw new ArgumentOutOfRangeException(nameof(pageIndex), $"Page {pageIndex} is outside 0..{PageCount - 1}.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_renderer.IsValueCreated) _renderer.Value.Dispose();
        _pig.Dispose();
        _stream.Dispose();
    }
}

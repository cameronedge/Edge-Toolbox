using System.Collections.Concurrent;
using System.Globalization;
using Toolbox.Documents;

namespace Toolbox.Tools.ShopReview;

/// <summary>
/// Renders labelled page tiles for Claude. Arch images are cached (memory + PNG files in the run's work folder)
/// because the same schedule and detail sheets are sent with many shop sheets.
/// </summary>
public sealed class PageImages(string cacheFolder)
{
    public const int TileWidthPx = 1568;   // long edge Claude reads without downscaling
    public const int ThumbWidthPx = 640;
    public const double Overlap = 0.04;

    private readonly ConcurrentDictionary<string, byte[]> _memory = new();
    public int Renders { get; private set; }
    public int CacheHits { get; private set; }

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Region tiles (cols x rows, slight overlap) labelled "[prefix tile r0 c1: x a-b pt, y c-d pt]".</summary>
    public async Task<IReadOnlyList<LabelledImage>> TilesAsync(IPdfDocument doc, int page, string prefix, int cols, int rows,
        bool cache, CancellationToken ct)
    {
        var (w, h) = doc.PageSize(page);
        var list = new List<LabelledImage>();
        double tw = w / cols, th = h / rows, ox = tw * Overlap, oy = th * Overlap;
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                ct.ThrowIfCancellationRequested();
                double x0 = Math.Max(0, c * tw - ox), y0 = Math.Max(0, r * th - oy);
                double x1 = Math.Min(w, (c + 1) * tw + ox), y1 = Math.Min(h, (r + 1) * th + oy);
                var region = new RectPt(x0, y0, x1 - x0, y1 - y0);
                var png = await RenderAsync(doc, page, TileWidthPx, region, cache, ct).ConfigureAwait(false);
                list.Add(new LabelledImage(png, string.Create(Inv, $"{prefix} tile r{r} c{c}: x {x0:0}-{x1:0} pt, y {y0:0}-{y1:0} pt")));
            }
        return list;
    }

    public async Task<LabelledImage> RegionAsync(IPdfDocument doc, int page, string label, RectPt region, int widthPx, bool cache, CancellationToken ct)
    {
        var png = await RenderAsync(doc, page, widthPx, region, cache, ct).ConfigureAwait(false);
        return new LabelledImage(png, string.Create(Inv, $"{label}: x {region.X:0}-{region.X + region.W:0} pt, y {region.Y:0}-{region.Y + region.H:0} pt"));
    }

    public async Task<LabelledImage> WholeAsync(IPdfDocument doc, int page, string label, int widthPx, bool cache, CancellationToken ct)
    {
        var png = await RenderAsync(doc, page, widthPx, null, cache, ct).ConfigureAwait(false);
        var (w, h) = doc.PageSize(page);
        return new LabelledImage(png, string.Create(Inv, $"{label}: whole sheet, {w:0} x {h:0} pt"));
    }

    private async Task<byte[]> RenderAsync(IPdfDocument doc, int page, int widthPx, RectPt? region, bool cache, CancellationToken ct)
    {
        if (!cache)
        {
            Renders++;
            return await doc.RenderPngAsync(page, widthPx, region, ct).ConfigureAwait(false);
        }
        var key = string.Create(Inv, $"{Path.GetFileNameWithoutExtension(doc.Path)}-p{page}-w{widthPx}") +
                  (region is { } r ? string.Create(Inv, $"-{r.X:0}_{r.Y:0}_{r.W:0}_{r.H:0}") : "");
        if (_memory.TryGetValue(key, out var hit)) { CacheHits++; return hit; }
        var file = Path.Combine(cacheFolder, Sanitize(key) + ".png");
        if (File.Exists(file))
        {
            CacheHits++;
            return _memory[key] = await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
        }
        Renders++;
        var png = await doc.RenderPngAsync(page, widthPx, region, ct).ConfigureAwait(false);
        _memory[key] = png;
        try
        {
            Directory.CreateDirectory(cacheFolder);
            await File.WriteAllBytesAsync(file, png, ct).ConfigureAwait(false); // safe-write-ok: image cache inside the run's work folder (ctx.WorkFolder), never a project folder
        }
        catch (IOException) { /* memory cache still works */ }
        return png;
    }

    private static string Sanitize(string s) => string.Concat(s.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) || ch == ' ' ? '_' : ch));

    /// <summary>
    /// Guesses where a numbered detail sits: a word equal to the detail number set much larger than the
    /// sheet's typical text (the detail bubble), excluding the title block. Returns a region around the drawing
    /// above and to the right of the bubble, or null.
    /// </summary>
    public static RectPt? DetailRegion(IPdfDocument doc, int page, string detail)
    {
        var words = doc.Words(page);
        if (words.Count == 0) return null;
        var (w, h) = doc.PageSize(page);
        var heights = words.Select(x => x.Box.H).OrderBy(x => x).ToList();
        double median = heights[heights.Count / 2];
        var bubble = words
            .Where(x => x.Text.Trim().Equals(detail.Trim(), StringComparison.OrdinalIgnoreCase) && x.Box.H >= median * 1.6)
            .Where(x => !(x.Box.X > w * 0.85 && x.Box.Y > h * 0.6))
            .OrderByDescending(x => x.Box.H).FirstOrDefault();
        if (bubble is null) return null;
        double rw = w * 0.32, rh = h * 0.40;
        double x0 = Math.Clamp(bubble.Box.X - w * 0.04, 0, w - rw);
        double y0 = Math.Clamp(bubble.Box.Y + bubble.Box.H + h * 0.04 - rh, 0, h - rh);
        return new RectPt(x0, y0, rw, rh);
    }
}

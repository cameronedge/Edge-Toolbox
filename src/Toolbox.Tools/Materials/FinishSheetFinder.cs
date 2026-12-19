using System.Text.RegularExpressions;
using Toolbox.Documents;

namespace Toolbox.Tools.Materials;

/// <summary>A page that may hold a finish / accessories schedule. <see cref="Use"/> is the pre-selection.</summary>
public sealed record SheetCandidate(int PageIndex, string? Sheet, string Title, bool Use, string Reason);

/// <summary>
/// Intake helpers on <see cref="IPdfDocument"/> text: finds the finish schedule sheets (A7xx with a
/// "FINISH SCHEDULE" / "ACCESSORIES SCHEDULE" heading), the takeoff summary pages (small pages in a set of
/// big drawing sheets) and the "EDGE TAKEOFF KEY" box on a sheet.
/// </summary>
public static partial class FinishSheetFinder
{
    [GeneratedRegex(@"^A-?70\d", RegexOptions.IgnoreCase)]
    private static partial Regex A70x();

    [GeneratedRegex(@"\b(RE|SEE|REFER|PER)\b|RE:", RegexOptions.IgnoreCase)]
    private static partial Regex Reference();

    /// <summary>A line of words (same baseline, similar height).</summary>
    public sealed record TextLine(string Text, RectPt Box, double Height);

    public static IReadOnlyList<SheetCandidate> FindScheduleSheets(IPdfDocument doc, CancellationToken ct = default)
    {
        var result = new List<SheetCandidate>();
        double maxW = Enumerable.Range(0, doc.PageCount).Select(i => doc.PageSize(i).Width).DefaultIfEmpty(0).Max();
        for (int i = 0; i < doc.PageCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (IsSmallPage(doc, i, maxW)) continue; // takeoff summary pages, not schedules
            var words = doc.Words(i);
            var sheet = doc.SheetNumber(i);
            var lines = Lines(words);
            var all = string.Join(" ", lines.Select(l => l.Text));
            bool mentionsFinish = all.Contains("FINISH SCHEDULE", StringComparison.OrdinalIgnoreCase);
            bool mentionsAccessories = Regex.IsMatch(all, @"ACCESSOR(Y|IES) SCHEDULE", RegexOptions.IgnoreCase);
            bool a70 = sheet is not null && A70x().IsMatch(sheet);
            if (!mentionsFinish && !mentionsAccessories && !a70) continue;

            var heading = Heading(lines);
            bool use = heading is not null;
            var reason = use ? "schedule heading" : a70 ? "A70x sheet" : "mentions a finish schedule";
            result.Add(new SheetCandidate(i, sheet, heading?.Text ?? "", use, reason));
        }
        return result;
    }

    /// <summary>The largest line that is a FINISH / ACCESSORIES SCHEDULE heading (not "RE: FINISH SCHEDULE").</summary>
    public static TextLine? Heading(IReadOnlyList<TextLine> lines)
    {
        if (lines.Count == 0) return null;
        var heights = lines.Select(l => l.Height).OrderBy(h => h).ToList();
        double median = heights[heights.Count / 2];
        return lines
            .Where(l => l.Height >= median * 1.25)
            .Where(l => Regex.IsMatch(l.Text, @"\b(FINISH|ACCESSOR(Y|IES))\b.*\bSCHEDULES?\b", RegexOptions.IgnoreCase))
            .Where(l => !Reference().IsMatch(l.Text))
            .OrderByDescending(l => l.Height).ThenBy(l => l.Box.Y)
            .FirstOrDefault();
    }

    /// <summary>
    /// Takeoff summary pages: pages clearly smaller than the drawing sheets (letter / tabloid in a set of
    /// 30x42 sheets) that mention the takeoff, scope or VE. At most <paramref name="max"/>.
    /// </summary>
    public static IReadOnlyList<int> FindTakeoffSummaryPages(IPdfDocument doc, int max = 8)
    {
        double maxW = Enumerable.Range(0, doc.PageCount).Select(i => doc.PageSize(i).Width).DefaultIfEmpty(0).Max();
        var pages = new List<int>();
        for (int i = 0; i < doc.PageCount && pages.Count < max; i++)
        {
            if (!IsSmallPage(doc, i, maxW)) continue;
            var text = string.Join(" ", doc.Words(i).Select(w => w.Text));
            if (Regex.IsMatch(text, @"TAKEOFF|SCOPE|PROPOSAL|\bVE\b", RegexOptions.IgnoreCase)) pages.Add(i);
        }
        return pages;
    }

    private static bool IsSmallPage(IPdfDocument doc, int i, double maxW) => doc.PageSize(i).Width < maxW * 0.5;

    /// <summary>The "EDGE TAKEOFF KEY" box region on a sheet (top-left points), or null if the sheet has none.</summary>
    public static RectPt? TakeoffKeyRegion(IPdfDocument doc, int page)
    {
        var words = doc.Words(page);
        var (pw, ph) = doc.PageSize(page);
        for (int i = 0; i + 1 < words.Count; i++)
        {
            if (!words[i].Text.Equals("TAKEOFF", StringComparison.OrdinalIgnoreCase)) continue;
            var key = words.Skip(i + 1).Take(2).FirstOrDefault(w => w.Text.StartsWith("KEY", StringComparison.OrdinalIgnoreCase));
            if (key is null) continue;
            var t = words[i].Box;
            double x = Math.Max(0, t.X - t.H * 4);
            double y = Math.Max(0, t.Y - t.H);
            // The box runs down the sheet's right edge; take the words below it in that column.
            var below = words.Where(w => w.Box.X >= x - 2 && w.Box.Y > t.Y && w.Box.Y < ph * 0.6).ToList();
            double bottom = below.Count > 0 ? below.Max(w => w.Box.Y + w.Box.H) + t.H : y + ph * 0.3;
            return new RectPt(x, y, pw - x, Math.Min(ph - y, bottom - y));
        }
        return null;
    }

    /// <summary>Vector text inside a region, in reading order, one line per text line.</summary>
    public static string TextIn(IPdfDocument doc, int page, RectPt? region = null)
    {
        var words = doc.Words(page).Where(w => region is not { } r ||
            (w.Box.X + w.Box.W / 2 >= r.X && w.Box.X + w.Box.W / 2 <= r.X + r.W &&
             w.Box.Y + w.Box.H / 2 >= r.Y && w.Box.Y + w.Box.H / 2 <= r.Y + r.H)).ToList();
        return string.Join("\n", Lines(words).OrderBy(l => l.Box.Y).ThenBy(l => l.Box.X).Select(l => l.Text));
    }

    /// <summary>Groups words into lines: same baseline (within half a height), similar height, near each other.</summary>
    public static IReadOnlyList<TextLine> Lines(IReadOnlyList<PdfWord> words)
    {
        var lines = new List<List<PdfWord>>();
        foreach (var w in words.Where(w => w.Text.Trim().Length > 0).OrderBy(w => w.Box.Y + w.Box.H).ThenBy(w => w.Box.X))
        {
            double h = Math.Max(w.Box.H, 0.1);
            var line = lines.LastOrDefault(l =>
            {
                var last = l[^1];
                double lh = Math.Max(last.Box.H, 0.1);
                return Math.Abs((last.Box.Y + last.Box.H) - (w.Box.Y + w.Box.H)) < h * 0.5
                       && Math.Abs(lh - h) < Math.Max(lh, h) * 0.3
                       && l.Any(o => Math.Abs(o.Box.X + o.Box.W - w.Box.X) < h * 3 || Math.Abs(w.Box.X + w.Box.W - o.Box.X) < h * 3);
            });
            if (line is null) lines.Add([w]); else line.Add(w);
        }
        return lines.Select(l =>
        {
            var ordered = l.OrderBy(w => w.Box.X).ToList();
            double x0 = ordered.Min(w => w.Box.X), y0 = ordered.Min(w => w.Box.Y);
            double x1 = ordered.Max(w => w.Box.X + w.Box.W), y1 = ordered.Max(w => w.Box.Y + w.Box.H);
            return new TextLine(string.Join(" ", ordered.Select(w => w.Text.Trim())), new RectPt(x0, y0, x1 - x0, y1 - y0),
                ordered.Average(w => w.Box.H));
        }).ToList();
    }
}

/// <summary>High-resolution tiles of a schedule sheet, the way the skill scrubs it (about 10800 px across the sheet).</summary>
public static class ScheduleTiler
{
    public const int HiResWidth = 10800;
    public const int TileW = 1680, TileH = 1000, Overlap = 80;
    public const int MaxTiles = 48;

    /// <summary>
    /// The table area to tile: the bounding box of the sheet's text, leaving out the right-hand strip
    /// (title block and EDGE TAKEOFF KEY). The whole sheet minus that strip if it has no text.
    /// </summary>
    public static RectPt TableRegion(IPdfDocument doc, int page)
    {
        var (pw, ph) = doc.PageSize(page);
        double right = pw * 0.80;
        var words = doc.Words(page).Where(w => w.Box.X + w.Box.W / 2 < right).ToList();
        if (words.Count < 20) return new RectPt(0, 0, right, ph);
        double pad = 12;
        double x0 = Math.Max(0, words.Min(w => w.Box.X) - pad), y0 = Math.Max(0, words.Min(w => w.Box.Y) - pad);
        double x1 = Math.Min(right, words.Max(w => w.Box.X + w.Box.W) + pad), y1 = Math.Min(ph, words.Max(w => w.Box.Y + w.Box.H) + pad);
        return new RectPt(x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>The tile rectangles (points) for a region at a scale, in reading order, with their row / column.</summary>
    public static IReadOnlyList<(RectPt Box, int Row, int Col)> Layout(RectPt region, double pxPerPt)
    {
        double stepX = (TileW - Overlap) / pxPerPt, stepY = (TileH - Overlap) / pxPerPt;
        double tw = TileW / pxPerPt, th = TileH / pxPerPt;
        var list = new List<(RectPt, int, int)>();
        int r = 0;
        for (double ty = region.Y; ; ty += stepY, r++)
        {
            int c = 0;
            for (double tx = region.X; ; tx += stepX, c++)
            {
                double w = Math.Min(tw, region.X + region.W - tx), h = Math.Min(th, region.Y + region.H - ty);
                if (w > 1 && h > 1) list.Add((new RectPt(tx, ty, w, h), r, c));
                if (tx + tw >= region.X + region.W) break;
            }
            if (ty + th >= region.Y + region.H) break;
        }
        return list;
    }

    /// <summary>
    /// The tiles of one sheet without rendering them: the boxes (points) and the px-per-point scale. The scale drops
    /// below 10800 px/sheet only if the area needs over <see cref="MaxTiles"/> tiles. The cost estimate uses the same plan.
    /// </summary>
    public static (IReadOnlyList<(RectPt Box, int Row, int Col)> Layout, double Scale) Plan(IPdfDocument doc, int page, RectPt area)
    {
        var (pw, _) = doc.PageSize(page);
        double scale = HiResWidth / pw;
        var layout = Layout(area, scale);
        while (layout.Count > MaxTiles && scale > 1.0)
        {
            scale *= 0.85;
            layout = Layout(area, scale);
        }
        return (layout, scale);
    }

    /// <summary>The tile sizes in pixels a <see cref="Plan"/> renders (for the image token estimate).</summary>
    public static IReadOnlyList<(int W, int H)> PixelSizes(IPdfDocument doc, int page, RectPt area)
    {
        var (layout, scale) = Plan(doc, page, area);
        return layout.Select(t => (Math.Max(1, (int)Math.Round(t.Box.W * scale)), Math.Max(1, (int)Math.Round(t.Box.H * scale)))).ToList();
    }

    /// <summary>
    /// The tiles of several areas of one sheet (a scoped read: row bands or set boxes), at one shared scale that drops
    /// only if all of them together need over <see cref="MaxTiles"/> tiles.
    /// </summary>
    public static (IReadOnlyList<(RectPt Box, int Band, int Row, int Col)> Layout, double Scale) PlanAreas(IPdfDocument doc, int page, IReadOnlyList<RectPt> areas)
    {
        var (pw, _) = doc.PageSize(page);
        double scale = HiResWidth / pw;
        List<(RectPt, int, int, int)> Build(double s) =>
            areas.SelectMany((a, b) => Layout(a, s).Select(t => (t.Box, b + 1, t.Row, t.Col))).ToList();
        var layout = Build(scale);
        while (layout.Count > MaxTiles && scale > 1.0)
        {
            scale *= 0.85;
            layout = Build(scale);
        }
        return (layout, scale);
    }

    /// <summary>The pixel sizes <see cref="PlanAreas"/> renders (one area = the same as <see cref="PixelSizes"/>).</summary>
    public static IReadOnlyList<(int W, int H)> PixelSizes(IPdfDocument doc, int page, IReadOnlyList<RectPt> areas)
    {
        if (areas.Count == 1) return PixelSizes(doc, page, areas[0]);
        if (Scope.BandStack.Stackable(areas)) return Scope.BandStack.PixelSizes(doc, page, areas);
        var (layout, scale) = PlanAreas(doc, page, areas);
        return layout.Select(t => (Math.Max(1, (int)Math.Round(t.Box.W * scale)), Math.Max(1, (int)Math.Round(t.Box.H * scale)))).ToList();
    }

    /// <summary>
    /// Renders the tiles of the areas of a scoped read: row bands stacked into one strip (see <see cref="Scope.BandStack"/>), other areas tiled each, labelled "band N". One area that is the whole schedule renders
    /// exactly as <see cref="RenderTilesAsync"/> does.
    /// </summary>
    public static async Task<IReadOnlyList<(byte[] Png, string Label)>> RenderAreasAsync(IPdfDocument doc, int page, string sheetName,
        IReadOnlyList<RectPt> areas, bool scoped, CancellationToken ct = default)
    {
        if (!scoped || areas.Count == 0) return await RenderTilesAsync(doc, page, sheetName, areas.Count > 0 ? areas[0] : null, ct).ConfigureAwait(false);
        if (Scope.BandStack.Stackable(areas))
        {
            try { return await Scope.BandStack.RenderAsync(doc, page, sheetName, areas, ct).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException) { /* a render the codecs can't decode: send the bands as they are */ }
        }
        var (layout, scale) = PlanAreas(doc, page, areas);
        var tiles = new List<(byte[], string)>();
        foreach (var (box, band, row, col) in layout)
        {
            ct.ThrowIfCancellationRequested();
            var png = await doc.RenderPngAsync(page, Math.Max(1, (int)Math.Round(box.W * scale)), box, ct).ConfigureAwait(false);
            tiles.Add((png, $"sheet {sheetName} band {band} tile r{row} c{col}"));
        }
        return tiles;
    }

    /// <summary>The area to tile for a schedule: its crop where the vector text shows it, else the table region.</summary>
    public static RectPt AreaFor(IPdfDocument doc, int page, ScheduleArea area) => ScheduleCrop.Find(doc, page, area).Region;

    /// <summary>Renders the tiles of one sheet (see <see cref="Plan"/>).</summary>
    public static async Task<IReadOnlyList<(byte[] Png, string Label)>> RenderTilesAsync(IPdfDocument doc, int page, string sheetName,
        RectPt? region = null, CancellationToken ct = default)
    {
        var area = region ?? TableRegion(doc, page);
        var (layout, scale) = Plan(doc, page, area);
        var tiles = new List<(byte[], string)>();
        foreach (var (box, row, col) in layout)
        {
            ct.ThrowIfCancellationRequested();
            var png = await doc.RenderPngAsync(page, Math.Max(1, (int)Math.Round(box.W * scale)), box, ct);
            tiles.Add((png, $"sheet {sheetName} tile r{row} c{col}"));
        }
        return tiles;
    }
}

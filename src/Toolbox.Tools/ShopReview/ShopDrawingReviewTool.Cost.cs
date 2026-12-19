using Toolbox.Claude;
using Toolbox.Documents;
using Toolbox.Tools.Narrative;

namespace Toolbox.Tools.ShopReview;

public sealed partial class ShopDrawingReviewTool : ICostEstimator
{
    /// <summary>Scope text the review sends when a narrative is given (up to 400 lines, about 100 characters each).</summary>
    public const int NarrativeScopeChars = 30_000;

    /// <summary>
    /// The run's Claude steps, planned the way the run does them: the pairing call (thumbnails of the shop sheets with a
    /// sheet number and the A / I arch sheets) and one review per shop sheet with its 6 tiles plus the arch images of the
    /// sheets its printed refs and the schedule sheets point to, capped at <see cref="MaxImagesPerReview"/>. Rough: the
    /// pairing call may add arch sheets, and you pick the sheets at the first gate.
    /// </summary>
    public Task<CostEstimate?> EstimateCostAsync(CostEstimateContext ctx, CancellationToken ct = default) => Task.Run(async () =>
    {
        if (!ctx.Inputs.TryGetValue(InputShop, out var shopPath) || !File.Exists(shopPath)) return (CostEstimate?)null;
        if (!ctx.Inputs.TryGetValue(InputArch, out var archPath) || !File.Exists(archPath)) return null;
        var modelFor = ToolCostEstimates.ModelResolver(_claude);
        using var shop = _pdf.Open(shopPath);
        using var arch = _pdf.Open(archPath);
        var shopMap = await SheetMapper.MapAsync(shop, ct).ConfigureAwait(false);
        var archMap = await SheetMapper.MapAsync(arch, ct).ConfigureAwait(false);
        if (archMap.All(a => a.Number is null)) return null;
        var selected = shopMap.Where(s => s.Number is not null).ToList(); // the sheet gate's default
        if (selected.Count == 0) return null;
        var steps = new List<CostStep>();

        long scopeChars = 0;
        if (ctx.Inputs.TryGetValue(InputNarrative, out var narr) && !string.IsNullOrWhiteSpace(narr) && File.Exists(narr))
        {
            scopeChars = NarrativeScopeChars;
            if (NarrativeLoader.EstimateMapping(_excel, narr, ctx.Project, _claude, _prompts) is { } map) steps.Add(map);
        }
        if (ctx.Options.TryGetValue(OptionScopeText, out var pasted)) scopeChars += pasted?.Length ?? 0;

        // pairing: thumbnails + sheet lists
        var thumbs = new List<(int W, int H)>();
        foreach (var s in selected.Take(40)) thumbs.Add(Size(shop, s.Page, PageImages.ThumbWidthPx));
        foreach (var a in archMap.Where(a => a.Number is { } n && (n.StartsWith('A') || n.StartsWith('I'))))
        {
            if (thumbs.Count >= MaxPlanThumbnails) break;
            thumbs.Add(Size(arch, a.Page, PageImages.ThumbWidthPx / 2));
        }
        long listChars = (selected.Count + archMap.Count) * 60L;
        steps.Add(PromptCost.Step(_prompts.Get(ShopReviewPrompts.PlanPairsId, "1"), modelFor, "Sheet pairing", 1, listChars, thumbs,
            focus: "pairing the sheets", imageUnit: "thumbnails"));

        // one review per sheet
        var planner = new PairPlanner(archMap);
        var review = _prompts.Get(ShopReviewPrompts.ReviewSheetId, ShopReviewPrompts.ReviewSheetVersion);
        var perSheet = new List<CostStep>();
        foreach (var s in selected)
        {
            ct.ThrowIfCancellationRequested();
            var lines = SheetMapper.Lines(shop.Words(s.Page));
            var pair = planner.Plan(s, SheetMapper.RefsOn(lines), null);
            var images = TileSizes(shop, s.Page, 3, 2);
            int budget = MaxImagesPerReview - images.Count;
            long chars = scopeChars + lines.Take(2500).Sum(l => l.Text.Length + 24L);
            foreach (var link in pair.Arch)
            {
                var regions = link.Reason == PairReason.Schedule ? [] :
                    link.Details.Select(d => PageImages.DetailRegion(arch, link.Page, d)).Where(r => r is not null).Take(3).ToList();
                var batch = new List<(int W, int H)>();
                if (regions.Count > 0)
                {
                    batch.Add(Size(arch, link.Page, PageImages.TileWidthPx));
                    batch.AddRange(regions.Select(r => PromptCost.RenderSize(PageImages.TileWidthPx, r!.Value.W, r.Value.H)));
                }
                else batch.AddRange(TileSizes(arch, link.Page, 3, 2));
                if (batch.Count > budget) break;
                budget -= batch.Count;
                images.AddRange(batch);
                int cap = link.Reason == PairReason.Schedule ? 15000 : 5000;
                chars += Math.Min(cap, SheetMapper.Lines(arch.Words(link.Page)).Sum(l => l.Text.Length + 1));
            }
            perSheet.Add(PromptCost.Step(review, modelFor, "Sheet review", 1, chars, images, rough: true));
        }
        steps.Add(PromptCost.Sum("Sheet reviews", "reviewing the shop sheets", perSheet, "drawing sections"));
        return new CostEstimate(steps);
    }, ct);

    private static (int W, int H) Size(IPdfDocument doc, int page, int widthPx)
    {
        var (w, h) = doc.PageSize(page);
        return PromptCost.RenderSize(widthPx, w, h);
    }

    /// <summary>The pixel sizes <see cref="PageImages.TilesAsync"/> renders.</summary>
    private static List<(int W, int H)> TileSizes(IPdfDocument doc, int page, int cols, int rows)
    {
        var (w, h) = doc.PageSize(page);
        double tw = w / cols, th = h / rows, ox = tw * PageImages.Overlap, oy = th * PageImages.Overlap;
        var list = new List<(int, int)>();
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                double x0 = Math.Max(0, c * tw - ox), y0 = Math.Max(0, r * th - oy);
                double x1 = Math.Min(w, (c + 1) * tw + ox), y1 = Math.Min(h, (r + 1) * th + oy);
                list.Add(PromptCost.RenderSize(PageImages.TileWidthPx, x1 - x0, y1 - y0));
            }
        return list;
    }
}

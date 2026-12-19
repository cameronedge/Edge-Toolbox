using System.Globalization;
using System.Text;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Tools.Narrative;
using Toolbox.Tools.Prompts;

namespace Toolbox.Tools.ShopReview;

/// <summary>
/// Shop Drawing Review (spec 5.3), modelled on the Golden Hotel units review (2026-12-15, R-01..R-36):
/// <list type="number">
/// <item>Map both sets (sheet numbers + titles); gate "shop-sheets" picks the sheets to review.</item>
/// <item>Pair each shop sheet with arch sheets: refs printed on it, Claude ("shopreview.plan-pairs"), schedule sheets.</item>
/// <item>Review each sheet ("shopreview.review-sheet", deep, effort high) with high-res tiles; arch images cached.</item>
/// <item>Gate "findings": the user drops false positives and edits text.</item>
/// <item>Redline: comment log page(s) in front, then a cloud + numbered callout (leader, clear space) per finding,
/// saved to Drafting\3 Internal Redlines\&lt;shop pdf&gt; - REDLINE yyyy-MM-dd.pdf.</item>
/// </list>
/// The run log gets counts and decisions only, never drawing or scope text.
/// </summary>
public sealed partial class ShopDrawingReviewTool : ITool
{
    public const string ToolId = "shop-drawing-review";
    public const string InputShop = "shop";
    public const string InputArch = "arch";
    public const string InputNarrative = "narrative";
    public const string OptionScopeText = "scopeText";
    public const string GateSheets = "shop-sheets";
    public const string GateFindings = "findings";

    public const int MaxImagesPerReview = 60;
    public const int MaxPlanThumbnails = 90;

    private readonly IClaudeClient _claude;
    private readonly IPdfService _pdf;
    private readonly IPdfMarkupWriter _markups;
    private readonly IExcelService _excel;
    private readonly PromptRegistry _prompts;
    private readonly Func<DateTime> _clock;

    public ShopDrawingReviewTool(IClaudeClient claude, IPdfService pdf, IPdfMarkupWriter markups, IExcelService excel,
        PromptRegistry? prompts = null, Func<DateTime>? clock = null)
    {
        _claude = claude;
        _pdf = pdf;
        _markups = markups;
        _excel = excel;
        _prompts = prompts ?? PromptRegistry.Default;
        _clock = clock ?? (() => DateTime.Now);
    }

    /// <summary>Placement quality of the last redline written (for tests and diagnostics).</summary>
    public PlacementMetrics? LastPlacement { get; private set; }

    /// <summary>Word boxes covered by callouts in the last redline, per shop page (for tests).</summary>
    public int LastWordCount { get; private set; }

    public ToolInfo Info { get; } = new(
        ToolId, Department.Engineering, "Review", "Shop Drawing Review",
        "Checks the shop drawings against the arch set and the scope narrative (door schedule, handing, hardware sets, " +
        "assembly types, material grade, sizes and thicknesses, sheet index) and writes a redlined copy with numbered " +
        "Bluebeam clouds and callouts and a comment log in front. You pick the sheets and review every finding first.",
        "review", NeedsFullAutoCad: false,
        [
            new(InputShop, "Shop drawings", [".pdf"], FolderStandard.ShopPdf, "*.pdf", PickLargestOrNewest: false),
            new(InputArch, "Arch drawings", [".pdf"], FolderStandard.ArchPdfs, "*.pdf", PickLargestOrNewest: false),
            new(InputNarrative, "Scope narrative", [".xlsx", ".xlsm"],
                FolderStandard.Narratives, "*Narrative*.xls*", Required: false),
        ]);

    public async Task<ToolOutcome> RunAsync(ToolRunContext ctx, CancellationToken ct = default)
    {
        var host = ctx.Host;
        if (!ctx.Inputs.TryGetValue(InputShop, out var shopPath) || !File.Exists(shopPath))
            return Fail(ctx, "Pick the shop drawing PDF (2 Shop PDF Files).");
        if (!ctx.Inputs.TryGetValue(InputArch, out var archPath) || !File.Exists(archPath))
            return Fail(ctx, "Pick the arch drawing set PDF.");
        ctx.Log.Input(shopPath);
        ctx.Log.Input(archPath);

        // ---- scope ----
        var (scopeText, scopeSource) = await ReadScopeAsync(ctx, ct);

        // ---- 1. map both sets ----
        using var shop = _pdf.Open(shopPath);
        using var arch = _pdf.Open(archPath);
        host.Progress($"Reading sheet numbers in {Path.GetFileName(shopPath)}...", 0.02);
        ctx.Progress.Working("Reading sheet numbers in both sets");
        var shopMap = await SheetMapper.MapAsync(shop, ct).ConfigureAwait(false);
        host.Progress($"Reading sheet numbers on {arch.PageCount} pages of {Path.GetFileName(archPath)}...", 0.05);
        var archMap = await SheetMapper.MapAsync(arch, ct).ConfigureAwait(false);
        if (archMap.All(a => a.Number is null))
            return Fail(ctx, "No sheet numbers were found in the arch set (scanned drawings?). Pick a vector PDF set.");

        host.Progress("Waiting for the sheet list review...", 0.12);
        var sheetGate = await host.ReviewAsync(GateSheets, [ReviewTables.Sheets(Path.GetFileName(shopPath), shopMap)], ct).ConfigureAwait(false);
        if (!sheetGate.Approved)
        {
            ctx.Log.Gate(GateSheets, "cancelled");
            return new ToolOutcome(false, "Cancelled at the sheet list. Nothing was written.", []);
        }
        var selected = ReviewTables.SheetsFromReview(shopMap, sheetGate.Tables.FirstOrDefault()?.Rows ?? []);
        ctx.Log.Gate(GateSheets, $"{selected.Count} of {shopMap.Count} sheets");
        if (selected.Count == 0) return new ToolOutcome(false, "No shop sheets were picked for review. Nothing was written.", []);

        var images = new PageImages(Path.Combine(ctx.WorkFolder, "image-cache"));

        // ---- 2. pairs ----
        var linesByPage = selected.ToDictionary(s => s.Page, s => SheetMapper.Lines(shop.Words(s.Page)));
        var refsByPage = selected.ToDictionary(s => s.Page, s => SheetMapper.RefsOn(linesByPage[s.Page]));
        var claudePairs = await PlanPairsAsync(ctx, shop, arch, selected, archMap, refsByPage, images, ct).ConfigureAwait(false);
        var planner = new PairPlanner(archMap);
        var pairs = selected.Select(s => planner.Plan(s, refsByPage[s.Page], claudePairs.GetValueOrDefault(s.Page))).ToList();
        ctx.Log.Gate("pairs", $"{pairs.Count} sheets, {pairs.Sum(p => p.Arch.Count)} arch links");

        // ---- 3. review each sheet ----
        var findings = new List<Finding>();
        var notes = new List<string>();
        int failed = 0;
        for (int i = 0; i < pairs.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var pair = pairs[i];
            host.Progress($"Reviewing {pair.Shop.Label} ({i + 1} of {pairs.Count})...", 0.2 + 0.6 * i / pairs.Count);
            ctx.Progress.Report($"Claude is reviewing {pair.Shop.Label}", i, pairs.Count);
            try
            {
                var req = await BuildReviewAsync(shop, arch, pair, linesByPage[pair.Shop.Page], scopeText, images, ct).ConfigureAwait(false);
                var res = await AskAsync(ctx, req, ct).ConfigureAwait(false);
                findings.AddRange(ShopReviewPrompts.ParseFindings(res.Json, pair.Shop, shop.PageSize(pair.Shop.Page), linesByPage[pair.Shop.Page], notes));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                ctx.Log.Warning($"Sheet review {i + 1} of {pairs.Count} failed ({ex.GetType().Name}).");
            }
        }
        ctx.Progress.Report("Reviewed the shop sheets", pairs.Count, pairs.Count);
        ctx.Log.Gate("reviewed", $"{pairs.Count - failed} sheets ok,{failed} failed, {findings.Count} findings, " +
                                 $"{images.Renders} renders, {images.CacheHits} cached images");
        if (failed == pairs.Count)
            return Fail(ctx, "Claude could not review any sheet (check the API key and the connection on the Settings page). Nothing was written.");
        if (findings.Count == 0)
        {
            host.Progress("Done.", 1.0);
            return new ToolOutcome(true, $"Reviewed {pairs.Count - failed} sheet(s): no findings, so no redline was written." +
                (failed > 0 ? $" {failed} sheet(s) could not be reviewed." : "") + NotesText(notes), []);
        }

        // ---- 4. findings gate ----
        host.Progress("Waiting for the findings review...", 0.82);
        var gate = await host.ReviewAsync(GateFindings, [ReviewTables.Findings(findings)], ct).ConfigureAwait(false);
        if (!gate.Approved)
        {
            ctx.Log.Gate(GateFindings, "cancelled");
            return new ToolOutcome(false, "Cancelled at the findings review. Nothing was written.", []);
        }
        var kept = ReviewTables.FindingsFromReview(findings, gate.Tables.FirstOrDefault()?.Rows ?? []);
        ctx.Log.Gate(GateFindings, $"{kept.Count} of {findings.Count} included");
        if (kept.Count == 0) return new ToolOutcome(true, "All findings were dropped at the review. No redline was written.", []);

        // ---- 5. redline ----
        host.Progress("Writing the redline...", 0.86);
        ctx.Progress.Working("Writing the redline");
        var date = _clock();
        var target = Path.Combine(ctx.Project.PathOf(FolderStandard.InternalRedlines),
            $"{Path.GetFileNameWithoutExtension(shopPath)} - REDLINE {date:yyyy-MM-dd}.pdf");
        var archUsed = pairs.SelectMany(p => p.Arch).Select(a => a.Sheet).Distinct().OrderBy(s => s, StringComparer.Ordinal).ToList();
        var logPdf = Path.Combine(ctx.WorkFolder, "comment-log.pdf");
        int logPages = RedlineComposer.SaveCommentLog(new CommentLogData(ctx.Project.Name, Path.GetFileName(shopPath), shopMap.Count,
            pairs.Count, Path.GetFileName(archPath), archUsed, scopeSource, date, kept), logPdf, shop.PageSize(0));
        var merged = Path.Combine(ctx.WorkFolder, "merged.pdf");
        await _pdf.MergeAsync([logPdf, shopPath], merged, ct).ConfigureAwait(false);

        var inkMaps = new Dictionary<int, InkMap>();
        foreach (var page in kept.Select(f => f.ShopPage).Distinct())
        {
            ct.ThrowIfCancellationRequested();
            inkMaps[page] = await InkOfAsync(shop, page, ct).ConfigureAwait(false);
        }
        var placers = new Dictionary<int, CalloutPlacer>();
        CalloutPlacer PlacerFor(int page)
        {
            if (placers.TryGetValue(page, out var p)) return p;
            var (w, h) = shop.PageSize(page);
            return placers[page] = new CalloutPlacer(w, h, shop.Words(page).Select(x => x.Box).ToList(), inkMaps.GetValueOrDefault(page));
        }
        var markups = RedlineComposer.Markups(kept, logPages, PlacerFor, out var placed, ct);
        var words = kept.Select(f => f.ShopPage).Distinct().SelectMany(p => shop.Words(p).Select(w => (p, w.Box))).ToList();
        LastWordCount = words.Count;
        LastPlacement = MeasureAll(placed, words, kept);

        var final = Path.Combine(ctx.WorkFolder, "redline.pdf");
        await _markups.WriteAsync(merged, final, markups, ct).ConfigureAwait(false);
        ctx.Writer.EnsureFolder(Path.GetDirectoryName(target)!);
        WriteResult written;
        try { written = await ctx.Writer.CommitAsync(final, target, ct).ConfigureAwait(false); }
        catch (SafeWriteException ex)
        {
            ctx.Log.Warning("The redline could not be saved (file locked or archive failed).");
            return new ToolOutcome(false, $"The redline could not be saved: {ex.Message}. Close it in Bluebeam and run again. Nothing was overwritten.", []);
        }
        ctx.Log.Output(written);

        // ---- 6. summary ----
        host.Progress("Done.", 1.0);
        return new ToolOutcome(true, Summary(kept, findings.Count, pairs.Count, failed, written, notes), [written]);
    }

    // ---------------- scope ----------------

    private async Task<(string Text, string Source)> ReadScopeAsync(ToolRunContext ctx, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var sources = new List<string>();
        if (ctx.Inputs.TryGetValue(InputNarrative, out var narr) && !string.IsNullOrWhiteSpace(narr) && File.Exists(narr))
        {
            ctx.Log.Input(narr);
            try
            {
                var r = await NarrativeLoader.LoadAsync(ctx, _excel, narr, _claude, _prompts, ct);
                int n = 0;
                foreach (var wo in r.WorkOrders)
                    foreach (var l in wo.Lines)
                    {
                        if (n++ >= 400) break;
                        sb.Append(string.Create(CultureInfo.InvariantCulture,
                            $"{wo.DwgNo} {wo.Description} | {l.Description} | {l.ScopeCode} | {l.Area} | {l.QuantityText} {l.UnitOfMeasure} | {l.FloorPlanText} {l.ElevationText}").Replace('\n', ' '));
                        sb.Append('\n');
                    }
                sources.Add($"NARRATIVE {Path.GetFileName(narr)} ({n} LINES)");
            }
            catch (NarrativeLayoutException ex)
            {
                ctx.Log.Warning("The narrative was not used: " + ex.Message);
            }
        }
        if (ctx.Options.TryGetValue(OptionScopeText, out var pasted) && !string.IsNullOrWhiteSpace(pasted))
        {
            var lines = pasted.Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            foreach (var l in lines) sb.Append(l).Append('\n');
            sources.Add($"PASTED SCOPE LINES ({lines.Count})");
        }
        if (sources.Count == 0) ctx.Log.Warning("No scope narrative or scope lines: reviewed against the arch set only.");
        return (sb.ToString(), sources.Count == 0 ? "NONE PROVIDED (ARCH SET ONLY)" : string.Join("; ", sources));
    }

    // ---------------- pairs ----------------

    private async Task<Dictionary<int, ClaudePairs>> PlanPairsAsync(ToolRunContext ctx, IPdfDocument shop, IPdfDocument arch,
        IReadOnlyList<SheetEntry> selected, IReadOnlyList<SheetEntry> archMap, Dictionary<int, IReadOnlyList<DrawingRef>> refs,
        PageImages images, CancellationToken ct)
    {
        ctx.Host.Progress("Pairing shop sheets with arch sheets...", 0.15);
        ctx.Progress.Working("Claude is pairing shop sheets with arch sheets");
        var thumbs = new List<LabelledImage>();
        foreach (var s in selected.Take(40))
            thumbs.Add(await images.WholeAsync(shop, s.Page, $"shop p{s.Page + 1} {s.Label}", PageImages.ThumbWidthPx, false, ct).ConfigureAwait(false));
        // Arch thumbnails: architectural / interiors sheets only (MEP rarely applies), as many as fit.
        foreach (var a in archMap.Where(a => a.Number is { } n && (n.StartsWith('A') || n.StartsWith('I'))))
        {
            if (thumbs.Count >= MaxPlanThumbnails) break;
            thumbs.Add(await images.WholeAsync(arch, a.Page, $"arch p{a.Page + 1} {a.Label}", PageImages.ThumbWidthPx / 2, true, ct).ConfigureAwait(false));
        }
        var refText = refs.ToDictionary(k => k.Key, v => (IReadOnlyList<string>)v.Value.Select(r => r.ToString()).Distinct().ToList());
        try
        {
            var req = ShopReviewPrompts.PlanPairs(selected, refText, archMap, thumbs, _prompts);
            var res = await AskAsync(ctx, req, ct).ConfigureAwait(false);
            return ShopReviewPrompts.ParsePlanPairs(res.Json).GroupBy(p => p.ShopPage).ToDictionary(g => g.Key, g => g.First());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ctx.Log.Warning($"Pairing by Claude failed ({ex.GetType().Name}); using printed refs and schedule sheets only.");
            return [];
        }
    }

    // ---------------- review ----------------

    private async Task<ClaudeRequest> BuildReviewAsync(IPdfDocument shop, IPdfDocument arch, SheetPair pair,
        IReadOnlyList<TextLine> shopLines, string scopeText, PageImages images, CancellationToken ct)
    {
        const int shopCols = 3, shopRows = 2;
        var shopTiles = await images.TilesAsync(shop, pair.Shop.Page, $"shop {pair.Shop.Label}", shopCols, shopRows, false, ct).ConfigureAwait(false);
        int budget = MaxImagesPerReview - shopTiles.Count;
        var archImages = new List<LabelledImage>();
        var archText = new StringBuilder();
        foreach (var link in pair.Arch)
        {
            ct.ThrowIfCancellationRequested();
            var label = $"arch {link.Sheet}";
            var regions = link.Reason == PairReason.Schedule ? [] :
                link.Details.Select(d => (Detail: d, Region: PageImages.DetailRegion(arch, link.Page, d)))
                            .Where(x => x.Region is not null).Take(3).ToList();
            var batch = new List<LabelledImage>();
            if (regions.Count > 0)
            {
                batch.Add(await images.WholeAsync(arch, link.Page, label, PageImages.TileWidthPx, true, ct).ConfigureAwait(false));
                foreach (var (d, r) in regions)
                    batch.Add(await images.RegionAsync(arch, link.Page, $"{label} detail {d} (located automatically)", r!.Value, PageImages.TileWidthPx, true, ct).ConfigureAwait(false));
            }
            else
            {
                batch.AddRange(await images.TilesAsync(arch, link.Page, label, 3, 2, true, ct).ConfigureAwait(false));
            }
            if (batch.Count > budget) break;
            budget -= batch.Count;
            archImages.AddRange(batch);
            int cap = link.Reason == PairReason.Schedule ? 15000 : 5000;
            var text = string.Join("\n", SheetMapper.Lines(arch.Words(link.Page)).Select(l => l.Text));
            if (text.Length > cap) text = text[..cap];
            if (text.Length > 0) archText.Append($"--- {link.Sheet} ---\n{text}\n");
        }
        return ShopReviewPrompts.ReviewSheet(pair, shop.PageSize(pair.Shop.Page), scopeText, archImages, archText.ToString(),
            shopTiles, shopLines, _prompts);
    }

    private async Task<ClaudeResult> AskAsync(ToolRunContext ctx, ClaudeRequest req, CancellationToken ct)
    {
        var res = await _claude.AskLoggedAsync(ctx.Log, req, ct).ConfigureAwait(false);
        return res;
    }

    // ---------------- redline helpers ----------------

    private static async Task<InkMap> InkOfAsync(IPdfDocument doc, int page, CancellationToken ct)
    {
        try
        {
            var (w, h) = doc.PageSize(page);
            var png = await doc.RenderPngAsync(page, (int)Math.Clamp(w / 2, 200, 1600), null, ct).ConfigureAwait(false);
            return await InkMap.FromPngAsync(png, w, h, 220, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return InkMap.Empty; // words still keep callouts off the text
        }
    }

    private static PlacementMetrics MeasureAll(IReadOnlyList<(int Page, CalloutPlacement P)> placed,
        IReadOnlyList<(int Page, RectPt Box)> words, IReadOnlyList<Finding> kept)
    {
        var per = placed.GroupBy(p => p.Page).Select(g => CalloutPlacer.Measure(
            g.Select(x => x.P).ToList(),
            words.Where(w => w.Page == g.Key).Select(w => w.Box).ToList(),
            kept.Where(f => f.ShopPage == g.Key).Select(f => f.Box).ToList())).ToList();
        if (per.Count == 0) return new PlacementMetrics(0, 0, 0, 0, 0);
        return new PlacementMetrics(per.Average(m => m.MeanInk), per.Average(m => m.WordAreaFraction),
            per.Sum(m => m.WordsHit), per.Sum(m => m.CalloutOverlaps), per.Sum(m => m.CloudOverlaps));
    }

    private static string Summary(IReadOnlyList<Finding> kept, int total, int sheets, int failed, WriteResult written, List<string> notes)
    {
        var sev = string.Join(", ", Severities.All.Select(s => $"{kept.Count(f => f.Severity == s)} {s}{(kept.Count(f => f.Severity == s) == 1 ? "" : "s")}"));
        var cat = string.Join(", ", kept.GroupBy(f => f.Category).OrderByDescending(g => g.Count())
            .Select(g => $"{FindingCategories.Display(g.Key)} {g.Count()}"));
        return $"Redline saved: {Path.GetFileName(written.TargetPath)} with {kept.Count} markup(s) R-01..R-{kept.Count:00} " +
               $"({sev}; dropped {total - kept.Count} of {total}). By category: {cat}. Reviewed {sheets - failed} of {sheets} sheet(s)" +
               (failed > 0 ? $"; {failed} could not be reviewed" : "") + "." +
               (written.ArchivedTo is not null ? " The earlier redline of today was moved to Archive." : "") + NotesText(notes);
    }

    private static string NotesText(List<string> notes) =>
        notes.Count == 0 ? "" : $" Claude noted {notes.Count} thing(s) it could not check: " + string.Join(" | ", notes.Take(5)) + (notes.Count > 5 ? " ..." : "");

    private static ToolOutcome Fail(ToolRunContext ctx, string message)
    {
        ctx.Log.Warning(message);
        return new ToolOutcome(false, message, []);
    }
}

using System.Text.RegularExpressions;
using Toolbox.Claude;
using Toolbox.Documents;
using Toolbox.Tools.CutSheets;
using Toolbox.Tools.Narrative;

namespace Toolbox.Tools.Materials;

public sealed partial class FinishHardwarePackageTool : ICostEstimator
{
    /// <summary>Text the house rules step sends per schedule mark (rows, scope and rules JSON), from the live runs.</summary>
    public const int HouseRuleCharsPerMark = 260, HouseRuleBaseChars = 3000;
    /// <summary>Share of cut sheet items that end up as an AI GEN summary (no manufacturer PDF found).</summary>
    public const double AiGenShare = 1.0 / 3;

    /// <summary>
    /// The run's Claude steps, planned the way the run does them: the pre-selected finish schedule sheets tiled
    /// (crop included), the takeoff scope images, house rules on the marks the sheets show, the narrative mapping fallback
    /// and the cut sheets. Mark counts come from the sheets' vector text, so house rules and cut sheets are rough.
    /// </summary>
    public Task<CostEstimate?> EstimateCostAsync(CostEstimateContext ctx, CancellationToken ct = default) => Task.Run(() =>
    {
        if (!ctx.Inputs.TryGetValue(InputPdf, out var pdfPath) || !File.Exists(pdfPath)) return (CostEstimate?)null;
        var modelFor = ToolCostEstimates.ModelResolver(claude);
        using var doc = pdf.Open(pdfPath);
        var steps = new List<CostStep>();

        // sheets: the pre-selected ones; none pre-selected -> the run can't be planned, so assume one schedule sheet
        var candidates = FinishSheetFinder.FindScheduleSheets(doc, ct);
        var chosen = candidates.Where(c => c.Use).Select(c => c.PageIndex).ToList();
        bool guessSheets = chosen.Count == 0;
        if (guessSheets) chosen = [candidates.Count > 0 ? candidates[0].PageIndex : LargestPage(doc)];

        // 1. finish schedule extraction: one call per sheet with its tiles
        var extract = _prompts.Get(MaterialsPrompts.ExtractId);
        var perSheet = chosen.Select(p => PromptCost.Step(extract, modelFor, "Finish schedule", 1, 200,
            ScheduleTiler.PixelSizes(doc, p, ScheduleTiler.AreaFor(doc, p, ScheduleArea.Finish)), rough: guessSheets)).ToList();
        steps.Add(PromptCost.Sum("Finish schedule", "reading the finish schedule", perSheet, "drawing sections"));

        // 2. takeoff scope: summary pages + TAKEOFF KEY crops
        var scopeImages = new List<(int W, int H)>();
        long scopeChars = 0;
        foreach (var p in FinishSheetFinder.FindTakeoffSummaryPages(doc))
        {
            var (w, h) = doc.PageSize(p);
            scopeImages.Add(PromptCost.RenderSize(1600, w, h));
            scopeChars += FinishSheetFinder.TextIn(doc, p).Length + 40;
        }
        foreach (var p in chosen)
        {
            if (FinishSheetFinder.TakeoffKeyRegion(doc, p) is not { } key) continue;
            scopeImages.Add(PromptCost.RenderSize(900, key.W, key.H));
            scopeChars += FinishSheetFinder.TextIn(doc, p, key).Length + 40;
        }
        if (scopeImages.Count > 0)
            steps.Add(PromptCost.Step(_prompts.Get(ScopePrompts.ReadTakeoffScopeId), modelFor, "Takeoff scope", 1, scopeChars,
                scopeImages, focus: "reading the takeoff scope", imageUnit: "pages"));

        // 3. house rules (a second pass when questions are answered is not counted)
        int marks = Math.Max(5, MarksOn(doc, chosen));
        steps.Add(PromptCost.Step(_prompts.Get(MaterialsPrompts.HouseRulesId), modelFor, "House rules", 1,
            HouseRuleBaseChars + marks * HouseRuleCharsPerMark, rough: true, focus: "applying the house rules"));

        // narrative column mapping (only when the titles don't place a required column)
        if (ctx.Inputs.TryGetValue(InputNarrative, out var narr) && NarrativeLoader.EstimateMapping(excel, narr, ctx.Project, claude, _prompts) is { } map)
            steps.Add(map);

        // 4. cut sheets (asked for during the run): a web search per item, AI GEN for some; library hits cost nothing
        if (cutSheets is not null)
        {
            int items = marks;
            var find = _prompts.Get(CutSheetPrompts.FindPdfId);
            var ai = _prompts.Get(CutSheetPrompts.AiSpecId);
            steps.Add(PromptCost.Step(find, modelFor, "Cut sheet search", items, 300, rough: true, focus: "searching for cut sheets",
                webSearch: true, webUses: find.WebMaxUses ?? CutSheetPrompts.FindPdfWebUses));
            steps.Add(PromptCost.Step(ai, modelFor, "AI GEN cut sheets", (int)Math.Ceiling(items * AiGenShare), 300, rough: true,
                focus: "writing AI GEN cut sheets", webSearch: true, webUses: ai.WebMaxUses ?? CutSheetPrompts.AiSpecWebUses));
        }
        return new CostEstimate(steps);
    }, ct);

    private static readonly Regex MarkRx = new(@"\b[A-Z]{1,4}-\d{1,4}[A-Z]?\b", RegexOptions.Compiled);

    /// <summary>Distinct schedule marks (WD-1000, AHD-01) in the sheets' vector text.</summary>
    public static int MarksOn(IPdfDocument doc, IEnumerable<int> pages)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in pages)
        {
            var area = ScheduleTiler.AreaFor(doc, p, ScheduleArea.Finish);
            foreach (Match m in MarkRx.Matches(FinishSheetFinder.TextIn(doc, p, area).ToUpperInvariant())) set.Add(m.Value);
        }
        return set.Count;
    }

    private static int LargestPage(IPdfDocument doc)
    {
        int best = 0;
        double area = -1;
        for (int i = 0; i < doc.PageCount; i++)
        {
            var (w, h) = doc.PageSize(i);
            if (w * h > area) { area = w * h; best = i; }
        }
        return best;
    }
}

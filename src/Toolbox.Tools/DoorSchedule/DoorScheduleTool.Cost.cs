using System.Text.RegularExpressions;
using Toolbox.Claude;
using Toolbox.Documents;
using Toolbox.Tools.Materials;
using Toolbox.Tools.Narrative;
using Toolbox.Tools.Scope;

namespace Toolbox.Tools.DoorSchedule;

public sealed partial class DoorScheduleTool : ICostEstimator
{
    /// <summary>Characters of the schedule summary JSON the scope check sends per door (from the Golden Hotel run).</summary>
    public const int ScopeSummaryCharsPerDoor = 40, ScopeSummaryBaseChars = 2000;
    /// <summary>Narrative door / frame / hardware lines sent to the scope check when the narrative is the scope input.</summary>
    public const int NarrativeScopeChars = 4000;

    /// <summary>The sheet's vector text the extraction prompts get (capped).</summary>
    internal static string SheetText(IPdfDocument doc, int page)
    {
        var text = FinishSheetFinder.TextIn(doc, page);
        return text.Length > MaxSheetText ? text[..MaxSheetText] : text;
    }

    /// <summary>Whether a schedule sheet holds the door schedule, the hardware sets, or both.</summary>
    internal static (bool Doors, bool Sets) SheetHolds(string text) =>
        (Regex.IsMatch(text, @"DOOR\s+SCHEDULE", RegexOptions.IgnoreCase) || !Regex.IsMatch(text, @"HARDWARE\s+SET", RegexOptions.IgnoreCase),
         SetHeadingRx().IsMatch(text));

    /// <summary>
    /// The run's Claude steps, planned the way the run does them: the pre-selected schedule sheets tiled per schedule
    /// (crop included) and read in parts of <see cref="DoorPartSize"/> openings / <see cref="SetPartSize"/> sets, the
    /// scope check, and handing crops in batches of <see cref="HandingBatch"/> for every door tag (rough: the run only
    /// reads the doors the schedule leaves without handing, often fewer).
    /// </summary>
    public Task<CostEstimate?> EstimateCostAsync(CostEstimateContext ctx, CancellationToken ct = default) => Task.Run(async () =>
    {
        if (!ctx.Inputs.TryGetValue(InputPdf, out var pdfPath) || !File.Exists(pdfPath)) return (CostEstimate?)null;
        var modelFor = ToolCostEstimates.ModelResolver(claude);
        using var doc = pdf.Open(pdfPath);
        await doc.PrefetchAsync(ct).ConfigureAwait(false);
        var steps = new List<CostStep>();

        var schedules = DoorSheetFinder.FindScheduleSheets(doc, ct);
        var used = schedules.Where(s => s.Use).Select(s => s.PageIndex).ToList();
        bool guess = used.Count == 0;
        if (guess && schedules.Count > 0) used = [schedules[0].PageIndex];
        if (used.Count == 0) return null;

        var doorSteps = new List<CostStep>();
        var setSteps = new List<CostStep>();
        // scoped (a confirmed scope.json and the panel's "use the saved scope"): only the in-scope rows and set boxes
        var scoped = ScopedRun.For(ctx, doc, used);
        var version = scoped is null ? DoorPrompts.ExtractVersion : DoorPrompts.ScopedExtractVersion;
        var doorPrompt = _prompts.Get(DoorPrompts.ExtractDoorsId, version);
        var setPrompt = _prompts.Get(DoorPrompts.ExtractSetsId, version);
        foreach (var page in used)
        {
            ct.ThrowIfCancellationRequested();
            var text = SheetText(doc, page);
            var (hasDoors, hasSets) = SheetHolds(text);
            var sheet = doc.SheetNumber(page) is { Length: > 0 } sn ? sn : $"p{page + 1}";
            if (hasDoors)
            {
                var (areas, allow) = scoped?.DoorAreas(doc, page, sheet)
                    ?? (new ScopedAreas([ScheduleTiler.AreaFor(doc, page, ScheduleArea.Doors)], false, "", []), null);
                if (areas.Regions.Count > 0)
                {
                    int tags = allow?.Count ?? DoorSheetFinder.TagLikeWords(doc, [page]).Count;
                    int parts = Math.Max(1, (int)Math.Ceiling(tags / (double)DoorPartSize));
                    doorSteps.Add(PromptCost.Step(doorPrompt, modelFor, "Door schedule", parts, text.Length + 300 + (allow?.Count ?? 0) * 6,
                        ScheduleTiler.PixelSizes(doc, page, areas.Regions), rough: guess, cachedImages: parts > 1));
                }
            }
            if (hasSets)
            {
                var (areas, allow) = scoped?.SetAreas(doc, page, sheet)
                    ?? (new ScopedAreas([ScheduleTiler.AreaFor(doc, page, ScheduleArea.HardwareSets)], false, "", []), null);
                if (areas.Regions.Count > 0)
                {
                    int sets = allow?.Count ?? SetHeadingRx().Matches(text).Count;
                    int parts = Math.Max(1, (int)Math.Ceiling(sets / (double)SetPartSize));
                    setSteps.Add(PromptCost.Step(setPrompt, modelFor, "Hardware sets", parts, text.Length + 300,
                        ScheduleTiler.PixelSizes(doc, page, areas.Regions), rough: guess, cachedImages: parts > 1));
                }
            }
        }
        if (doorSteps.Count > 0) steps.Add(PromptCost.Sum("Door schedule", "reading the door schedule", doorSteps, "drawing sections"));
        if (setSteps.Count > 0) steps.Add(PromptCost.Sum("Hardware sets", "reading the hardware sets", setSteps, "drawing sections"));

        // scope cross-check
        int doors = Math.Max(1, scoped?.Doors?.Count ?? DoorSheetFinder.TagLikeWords(doc, used).Count);
        // a scoped run checks text scope lines locally (no call); images still need reading
        if (ctx.Inputs.TryGetValue(InputScope, out var scope) && !string.IsNullOrWhiteSpace(scope) && File.Exists(scope)
            && (scoped is null || ScopeNeedsReading(scope)))
        {
            var images = new List<(int W, int H)>();
            long chars = ScopeSummaryBaseChars + doors * ScopeSummaryCharsPerDoor;
            switch (Path.GetExtension(scope).ToLowerInvariant())
            {
                case ".png":
                    var png = await File.ReadAllBytesAsync(scope, ct).ConfigureAwait(false);
                    images.Add(PngSize(png));
                    break;
                case ".jpg" or ".jpeg":
                    images.Add((1600, 1200));
                    break;
                case ".pdf":
                    using (var sd = pdf.Open(scope))
                        for (int p = 0; p < Math.Min(4, sd.PageCount); p++)
                        {
                            var (w, h) = sd.PageSize(p);
                            images.Add(PromptCost.RenderSize(1600, w, h));
                        }
                    chars += NarrativeScopeChars;
                    break;
                default:
                    chars += NarrativeScopeChars;
                    if (NarrativeLoader.EstimateMapping(excel, scope, ctx.Project, claude, _prompts) is { } map) steps.Add(map);
                    break;
            }
            steps.Add(PromptCost.Step(_prompts.Get(DoorPrompts.ScopeId, DoorPrompts.ScopeVersion), modelFor, "Scope check", 1, chars,
                images, focus: "checking the counts against Edge's scope", imageUnit: "pages"));
        }

        // handing from the plans: every door tag, crops of CropPx square
        var plans = DoorSheetFinder.FindPlanSheets(doc, DoorSheetFinder.TagLikeWords(doc, used), schedules.Select(s => s.PageIndex).ToHashSet(), ct)
            .Where(p => p.Use).ToList();
        if (plans.Count > 0)
        {
            int batches = (int)Math.Ceiling(doors / (double)HandingBatch);
            var crop = Enumerable.Repeat((CropPx, CropPx), HandingBatch).ToList();
            steps.Add(PromptCost.Step(_prompts.Get(DoorPrompts.HandingId, DoorPrompts.HandingVersion), modelFor, "Door handing", batches,
                HandingBatch * 60, crop, rough: true, focus: "reading door handing from the plans", imageUnit: "plan crops"));
        }
        return new CostEstimate(steps) { Scoped = scoped is not null };
    }, ct);

    private static (int W, int H) PngSize(byte[] png) =>
        png.Length < 24 ? (1600, 1200)
            : (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)), System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)));
}

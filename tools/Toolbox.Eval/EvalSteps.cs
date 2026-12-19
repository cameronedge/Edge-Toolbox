using System.Text.Json;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Tools.CutSheets;
using Toolbox.Tools.DoorSchedule;
using Toolbox.Tools.Materials;
using Toolbox.Tools.ShopReview;

namespace Toolbox.Eval;

/// <summary>Sends one request for the variant being evaluated. Null = not sent (budget) or failed: the variant is incomplete.</summary>
public interface IEvalAsk
{
    Task<string?> AskAsync(ClaudeRequest request, string inputs, CancellationToken ct);
}

/// <summary>One prompt compared across model settings. <see cref="Variants"/>[0] is the baseline: today's setting.</summary>
public interface IEvalStep
{
    string Id { get; }
    string Title { get; }
    IReadOnlyList<Variant> Variants { get; }
    /// <summary>Steps whose baseline answer this step's input is built from.</summary>
    IReadOnlyList<string> DependsOn => [];
    /// <summary>Loads the fixtures and renders the inputs (no API call). Throws <see cref="EvalSetupException"/>.</summary>
    Task PrepareAsync(EvalContext ctx, CancellationToken ct);
    /// <summary>Runs the step's calls through <paramref name="ask"/>; returns the parsed answer, or null when incomplete.</summary>
    Task<object?> RunAsync(IEvalAsk ask, EvalContext ctx, CancellationToken ct);
    /// <summary>Scores an answer against the reference and/or the baseline's answer.</summary>
    StepScore Score(object output, object baseline);
}

/// <summary>The steps in priority order (the budget is spent top down).</summary>
public static class EvalSteps
{
    public static IReadOnlyList<IEvalStep> All() =>
    [
        new FinishScheduleStep(),
        new DoorScheduleStep(),
        new HardwareSetsStep(),
        new HandingStep(),
        new FindPdfStep(),
        new AiSpecStep(),
        new ReviewSheetStep(),
        new PlanPairsStep(),
        new TakeoffScopeStep(),
        new HouseRulesStep(),
    ];

    internal static Metric Agreement(string name, IEnumerable<string> baseline, IEnumerable<string> variant, bool critical = true)
    {
        var b = baseline.ToList();
        var v = variant.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
        int hit = 0;
        foreach (var x in b)
            if (v.TryGetValue(x, out var n) && n > 0) { hit++; v[x] = n - 1; }
        return new Metric(name, hit, b.Count, critical);
    }
}

// ---------------------------------------------------------------------------------------------------------
// 1. materials.extract-finish-schedule (WACC A700/A701): Opus low (today) vs Sonnet low / medium
// ---------------------------------------------------------------------------------------------------------

public sealed class FinishScheduleStep : IEvalStep
{
    public string Id => MaterialsPrompts.ExtractId;
    public string Title => "Finish schedule read (WACC)";
    public IReadOnlyList<Variant> Variants { get; } = [Variant.Opus("low"), Variant.Sonnet("low"), Variant.Sonnet("medium")];

    private IReadOnlyList<string> _reference = [];

    public async Task PrepareAsync(EvalContext ctx, CancellationToken ct)
    {
        await ctx.Shared<WaccMaterialsInputs>().EnsureAsync(ctx, ct);
        _reference = ctx.Shared<WaccMaterialsInputs>().ReferenceTags;
    }

    public async Task<object?> RunAsync(IEvalAsk ask, EvalContext ctx, CancellationToken ct)
    {
        var inp = ctx.Shared<WaccMaterialsInputs>();
        var rows = new List<FinishScheduleRow>();
        var notes = new List<string>();
        foreach (var (name, tiles) in inp.Sheets)
        {
            var json = await ask.AskAsync(MaterialsPrompts.ExtractFinishSchedule(tiles, name), $"sheet {name}", ct);
            if (json is null) return null;
            var ex = MaterialsPrompts.ParseExtraction(json);
            rows.AddRange(ex.Rows);
            notes.AddRange(ex.ReviewerNotes);
        }
        // merged as the tool merges: one row per mark, the most confident
        var merged = rows.Where(r => !string.IsNullOrWhiteSpace(r.Mark))
            .GroupBy(r => r.Mark.Trim().ToUpperInvariant())
            .Select(g => g.OrderByDescending(r => r.Confidence).First() with { Mark = g.Key }).ToList();
        return new FinishScheduleExtraction(string.Join(",", inp.Sheets.Select(s => s.Name)), merged, notes);
    }

    public StepScore Score(object output, object baseline) => Score((FinishScheduleExtraction)output, (FinishScheduleExtraction)baseline, _reference);

    /// <summary>Reference tags (the scheduled entry DWGs) when known; else only the baseline comparison.</summary>
    public static StepScore Score(FinishScheduleExtraction v, FinishScheduleExtraction b, IReadOnlyCollection<string>? reference)
    {
        var vm = v.Rows.ToDictionary(r => Norm.Key(r.Mark), r => r);
        var bm = b.Rows.GroupBy(r => Norm.Key(r.Mark)).ToDictionary(g => g.Key, g => g.First());
        var metrics = new List<Metric>();
        if (reference is { Count: > 0 })
            metrics.Add(new Metric("reference tags found", reference.Count(t => vm.ContainsKey(Norm.Key(t))), reference.Count));
        metrics.Add(new Metric("baseline marks found", bm.Keys.Count(vm.ContainsKey), bm.Count));
        metrics.Add(new Metric("sizes same as baseline", bm.Count(kv => vm.TryGetValue(kv.Key, out var r) && Norm.Key(r.Size) == Norm.Key(kv.Value.Size)), bm.Count));
        metrics.Add(new Metric("maker/product same as baseline", bm.Count(kv => vm.TryGetValue(kv.Key, out var r) &&
            Norm.Key(r.Manufacturer) == Norm.Key(kv.Value.Manufacturer) && Norm.Key(r.Product) == Norm.Key(kv.Value.Product)), bm.Count, Critical: false));
        metrics.Add(new Metric("extra marks", vm.Keys.Count(k => !bm.ContainsKey(k)), vm.Count, Critical: false));
        return new StepScore(metrics, []);
    }
}

// ---------------------------------------------------------------------------------------------------------
// 2. doors.extract-door-schedule + doors.extract-hardware-sets (Golden Hotel): Opus default (today) vs Opus low vs Sonnet medium
// ---------------------------------------------------------------------------------------------------------

public sealed class DoorScheduleStep : IEvalStep
{
    public const int MaxParts = 10;
    public string Id => DoorPrompts.ExtractDoorsId;
    public string Title => "Door schedule read (Golden Hotel)";
    public IReadOnlyList<Variant> Variants { get; } = [Variant.Opus(), Variant.Opus("low"), Variant.Sonnet("medium")];
    private IReadOnlyList<GoldenDoor> _golden = [];

    public async Task PrepareAsync(EvalContext ctx, CancellationToken ct)
    {
        var inp = ctx.Shared<GhDoorInputs>();
        await inp.EnsureAsync(ctx, ct);
        _golden = inp.Doors;
        if (!inp.Sheets.Any(s => s.DoorTiles is not null)) throw new EvalSetupException("Golden Hotel: no sheet holds the door schedule.");
    }

    public async Task<object?> RunAsync(IEvalAsk ask, EvalContext ctx, CancellationToken ct)
    {
        var doors = new List<ExtractedDoor>();
        foreach (var s in ctx.Shared<GhDoorInputs>().Sheets.Where(s => s.DoorTiles is not null))
        {
            var m = new DoorPartMerger(s.Name);
            bool cache = s.DenseDoors;
            for (int part = 1; part <= MaxParts; part++)
            {
                var req = DoorPrompts.ExtractDoorSchedule(s.DoorTiles!, s.Name, s.Text, m.Keys.ToList(), DoorScheduleTool.DoorPartSize) with { CacheParts = cache };
                var json = await ask.AskAsync(req, $"sheet {s.Name} part {part}", ct);
                if (json is null) return null;
                int added = m.Accept(json, out bool more);
                if (!more || added == 0) break;
                cache = true;
            }
            doors.AddRange(m.ToExtraction().Doors);
        }
        return doors;
    }

    public StepScore Score(object output, object baseline) => Score((List<ExtractedDoor>)output, _golden);

    public static StepScore Score(IReadOnlyList<ExtractedDoor> got, IReadOnlyList<GoldenDoor> golden)
    {
        var byDoor = got.GroupBy(d => Norm.Key(d.Door)).ToDictionary(g => g.Key, g => g.First());
        int found = 0, size = 0, hw = 0;
        foreach (var d in golden)
        {
            if (!byDoor.TryGetValue(Norm.Key(d.Door), out var r)) continue;
            found++;
            if (Norm.Key(r.Width) == Norm.Key(d.Width) && Norm.Key(r.Height) == Norm.Key(d.Height)) size++;
            if (GhDoorInputs.SetKey(r.HardwareSet) == GhDoorInputs.SetKey(d.Hw)) hw++;
        }
        int extra = byDoor.Keys.Count(k => !golden.Any(d => Norm.Key(d.Door) == k));
        return StepScore.Of(
            new Metric("openings found", found, golden.Count),
            new Metric("sizes right", size, golden.Count),
            new Metric("hardware set numbers right", hw, golden.Count),
            new Metric("extra openings", extra, byDoor.Count, Critical: false));
    }
}

public sealed class HardwareSetsStep : IEvalStep
{
    public string Id => DoorPrompts.ExtractSetsId;
    public string Title => "Hardware sets read (Golden Hotel)";
    public IReadOnlyList<Variant> Variants { get; } = [Variant.Opus(), Variant.Opus("low"), Variant.Sonnet("medium")];
    private IReadOnlyList<GoldenSet> _golden = [];

    public async Task PrepareAsync(EvalContext ctx, CancellationToken ct)
    {
        var inp = ctx.Shared<GhDoorInputs>();
        await inp.EnsureAsync(ctx, ct);
        _golden = inp.Sets;
        if (!inp.Sheets.Any(s => s.SetTiles is not null)) throw new EvalSetupException("Golden Hotel: no sheet holds the hardware sets.");
    }

    public async Task<object?> RunAsync(IEvalAsk ask, EvalContext ctx, CancellationToken ct)
    {
        var sets = new List<ExtractedSet>();
        foreach (var s in ctx.Shared<GhDoorInputs>().Sheets.Where(s => s.SetTiles is not null))
        {
            var m = new SetPartMerger();
            bool cache = s.DenseSets;
            for (int part = 1; part <= DoorScheduleStep.MaxParts; part++)
            {
                var req = DoorPrompts.ExtractHardwareSets(s.SetTiles!, s.Name, s.Text, m.Keys.ToList(), DoorScheduleTool.SetPartSize) with { CacheParts = cache };
                var json = await ask.AskAsync(req, $"sheet {s.Name} part {part}", ct);
                if (json is null) return null;
                int added = m.Accept(json, out bool more);
                if (!more || added == 0) break;
                cache = true;
            }
            sets.AddRange(m.ToExtraction().Sets);
        }
        return sets;
    }

    public StepScore Score(object output, object baseline) => Score((List<ExtractedSet>)output, _golden);

    public static StepScore Score(IReadOnlyList<ExtractedSet> got, IReadOnlyList<GoldenSet> golden)
    {
        var bySet = got.GroupBy(s => GhDoorInputs.SetKey(s.Number ?? s.Label)).ToDictionary(g => g.Key, g => g.First());
        int found = 0, lines = 0, qty = 0;
        foreach (var g in golden)
        {
            if (!bySet.TryGetValue(GhDoorInputs.SetKey(g.Set), out var s)) continue;
            found++;
            if (s.Items.Count == g.Items) lines++;
            if (s.Items.Sum(i => GhDoorInputs.Qty(i.Qty)) == g.TotalQty) qty++;
        }
        return StepScore.Of(
            new Metric("set numbers found", found, golden.Count),
            new Metric("sets with the right item count", lines, golden.Count),
            new Metric("sets with the right total qty", qty, golden.Count));
    }
}

// ---------------------------------------------------------------------------------------------------------
// 3. doors.read-handing (Golden Hotel plan crops, 16 doors): Opus default (today) vs Opus low vs Sonnet
// ---------------------------------------------------------------------------------------------------------

public sealed class HandingStep : IEvalStep
{
    public string Id => DoorPrompts.HandingId;
    public string Title => "Door handing from plans (Golden Hotel, 16 doors)";
    public IReadOnlyList<Variant> Variants { get; } = [Variant.Opus(), Variant.Opus("low"), Variant.Sonnet()];
    private IReadOnlyList<GoldenDoor> _sample = [];

    public async Task PrepareAsync(EvalContext ctx, CancellationToken ct)
    {
        var inp = ctx.Shared<GhDoorInputs>();
        await inp.EnsureAsync(ctx, ct);
        _sample = inp.HandingCrops.Select(c => c.Door).ToList();
    }

    public async Task<object?> RunAsync(IEvalAsk ask, EvalContext ctx, CancellationToken ct)
    {
        var crops = ctx.Shared<GhDoorInputs>().HandingCrops;
        var read = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int b = 0; b < crops.Count; b += DoorScheduleTool.HandingBatch)
        {
            var batch = crops.Skip(b).Take(DoorScheduleTool.HandingBatch).ToList();
            var req = DoorPrompts.ReadHanding(batch.Select(c => (c.Png, c.Label)).ToList(),
                batch.Select(c => (c.Door.Door, c.Door.Location, DoorScheduleLogic.SecureSide(c.Door.Location))).ToList());
            var json = await ask.AskAsync(req, $"doors {b + 1}-{b + batch.Count}", ct);
            if (json is null) return null;
            foreach (var r in DoorPrompts.ParseHanding(json).Doors)
                if (DoorScheduleLogic.IsHanding(r.Handing)) read[r.Door.Trim()] = DoorScheduleLogic.NormalizeHanding(r.Handing);
        }
        return read;
    }

    public StepScore Score(object output, object baseline) => Score((Dictionary<string, string>)output, _sample);

    public static StepScore Score(IReadOnlyDictionary<string, string> read, IReadOnlyList<GoldenDoor> sample) =>
        StepScore.Of(new Metric("handing right", sample.Count(d => read.TryGetValue(d.Door, out var h) &&
            Norm.Key(h) == Norm.Key(DoorScheduleLogic.NormalizeHanding(d.Handing))), sample.Count));
}

// ---------------------------------------------------------------------------------------------------------
// 4. cutsheets.* (3 WACC hardware items): Sonnet (today) vs Haiku
// ---------------------------------------------------------------------------------------------------------

public sealed class FindPdfStep : IEvalStep
{
    public string Id => CutSheetPrompts.FindPdfId;
    public string Title => "Cut sheet PDF search (3 WACC items)";
    public IReadOnlyList<Variant> Variants { get; } = [Variant.Sonnet(), Variant.Haiku()];
    private IReadOnlyList<CutSheetItem> _items = [];

    public async Task PrepareAsync(EvalContext ctx, CancellationToken ct)
    {
        await ctx.Shared<CutSheetInputs>().EnsureAsync(ctx, ct);
        _items = ctx.Shared<CutSheetInputs>().Items;
    }

    public async Task<object?> RunAsync(IEvalAsk ask, EvalContext ctx, CancellationToken ct)
    {
        var got = new List<(CutSheetItem, PdfCandidates)>();
        foreach (var i in ctx.Shared<CutSheetInputs>().Items)
        {
            var json = await ask.AskAsync(CutSheetPrompts.FindManufacturerPdf(i), $"{i.Tag} {i.Mfr} {i.Model}", ct);
            if (json is null) return null;
            got.Add((i, CutSheetPrompts.ParseCandidates(json)));
        }
        return got;
    }

    public StepScore Score(object output, object baseline) => Score((List<(CutSheetItem, PdfCandidates)>)output);

    public static StepScore Score(IReadOnlyList<(CutSheetItem Item, PdfCandidates Found)> got)
    {
        static string Host(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? Norm.Letters(u.Host) : "";
        int urls = got.Count(g => g.Found.Candidates.Any(c => c.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase)));
        int maker = got.Count(g => g.Found.Candidates.Any(c => Host(c.Url).Contains(CutSheetInputs.MakerKey(g.Item.Mfr), StringComparison.Ordinal)));
        return StepScore.Of(new Metric("URL returned", urls, got.Count), new Metric("URL on the maker's site", maker, got.Count));
    }
}

public sealed class AiSpecStep : IEvalStep
{
    public string Id => CutSheetPrompts.AiSpecId;
    public string Title => "AI GEN spec sheet (3 WACC items)";
    public IReadOnlyList<Variant> Variants { get; } = [Variant.Sonnet(), Variant.Haiku()];

    public Task PrepareAsync(EvalContext ctx, CancellationToken ct) => ctx.Shared<CutSheetInputs>().EnsureAsync(ctx, ct);

    public async Task<object?> RunAsync(IEvalAsk ask, EvalContext ctx, CancellationToken ct)
    {
        var got = new List<(CutSheetItem, AiSpec)>();
        foreach (var i in ctx.Shared<CutSheetInputs>().Items)
        {
            var json = await ask.AskAsync(CutSheetPrompts.AiSpecSheet(i), $"{i.Tag} {i.Mfr} {i.Model}", ct);
            if (json is null) return null;
            got.Add((i, AiSpec.Parse(json)));
        }
        return got;
    }

    public StepScore Score(object output, object baseline)
    {
        var got = (List<(CutSheetItem Item, AiSpec Spec)>)output;
        return StepScore.Of(
            new Metric("same manufacturer", got.Count(g => Norm.Letters(g.Spec.Manufacturer).Contains(CutSheetInputs.MakerKey(g.Item.Mfr), StringComparison.Ordinal)), got.Count),
            new Metric("model named", got.Count(g => Norm.Key(g.Spec.Title + " " + g.Spec.Description).Contains(Norm.Key(g.Item.Model), StringComparison.Ordinal)), got.Count, Critical: false));
    }
}

// ---------------------------------------------------------------------------------------------------------
// 5. shopreview.review-sheet (Golden Hotel U-01A, U-02A, U-06F): Opus high (today) vs Opus medium
// ---------------------------------------------------------------------------------------------------------

public sealed record FindingKey(string Sheet, string Category, string Severity);

public sealed class ReviewSheetStep : IEvalStep
{
    public string Id => ShopReviewPrompts.ReviewSheetId;
    public string Title => "Shop drawing review (Golden Hotel, 3 sheets)";
    public IReadOnlyList<Variant> Variants { get; } = [Variant.Opus("high"), Variant.Opus("medium")];

    public Task PrepareAsync(EvalContext ctx, CancellationToken ct) => ctx.Shared<ShopReviewInputs>().EnsureAsync(ctx, ct);

    public async Task<object?> RunAsync(IEvalAsk ask, EvalContext ctx, CancellationToken ct)
    {
        var all = new List<FindingKey>();
        foreach (var req in ctx.Shared<ShopReviewInputs>().Reviews)
        {
            var sheet = ShopReviewInputs.SheetOf(req);
            var json = await ask.AskAsync(req, $"sheet {sheet}", ct);
            if (json is null) return null;
            all.AddRange(Parse(json, sheet));
        }
        return all;
    }

    public static IEnumerable<FindingKey> Parse(string json, string sheet)
    {
        using var doc = JsonDocument.Parse(json);
        foreach (var f in doc.RootElement.GetProperty("findings").EnumerateArray())
            yield return new FindingKey(sheet, f.GetProperty("category").GetString() ?? "", f.GetProperty("severity").GetString() ?? "");
    }

    public StepScore Score(object output, object baseline)
    {
        var v = (List<FindingKey>)output;
        var b = (List<FindingKey>)baseline;
        return new StepScore([
            EvalSteps.Agreement("baseline errors matched by sheet+category", b.Where(f => f.Severity == "error").Select(f => $"{f.Sheet}|{f.Category}"),
                v.Where(f => f.Severity == "error").Select(f => $"{f.Sheet}|{f.Category}")),
            EvalSteps.Agreement("baseline findings matched by sheet+category", b.Select(f => $"{f.Sheet}|{f.Category}"), v.Select(f => $"{f.Sheet}|{f.Category}"), critical: false),
            new Metric("findings", v.Count, Math.Max(v.Count, b.Count), Critical: false),
        ], []);
    }
}

// ---------------------------------------------------------------------------------------------------------
// 6. plan-pairs / read-takeoff-scope / apply-house-rules: Sonnet (today) vs Haiku, scored by agreement with Sonnet
// ---------------------------------------------------------------------------------------------------------

public sealed class PlanPairsStep : IEvalStep
{
    public string Id => ShopReviewPrompts.PlanPairsId;
    public string Title => "Shop to arch sheet pairing (Golden Hotel)";
    public IReadOnlyList<Variant> Variants { get; } = [Variant.Sonnet(), Variant.Haiku()];

    public Task PrepareAsync(EvalContext ctx, CancellationToken ct) => ctx.Shared<ShopReviewInputs>().EnsureAsync(ctx, ct);

    public async Task<object?> RunAsync(IEvalAsk ask, EvalContext ctx, CancellationToken ct)
    {
        var json = await ask.AskAsync(ctx.Shared<ShopReviewInputs>().PlanPairs!, "sheet lists + thumbnails", ct);
        return json is null ? null : ShopReviewPrompts.ParsePlanPairs(json)
            .SelectMany(p => p.Arch.Select(a => $"{p.ShopPage}|{Norm.Key(a.Item1)}")).ToList();
    }

    public StepScore Score(object output, object baseline) =>
        StepScore.Of(EvalSteps.Agreement("baseline pairs found", (List<string>)baseline, (List<string>)output));
}

public sealed class TakeoffScopeStep : IEvalStep
{
    public string Id => ScopePrompts.ReadTakeoffScopeId;
    public string Title => "Takeoff scope read (WACC)";
    public IReadOnlyList<Variant> Variants { get; } = [Variant.Sonnet(), Variant.Haiku()];

    public Task PrepareAsync(EvalContext ctx, CancellationToken ct) => ctx.Shared<WaccMaterialsInputs>().EnsureAsync(ctx, ct);

    public async Task<object?> RunAsync(IEvalAsk ask, EvalContext ctx, CancellationToken ct)
    {
        var inp = ctx.Shared<WaccMaterialsInputs>();
        var json = await ask.AskAsync(ScopePrompts.ReadTakeoffScope(inp.ScopeImages, inp.ScopeText), "takeoff pages + keys", ct);
        return json is null ? null : ScopePrompts.Parse(json);
    }

    public StepScore Score(object output, object baseline)
    {
        static IEnumerable<string> Keys(TakeoffScopeResult r) => r.ToDecisions().Status.Select(kv => $"{kv.Key}|{kv.Value}");
        return StepScore.Of(EvalSteps.Agreement("marks with the same status", Keys((TakeoffScopeResult)baseline), Keys((TakeoffScopeResult)output)));
    }
}

public sealed class HouseRulesStep : IEvalStep
{
    public string Id => MaterialsPrompts.HouseRulesId;
    public string Title => "Edge house rules (WACC)";
    public IReadOnlyList<Variant> Variants { get; } = [Variant.Sonnet(), Variant.Haiku()];
    public IReadOnlyList<string> DependsOn => [MaterialsPrompts.ExtractId, ScopePrompts.ReadTakeoffScopeId];

    public Task PrepareAsync(EvalContext ctx, CancellationToken ct) => ctx.Shared<WaccMaterialsInputs>().EnsureAsync(ctx, ct);

    public async Task<object?> RunAsync(IEvalAsk ask, EvalContext ctx, CancellationToken ct)
    {
        // Input: the baseline answers of the finish schedule and takeoff steps (in the dry run, the reference tags stand in).
        var extraction = ctx.Baseline(MaterialsPrompts.ExtractId) as FinishScheduleExtraction
            ?? new FinishScheduleExtraction("plan", ctx.Shared<WaccMaterialsInputs>().ReferenceTags
                .Select(t => new FinishScheduleRow(t, "MAKER", "PRODUCT", "COLOR", "", "", 1)).ToList(), []);
        var scope = (ctx.Baseline(ScopePrompts.ReadTakeoffScopeId) as TakeoffScopeResult)?.ToDecisions() ?? new ScopeDecisions();
        if (scope.Status.Count > 0)
            foreach (var mk in extraction.Rows.Select(r => r.Mark))
                if (!scope.Status.ContainsKey(mk))
                    scope.Status[mk] = FinishHardwarePackageTool.IsCabinetHardwareMark(mk) ? ScopeStatus.Unknown : ScopeStatus.Excluded;
        var json = await ask.AskAsync(MaterialsPrompts.ApplyHouseRules(extraction, scope, new HouseRules()), $"{extraction.Rows.Count} rows", ct);
        return json is null ? null : MaterialsPrompts.ParseHouseRules(json);
    }

    public StepScore Score(object output, object baseline)
    {
        var v = (HouseRulesResult)output;
        var b = (HouseRulesResult)baseline;
        static IEnumerable<string> Tags(HouseRulesResult r) => r.Materials.Select(m => Norm.Key(m.Tag)).Concat(r.Hardware.Select(h => Norm.Key(h.Tag)));
        static IEnumerable<string> Descs(HouseRulesResult r) => r.Materials.Select(m => Norm.Key(m.Tag + "|" + m.Desc)).Concat(r.Hardware.Select(h => Norm.Key(h.Tag + "|" + h.Desc)));
        return StepScore.Of(
            EvalSteps.Agreement("baseline tags kept", Tags(b), Tags(v)),
            EvalSteps.Agreement("baseline omitted tags agreed", b.Omitted.Select(o => Norm.Key(o.Tag)), v.Omitted.Select(o => Norm.Key(o.Tag))),
            EvalSteps.Agreement("descriptions identical", Descs(b), Descs(v), critical: false));
    }
}

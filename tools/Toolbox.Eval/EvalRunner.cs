using Toolbox.Claude;

namespace Toolbox.Eval;

/// <summary>One call in the plan: what is sent, on which model, and what it can cost.</summary>
public sealed record PlannedCall(string StepId, string Variant, string Inputs, string Model, string Effort, int Images, int TextChars,
    decimal UpperUsd, decimal ExpectedUsd);

public sealed class VariantRun(IEvalStep step, Variant variant)
{
    public IEvalStep Step { get; } = step;
    public Variant Variant { get; } = variant;
    public int Calls { get; set; }
    public int CachedCalls { get; set; }
    /// <summary>Spent in this run.</summary>
    public decimal CostUsd { get; set; }
    /// <summary>What the cached answers cost when they were bought (spent 0 now).</summary>
    public decimal CachedCostUsd { get; set; }
    public decimal TotalCostUsd => CostUsd + CachedCostUsd;
    public bool Incomplete { get; set; }
    public string? Note { get; set; }
    public object? Output { get; set; }
    public StepScore? Score { get; set; }
    public bool? Pass { get; set; }
    public string PassWhy { get; set; } = "";
    public bool IsBaseline => ReferenceEquals(Variant, Step.Variants[0]);
}

public sealed class StepRun(IEvalStep step)
{
    public IEvalStep Step { get; } = step;
    public List<VariantRun> Variants { get; } = [];
    public string? Skipped { get; set; }
}

/// <summary>
/// Runs every step x variant in priority order under the <see cref="BudgetGuard"/>: a variant starts only when its
/// expected cost fits what is left, and each call is sent only when the spend so far plus that call's upper bound fits.
/// </summary>
public sealed class EvalRunner(IReadOnlyList<IEvalStep> steps, EvalContext ctx)
{
    public IReadOnlyList<IEvalStep> Steps { get; } = steps;

    /// <summary>Loads every step's fixtures, references and prompts. Returns the problems (empty = all good).</summary>
    public async Task<IReadOnlyList<string>> PrepareAsync(CancellationToken ct = default)
    {
        var problems = new List<string>();
        foreach (var s in Steps)
        {
            try { await s.PrepareAsync(ctx, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                problems.Add($"{s.Id}: {(ex is EvalSetupException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}")}");
            }
        }
        return problems;
    }

    /// <summary>The dry run: every call each variant would make, answered with schema-minimal JSON. Never calls Claude.</summary>
    public async Task<IReadOnlyList<PlannedCall>> PlanAsync(List<string>? problems = null, CancellationToken ct = default)
    {
        var plan = new List<PlannedCall>();
        ctx.Planning = true;
        try
        {
            foreach (var s in Steps)
                foreach (var v in s.Variants)
                {
                    var ask = new PlanningAsk(s, v, plan);
                    try { await s.RunAsync(ask, ctx, ct); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        problems?.Add($"{s.Id} / {v.Name}: the plan could not be built ({ex.GetType().Name}: {ex.Message})");
                    }
                }
        }
        finally { ctx.Planning = false; }
        return plan;
    }

    public async Task<IReadOnlyList<StepRun>> RunAsync(IClaudeClient client, IReadOnlyList<PlannedCall> plan, BudgetGuard guard,
        ResponseCache cache, CancellationToken ct = default)
    {
        var runs = new List<StepRun>();
        bool stopped = false;
        foreach (var s in Steps)
        {
            var sr = new StepRun(s);
            runs.Add(sr);
            if (stopped) { sr.Skipped = "budget cap reached"; continue; }
            if (s.DependsOn.FirstOrDefault(d => ctx.Baseline(d) is null) is { } missing)
            {
                sr.Skipped = $"needs the baseline answer of {missing}";
                ctx.Log($"[skip] {s.Id}: {sr.Skipped}");
                continue;
            }
            foreach (var v in s.Variants)
            {
                var vr = new VariantRun(s, v);
                sr.Variants.Add(vr);
                var expected = plan.Where(p => p.StepId == s.Id && p.Variant == v.Name).Sum(p => p.ExpectedUsd);
                if (!guard.Fits(expected))
                {
                    vr.Incomplete = true;
                    vr.Note = $"not started: expected ${expected:0.00} does not fit the ${guard.Remaining:0.00} left";
                    ctx.Log($"[budget] {s.Id} / {v.Name}: {vr.Note}");
                    if (vr.IsBaseline) break;
                    continue;
                }
                ctx.Log($"== {s.Id} / {v.Name} ({v.Model}, effort {v.EffortText})");
                var ask = new GuardedAsk(vr, client, guard, cache, ctx.Log);
                try
                {
                    vr.Output = await s.RunAsync(ask, ctx, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    vr.Note = $"answer could not be read: {ex.GetType().Name}";
                    vr.Output = null;
                }
                if (vr.Output is null) vr.Incomplete = true;
                if (vr.IsBaseline && vr.Output is not null) ctx.SetBaseline(s.Id, vr.Output);
                if (vr.IsBaseline && vr.Output is null) break; // nothing to compare against
            }
            var baseline = sr.Variants.FirstOrDefault(x => x.IsBaseline && x.Output is not null);
            if (baseline is null)
            {
                sr.Skipped ??= sr.Variants.FirstOrDefault()?.Note ?? "baseline did not complete";
            }
            else
            {
                foreach (var vr in sr.Variants.Where(x => x.Output is not null))
                {
                    try
                    {
                        vr.Score = s.Score(vr.Output!, baseline.Output!);
                        (bool pass, string why) = vr.IsBaseline ? (true, "baseline") : PassRule.Check(s.Score(baseline.Output!, baseline.Output!), vr.Score);
                        vr.Pass = pass;
                        vr.PassWhy = why;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        vr.Note = $"could not be scored: {ex.GetType().Name}";
                        vr.Pass = false;
                    }
                }
            }
            // stop at the cap: nothing left in the plan fits
            var remaining = plan.SkipWhile(p => p.StepId != s.Id).SkipWhile(p => p.StepId == s.Id).ToList();
            if (remaining.Count > 0 && !remaining.Any(p => guard.Fits(p.UpperUsd)))
            {
                stopped = true;
                ctx.Log($"[budget] cap reached: ${guard.Spent:0.00} of ${guard.Budget:0.00} spent; no remaining call fits.");
            }
        }
        return runs;
    }

    /// <summary>
    /// The model-overrides.json to apply: per prompt, the cheapest variant that passed, when it is cheaper than today's
    /// setting. Steps where today's setting stays get no entry.
    /// </summary>
    public static Dictionary<string, PromptModelOverride> Recommend(IReadOnlyList<StepRun> runs)
    {
        var rec = new Dictionary<string, PromptModelOverride>(StringComparer.Ordinal);
        foreach (var sr in runs)
        {
            var baseline = sr.Variants.FirstOrDefault(v => v.IsBaseline && v.Pass == true && !v.Incomplete);
            if (baseline is null) continue;
            var best = sr.Variants.Where(v => !v.IsBaseline && v.Pass == true && !v.Incomplete && v.TotalCostUsd < baseline.TotalCostUsd)
                .OrderBy(v => v.TotalCostUsd).FirstOrDefault();
            if (best is null) continue;
            rec[sr.Step.Id] = new PromptModelOverride(null, best.Variant.Model, best.Variant.Effort ?? PromptModelOverride.DefaultEffort);
        }
        return rec;
    }

    /// <summary>Which variants a run reaches when every call costs <paramref name="cost"/> of itself (worst case or typical).</summary>
    public static List<(string StepId, string Variant, bool Reached)> Simulate(IReadOnlyList<IEvalStep> steps, IReadOnlyList<PlannedCall> plan,
        decimal budget, Func<PlannedCall, decimal> cost)
    {
        var guard = new BudgetGuard(budget);
        var list = new List<(string, string, bool)>();
        foreach (var s in steps)
        {
            bool baselineOk = true;
            foreach (var v in s.Variants)
            {
                var calls = plan.Where(p => p.StepId == s.Id && p.Variant == v.Name).ToList();
                bool ok = baselineOk && guard.Fits(calls.Sum(c => c.ExpectedUsd));
                if (ok)
                    foreach (var c in calls)
                    {
                        if (!guard.Fits(c.UpperUsd)) { ok = false; break; }
                        guard.Add(cost(c));
                    }
                if (ReferenceEquals(v, s.Variants[0])) baselineOk = ok;
                list.Add((s.Id, v.Name, ok));
            }
        }
        return list;
    }

    private static PlannedCall Describe(IEvalStep s, Variant v, ClaudeRequest r, string inputs) =>
        new(s.Id, v.Name, inputs, v.Model, v.EffortText, r.Parts.OfType<ImagePart>().Count(), r.Parts.OfType<TextPart>().Sum(t => t.Text.Length),
            CostEstimator.Upper(r, v.Model), CostEstimator.Expected(r, v.Model));

    private sealed class PlanningAsk(IEvalStep step, Variant variant, List<PlannedCall> plan) : IEvalAsk
    {
        public Task<string?> AskAsync(ClaudeRequest request, string inputs, CancellationToken ct)
        {
            var r = variant.ApplyTo(request);
            plan.Add(Describe(step, variant, r, inputs));
            var json = SchemaSample.Minimal(r.JsonSchema);
            // checks the prompt's schema loads and that the dry-run answer is one Claude could give
            if (JsonSchemaValidator.Validate(json, r.JsonSchema) is { Count: > 0 } errors)
                throw new EvalSetupException($"{r.PromptId}: dry-run answer does not match its schema: {string.Join("; ", errors.Take(3))}");
            return Task.FromResult<string?>(json);
        }
    }

    private sealed class GuardedAsk(VariantRun run, IClaudeClient client, BudgetGuard guard, ResponseCache cache, Action<string> log) : IEvalAsk
    {
        public async Task<string?> AskAsync(ClaudeRequest request, string inputs, CancellationToken ct)
        {
            if (run.Incomplete) return null;
            var r = run.Variant.ApplyTo(request);
            var model = run.Variant.Model;
            var key = ResponseCache.Key(r, model);
            if (cache.Get(key) is { } hit)
            {
                run.CachedCalls++;
                run.CachedCostUsd += hit.CostUsd;
                log($"[cache] {r.PromptId} {inputs} model={model} effort={run.Variant.EffortText} (paid ${hit.CostUsd:0.0000} on {hit.At:yyyy-MM-dd})");
                return hit.Json;
            }
            var upper = CostEstimator.Upper(r, model);
            if (!guard.Fits(upper))
            {
                run.Incomplete = true;
                run.Note = $"stopped: next call est<=${upper:0.00} does not fit the ${guard.Remaining:0.00} left";
                log($"[budget] SKIP {r.PromptId} {inputs}: est<=${upper:0.000}, spent ${guard.Spent:0.000} of ${guard.Budget:0.00}");
                return null;
            }
            log($"[ask] {r.PromptId} v{r.PromptVersion} {inputs} model={model} effort={run.Variant.EffortText} images={r.Parts.OfType<ImagePart>().Count()} " +
                $"max={r.MaxTokens} web={r.AllowWebSearch} est<=${upper:0.000} override: eval variant {run.Variant.Name}");
            try
            {
                var res = await client.AskAsync(r, ct);
                run.Calls++;
                run.CostUsd += res.Usage.CostUsd;
                guard.Add(res.Usage.CostUsd);
                cache.Put(key, new CachedAnswer(res.Json, res.Usage.Model, res.Usage.InputTokens, res.Usage.OutputTokens, res.Usage.CostUsd, DateTime.Now));
                log($"[ok] {r.PromptId} ${res.Usage.CostUsd:0.0000} (spent ${guard.Spent:0.000} of ${guard.Budget:0.00})");
                return res.Json;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var spent = ClaudeSpend.Of(ex)?.CostUsd ?? 0;
                run.Calls++;
                run.CostUsd += spent;
                guard.Add(spent);
                run.Incomplete = true;
                run.Note = $"call failed: {ex.GetType().Name}";
                log($"[fail] {r.PromptId} {ex.GetType().Name}: {ex.Message} (cost ${spent:0.0000})");
                return null;
            }
        }
    }
}

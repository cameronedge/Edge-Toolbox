using System.Globalization;
using System.Text;
using System.Text.Json;
using Toolbox.Claude;

namespace Toolbox.Eval;

public static class EvalReport
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Plan(IReadOnlyList<IEvalStep> steps, IReadOnlyList<PlannedCall> plan, decimal budget, IReadOnlyList<string> problems)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Model eval plan").AppendLine();
        sb.AppendLine("Every call the comparison would make, in priority order. est<= is the worst case of one call (the shared");
        sb.AppendLine("ClaudeCostEstimator upper bound); typical is the high end of what real runs cost (75% of it).").AppendLine();
        sb.AppendLine("| # | Step | Variant | Model | Effort | Inputs | Images | est<= | typical |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|");
        int n = 0;
        foreach (var c in plan)
            sb.AppendLine(Inv, $"| {++n} | {c.StepId} | {c.Variant} | {c.Model} | {c.Effort} | {c.Inputs} | {c.Images} | ${c.UpperUsd:0.000} | ${c.ExpectedUsd:0.000} |");
        sb.AppendLine();
        sb.AppendLine("| Step | Variant | Calls | est<= | typical |");
        sb.AppendLine("|---|---|---|---|---|");
        foreach (var g in plan.GroupBy(c => (c.StepId, c.Variant)))
            sb.AppendLine(Inv, $"| {g.Key.StepId} | {g.Key.Variant} | {g.Count()} | ${g.Sum(c => c.UpperUsd):0.00} | ${g.Sum(c => c.ExpectedUsd):0.00} |");
        decimal upper = plan.Sum(c => c.UpperUsd), typical = plan.Sum(c => c.ExpectedUsd);
        sb.AppendLine();
        sb.AppendLine(Inv, $"**Total: {plan.Count} calls, est<= ${upper:0.00}, typical ${typical:0.00}; budget ${budget:0.00}.**");
        sb.AppendLine(Inv, $"Expected real spend (40-75% of est<=): ${upper * ClaudeCostEstimator.LowFactor:0.00}-${upper * ClaudeCostEstimator.HighFactor:0.00}.");
        sb.AppendLine();
        void Reach(string title, Func<PlannedCall, decimal> cost)
        {
            var sim = EvalRunner.Simulate(steps, plan, budget, cost);
            var missed = sim.Where(x => !x.Reached).ToList();
            sb.AppendLine(string.Create(Inv, $"- {title}: {sim.Count - missed.Count} of {sim.Count} variants run") +
                          (missed.Count == 0 ? "." : $"; not reached: {string.Join(", ", missed.Select(m => $"{m.StepId} / {m.Variant}"))}."));
        }
        Reach("If every call cost its full est<=", c => c.UpperUsd);
        Reach("If calls cost the typical amount", c => c.ExpectedUsd);
        sb.AppendLine();
        sb.AppendLine(problems.Count == 0 ? "All fixtures, references and prompts loaded." : "PROBLEMS (these steps cannot run):");
        foreach (var p in problems) sb.AppendLine("- " + p);
        return sb.ToString();
    }

    public static string PlanCsv(IReadOnlyList<PlannedCall> plan)
    {
        var sb = new StringBuilder("step,variant,model,effort,inputs,images,text_chars,est_upper_usd,typical_usd\n");
        foreach (var c in plan)
            sb.AppendLine(Inv, $"{Csv(c.StepId)},{Csv(c.Variant)},{c.Model},{c.Effort},{Csv(c.Inputs)},{c.Images},{c.TextChars},{c.UpperUsd:0.0000},{c.ExpectedUsd:0.0000}");
        return sb.ToString();
    }

    public static string ResultsMarkdown(IReadOnlyList<StepRun> runs, BudgetGuard guard, IReadOnlyDictionary<string, PromptModelOverride> rec)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Model eval results").AppendLine();
        sb.AppendLine(Inv, $"Spent ${guard.Spent:0.00} of the ${guard.Budget:0.00} budget. A variant passes when it is never worse than today's");
        sb.AppendLine("setting on a critical number, except 1 item on lists of 20 or more.").AppendLine();
        foreach (var sr in runs)
        {
            sb.AppendLine($"## {sr.Step.Title}").AppendLine().AppendLine($"Prompt `{sr.Step.Id}`.").AppendLine();
            if (sr.Skipped is not null && sr.Variants.All(v => v.Output is null)) { sb.AppendLine($"Skipped: {sr.Skipped}.").AppendLine(); continue; }
            var names = sr.Variants.SelectMany(v => v.Score?.Metrics ?? []).Select(m => m.Name).Distinct().ToList();
            sb.AppendLine("| Variant | Model | Effort | Cost | " + string.Join(" | ", names) + " | Result |");
            sb.AppendLine("|---|---|---|---|" + string.Concat(names.Select(_ => "---|")) + "---|");
            foreach (var v in sr.Variants)
            {
                var cells = names.Select(n => v.Score?.Metrics.FirstOrDefault(m => m.Name == n) is { } m ? $"{m.Value}/{m.OutOf}" : "-");
                sb.AppendLine(string.Create(Inv, $"| {v.Variant.Name}{(v.IsBaseline ? ", today" : "")} | {v.Variant.Model} | {v.Variant.EffortText} | ${v.TotalCostUsd:0.000} | ") +
                                   string.Join(" | ", cells) + $" | {ResultText(v)} |");
            }
            sb.AppendLine();
        }
        sb.AppendLine("## Recommended model-overrides.json").AppendLine();
        sb.AppendLine(rec.Count == 0 ? "No cheaper setting passed; keep today's settings (no file needed)." : "```json\n" + OverridesJson(rec) + "\n```");
        return sb.ToString();
    }

    private static string ResultText(VariantRun v) =>
        v.Output is null ? "INCOMPLETE" + (v.Note is null ? "" : ": " + v.Note)
        : v.IsBaseline ? "baseline"
        : v.Pass == true ? "PASS" : "FAIL: " + (v.Note ?? v.PassWhy);

    public static string ResultsCsv(IReadOnlyList<StepRun> runs)
    {
        var sb = new StringBuilder("step,variant,model,effort,baseline,calls,cached_calls,cost_usd,result,metric,value,out_of,critical\n");
        foreach (var sr in runs)
            foreach (var v in sr.Variants)
            {
                var head = string.Create(Inv, $"{Csv(sr.Step.Id)},{Csv(v.Variant.Name)},{v.Variant.Model},{v.Variant.EffortText},{v.IsBaseline},{v.Calls},{v.CachedCalls},{v.TotalCostUsd:0.0000},{Csv(ResultText(v))}");
                var metrics = v.Score?.Metrics ?? [];
                if (metrics.Count == 0) sb.AppendLine(head + ",,,,");
                foreach (var m in metrics) sb.AppendLine(Inv, $"{head},{Csv(m.Name)},{m.Value},{m.OutOf},{m.Critical}");
            }
        return sb.ToString();
    }

    public static string OverridesJson(IReadOnlyDictionary<string, PromptModelOverride> rec)
    {
        var o = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["_note"] = $"From the model eval on {DateTime.Now:yyyy-MM-dd}. Copy to %LOCALAPPDATA%\\EdgeToolbox\\model-overrides.json to use.",
        };
        foreach (var (id, r) in rec) o[id] = new { model = r.Model, effort = r.Effort };
        return JsonSerializer.Serialize(o, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string Csv(string s) => s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
}

using Toolbox.Claude;
using Toolbox.Eval;
using Toolbox.Tools.CutSheets;
using Toolbox.Tools.DoorSchedule;
using Toolbox.Tools.Materials;
using Toolbox.Tools.Prompts;

namespace Toolbox.Tests.Eval;

/// <summary>The model eval kit with fake clients and fake steps only: nothing here can reach the API.</summary>
public class EvalKitTests
{
    private const string Schema = """{"type":"object","required":["n"],"properties":{"n":{"type":"integer"}}}""";

    /// <summary>A step whose answer is {"n": k}; the score is k out of 10 (critical).</summary>
    private sealed class FakeStep(string id, int calls, int maxTokens, params Variant[] variants) : IEvalStep
    {
        public string Id => id;
        public string Title => id;
        public IReadOnlyList<Variant> Variants { get; } = variants;
        public IReadOnlyList<string> DependsOn { get; init; } = [];
        public Task PrepareAsync(EvalContext ctx, CancellationToken ct) => Task.CompletedTask;

        public async Task<object?> RunAsync(IEvalAsk ask, EvalContext ctx, CancellationToken ct)
        {
            int last = 0;
            for (int i = 0; i < calls; i++)
            {
                var json = await ask.AskAsync(new ClaudeRequest(id, "1", "system", [new TextPart($"x{i}")], Schema, MaxTokens: maxTokens), $"call {i + 1}", ct);
                if (json is null) return null;
                last = System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("n").GetInt32();
            }
            return last;
        }

        public StepScore Score(object output, object baseline) => StepScore.Of(new Metric("right", (int)output, 10));
    }

    /// <summary>Answers {"n": score per model} and bills a fixed cost per call.</summary>
    private sealed class FakeClaude(Dictionary<string, int> scoreByModel, decimal costPerCall) : IClaudeClient
    {
        public List<ClaudeRequest> Seen { get; } = [];
        public Task<ClaudeResult> AskAsync(ClaudeRequest request, CancellationToken ct = default)
        {
            Seen.Add(request);
            var n = scoreByModel.GetValueOrDefault(request.Tier, 0);
            return Task.FromResult(new ClaudeResult($$"""{"n":{{n}}}""", new ClaudeUsage(request.Tier, 100, 100, costPerCall)));
        }
    }

    private static EvalContext Ctx() => new(new EvalFixtures(@"C:\nowhere"), Path.Combine(Path.GetTempPath(), "w4-eval-" + Guid.NewGuid().ToString("N")));

    private static async Task<(IReadOnlyList<StepRun> Runs, BudgetGuard Guard, FakeClaude Client)> Run(IReadOnlyList<IEvalStep> steps, decimal budget,
        Dictionary<string, int> scores, decimal costPerCall, ResponseCache? cache = null)
    {
        var ctx = Ctx();
        var runner = new EvalRunner(steps, ctx);
        var plan = await runner.PlanAsync();
        var guard = new BudgetGuard(budget);
        var client = new FakeClaude(scores, costPerCall);
        var runs = await runner.RunAsync(client, plan, guard, cache ?? new ResponseCache(null));
        return (runs, guard, client);
    }

    // ------------------------------------------------------------------ pass rule

    [Fact]
    public void Pass_rule_never_worse_on_short_lists_one_item_on_twenty_or_more()
    {
        var b = StepScore.Of(new Metric("found", 10, 10), new Metric("extra", 0, 10, Critical: false));
        Assert.True(PassRule.Check(b, StepScore.Of(new Metric("found", 10, 10), new Metric("extra", 5, 10, false))).Pass);
        Assert.False(PassRule.Check(b, StepScore.Of(new Metric("found", 9, 10))).Pass);
        var big = StepScore.Of(new Metric("found", 30, 32));
        Assert.True(PassRule.Check(big, StepScore.Of(new Metric("found", 29, 32))).Pass);
        var (pass, why) = PassRule.Check(big, StepScore.Of(new Metric("found", 28, 32)));
        Assert.False(pass);
        Assert.Contains("found 28 vs baseline 30", why);
        Assert.False(PassRule.Check(b, StepScore.Of(new Metric("other", 10, 10))).Pass);
    }

    // ------------------------------------------------------------------ budget

    [Fact]
    public void Budget_guard_fits_only_when_spent_plus_estimate_is_within_the_cap()
    {
        var g = new BudgetGuard(1.00m);
        Assert.True(g.Fits(1.00m));
        g.Add(0.60m);
        Assert.True(g.Fits(0.40m));
        Assert.False(g.Fits(0.41m));
        Assert.Equal(0.40m, g.Remaining);
    }

    [Fact]
    public async Task Calls_that_do_not_fit_are_skipped_and_spend_never_passes_the_cap()
    {
        // each call's upper bound on Opus with 32000 max tokens is about $0.64; the fake bills $0.30 a call
        var opus = Variant.Opus();
        var sonnet = Variant.Sonnet();
        var steps = new IEvalStep[]
        {
            new FakeStep("a", 2, 32000, opus, sonnet),
            new FakeStep("b", 2, 32000, opus, sonnet),
        };
        var (runs, guard, client) = await Run(steps, 1.50m, new() { [opus.Model] = 10, [sonnet.Model] = 10 }, 0.30m);
        Assert.True(guard.Spent <= 1.50m);
        Assert.All(client.Seen, r => Assert.True(r.Tier is "claude-opus-5-5" or "claude-sonnet-5-5"));
        Assert.Equal("budget cap reached", runs[1].Skipped);
        // whatever was sent, each one was checked: spent so far + its upper bound <= the cap
        decimal spent = 0;
        foreach (var r in client.Seen)
        {
            Assert.True(spent + CostEstimator.Upper(r, r.Tier) <= 1.50m);
            spent += 0.30m;
        }
    }

    [Fact]
    public async Task Run_stops_at_the_cap()
    {
        var opus = Variant.Opus();
        var steps = Enumerable.Range(0, 5).Select(i => (IEvalStep)new FakeStep($"s{i}", 1, 32000, opus)).ToList();
        var (runs, guard, client) = await Run(steps, 1.00m, new() { [opus.Model] = 10 }, 0.60m);
        Assert.Single(client.Seen);
        Assert.Equal(0.60m, guard.Spent);
        Assert.Equal("budget cap reached", runs[^1].Skipped);
    }

    [Fact]
    public async Task Cached_answers_cost_nothing_on_a_rerun()
    {
        var cacheDir = Path.Combine(Path.GetTempPath(), "w4-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new ResponseCache(cacheDir);
            var opus = Variant.Opus();
            var steps = new IEvalStep[] { new FakeStep("a", 2, 1000, opus) };
            var first = await Run(steps, 5m, new() { [opus.Model] = 7 }, 0.25m, cache);
            Assert.Equal(0.50m, first.Guard.Spent);
            var second = await Run(steps, 5m, new() { [opus.Model] = 7 }, 0.25m, cache);
            Assert.Empty(second.Client.Seen);
            Assert.Equal(0m, second.Guard.Spent);
            Assert.Equal(0.50m, second.Runs[0].Variants[0].TotalCostUsd);
        }
        finally { if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, true); }
    }

    // ------------------------------------------------------------------ scoring + recommendation

    [Fact]
    public async Task Cheapest_passing_variant_is_recommended_and_failing_ones_are_not()
    {
        var opus = Variant.Opus("low");
        var sonnet = Variant.Sonnet("low");
        var haiku = Variant.Haiku();
        var steps = new IEvalStep[] { new FakeStep("p.one", 1, 1000, opus, sonnet, haiku), new FakeStep("p.two", 1, 1000, sonnet, haiku) };
        var client = new Dictionary<string, int> { [opus.Model] = 10, [sonnet.Model] = 10, [haiku.Model] = 9 };
        var ctx = Ctx();
        var runner = new EvalRunner(steps, ctx);
        var plan = await runner.PlanAsync();
        // bill by model so the cheaper model is cheaper
        var fake = new PricedFake(client);
        var runs = await runner.RunAsync(fake, plan, new BudgetGuard(5m), new ResponseCache(null));
        Assert.Equal(true, runs[0].Variants[1].Pass);
        Assert.Equal(false, runs[0].Variants[2].Pass);
        var rec = EvalRunner.Recommend(runs);
        Assert.Equal("claude-sonnet-5-5", rec["p.one"].Model);
        Assert.Equal("low", rec["p.one"].Effort);
        Assert.False(rec.ContainsKey("p.two")); // Haiku failed: keep today's Sonnet
        // the recommended file loads as overrides
        var o = PromptModelOverrides.Parse(EvalReport.OverridesJson(rec));
        Assert.Empty(o.Warnings);
        Assert.Equal("claude-sonnet-5-5", o.Entries["p.one"].Model);
        var md = EvalReport.ResultsMarkdown(runs, new BudgetGuard(5m), rec);
        Assert.Contains("PASS", md);
        Assert.Contains("FAIL: right 9 vs baseline 10", md);
        Assert.Contains("p.one,Haiku default", EvalReport.ResultsCsv(runs));
    }

    private sealed class PricedFake(Dictionary<string, int> scores) : IClaudeClient
    {
        public Task<ClaudeResult> AskAsync(ClaudeRequest r, CancellationToken ct = default) =>
            Task.FromResult(new ClaudeResult($$"""{"n":{{scores[r.Tier]}}}""",
                new ClaudeUsage(r.Tier, 1000, 1000, ClaudePriceTable.Cost(r.Tier, 1000, 1000))));
    }

    [Fact]
    public async Task Dependent_step_is_skipped_when_its_baseline_is_missing()
    {
        var opus = Variant.Opus();
        var steps = new IEvalStep[] { new FakeStep("dep", 1, 1000, opus) { DependsOn = ["never-ran"] } };
        var (runs, _, client) = await Run(steps, 5m, new() { [opus.Model] = 10 }, 0.1m);
        Assert.Empty(client.Seen);
        Assert.Contains("needs the baseline answer of never-ran", runs[0].Skipped);
    }

    [Fact]
    public void Door_scoring_against_the_golden_schedule()
    {
        var golden = new List<GoldenDoor>
        {
            new("200A", "200", "Bath", "3'-0\"", "7'-0\"", "RH", "#1", 1),
            new("200B", "200", "Bath", "3'-0\"", "7'-0\"", "LH", "#2", 1),
        };
        ExtractedDoor D(string door, string w, string hw) => new(door, "", "", "", "", "", w, "7'-0\"", "", 1, "", "", "", hw, "", "", 0.9);
        var s = DoorScheduleStep.Score([D("200A", "3'-0\"", "1"), D("200B", "2'-8\"", "SET 2"), D("999", "3'-0\"", "1")], golden);
        Assert.Equal("openings found 2/2", s.Metrics[0].ToString());
        Assert.Equal("sizes right 1/2", s.Metrics[1].ToString());
        Assert.Equal("hardware set numbers right 2/2", s.Metrics[2].ToString());
        Assert.Equal(1, s.Metrics[3].Value);
        Assert.False(s.Metrics[3].Critical);

        var h = HandingStep.Score(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["200a"] = "RH", ["200B"] = "RH" }, golden);
        Assert.Equal("handing right 1/2", h.Metrics[0].ToString());
    }

    [Fact]
    public void Set_scoring_and_set_keys()
    {
        Assert.Equal("1", GhDoorInputs.SetKey("#1"));
        Assert.Equal("1", GhDoorInputs.SetKey("HARDWARE SET #1"));
        Assert.Equal("12", GhDoorInputs.SetKey("SET 12"));
        var golden = new List<GoldenSet> { new("#1", 2, 4), new("#2", 1, 1) };
        ExtractedItem I(string q) => new(q, "", "", "", "", "");
        var s = HardwareSetsStep.Score([new ExtractedSet("HARDWARE SET #1", "1", "", null, [I("3"), I("1 EA")])], golden);
        Assert.Equal(["set numbers found 1/2", "sets with the right item count 1/2", "sets with the right total qty 1/2"], s.Metrics.Select(m => m.ToString()).ToArray());
    }

    [Fact]
    public void Finish_schedule_scoring_compares_to_reference_and_baseline()
    {
        FinishScheduleRow R(string mark, string size) => new(mark, "M", "P", "C", size, "", 0.9);
        var b = new FinishScheduleExtraction("A", [R("WD-1", "3/4"), R("PL-1", "")], []);
        var v = new FinishScheduleExtraction("A", [R("WD-1", "1/2"), R("XX-9", "")], []);
        var s = FinishScheduleStep.Score(v, b, ["WD-1", "PL-1", "MT-1"]);
        Assert.Equal("reference tags found 1/3", s.Metrics[0].ToString());
        Assert.Equal("baseline marks found 1/2", s.Metrics[1].ToString());
        Assert.Equal("sizes same as baseline 0/2", s.Metrics[2].ToString());
        Assert.False(PassRule.Check(FinishScheduleStep.Score(b, b, ["WD-1", "PL-1", "MT-1"]), s).Pass);
    }

    [Fact]
    public void Cut_sheet_items_parse_from_entry_names_and_score_the_maker()
    {
        var i = CutSheetInputs.Parse("HW-04 KNAPE & VOGT 8450FM 100LB SIDE-MOUNT SOFT-CLOSE DRAWER")!;
        Assert.Equal(("HW-04", "KNAPE & VOGT", "8450FM"), (i.Tag, i.Mfr, i.Model));
        Assert.Equal("knape", CutSheetInputs.MakerKey(i.Mfr));
        Assert.Null(CutSheetInputs.Parse("AHD-01 CABINET HARDWARE - PLEASE SPECIFY"));
        var s = FindPdfStep.Score([
            (i, new PdfCandidates([new PdfCandidate("https://www.knapeandvogt.com/x.pdf", "", true, 0.9)], "")),
            (i, new PdfCandidates([new PdfCandidate("https://example.com/x.pdf", "", false, 0.5)], "")),
            (i, new PdfCandidates([], "")),
        ]);
        Assert.Equal(["URL returned 2/3", "URL on the maker's site 1/3"], s.Metrics.Select(m => m.ToString()).ToArray());
    }

    // ------------------------------------------------------------------ dry-run answers and the estimate

    [Fact]
    public void Every_prompt_has_a_dry_run_answer_that_matches_its_schema()
    {
        foreach (var p in PromptRegistry.Default.All)
        {
            var json = SchemaSample.Minimal(p.JsonSchema);
            Assert.True(JsonSchemaValidator.IsValid(json, p.JsonSchema), $"{p.Id} v{p.Version}: {string.Join("; ", JsonSchemaValidator.Validate(json, p.JsonSchema))}");
        }
    }

    [Fact]
    public void Upper_bound_is_the_shared_estimator_and_typical_is_its_high_end()
    {
        var r = new ClaudeRequest("x", "1", "system text", [new TextPart(new string('a', 3000))], Schema, MaxTokens: 8000);
        var upper = CostEstimator.Upper(r, "claude-opus-5-5");
        Assert.Equal(ClaudeCostEstimator.UpperBound(r, "claude-opus-5-5"), upper);
        Assert.Equal(Math.Round(upper * ClaudeCostEstimator.HighFactor, 4), CostEstimator.Expected(r, "claude-opus-5-5"));
        Assert.True(CostEstimator.Upper(r, "claude-haiku-5-5") < upper);
    }

    // ------------------------------------------------------------------ command line safety

    private static async Task<(int Code, string Out, bool FactoryCalled)> Cli(string[] args, string stdin = "", string? envKey = null)
    {
        bool called = false;
        var outDir = Path.Combine(Path.GetTempPath(), "w4-cli-" + Guid.NewGuid().ToString("N"));
        var sw = new StringWriter();
        var opus = Variant.Opus();
        try
        {
            int code = await EvalCli.RunAsync([.. args, "--out", outDir], new StringReader(stdin), sw,
                () => { called = true; return new FakeClaude(new() { [opus.Model] = 10 }, 0.01m); },
                k => k == "ANTHROPIC_API_KEY" ? envKey : null,
                [new FakeStep("fake.step", 1, 1000, opus)]);
            return (code, sw.ToString(), called);
        }
        finally { if (Directory.Exists(outDir)) Directory.Delete(outDir, true); }
    }

    [Fact]
    public async Task Default_is_a_dry_run_that_never_builds_the_live_client()
    {
        var (code, output, called) = await Cli(["--budget", "8.00"]);
        Assert.Equal(0, code);
        Assert.False(called);
        Assert.Contains("DRY RUN: no API calls were made", output);
        Assert.Contains("Total: 1 calls", output);
    }

    [Fact]
    public async Task Live_asks_first_and_no_means_nothing_is_spent()
    {
        var (code, output, called) = await Cli(["--live", "--budget", "2"], stdin: "n\n");
        Assert.Equal(0, code);
        Assert.False(called);
        Assert.Contains("Spend up to $2.00? (y/N)", output);
        Assert.Contains("Nothing was spent", output);
    }

    [Fact]
    public async Task Live_refuses_an_environment_key()
    {
        var (code, output, called) = await Cli(["--live"], stdin: "y\n", envKey: "sk-test-not-real");
        Assert.Equal(1, code);
        Assert.False(called);
        Assert.Contains("Credential Manager", output);
    }

    [Fact]
    public async Task Live_with_yes_runs_through_the_injected_client_and_writes_results()
    {
        var (code, output, called) = await Cli(["--live", "--budget", "1"], stdin: "y\n");
        Assert.Equal(0, code);
        Assert.True(called);
        Assert.Contains("# Model eval results", output);
    }

    [Fact]
    public async Task Bad_options_print_usage()
    {
        Assert.Equal(2, (await Cli(["--budget", "lots"])).Code);
        Assert.Equal(2, (await Cli(["--live", "--dry-run"])).Code);
    }
}

using System.Globalization;
using Toolbox.Claude;

namespace Toolbox.Eval;

public sealed record EvalOptions(bool Live, decimal Budget, string Fixtures, string Out, IReadOnlyList<string> StepFilter)
{
    public const decimal DefaultBudget = 8.00m;
    public const string DefaultFixtures = @"C:\dev\Toolbox-fixtures";
    public static string DefaultOut => Path.Combine(DefaultFixtures, "_out", "eval");

    public static EvalOptions Parse(IReadOnlyList<string> args)
    {
        bool live = false, dry = false;
        decimal budget = DefaultBudget;
        string fixtures = DefaultFixtures, outDir = DefaultOut;
        var steps = new List<string>();
        for (int i = 0; i < args.Count; i++)
        {
            string Next() => i + 1 < args.Count ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            switch (args[i].ToLowerInvariant())
            {
                case "--live": live = true; break;
                case "--dry-run": dry = true; break;
                case "--budget":
                    var b = Next().TrimStart('$');
                    if (!decimal.TryParse(b, NumberStyles.Number, CultureInfo.InvariantCulture, out budget) || budget <= 0 || budget > 100)
                        throw new ArgumentException("--budget must be a dollar amount between 0 and 100, e.g. --budget 8.00.");
                    break;
                case "--fixtures": fixtures = Next(); break;
                case "--out": outDir = Next(); break;
                case "--steps": steps.AddRange(Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); break;
                case "-h": case "--help": case "/?": throw new ArgumentException("");
                default: throw new ArgumentException($"Unknown option {args[i]}.");
            }
        }
        if (live && dry) throw new ArgumentException("Choose --dry-run or --live, not both.");
        return new EvalOptions(live, budget, fixtures, outDir, steps);
    }

    public const string Usage =
        "Toolbox.Eval: A/B model comparison for Edge Kit's Claude steps.\n" +
        "  (no options) / --dry-run   print the plan and its cost; makes NO API calls (the default)\n" +
        "  --live                     run it for real (asks before spending; key from Credential Manager)\n" +
        "  --budget 8.00              hard cap in US dollars (default 8.00)\n" +
        "  --steps a,b                only steps whose prompt id contains one of these\n" +
        "  --fixtures <dir>           default C:\\dev\\Toolbox-fixtures\n" +
        "  --out <dir>                default C:\\dev\\Toolbox-fixtures\\_out\\eval";
}

/// <summary>The command line: plan (always), then the live run only with --live, a key, and a "y" on the console.</summary>
public static class EvalCli
{
    /// <param name="liveClient">Builds the real client; called only after the user said yes. Returns null when no key is stored.</param>
    /// <param name="env">Environment lookup (tests pass a fake).</param>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, TextReader stdin, TextWriter stdout,
        Func<IClaudeClient?> liveClient, Func<string, string?>? env = null, IReadOnlyList<IEvalStep>? steps = null, CancellationToken ct = default)
    {
        env ??= Environment.GetEnvironmentVariable;
        EvalOptions o;
        try { o = EvalOptions.Parse(args); }
        catch (ArgumentException ex)
        {
            if (ex.Message.Length > 0) stdout.WriteLine(ex.Message);
            stdout.WriteLine(EvalOptions.Usage);
            return 2;
        }

        // the live run refuses any key but the Credential Manager one, before anything is rendered
        if (o.Live && !string.IsNullOrEmpty(env("ANTHROPIC_API_KEY")))
        {
            stdout.WriteLine("ANTHROPIC_API_KEY is set in the environment. The live eval only uses the key stored in Windows Credential Manager; clear the variable and run again. Nothing was spent.");
            return 1;
        }

        Directory.CreateDirectory(o.Out);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        using var logFile = new StreamWriter(Path.Combine(o.Out, $"eval-{stamp}.log")) { AutoFlush = true };
        void Log(string line)
        {
            lock (logFile) logFile.WriteLine($"{DateTime.Now:HH:mm:ss} {line}");
            if (!line.StartsWith("[cache]", StringComparison.Ordinal)) stdout.WriteLine(line);
        }

        var all = steps ?? EvalSteps.All();
        var chosen = o.StepFilter.Count == 0 ? all : all.Where(s => o.StepFilter.Any(f => s.Id.Contains(f, StringComparison.OrdinalIgnoreCase))).ToList();
        if (chosen.Count == 0) { stdout.WriteLine("No step matches --steps."); return 2; }

        var ctx = new EvalContext(new EvalFixtures(o.Fixtures), o.Out, Log);
        var runner = new EvalRunner(chosen, ctx);
        stdout.WriteLine($"Loading fixtures and rendering inputs for {chosen.Count} step(s) (no API calls)...");
        var problems = (await runner.PrepareAsync(ct)).ToList();
        var ok = chosen.Where(s => !problems.Any(p => p.StartsWith(s.Id + ":", StringComparison.Ordinal))).ToList();
        runner = new EvalRunner(ok, ctx);
        var plan = await runner.PlanAsync(problems, ct);

        var planText = EvalReport.Plan(ok, plan, o.Budget, problems);
        File.WriteAllText(Path.Combine(o.Out, "plan.md"), planText);
        File.WriteAllText(Path.Combine(o.Out, "plan.csv"), EvalReport.PlanCsv(plan));
        stdout.WriteLine(planText);
        stdout.WriteLine($"Plan written to {Path.Combine(o.Out, "plan.md")}");

        if (!o.Live)
        {
            stdout.WriteLine("DRY RUN: no API calls were made and nothing was spent. Add --live to run it.");
            return problems.Count == 0 ? 0 : 1;
        }
        if (problems.Count > 0)
        {
            stdout.WriteLine("Fix the problems above first; the live run does not start with missing fixtures. Nothing was spent.");
            return 1;
        }

        stdout.Write($"Spend up to ${o.Budget.ToString("0.00", CultureInfo.InvariantCulture)}? (y/N) ");
        var answer = (stdin.ReadLine() ?? "").Trim();
        if (!answer.Equals("y", StringComparison.OrdinalIgnoreCase) && !answer.Equals("yes", StringComparison.OrdinalIgnoreCase))
        {
            stdout.WriteLine("Not started. Nothing was spent.");
            return 0;
        }

        var client = liveClient();
        if (client is null)
        {
            stdout.WriteLine("No API key is stored in Windows Credential Manager (set it in Edge Kit Settings). Nothing was spent.");
            return 1;
        }

        var guard = new BudgetGuard(o.Budget);
        var cache = new ResponseCache(Path.Combine(o.Out, "cache"));
        var runs = await runner.RunAsync(client, plan, guard, cache, ct);
        var rec = EvalRunner.Recommend(runs);
        var md = EvalReport.ResultsMarkdown(runs, guard, rec);
        File.WriteAllText(Path.Combine(o.Out, $"results-{stamp}.md"), md);
        File.WriteAllText(Path.Combine(o.Out, $"results-{stamp}.csv"), EvalReport.ResultsCsv(runs));
        File.WriteAllText(Path.Combine(o.Out, "recommended-model-overrides.json"), EvalReport.OverridesJson(rec));
        stdout.WriteLine(md);
        stdout.WriteLine($"Results: {Path.Combine(o.Out, $"results-{stamp}.md")} (and .csv); recommended overrides: {Path.Combine(o.Out, "recommended-model-overrides.json")}");
        return 0;
    }
}

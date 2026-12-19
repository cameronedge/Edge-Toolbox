using Microsoft.Extensions.DependencyInjection;
using Toolbox.App;
using Toolbox.App.Services;
using Toolbox.App.Services.Updates;
using Toolbox.App.ViewModels;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Tools;

namespace Toolbox.Tests.Shell;

/// <summary>A clock the test moves by hand.</summary>
internal sealed class ManualClock(DateTimeOffset start)
{
    public DateTimeOffset Now { get; private set; } = start;
    public void Advance(TimeSpan t) => Now += t;
}

public class ProgressModelTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 9, 0, 0, TimeSpan.FromHours(-6));

    [Fact]
    public void Determinate_percent_and_estimate_from_the_pace_of_the_phase()
    {
        var clock = new ManualClock(T0);
        var m = new ProgressModel(() => clock.Now);
        m.Start();
        Assert.True(m.IsIndeterminate);           // nothing known yet
        m.Report("Building packages", 0, 12);
        Assert.False(m.IsIndeterminate);
        Assert.Equal(0, m.Percent);
        Assert.Null(m.Remaining);                 // no pace yet
        clock.Advance(TimeSpan.FromSeconds(30));
        m.Report("Building packages", 3, 12);
        Assert.Equal(0.25, m.Percent, 3);
        Assert.Equal(TimeSpan.FromSeconds(90), m.Remaining); // 10 s each, 9 to go
        Assert.Equal(TimeSpan.FromSeconds(30), m.Elapsed);
        m.Report("Building packages", 12, 12);
        Assert.Equal(1, m.Percent);
        Assert.Null(m.Remaining);
    }

    [Fact]
    public void Working_is_indeterminate_and_a_resumed_count_keeps_its_pace()
    {
        var clock = new ManualClock(T0);
        var m = new ProgressModel(() => clock.Now);
        m.Start();
        m.Report("Reading sheet A610", 0, 5);
        clock.Advance(TimeSpan.FromSeconds(20));
        m.Working("Claude is reading the sheet");
        Assert.True(m.IsIndeterminate);
        Assert.Null(m.Remaining);
        Assert.Equal("Claude is reading the sheet", m.Step);
        m.Report("Reading sheet A611", 1, 5);
        Assert.False(m.IsIndeterminate);
        Assert.Equal(TimeSpan.FromSeconds(80), m.Remaining); // 20 s for the first, 4 to go

        // a new total starts a new phase
        clock.Advance(TimeSpan.FromSeconds(5));
        m.Report("Reading handing", 0, 3);
        Assert.Null(m.Remaining);
    }

    [Fact]
    public void Legacy_fraction_moves_the_bar_until_structured_progress_arrives()
    {
        var m = new ProgressModel();
        m.Start();
        m.Message("Reading the PDF...", 0.2);
        Assert.False(m.IsIndeterminate);
        Assert.Equal(0.2, m.Percent, 3);
        Assert.Equal("Reading the PDF...", m.Step);
        m.Working("Claude is reading");
        m.Message("Some log line (1 of 3)", 0.6);
        Assert.True(m.IsIndeterminate);
        Assert.Equal("Claude is reading", m.Step); // the log keeps the line; the card keeps the structured step
    }

    [Fact]
    public void Waiting_for_the_user_then_resume()
    {
        var m = new ProgressModel();
        m.Start();
        m.Report("Reading", 2, 4);
        m.WaitForUser("Waiting for your review");
        Assert.True(m.IsIndeterminate);
        Assert.True(m.IsWaitingForUser);
        Assert.Null(m.Remaining);
        m.Resume();
        Assert.False(m.IsWaitingForUser);
        Assert.Equal("Working", m.Step);
    }

    [Fact]
    public void Finish_states_and_reset()
    {
        var clock = new ManualClock(T0);
        var m = new ProgressModel(() => clock.Now);
        m.Start();
        m.Report("Building", 4, 10);
        clock.Advance(TimeSpan.FromMinutes(2));
        m.Finish(ProgressState.Failed, "Stopped with an error");
        Assert.Equal(ProgressState.Failed, m.State);
        Assert.Equal(0.4, m.Percent, 3);
        Assert.False(m.IsIndeterminate);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(TimeSpan.FromMinutes(2), m.Elapsed); // frozen at the end
        m.Report("ignored", 9, 10);
        Assert.Equal(4, m.Current);

        m.Start();
        Assert.Equal(ProgressState.Running, m.State);
        Assert.Equal(0, m.Percent);
        m.Finish(ProgressState.Complete, "Finished");
        Assert.Equal(1, m.Percent);
        Assert.Throws<ArgumentOutOfRangeException>(() => m.Finish(ProgressState.Running));
    }

    [Theory]
    [InlineData(42, "0:42")]
    [InlineData(725, "12:05")]
    [InlineData(3729, "1:02:09")]
    public void Elapsed_format(int secs, string expected) =>
        Assert.Equal(expected, ProgressModel.FormatElapsed(TimeSpan.FromSeconds(secs)));

    [Fact]
    public void Remaining_format_has_no_parentheses()
    {
        Assert.Equal("less than a minute left", ProgressModel.FormatRemaining(TimeSpan.FromSeconds(40)));
        Assert.Equal("about 3 min left", ProgressModel.FormatRemaining(TimeSpan.FromSeconds(170)));
        Assert.Equal("about 1 h 20 min left", ProgressModel.FormatRemaining(TimeSpan.FromMinutes(80)));
    }

    [Fact]
    public void Run_context_defaults_to_a_no_op_progress()
    {
        using var t = new P2Temp();
        var ctx = new ToolRunContext
        {
            Project = new ProjectContext(t.Path), Inputs = new Dictionary<string, string>(), Host = new NullHost(),
            Log = new RunLog(null, "u").Start("x", new ProjectContext(t.Path)), Writer = new SafeFileWriter(), WorkFolder = t.Path,
        };
        Assert.Same(NullStepProgress.Instance, ctx.Progress);
        ctx.Progress.Report("a", 1, 2); // never throws
        ctx.Log.Dispose();
    }

    internal sealed class NullHost : IToolHost
    {
        public void Progress(string message, double? fraction = null) { }
        public Task<string> AskAsync(Question question, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ReviewResult> ReviewAsync(string gate, IReadOnlyList<ReviewTable> tables, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> ConfirmAsync(string message, CancellationToken ct = default) => Task.FromResult(true);
    }
}

public class UsageLedgerTests
{
    private static UsageEntry E(int y, int mo, int d, string tool, decimal cost, string status = "complete", string project = "Golden Hotel") =>
        new(new DateTimeOffset(y, mo, d, 12, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(y, mo, d, 12, 0, 0))),
            tool, project, 1000, 200, cost, status);

    [Fact]
    public void Month_rollover_totals_by_tool_and_recent()
    {
        using var t = new P2Temp();
        var ledger = new UsageLedger(t.Path);
        ledger.Record(E(2026, 11, 30, "door-schedule", 3.00m));
        ledger.Record(E(2026, 12, 1, "door-schedule", 1.25m));
        ledger.Record(E(2026, 12, 2, "shop-drawing-review", 2.50m));
        ledger.Record(E(2026, 12, 3, "door-schedule", 0.75m, "fail"));

        Assert.Equal(Path.Combine(t.Path, "usage.json"), ledger.FilePath);
        var all = new UsageLedger(t.Path).Entries(); // reread from disk
        Assert.Equal(4, all.Count);
        Assert.Equal(4.50m, ledger.MonthTotal(new DateTime(2026, 12, 18)));
        Assert.Equal(3.00m, ledger.MonthTotal(new DateTime(2026, 11, 5)));
        Assert.Equal(0m, ledger.MonthTotal(new DateTime(2027, 1, 1))); // a new month starts at zero

        var byTool = UsageLedger.Summary.ByTool(all, "2026-12");
        Assert.Equal(2, byTool.Count);
        Assert.Equal(new UsageByTool("shop-drawing-review", 1, 2.50m), byTool[0]);
        Assert.Equal(new UsageByTool("door-schedule", 2, 2.00m), byTool[1]); // the failed run counts

        var recent = UsageLedger.Summary.Recent(all, 2);
        Assert.Equal(new[] { "door-schedule", "shop-drawing-review" }, recent.Select(r => r.Tool));
        Assert.Equal("fail", recent[0].Status);
    }

    [Fact]
    public void Run_log_records_a_failed_run_with_spend_and_skips_runs_without_claude()
    {
        using var t = new P2Temp();
        var ledger = new UsageLedger(t.Sub("local"));
        var project = new ProjectContext(t.Sub("Job 1"));
        var log = new RunLog(null, "tester", ledger);
        UsageEntry? raised = null;
        ledger.Recorded += (_, e) => raised = e;

        using (var s = log.Start("door-schedule", project))
        {
            s.Usage("claude-opus-5-5", 12000, 3000, 0.42m);
            s.Usage("claude-opus-5-5", 8000, 1000, 0.18m);
            s.Fail(new InvalidOperationException("cut off"));
        }
        using (var s = log.Start("drawing-hyperlinker", project)) s.Complete(); // no Claude: not in the ledger

        var e = Assert.Single(ledger.Entries());
        Assert.Equal("door-schedule", e.Tool);
        Assert.Equal("Job 1", e.Project);
        Assert.Equal(0.60m, e.CostUsd);
        Assert.Equal(20000, e.InputTokens);
        Assert.Equal(4000, e.OutputTokens);
        Assert.Equal("fail", e.Status);
        Assert.Equal(e, raised);
        // never the key, never document text: only these fields are written
        var json = File.ReadAllText(ledger.FilePath);
        Assert.DoesNotContain("sk-ant", json);
    }

    [Fact]
    public void A_corrupt_ledger_reads_as_empty_and_is_replaced()
    {
        using var t = new P2Temp();
        File.WriteAllText(Path.Combine(t.Path, "usage.json"), "{ not json");
        var ledger = new UsageLedger(t.Path);
        Assert.Empty(ledger.Entries());
        Assert.True(ledger.Record(E(2026, 12, 1, "door-schedule", 1m)));
        Assert.Single(ledger.Entries());
    }
}

public class BudgetTests
{
    [Theory]
    [InlineData("5", null, BudgetLevel.NoLimit)]
    [InlineData("5", "0", BudgetLevel.NoLimit)]
    [InlineData("7.99", "10", BudgetLevel.Normal)]
    [InlineData("8", "10", BudgetLevel.Warning)]
    [InlineData("10", "10", BudgetLevel.Warning)]
    [InlineData("10.01", "10", BudgetLevel.Over)]
    public void Levels(string spent, string? budget, BudgetLevel expected) =>
        Assert.Equal(expected, ClaudeBudget.Level(decimal.Parse(spent, System.Globalization.CultureInfo.InvariantCulture),
            budget is null ? null : decimal.Parse(budget, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void Asks_only_for_claude_tools_over_the_budget()
    {
        Assert.True(ClaudeBudget.NeedsConfirm(true, 21m, 20m));
        Assert.False(ClaudeBudget.NeedsConfirm(false, 21m, 20m));
        Assert.False(ClaudeBudget.NeedsConfirm(true, 19m, 20m));
        Assert.False(ClaudeBudget.NeedsConfirm(true, 500m, null));
        Assert.Equal("You're over your monthly Claude budget ($20.00). Run anyway?", ClaudeBudget.ConfirmText(20m));
    }

    [Fact]
    public void Settings_text_parsing()
    {
        Assert.True(ClaudeBudget.TryParse("", out var none)); Assert.Null(none);
        Assert.True(ClaudeBudget.TryParse(" $25.50 ", out var b)); Assert.Equal(25.50m, b);
        Assert.False(ClaudeBudget.TryParse("abc", out _));
        Assert.False(ClaudeBudget.TryParse("-3", out _));
        Assert.False(ClaudeBudget.TryParse("0", out _));
    }

    [Fact]
    public void Budget_round_trips_through_settings_and_defaults_to_no_limit()
    {
        using var t = new P2Temp();
        var store = new JsonSettingsStore(t.Path);
        Assert.Null(store.Load().MonthlyBudgetUsd);
        var s = store.Load();
        s.MonthlyBudgetUsd = 30m;
        store.Save(s);
        Assert.Equal(30m, new JsonSettingsStore(t.Path).Load().MonthlyBudgetUsd);
    }
}

// ---------------- view models, headless ----------------

internal sealed class ConfirmDialogs(bool answer) : IDialogService
{
    public List<string> Confirms { get; } = [];
    public Task<string> AskAsync(Question question, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> ConfirmAsync(string message, CancellationToken ct) { Confirms.Add(message); return Task.FromResult(answer); }
    public string? BrowseFile(InputSpec spec, string? initialFolder) => null;
    public string? BrowseFolder(string title, string? initialFolder) => null;
    public bool ShowSettings() => false;
    public void ShowMessage(string title, string message) { }
    public string? SaveFile(string title, string filter, string defaultName) => null;
}

internal sealed class NoReview : IReviewPresenter
{
    public Task<ReviewResult> ReviewAsync(string gate, IReadOnlyList<ReviewTable> tables, CancellationToken ct) =>
        Task.FromResult(new ReviewResult(true, tables));
}

internal sealed class NoClaude : IClaudeClient
{
    public Task<ClaudeResult> AskAsync(ClaudeRequest request, CancellationToken ct = default) => throw new NotSupportedException();
}

/// <summary>A Claude tool (its constructor takes a client) that reports counted progress and two billed calls.</summary>
public sealed class FakeClaudeTool(IClaudeClient claude) : ITool
{
    public IClaudeClient Claude { get; } = claude;
    public bool Fail { get; set; }
    public List<double> SeenPercents { get; } = [];
    internal RunProgressViewModel? Watch { get; set; }
    public ToolInfo Info { get; } = new("fake-claude", Department.Engineering, "Test", "Fake Claude tool", "", "", false, []);

    public Task<ToolOutcome> RunAsync(ToolRunContext ctx, CancellationToken ct = default)
    {
        ctx.Progress.Working("Reading the PDF");
        for (int i = 0; i < 4; i++)
        {
            ctx.Progress.Report($"Sheet {i + 1}", i, 4);
            if (Watch is not null) SeenPercents.Add(Watch.Percent);
            ctx.Log.Usage("claude-opus-5-5", 1000, 100, 0.25m);
            if (Fail && i == 1) throw new InvalidOperationException("boom");
        }
        ctx.Progress.Report("Sheets read", 4, 4);
        return Task.FromResult(new ToolOutcome(true, "ok", []));
    }
}

public sealed class FakePlainTool : ITool
{
    public ToolInfo Info { get; } = new("fake-plain", Department.Engineering, "Test", "Fake plain tool", "", "", false, []);
    public Task<ToolOutcome> RunAsync(ToolRunContext ctx, CancellationToken ct = default) => Task.FromResult(new ToolOutcome(true, "ok", []));
}

public class ProgressUsageViewModelTests
{
    private sealed class Rig : IDisposable
    {
        public P2Temp Temp { get; } = new();
        public JsonSettingsStore Store { get; }
        public UsageLedger Ledger { get; }
        public UsageMeterViewModel Meter { get; }
        public ConfirmDialogs Dialogs { get; }
        public ShellContext Shell { get; }
        public IProjectContext Project { get; }

        public Rig(bool confirm = true, decimal? budget = null, DateTime? now = null)
        {
            Store = new JsonSettingsStore(Temp.Sub("local"));
            var s = Store.Load(); s.MonthlyBudgetUsd = budget; Store.Save(s);
            Ledger = new UsageLedger(Store.Root);
            Meter = new UsageMeterViewModel(Ledger, Store, () => now ?? DateTime.Now);
            Dialogs = new ConfirmDialogs(confirm);
            Project = new ProjectContext(Temp.Sub("Golden Hotel"));
            Shell = new ShellContext(Dialogs, new FakeDiagnostics(), new RunLog(null, "tester", Ledger), new AdminLog(() => null, "tester"),
                new SafeFileWriter(), new Workspace(Temp.Sub("work")), new NoReview(), Meter);
        }

        public async Task<ToolPageViewModel> PageAsync(ITool tool)
        {
            var page = new ToolPageViewModel(tool, Shell);
            await page.SetProjectAsync(Project);
            return page;
        }

        public void Dispose() => Temp.Dispose();
    }

    [Fact]
    public async Task A_run_shows_counted_progress_live_cost_and_completes()
    {
        using var rig = new Rig();
        var tool = new FakeClaudeTool(new NoClaude());
        var page = await rig.PageAsync(tool);
        tool.Watch = page.RunProgress;
        Assert.False(page.RunProgress.IsVisible);

        await page.RunCommand.ExecuteAsync(null);

        Assert.Equal(new double[] { 0, 0.25, 0.5, 0.75 }, tool.SeenPercents);
        var p = page.RunProgress;
        Assert.Equal(ProgressState.Complete, p.State);
        Assert.Equal("Complete", p.StateText);
        Assert.Equal(1, p.Percent);
        Assert.False(p.IsIndeterminate);
        Assert.Equal(1.00m, p.Cost);
        Assert.Equal("Claude: $1.00 this run", p.CostText);
        Assert.StartsWith("Took ", p.TimeText);
        Assert.Equal(1.00m, rig.Meter.MonthTotal); // recorded in the ledger at run end, meter refreshed
        Assert.Equal("Claude: $1.00 this month", rig.Meter.Text);
        Assert.Empty(rig.Dialogs.Confirms);
    }

    [Fact]
    public async Task A_failed_run_shows_failed_and_its_spend_is_counted_then_the_next_run_resets()
    {
        using var rig = new Rig();
        var tool = new FakeClaudeTool(new NoClaude()) { Fail = true };
        var page = await rig.PageAsync(tool);

        await page.RunCommand.ExecuteAsync(null);
        Assert.Equal(ProgressState.Failed, page.RunProgress.State);
        Assert.Equal("Failed", page.RunProgress.StateText);
        Assert.Equal(0.25, page.RunProgress.Percent, 3);
        Assert.Equal(0.50m, page.RunProgress.Cost);
        var e = Assert.Single(rig.Ledger.Entries());
        Assert.Equal("fail", e.Status);
        Assert.Equal(0.50m, rig.Meter.MonthTotal);
        Assert.True(rig.Meter.RecentRuns[0].Failed);

        tool.Fail = false;
        await page.RunCommand.ExecuteAsync(null);
        Assert.Equal(ProgressState.Complete, page.RunProgress.State);
        Assert.Equal(1.00m, page.RunProgress.Cost); // reset, not 1.50
        Assert.Equal(1.50m, rig.Meter.MonthTotal);
    }

    [Fact]
    public async Task Over_budget_asks_before_a_claude_tool_and_declining_does_not_run()
    {
        using var rig = new Rig(confirm: false, budget: 1.00m);
        rig.Ledger.Record(new UsageEntry(DateTimeOffset.Now, "door-schedule", "Golden Hotel", 1, 1, 1.20m, "complete"));
        var tool = new FakeClaudeTool(new NoClaude());
        var page = await rig.PageAsync(tool);
        Assert.True(page.UsesClaude);

        await page.RunCommand.ExecuteAsync(null);

        Assert.Equal(new[] { "You're over your monthly Claude budget ($1.00). Run anyway?" }, rig.Dialogs.Confirms);
        Assert.False(page.RunProgress.IsVisible);       // never started
        Assert.Single(rig.Ledger.Entries());            // nothing new spent
        Assert.Contains(page.Log, l => l.Contains("Not run"));
        Assert.True(rig.Meter.IsOver);
    }

    [Fact]
    public async Task Over_budget_run_anyway_runs_and_plain_tools_never_ask()
    {
        using var rig = new Rig(confirm: true, budget: 1.00m);
        rig.Ledger.Record(new UsageEntry(DateTimeOffset.Now, "door-schedule", "Golden Hotel", 1, 1, 1.20m, "complete"));

        var plain = await rig.PageAsync(new FakePlainTool());
        Assert.False(plain.UsesClaude);
        await plain.RunCommand.ExecuteAsync(null);
        Assert.Empty(rig.Dialogs.Confirms);
        Assert.Equal(ProgressState.Complete, plain.RunProgress.State);

        var page = await rig.PageAsync(new FakeClaudeTool(new NoClaude()));
        await page.RunCommand.ExecuteAsync(null);
        Assert.Single(rig.Dialogs.Confirms);
        Assert.Equal(ProgressState.Complete, page.RunProgress.State);
        Assert.Equal(2.20m, rig.Meter.MonthTotal);
    }

    [Fact]
    public void Meter_levels_text_and_breakdown()
    {
        var now = new DateTime(2026, 12, 18, 10, 0, 0);
        using var rig = new Rig(budget: 10m, now: now);
        var m = rig.Meter;
        Assert.Equal("Claude: $0.00 of $10.00 this month", m.Text);
        Assert.Equal(BudgetLevel.Normal, m.Level);

        rig.Ledger.Record(new UsageEntry(new DateTimeOffset(2026, 11, 28, 9, 0, 0, TimeSpan.Zero), "door-schedule", "Old Job", 1, 1, 50m, "complete"));
        rig.Ledger.Record(new UsageEntry(new DateTimeOffset(now.AddDays(-1)), "door-schedule", "Golden Hotel", 1, 1, 6m, "complete"));
        rig.Ledger.Record(new UsageEntry(new DateTimeOffset(now), "shop-drawing-review", "Golden Hotel", 1, 1, 2.5m, "fail"));
        m.ToolTitle = id => id == "door-schedule" ? "Door Schedule" : id;
        m.Refresh();
        Assert.Equal(8.5m, m.MonthTotal);            // last month's $50 is not counted
        Assert.True(m.IsWarning);
        Assert.Equal("Claude: $8.50 of $10.00 this month", m.Text);
        Assert.Equal("Door Schedule", m.ByTool[0].Tool);
        Assert.Equal("$6.00", m.ByTool[0].Cost);
        Assert.Equal(3, m.RecentRuns.Count);
        Assert.Equal("shop-drawing-review", m.RecentRuns[0].Tool);
        Assert.True(m.RecentRuns[0].Failed);
        Assert.DoesNotContain("(", m.Text);

        m.OpenCommand.Execute(null);
        Assert.True(m.IsOpen);
    }

    [Fact]
    public async Task The_estimate_shows_before_run_and_beside_the_actual_after()
    {
        using var rig = new Rig();
        var tool = new FakeEstimatingTool(new NoClaude(), 1.00m); // bound $1 -> $0.40–$0.75, under the $2 threshold
        var page = await rig.PageAsync(tool);
        await page.EstimateReadyAsync();
        Assert.Equal("Estimated Claude cost: about $0.40–$0.75", page.EstimateText);
        Assert.Contains("Opus", page.EstimateTooltip);
        Assert.Null(page.EstimateNote); // under $1: no step named

        await page.RunCommand.ExecuteAsync(null);
        Assert.Empty(rig.Dialogs.Confirms);
        Assert.Equal("Claude: $1.00 (estimated $0.40–$0.75)", page.RunProgress.CostText);
        var e = Assert.Single(rig.Ledger.Entries());
        Assert.Equal(0.40m, e.EstimateLowUsd);
        Assert.Equal(0.75m, e.EstimateHighUsd);
    }

    [Fact]
    public async Task A_run_estimated_over_the_threshold_asks_once_and_declining_does_not_run()
    {
        using var rig = new Rig(confirm: false);
        var page = await rig.PageAsync(new FakeEstimatingTool(new NoClaude(), 4.00m)); // $1.60–$3.00
        await page.EstimateReadyAsync();
        Assert.Equal("Most of this is reading the schedule: 30 drawing sections on Opus", page.EstimateNote);

        await page.RunCommand.ExecuteAsync(null);
        Assert.Equal(new[] { "This run is estimated at about $3.00. Run it?" }, rig.Dialogs.Confirms);
        Assert.False(page.RunProgress.IsVisible);
        Assert.Empty(rig.Ledger.Entries());
        Assert.Contains(page.Log, l => l.Contains("Not run"));
    }

    [Fact]
    public async Task Over_budget_and_over_the_threshold_is_one_dialog()
    {
        using var rig = new Rig(confirm: true, budget: 1.00m);
        rig.Ledger.Record(new UsageEntry(DateTimeOffset.Now, "door-schedule", "Golden Hotel", 1, 1, 1.20m, "complete"));
        var page = await rig.PageAsync(new FakeEstimatingTool(new NoClaude(), 4.00m));
        await page.EstimateReadyAsync();

        await page.RunCommand.ExecuteAsync(null);
        var q = Assert.Single(rig.Dialogs.Confirms);
        Assert.Equal("You're over your monthly Claude budget ($1.00), and this run is estimated at about $3.00. Run it anyway?", q);
        Assert.Equal(ProgressState.Complete, page.RunProgress.State);
    }

    [Fact]
    public async Task An_empty_threshold_never_asks()
    {
        using var rig = new Rig(confirm: false);
        var s = rig.Store.Load(); s.ConfirmRunsOverUsd = null; rig.Store.Save(s);
        var page = await rig.PageAsync(new FakeEstimatingTool(new NoClaude(), 40.00m));
        await page.EstimateReadyAsync();
        await page.RunCommand.ExecuteAsync(null);
        Assert.Empty(rig.Dialogs.Confirms);
        Assert.Equal(ProgressState.Complete, page.RunProgress.State);
    }

    [Fact]
    public async Task The_scope_panel_confirms_the_scope_and_the_estimate_and_run_use_it()
    {
        using var rig = new Rig();
        var tool = new Toolbox.Tests.Scoping.FakeScopedTool();
        var page = await rig.PageAsync(tool);
        Assert.True(page.HasScope);
        await page.ScopeReadyAsync();
        await page.EstimateReadyAsync();
        var scope = page.Scope!;
        Assert.True(scope.HasProposal);
        Assert.Equal("Estimated Claude cost: about $1.60–$3.00", page.EstimateText);
        Assert.Null(page.EstimateFullText);

        await scope.ConfirmCommand.ExecuteAsync(null);
        await page.EstimateReadyAsync();
        Assert.True(File.Exists(Toolbox.Tools.Scope.ScopeStore.PathFor(rig.Project)));
        Assert.Equal("Scoped: about $0.40–$0.75", page.EstimateText);
        Assert.Equal("Whole schedule: about $1.60–$3.00", page.EstimateFullText);
        Assert.DoesNotContain("(", page.EstimateText);

        await page.RunCommand.ExecuteAsync(null);
        Assert.Equal(Toolbox.Tools.Scope.ScopeOptions.UseSaved, tool.LastRunOptions![Toolbox.Tools.Scope.ScopeOptions.Key]);

        // unticking "use the saved scope" goes back to the whole schedule
        scope.UseSaved = false;
        await page.EstimateReadyAsync();
        Assert.Equal("Estimated Claude cost: about $1.60–$3.00", page.EstimateText);
        await page.RunCommand.ExecuteAsync(null);
        Assert.False(tool.LastRunOptions!.ContainsKey(Toolbox.Tools.Scope.ScopeOptions.Key));
    }

    [Fact]
    public async Task A_tool_without_scope_has_no_scope_panel()
    {
        using var rig = new Rig();
        var page = await rig.PageAsync(new FakeEstimatingTool(new NoClaude(), 1.00m));
        Assert.False(page.HasScope);
        Assert.Null(page.Scope);
    }

    [Fact]
    public void Meter_without_budget()
    {
        using var rig = new Rig();
        Assert.Equal(BudgetLevel.NoLimit, rig.Meter.Level);
        Assert.Equal("Claude: $0.00 this month", rig.Meter.Text);
        Assert.False(rig.Meter.NeedsConfirm(true));
    }

    [Fact]
    public void Live_scope_forwards_and_reports_each_call()
    {
        using var t = new P2Temp();
        var ledger = new UsageLedger(t.Path);
        var costs = new List<decimal>();
        using (var s = new LiveRunScope(new RunLog(null, "u", ledger).Start("door-schedule", new ProjectContext(t.Sub("P"))), costs.Add))
        {
            s.Usage("m", 10, 5, 0.10m);
            s.Usage("m", 10, 5, 0.20m);
            s.Complete();
        }
        Assert.Equal(new[] { 0.10m, 0.20m }, costs);
        Assert.Equal(0.30m, Assert.Single(ledger.Entries()).CostUsd);
    }

    [Fact]
    public void Real_tools_that_call_claude_are_detected()
    {
        using var t = new P2Temp();
        using var sp = AppServices.Build(new JsonSettingsStore(t.Sub("settings")), s => s.AddSingleton<IUpdateService>(new FakeUpdates()));
        var tools = sp.GetRequiredService<ToolCatalog>().Tools.ToDictionary(x => x.Info.Id);
        Assert.True(ToolClaudeUse.UsesClaude(tools[ToolIds.DoorSchedule]));
        Assert.True(ToolClaudeUse.UsesClaude(tools[ToolIds.ShopDrawingReview]));
        Assert.True(ToolClaudeUse.UsesClaude(tools[ToolIds.FinishHardwarePackage]));
        Assert.False(ToolClaudeUse.UsesClaude(tools[ToolIds.DrawingHyperlinker]));
        // the ledger lives next to the test's settings, never in the real %LOCALAPPDATA%
        Assert.StartsWith(t.Path, sp.GetRequiredService<UsageLedger>().FilePath);
        Assert.Same(sp.GetRequiredService<UsageMeterViewModel>(), sp.GetRequiredService<ShellContext>().Usage);
    }
}

/// <summary>A Claude tool with a fixed estimate (one Opus step of 30 images whose bound is <c>upperUsd</c>); spends $1.</summary>
public sealed class FakeEstimatingTool(IClaudeClient claude, decimal upperUsd) : ITool, ICostEstimator
{
    public IClaudeClient Claude { get; } = claude;
    public ToolInfo Info { get; } = new("fake-estimating", Department.Engineering, "Test", "Fake estimating tool", "", "", false, []);

    public Task<CostEstimate?> EstimateCostAsync(CostEstimateContext ctx, CancellationToken ct = default) =>
        Task.FromResult<CostEstimate?>(new CostEstimate([new CostStep
        {
            Name = "Schedule", Focus = "reading the schedule", Model = "claude-opus-5-5", Images = 30, ImageUnit = "drawing sections", UpperUsd = upperUsd,
        }]));

    public Task<ToolOutcome> RunAsync(ToolRunContext ctx, CancellationToken ct = default)
    {
        ctx.Log.Usage("claude-opus-5-5", 1000, 100, 1.00m);
        return Task.FromResult(new ToolOutcome(true, "ok", []));
    }
}

using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Toolbox.Core;

namespace Toolbox.App.ViewModels;

public sealed record UsageToolRow(string Tool, string Runs, string Cost);
public sealed record UsageRunRow(string When, string Tool, string Project, string Cost, bool Failed);

/// <summary>
/// The status bar's Claude spend meter (this month, from the local ledger) and its breakdown flyout.
/// Claude API cost only: never pricing from narratives, never the API key.
/// </summary>
public sealed partial class UsageMeterViewModel : ObservableObject
{
    private readonly UsageLedger _ledger;
    private readonly ISettingsStore _settings;
    private readonly Func<DateTime> _now;

    public UsageMeterViewModel(UsageLedger ledger, ISettingsStore settings, Func<DateTime>? now = null)
    {
        _ledger = ledger;
        _settings = settings;
        _now = now ?? (() => DateTime.Now);
        // A run's spend is added to the ledger when its run log ends: refresh the meter then.
        _ledger.Recorded += (_, _) => Services.UiPost.Post(Refresh);
        Refresh();
    }

    [ObservableProperty] public partial decimal MonthTotal { get; private set; }
    [ObservableProperty] public partial decimal? Budget { get; private set; }
    [ObservableProperty] public partial BudgetLevel Level { get; private set; }
    [ObservableProperty] public partial string Text { get; private set; } = "";
    [ObservableProperty] public partial string Detail { get; private set; } = "";
    [ObservableProperty] public partial string MonthTitle { get; private set; } = "";
    [ObservableProperty] public partial bool IsOpen { get; set; }

    public ObservableCollection<UsageToolRow> ByTool { get; } = [];
    public ObservableCollection<UsageRunRow> RecentRuns { get; } = [];
    public bool HasRuns => RecentRuns.Count > 0;
    public bool IsWarning => Level == BudgetLevel.Warning;
    public bool IsOver => Level == BudgetLevel.Over;

    partial void OnLevelChanged(BudgetLevel value)
    {
        OnPropertyChanged(nameof(IsWarning));
        OnPropertyChanged(nameof(IsOver));
    }

    /// <summary>Runs estimated over this ask first (Settings); null = never ask.</summary>
    public decimal? ConfirmOverUsd { get; private set; } = ClaudeBudget.DefaultConfirmOverUsd;

    /// <summary>
    /// The one question to ask before a run (over the monthly budget, the estimate over the Settings threshold, or both),
    /// or null when the run can start. <paramref name="estimateUsd"/> is the high end of the run's estimate.
    /// </summary>
    public string? RunConfirmText(bool usesClaude, decimal? estimateUsd)
    {
        Refresh();
        return ClaudeBudget.RunConfirmText(usesClaude, MonthTotal, Budget, estimateUsd, ConfirmOverUsd);
    }

    /// <summary>True when a Claude tool should ask before running.</summary>
    public bool NeedsConfirm(bool usesClaude)
    {
        Refresh();
        return ClaudeBudget.NeedsConfirm(usesClaude, MonthTotal, Budget);
    }

    public void Refresh()
    {
        var now = _now();
        var month = UsageLedger.MonthOf(now);
        var entries = _ledger.Entries();
        decimal? budget, confirmOver;
        try { var s = _settings.Load(); budget = s.MonthlyBudgetUsd; confirmOver = s.ConfirmRunsOverUsd; }
        catch (Exception) { budget = null; confirmOver = ClaudeBudget.DefaultConfirmOverUsd; }
        ConfirmOverUsd = confirmOver is < 0 ? null : confirmOver;
        if (budget is <= 0) budget = null;

        MonthTotal = UsageLedger.Summary.MonthTotal(entries, month);
        Budget = budget;
        Level = ClaudeBudget.Level(MonthTotal, budget);
        Text = budget is { } b
            ? $"Claude: {Money(MonthTotal)} of {Money(b)} this month"
            : $"Claude: {Money(MonthTotal)} this month";
        Detail = Level switch
        {
            BudgetLevel.Over => $"Over your monthly budget of {Money(budget!.Value)}. Tools that use Claude ask before they run.",
            BudgetLevel.Warning => $"Past 80% of your monthly budget of {Money(budget!.Value)}.",
            BudgetLevel.Normal => $"Monthly budget {Money(budget!.Value)}.",
            _ => "No monthly budget set. Add one in Settings.",
        };
        MonthTitle = now.ToString("MMMM yyyy", CultureInfo.CurrentCulture);

        ByTool.Clear();
        foreach (var t in UsageLedger.Summary.ByTool(entries, month))
            ByTool.Add(new UsageToolRow(ToolTitle(t.Tool), t.Runs == 1 ? "1 run" : $"{t.Runs} runs", Money(t.CostUsd)));
        RecentRuns.Clear();
        foreach (var e in UsageLedger.Summary.Recent(entries, 10))
            RecentRuns.Add(new UsageRunRow(e.Date.ToLocalTime().ToString("MMM d, h:mm tt", CultureInfo.CurrentCulture),
                ToolTitle(e.Tool), e.Project, Money(e.CostUsd), e.Status != "complete"));
        OnPropertyChanged(nameof(HasRuns));
    }

    [RelayCommand]
    private void Open()
    {
        Refresh();
        IsOpen = true;
    }

    /// <summary>Display titles for tool Ids (set by the shell from the tool catalog).</summary>
    public Func<string, string> ToolTitle { get; set; } = id => id;

    private static string Money(decimal usd) => "$" + usd.ToString("0.00", CultureInfo.InvariantCulture);
}

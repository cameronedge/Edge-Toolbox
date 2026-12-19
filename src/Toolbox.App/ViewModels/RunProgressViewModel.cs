using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Toolbox.Core;

namespace Toolbox.App.ViewModels;

/// <summary>
/// The tool page's progress card: bar (determinate or indeterminate), step text, elapsed time, time left,
/// the finished state and the run's live Claude cost. All calls on the UI thread.
/// </summary>
public sealed partial class RunProgressViewModel(Func<DateTimeOffset>? clock = null) : ObservableObject
{
    private readonly ProgressModel _model = new(clock);

    public ProgressModel Model => _model;

    [ObservableProperty] public partial ProgressState State { get; private set; }
    [ObservableProperty] public partial string Step { get; private set; } = "";
    [ObservableProperty] public partial bool IsIndeterminate { get; private set; }
    [ObservableProperty] public partial double Percent { get; private set; }
    [ObservableProperty] public partial string PercentText { get; private set; } = "";
    [ObservableProperty] public partial string CountText { get; private set; } = "";
    [ObservableProperty] public partial string TimeText { get; private set; } = "";
    [ObservableProperty] public partial string StateText { get; private set; } = "";
    [ObservableProperty] public partial decimal Cost { get; private set; }
    [ObservableProperty] public partial string CostText { get; private set; } = "";

    public bool IsVisible => State != ProgressState.Idle;
    public bool IsRunning => State == ProgressState.Running;
    public bool IsComplete => State == ProgressState.Complete;
    public bool IsProblem => State is ProgressState.Failed or ProgressState.Cancelled;
    public bool HasCost => CostText.Length > 0;

    partial void OnStateChanged(ProgressState value)
    {
        OnPropertyChanged(nameof(IsVisible));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsComplete));
        OnPropertyChanged(nameof(IsProblem));
    }

    partial void OnCostTextChanged(string value) => OnPropertyChanged(nameof(HasCost));

    /// <summary>Resets everything for a new run.</summary>
    public void Start(string? estimateRange = null)
    {
        _model.Start("Starting");
        EstimateRange = estimateRange;
        Cost = 0;
        CostText = "";
        Refresh();
    }

    public void Report(string step, int current, int total) { _model.Report(step, current, total); Refresh(); }
    public void Working(string step) { _model.Working(step); Refresh(); }
    public void Message(string message, double? fraction) { _model.Message(message, fraction); Refresh(); }
    public void WaitForUser(string step) { _model.WaitForUser(step); Refresh(); }
    public void Resume() { _model.Resume(); Refresh(); }

    /// <summary>One Claude call's cost (the run log's usage entry).</summary>
    public void AddCost(decimal costUsd)
    {
        Cost += costUsd;
        CostText = FormatCost(Cost, IsRunning ? "so far" : "this run");
    }

    public void Finish(ProgressState state, string step)
    {
        _model.Finish(state, step);
        if (EstimateRange is { } range) CostText = FormatCost(Cost, $"(estimated {range})");
        else if (Cost > 0) CostText = FormatCost(Cost, "this run");
        Refresh();
    }

    public void Reset()
    {
        _model.Reset();
        Cost = 0;
        CostText = "";
        EstimateRange = null;
        Refresh();
    }

    /// <summary>Recomputes the texts (called after each report and once a second by the page's timer).</summary>
    public void Refresh()
    {
        State = _model.State;
        Step = _model.Step;
        IsIndeterminate = _model.IsIndeterminate;
        Percent = _model.Percent;
        PercentText = IsIndeterminate || State == ProgressState.Idle ? "" : $"{Math.Floor(Percent * 100):0}%";
        CountText = _model.HasCount ? $"{_model.Current} of {_model.Total} done" : "";
        var time = State == ProgressState.Idle ? "" : (IsRunning ? "Elapsed " : "Took ") + ProgressModel.FormatElapsed(_model.Elapsed);
        if (_model.Remaining is { } left) time += " · " + ProgressModel.FormatRemaining(left);
        TimeText = time;
        StateText = State switch
        {
            ProgressState.Complete => "Complete",
            ProgressState.Failed => "Failed",
            ProgressState.Cancelled => "Cancelled",
            _ => "",
        };
    }

    /// <summary>The estimate shown before Run ("$0.80–$1.50"), shown again beside the actual cost when the run ends.</summary>
    public string? EstimateRange { get; private set; }

    public static string FormatCost(decimal usd, string suffix) =>
        $"Claude: ${usd.ToString("0.00", CultureInfo.InvariantCulture)} {suffix}";
}

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Toolbox.App.Services;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Tools;
using Toolbox.Tools.Scope;

namespace Toolbox.App.ViewModels;

public sealed record OutputItem(string Path, string? ArchivedTo)
{
    public string FileName => System.IO.Path.GetFileName(Path);
    public string Detail => ArchivedTo is null ? Path : $"{Path} · previous version archived";
}

/// <summary>The main-area page for one tool: inputs, Run/Cancel, progress log, result.</summary>
public sealed partial class ToolPageViewModel : ObservableObject
{
    private readonly ShellContext _shell;
    private CancellationTokenSource? _cts;

    public ToolPageViewModel(ITool tool, ShellContext shell)
    {
        Tool = tool;
        _shell = shell;
        if (tool is IScopeAware sa)
        {
            Scope = new ScopePanelViewModel(sa.ScopeDomain, shell.Writer);
            Scope.ScopeChanged += (_, _) => RefreshEstimate();
        }
        foreach (var spec in tool.Info.Inputs)
        {
            var row = new InputRowViewModel(spec, shell.Dialogs, shell.Diagnostics);
            row.Changed += (_, _) => { RefreshCanRun(); RefreshScope(); };
            Inputs.Add(row);
        }
        if (Info.NeedsFullAutoCad && !shell.Diagnostics.IsFullAutoCadAvailable(out _))
            CadBlockedMessage = "This tool needs full AutoCAD, which wasn't found on this PC. " +
                                "AutoCAD LT can't run it. Ask an admin or a full-AutoCAD user.";
        RefreshCanRun();
    }

    public ITool Tool { get; }
    public ToolInfo Info => Tool.Info;
    public string Glyph => Icons.ForTool(Info.Id, Info.Icon);
    public ObservableCollection<InputRowViewModel> Inputs { get; } = [];
    public bool HasInputs => Inputs.Count > 0;
    public ObservableCollection<string> Log { get; } = [];
    public ObservableCollection<OutputItem> Outputs { get; } = [];

    public string? CadBlockedMessage { get; }
    public bool IsCadBlocked => CadBlockedMessage is not null;

    [ObservableProperty] public partial IProjectContext? Project { get; private set; }
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RunCommand), nameof(CancelCommand))]
    public partial bool IsRunning { get; private set; }
    [ObservableProperty] public partial double ProgressValue { get; set; }
    [ObservableProperty] public partial bool ProgressIndeterminate { get; set; }
    [ObservableProperty] public partial string? RunBlockedReason { get; private set; }
    [ObservableProperty] public partial string? ResultSummary { get; private set; }
    [ObservableProperty] public partial bool? ResultOk { get; private set; }

    public event EventHandler<bool>? RunningChanged;
    /// <summary>Raised after the user saved Settings from this page (the shell refreshes its key status).</summary>
    public event EventHandler? SettingsSaved;

    public const string MissingKeyMessage =
        "This tool uses Claude, and no API key is set on this PC. Open Settings, choose \"My own key\" (or \"Company key\" " +
        "if your admin gave you one), paste the key and Save. Then run the tool again.";

    /// <summary>True when the last run stopped because no Claude API key is set.</summary>
    [ObservableProperty] public partial bool NeedsApiKey { get; private set; }

    /// <summary>A missing key anywhere in the exception chain (tools may wrap it).</summary>
    internal static bool IsMissingKey(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is Toolbox.Claude.ClaudeNotConfiguredException) return true;
            if (e is AggregateException agg && agg.InnerExceptions.Any(IsMissingKey)) return true;
        }
        return false;
    }

    [RelayCommand]
    private void OpenSettings()
    {
        if (!_shell.Dialogs.ShowSettings()) return;
        SettingsSaved?.Invoke(this, EventArgs.Empty);
        if (NeedsApiKey)
        {
            NeedsApiKey = false;
            ResultSummary = "Settings saved. Run the tool again.";
        }
    }

    public async Task SetProjectAsync(IProjectContext? project)
    {
        Project = project;
        await Task.WhenAll(Inputs.Select(i => i.LocateAsync(project)));
        RefreshCanRun();
        RefreshScope();
    }

    // ------------------------------------------------------------------ scope check (local, before Run)

    /// <summary>The Scope panel, for tools whose run can be cut to Edge's scope (null otherwise).</summary>
    public ScopePanelViewModel? Scope { get; }
    public bool HasScope => Scope is not null;

    private int _scopeVersion;
    private Task _scopeTask = Task.CompletedTask;

    /// <summary>Re-proposes the scope in the background (inputs or project changed). Never calls Claude.</summary>
    private void RefreshScope()
    {
        if (Scope is null || Tool is not IScopeAware sa) return;
        int version = ++_scopeVersion;
        Scope.Project = Project;
        if (RunBlockedReason is not null) { Scope.Clear(); _scopeTask = Task.CompletedTask; return; }
        var ctx = new CostEstimateContext { Project = Project, Inputs = Inputs.Where(i => i.HasPath).ToDictionary(i => i.Spec.Key, i => i.Path!) };
        Scope.SetBusy(true);
        _scopeTask = ComputeAsync();

        async Task ComputeAsync()
        {
            ScopeProposal? p;
            try { p = await Task.Run(() => sa.ProposeScopeAsync(ctx)).ConfigureAwait(false); }
            catch (Exception) { p = null; }
            UiPost.Post(() => { if (version == _scopeVersion) Scope.Show(p); });
        }
    }

    [RelayCommand]
    private void RecheckScope() => RefreshScope();

    /// <summary>Waits for the scope proposal being computed (tests).</summary>
    internal async Task ScopeReadyAsync()
    {
        try { await _scopeTask.ConfigureAwait(true); } catch (Exception) { /* no proposal */ }
    }

    /// <summary>The scope options for the run and the estimate ("use the saved scope").</summary>
    private IReadOnlyDictionary<string, string> ScopeOptionsNow => Scope?.Options ?? new Dictionary<string, string>();

    private void RefreshCanRun()
    {
        RunBlockedReason =
            IsCadBlocked ? "Needs full AutoCAD." :
            Project is null ? "Pick a project in the top bar first." :
            Inputs.FirstOrDefault(i => !i.IsSatisfied) is { } missing ? $"Choose: {missing.Spec.Label}." :
            null;
        RunCommand.NotifyCanExecuteChanged();
        RefreshEstimate();
    }

    private bool CanRun() => !IsRunning && RunBlockedReason is null;

    /// <summary>The progress card: bar, step, elapsed and time left, finished state, the run's live Claude cost.</summary>
    public RunProgressViewModel RunProgress { get; } = new();

    /// <summary>True when the tool calls Claude (asks first when the user is over their monthly budget).</summary>
    public bool UsesClaude => ToolClaudeUse.UsesClaude(Tool);

    // ------------------------------------------------------------------ cost estimate (local, before Run)

    private int _estimateVersion;
    private Task _estimateTask = Task.CompletedTask;

    /// <summary>The tool's Claude cost estimate for the chosen documents, or null (no estimate for this tool / inputs).</summary>
    [ObservableProperty] public partial CostEstimate? Estimate { get; private set; }
    /// <summary>"Estimated Claude cost: about $X–$Y" (empty when there is no estimate).</summary>
    [ObservableProperty] public partial string EstimateText { get; private set; } = "";
    /// <summary>Hover text: the per-step breakdown (model, images, calls).</summary>
    [ObservableProperty] public partial string? EstimateTooltip { get; private set; }
    /// <summary>The step that is most of the cost, when one is ("Most of this is reading the finish schedule: ...").</summary>
    [ObservableProperty] public partial string? EstimateNote { get; private set; }
    public bool HasEstimate => EstimateText.Length > 0;
    partial void OnEstimateTextChanged(string value) => OnPropertyChanged(nameof(HasEstimate));

    /// <summary>Recomputes the estimate in the background (inputs or project changed). Never calls Claude.</summary>
    private void RefreshEstimate()
    {
        int version = ++_estimateVersion;
        if (Tool is not ICostEstimator || RunBlockedReason is not null)
        {
            ShowEstimate(null);
            _estimateTask = Task.CompletedTask;
            return;
        }
        var options = ScopeOptionsNow;
        var ctx = new CostEstimateContext
        {
            Project = Project,
            Inputs = Inputs.Where(i => i.HasPath).ToDictionary(i => i.Spec.Key, i => i.Path!),
            Options = options,
        };
        _estimateTask = ComputeAsync();

        async Task ComputeAsync()
        {
            CostEstimate? est, full = null;
            try
            {
                est = await Task.Run(() => ToolCostEstimates.EstimateAsync(Tool, ctx)).ConfigureAwait(false);
                // a scoped estimate is shown beside the whole-schedule one, so the saving is visible
                if (est?.Scoped == true)
                    full = await Task.Run(() => ToolCostEstimates.EstimateAsync(Tool, new CostEstimateContext { Project = ctx.Project, Inputs = ctx.Inputs })).ConfigureAwait(false);
            }
            catch (Exception) { est = null; }
            UiPost.Post(() => { if (version == _estimateVersion) ShowEstimate(est, full); });
        }
    }

    /// <summary>"Whole schedule: about $X–$Y" beside a scoped estimate (empty otherwise).</summary>
    [ObservableProperty] public partial string? EstimateFullText { get; private set; }

    /// <summary>Waits for the estimate being computed (Run asks with the estimate for the current inputs).</summary>
    internal async Task EstimateReadyAsync()
    {
        try { await _estimateTask.ConfigureAwait(true); } catch (Exception) { /* no estimate */ }
    }

    private void ShowEstimate(CostEstimate? est, CostEstimate? full = null)
    {
        Estimate = est;
        EstimateText = est?.Summary ?? "";
        EstimateFullText = full is null ? null : "Whole schedule: about " + CostEstimate.Range(full.LowUsd, full.HighUsd);
        EstimateTooltip = est?.Breakdown;
        EstimateNote = est?.DominantText;
    }

    /// <summary>
    /// The one question before a run that uses Claude: over the monthly budget ("Run anyway?"), the estimate over the
    /// Settings threshold ("This run is estimated at about $X. Run it?"), or both in one dialog. True = go ahead.
    /// </summary>
    internal async Task<bool> ConfirmRunAsync(CancellationToken ct = default)
    {
        var usage = _shell.Usage;
        var text = usage.RunConfirmText(UsesClaude, Estimate?.HighUsd);
        if (text is null) return true;
        bool overBudget = usage.NeedsConfirm(UsesClaude);
        bool go;
        try { go = await _shell.Dialogs.ConfirmAsync(text, ct); }
        catch (OperationCanceledException) { go = false; }
        if (!go)
            AppendLog(overBudget && usage.Budget is { } b
                ? $"Not run: this month's Claude spend is over your budget of ${b:0.00}."
                : $"Not run: the run was estimated at about {CostEstimate.Money(Estimate!.HighUsd)}.");
        else if (overBudget) _shell.AdminLog.Record("budget.override", Project?.Name, Info.Id);
        return go;
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RunAsync()
    {
        if (Project is null) return;
        Log.Clear(); Outputs.Clear();
        ResultSummary = null; ResultOk = null; NeedsApiKey = false;
        RunProgress.Reset();
        await EstimateReadyAsync();
        if (!await ConfirmRunAsync()) return;
        var estimate = Estimate;
        ProgressValue = 0; ProgressIndeterminate = true;
        RunProgress.Start(estimate is null ? null : CostEstimate.Range(estimate.LowUsd, estimate.HighUsd));
        StartTicker();
        IsRunning = true;
        RunningChanged?.Invoke(this, true);
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var host = new WpfToolHost(this, _shell);
        _shell.AdminLog.Record("tool.run", Project.Name, Info.Id);
        using var scope = new LiveRunScope(_shell.RunLog.Start(Info.Id, Project), cost => UiPost.Post(() => RunProgress.AddCost(cost)));
        if (estimate is not null) scope.Estimate(estimate.LowUsd, estimate.HighUsd);
        var finalState = ProgressState.Failed;
        var finalStep = "Failed";
        try
        {
            var inputs = Inputs.Where(i => i.HasPath).ToDictionary(i => i.Spec.Key, i => i.Path!);
            foreach (var i in Inputs.Where(i => i.HasPath)) scope.Input(i.Path!, i.Spec.Label);
            var ctx = new ToolRunContext
            {
                Project = Project,
                Inputs = inputs,
                Host = host,
                Log = scope,
                Writer = _shell.Writer,
                WorkFolder = _shell.Workspace.NewRunFolder(Info.Id),
                Options = ScopeOptionsNow,
                Progress = new PageStepProgress(UiPost.Post, () => RunProgress),
            };
            AppendLog($"Started {Info.Title} on {Project.Name}.");
            var outcome = await Task.Run(() => Tool.RunAsync(ctx, ct), ct);
            foreach (var o in outcome.Outputs) { Outputs.Add(new OutputItem(o.TargetPath, o.ArchivedTo)); scope.Output(o); }
            ResultOk = outcome.Ok;
            ResultSummary = outcome.Summary;
            AppendLog(outcome.Ok ? "Finished." : "Finished with problems.");
            (finalState, finalStep) = outcome.Ok ? (ProgressState.Complete, "Finished") : (ProgressState.Failed, "Finished with problems");
            scope.Complete();
        }
        catch (OperationCanceledException)
        {
            ResultOk = false;
            ResultSummary = "Cancelled. Anything already written was archived-on-replace, never deleted.";
            AppendLog("Cancelled.");
            (finalState, finalStep) = (ProgressState.Cancelled, "Cancelled");
            scope.Gate("run", "cancelled");
        }
        catch (Exception ex) when (IsMissingKey(ex))
        {
            ResultOk = false;
            NeedsApiKey = true;
            ResultSummary = MissingKeyMessage;
            AppendLog("Stopped: no Claude API key is set.");
            finalStep = "Stopped: no Claude API key is set";
            scope.Gate("run", "no-api-key");
        }
        catch (Exception ex)
        {
            ResultOk = false;
            ResultSummary = "The tool stopped with an error: " + ex.Message;
            AppendLog("Error: " + ex.Message);
            finalStep = "Stopped with an error";
            scope.Fail(ex);
        }
        finally
        {
            StopTicker();
            ProgressIndeterminate = false;
            if (ResultOk == true) ProgressValue = 1;
            // Progress reports posted just before the end land first, then the final state.
            UiPost.Post(() => RunProgress.Finish(finalState, finalStep));
            IsRunning = false;
            _cts.Dispose(); _cts = null;
            RunningChanged?.Invoke(this, false);
            RefreshCanRun();
        }
    }

    private System.Windows.Threading.DispatcherTimer? _ticker;

    /// <summary>Ticks the elapsed time once a second inside the app (headless tests call Refresh themselves).</summary>
    private void StartTicker()
    {
        if (System.Windows.Application.Current is null) return;
        _ticker ??= new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(1),
            System.Windows.Threading.DispatcherPriority.Background, (_, _) => RunProgress.Refresh(),
            System.Windows.Application.Current.Dispatcher);
        _ticker.Start();
    }

    private void StopTicker() => _ticker?.Stop();

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private void Cancel()
    {
        AppendLog("Cancelling…");
        _cts?.Cancel();
    }

    [RelayCommand]
    private static void OpenOutput(OutputItem? item)
    {
        if (item is null) return;
        var args = File.Exists(item.Path) ? $"/select,\"{item.Path}\"" : $"\"{Path.GetDirectoryName(item.Path)}\"";
        Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
    }

    /// <summary>Called on the UI thread by the tool host.</summary>
    internal void ReportProgress(string message, double? fraction)
    {
        AppendLog(message);
        RunProgress.Message(message.TrimEnd('.', ' ', '…'), fraction);
        if (fraction is { } f)
        {
            ProgressIndeterminate = false;
            ProgressValue = Math.Clamp(f, 0, 1);
        }
    }

    internal void AppendLog(string message) => Log.Add($"{DateTime.Now:HH:mm:ss}  {message}");
}

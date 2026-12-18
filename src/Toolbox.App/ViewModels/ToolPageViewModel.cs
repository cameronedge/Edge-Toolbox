using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Toolbox.App.Services;
using Toolbox.Core;
using Toolbox.Tools;

namespace Toolbox.App.ViewModels;

public sealed record OutputItem(string Path, string? ArchivedTo)
{
    public string FileName => System.IO.Path.GetFileName(Path);
    public string Detail => ArchivedTo is null ? Path : $"{Path}  (previous version archived)";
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
        foreach (var spec in tool.Info.Inputs)
        {
            var row = new InputRowViewModel(spec, shell.Dialogs, shell.Diagnostics);
            row.Changed += (_, _) => RefreshCanRun();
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
    }

    private void RefreshCanRun()
    {
        RunBlockedReason =
            IsCadBlocked ? "Needs full AutoCAD." :
            Project is null ? "Pick a project in the top bar first." :
            Inputs.FirstOrDefault(i => !i.IsSatisfied) is { } missing ? $"Choose: {missing.Spec.Label}." :
            null;
        RunCommand.NotifyCanExecuteChanged();
    }

    private bool CanRun() => !IsRunning && RunBlockedReason is null;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RunAsync()
    {
        if (Project is null) return;
        Log.Clear(); Outputs.Clear();
        ResultSummary = null; ResultOk = null; NeedsApiKey = false;
        ProgressValue = 0; ProgressIndeterminate = true;
        IsRunning = true;
        RunningChanged?.Invoke(this, true);
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var host = new WpfToolHost(this, _shell);
        _shell.AdminLog.Record("tool.run", Project.Name, Info.Id);
        using var scope = _shell.RunLog.Start(Info.Id, Project);
        try
        {
            var inputs = Inputs.Where(i => i.HasPath).ToDictionary(i => i.Spec.Key, i => i.Path!);
            foreach (var p in inputs.Values) scope.Input(p);
            var ctx = new ToolRunContext
            {
                Project = Project,
                Inputs = inputs,
                Host = host,
                Log = scope,
                Writer = _shell.Writer,
                WorkFolder = _shell.Workspace.NewRunFolder(Info.Id),
            };
            AppendLog($"Started {Info.Title} on {Project.Name}.");
            var outcome = await Task.Run(() => Tool.RunAsync(ctx, ct), ct);
            foreach (var o in outcome.Outputs) { Outputs.Add(new OutputItem(o.TargetPath, o.ArchivedTo)); scope.Output(o); }
            ResultOk = outcome.Ok;
            ResultSummary = outcome.Summary;
            AppendLog(outcome.Ok ? "Finished." : "Finished with problems.");
            scope.Complete();
        }
        catch (OperationCanceledException)
        {
            ResultOk = false;
            ResultSummary = "Cancelled. Anything already written was archived-on-replace, never deleted.";
            AppendLog("Cancelled.");
            scope.Gate("run", "cancelled");
        }
        catch (Exception ex) when (IsMissingKey(ex))
        {
            ResultOk = false;
            NeedsApiKey = true;
            ResultSummary = MissingKeyMessage;
            AppendLog("Stopped: no Claude API key is set.");
            scope.Gate("run", "no-api-key");
        }
        catch (Exception ex)
        {
            ResultOk = false;
            ResultSummary = "The tool stopped with an error: " + ex.Message;
            AppendLog("Error: " + ex.Message);
            scope.Fail(ex);
        }
        finally
        {
            ProgressIndeterminate = false;
            if (ResultOk == true) ProgressValue = 1;
            IsRunning = false;
            _cts.Dispose(); _cts = null;
            RunningChanged?.Invoke(this, false);
            RefreshCanRun();
        }
    }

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
        if (fraction is { } f)
        {
            ProgressIndeterminate = false;
            ProgressValue = Math.Clamp(f, 0, 1);
        }
    }

    internal void AppendLog(string message) => Log.Add($"{DateTime.Now:HH:mm:ss}  {message}");
}

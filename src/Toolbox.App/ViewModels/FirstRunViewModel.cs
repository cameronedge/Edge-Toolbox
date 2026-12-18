using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Toolbox.App.Services;
using Toolbox.Core;

namespace Toolbox.App.ViewModels;

/// <summary>
/// First-run setup: company shared folder (optional), cut sheet library, Claude key source (+ key, handed straight
/// to <see cref="IKeyStore"/> and never shown again), then a diagnostics summary. Skippable at any step.
/// Shown on first launch, or whenever the cut sheet library path is empty.
/// </summary>
public sealed partial class FirstRunViewModel : ObservableObject
{
    public const string DoneKey = "firstRunCompleted";
    public const int SharedStep = 0, LibraryStep = 1, KeyStep = 2, DiagnosticsStep = 3;
    public static readonly IReadOnlyList<string> StepTitles =
        ["Company shared folder", "Cut sheet library", "Claude API key", "Diagnostics"];

    private readonly JsonSettingsStore _store;
    private readonly IKeyStore _keys;
    private readonly IDiagnostics _diagnostics;
    private readonly IDialogService _dialogs;
    private readonly IAdminLog _adminLog;
    private readonly CompanySettingsService _company;
    private readonly AdminAccess _access;
    private readonly ConnectionTester _tester;

    public FirstRunViewModel(JsonSettingsStore store, IKeyStore keys, IDiagnostics diagnostics, IDialogService dialogs,
        IAdminLog adminLog, CompanySettingsService company, AdminAccess access, ConnectionTester tester)
    {
        _store = store; _keys = keys; _diagnostics = diagnostics; _dialogs = dialogs; _adminLog = adminLog;
        _company = company; _access = access; _tester = tester;
        var s = store.Load();
        SharedFolder = s.CompanySharedFolder ?? "";
        SetSharedLater = string.IsNullOrWhiteSpace(s.CompanySharedFolder);
        LibraryPath = string.IsNullOrWhiteSpace(s.CutSheetLibrary) ? new AppSettings().CutSheetLibrary : s.CutSheetLibrary;
        PersonalKey = keys.KeySource == "personal";
        RefreshKeyStatus();
    }

    /// <summary>First launch (never finished or skipped) or a key setting is missing.</summary>
    public static bool ShouldShow(JsonSettingsStore store) =>
        store.GetExtra(DoneKey) is null || string.IsNullOrWhiteSpace(store.Load().CutSheetLibrary);

    public event EventHandler? RequestClose;
    /// <summary>"finished", "skipped" or null while open.</summary>
    public string? Outcome { get; private set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(StepTitle), nameof(StepNumber), nameof(IsFirstStep), nameof(IsLastStep), nameof(NextLabel))]
    [NotifyCanExecuteChangedFor(nameof(BackCommand), nameof(NextCommand))]
    public partial int Step { get; private set; }

    public string StepTitle => StepTitles[Step];
    public string StepNumber => $"Step {Step + 1} of {StepTitles.Count}";
    public bool IsFirstStep => Step == SharedStep;
    public bool IsLastStep => Step == DiagnosticsStep;
    public string NextLabel => IsLastStep ? "Finish" : "Next";

    [ObservableProperty] public partial string SharedFolder { get; set; }
    [ObservableProperty] public partial bool SetSharedLater { get; set; }
    [ObservableProperty] public partial string LibraryPath { get; set; }
    [ObservableProperty] public partial bool PersonalKey { get; set; }
    [ObservableProperty] public partial string KeyStatus { get; private set; } = "";
    [ObservableProperty] public partial string Error { get; private set; } = "";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(NextCommand), nameof(BackCommand))]
    public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string DiagnosticsSummary { get; private set; } = "";
    public ObservableCollection<DiagnosticResult> Results { get; } = [];

    partial void OnSharedFolderChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value)) SetSharedLater = false;
    }

    /// <summary>Hands a typed key to the key store (the view clears its box). The key is never kept here.</summary>
    public void EnterKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        _keys.KeySource = PersonalKey ? "personal" : "company";
        _keys.SetApiKey(key);
        _adminLog.Record("key.set", detail: _keys.KeySource + " (setup)"); // never the key itself
        RefreshKeyStatus();
    }

    private void RefreshKeyStatus()
    {
        bool set;
        try { set = !string.IsNullOrEmpty(_keys.GetApiKey()); }
        catch (Exception) { set = false; }
        KeyStatus = set
            ? "A key is saved (hidden). Paste a new one to replace it, or go on."
            : "No key saved yet. Paste it below, or leave it empty and add it later in Settings. It is stored in Windows Credential Manager and never shown again.";
    }

    [ObservableProperty] public partial string ConnectionStatus { get; private set; } = "";
    [ObservableProperty] public partial bool? ConnectionOk { get; private set; }

    /// <summary>Sends one tiny request with the saved key (the view saves a typed key first).</summary>
    [RelayCommand]
    public async Task TestConnectionAsync()
    {
        ConnectionOk = null;
        ConnectionStatus = "Testing…";
        try
        {
            var r = await _tester.TestAsync();
            ConnectionOk = r.Ok;
            ConnectionStatus = (r.Ok ? "OK: " : "Error: ") + r.Message;
        }
        catch (Exception e)
        {
            ConnectionOk = false;
            ConnectionStatus = "Error: " + e.GetType().Name;
        }
    }

    [RelayCommand]
    private void BrowseShared()
    {
        if (_dialogs.BrowseFolder("Company shared folder", string.IsNullOrWhiteSpace(SharedFolder) ? null : SharedFolder) is { } p) SharedFolder = p;
    }

    [RelayCommand]
    private void BrowseLibrary()
    {
        if (_dialogs.BrowseFolder("Cut sheet library folder", LibraryPath) is { } p) LibraryPath = p;
    }

    private bool CanBack() => !IsBusy && Step > SharedStep;
    private bool CanNext() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanBack))]
    private void Back()
    {
        Error = "";
        Step--;
    }

    [RelayCommand(CanExecute = nameof(CanNext))]
    private async Task NextAsync()
    {
        Error = "";
        switch (Step)
        {
            case SharedStep:
                if (!SetSharedLater && string.IsNullOrWhiteSpace(SharedFolder))
                {
                    Error = "Pick the company shared folder, or tick \"Set it later\".";
                    return;
                }
                Step = LibraryStep;
                break;
            case LibraryStep:
                if (string.IsNullOrWhiteSpace(LibraryPath))
                {
                    Error = "The cut sheet library path is needed.";
                    return;
                }
                Step = KeyStep;
                break;
            case KeyStep:
                await ApplyAsync();
                Step = DiagnosticsStep;
                await RunDiagnosticsAsync();
                break;
            default:
                Close("finished");
                break;
        }
    }

    [RelayCommand]
    private void Skip() => Close("skipped");

    /// <summary>Saves the folders and key source.</summary>
    internal async Task ApplyAsync()
    {
        var wasAdmin = _access.IsCurrentUserAdmin();
        var s = _store.Load();
        s.CompanySharedFolder = SetSharedLater || string.IsNullOrWhiteSpace(SharedFolder) ? null : SharedFolder.Trim();
        s.CutSheetLibrary = LibraryPath.Trim();
        s.KeySource = PersonalKey ? "personal" : "company";
        _store.Save(s);
        _adminLog.Record("setup.saved", detail: s.CompanySharedFolder is null ? "shared folder later" : "shared folder set");
        if (wasAdmin && s.CompanySharedFolder is not null)
        {
            try { await _company.SeedAdminIfMissingAsync(_access.UserName); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SafeWriteException) { Error = "Admin list not saved: " + e.Message; }
        }
    }

    internal async Task RunDiagnosticsAsync()
    {
        IsBusy = true;
        DiagnosticsSummary = "Running checks…";
        try
        {
            var r = await _diagnostics.RunAsync(null);
            Results.Clear();
            foreach (var d in r) Results.Add(d);
            var failed = Results.Count(x => !x.Ok);
            DiagnosticsSummary = failed == 0
                ? $"All {Results.Count} checks passed. You're ready to go."
                : $"{failed} of {Results.Count} checks need attention. You can fix them later (Settings, or ask your admin).";
        }
        catch (Exception e) { DiagnosticsSummary = "Diagnostics couldn't run: " + e.Message; }
        finally { IsBusy = false; }
    }

    /// <summary>The window was closed with its X button: same as Skip.</summary>
    public void Dismissed()
    {
        if (Outcome is null) Close("skipped", raise: false);
    }

    private void Close(string outcome, bool raise = true)
    {
        Outcome = outcome;
        _store.SetExtra(DoneKey, outcome == "finished" ? AppPaths.AppVersion : "skipped");
        if (raise) RequestClose?.Invoke(this, EventArgs.Empty);
    }
}

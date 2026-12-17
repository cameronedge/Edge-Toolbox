using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Toolbox.App.Services;
using Toolbox.Core;

namespace Toolbox.App.ViewModels.Admin;

/// <summary>Everything the admin pages use (one DI singleton, so the view models stay plain).</summary>
public sealed class AdminServices(
    JsonSettingsStore settings, IDiagnostics diagnostics, HouseRulesService houseRules, ISafeFileWriter writer,
    IWorkspace workspace, IAdminLog adminLog, IDialogService dialogs, ConnectionTester connection,
    CompanySettingsService company, ToolCatalog catalog)
{
    public JsonSettingsStore Settings { get; } = settings;
    public IDiagnostics Diagnostics { get; } = diagnostics;
    public HouseRulesService HouseRules { get; } = houseRules;
    public ISafeFileWriter Writer { get; } = writer;
    public IWorkspace Workspace { get; } = workspace;
    public IAdminLog AdminLog { get; } = adminLog;
    public IDialogService Dialogs { get; } = dialogs;
    public ConnectionTester Connection { get; } = connection;
    public CompanySettingsService Company { get; } = company;
    public ToolCatalog Catalog { get; } = catalog;
}

public static class AdminSections
{
    public const string Diagnostics = "Diagnostics";
    public const string Usage = "Usage & cost";
    public const string HouseRules = "House rules";
    public const string Logs = "Log viewer";
    public const string Library = "Library";
    public const string Flags = "Feature flags";

    public static readonly IReadOnlyList<(string Name, string Icon, string Description)> All =
    [
        (Diagnostics, "\uE9D9", "AutoCAD, folders, key, disk space; export a support bundle."),
        (Usage, "\uE9D2", "Claude cost and runs per user, tool, project and month."),
        (HouseRules, "\uE80F", "Company standard and per-project overrides."),
        (Logs, "\uE7C3", "Run log events, filterable."),
        (Library, "\uE8F1", "Cut sheet library maintenance."),
        (Flags, "\uE7C1", "Feature flags and release channel."),
    ];
}

/// <summary>The Admin page: one tab per section. Admins only (AppSettings.IsAdmin).</summary>
public sealed partial class AdminViewModel : ObservableObject
{
    public AdminViewModel(AdminServices services, IProjectContext? project, string section)
    {
        Services = services;
        Project = project;
        Diagnostics = new DiagnosticsSectionViewModel(services, project);
        Runs = new RunsViewModel(services);
        HouseRules = new HouseRulesEditorViewModel(services.HouseRules, services.Writer, services.Settings, services.AdminLog, project);
        Library = new LibrarySectionViewModel(services);
        Flags = new FlagsSectionViewModel(services);
        SelectedIndex = Math.Max(0, AdminSections.All.ToList().FindIndex(s => s.Name == section));
    }

    public AdminServices Services { get; }
    public IProjectContext? Project { get; }
    public string Title => "Admin toolbox";
    public string Subtitle => Project is null ? "No project open: project checks and overrides are off." : "Project: " + Project.Name;

    public DiagnosticsSectionViewModel Diagnostics { get; }
    public RunsViewModel Runs { get; }
    public HouseRulesEditorViewModel HouseRules { get; }
    public LibrarySectionViewModel Library { get; }
    public FlagsSectionViewModel Flags { get; }

    [ObservableProperty] public partial int SelectedIndex { get; set; }

    public void Select(string section)
    {
        var i = AdminSections.All.ToList().FindIndex(s => s.Name == section);
        if (i >= 0) SelectedIndex = i;
    }
}

public sealed partial class DiagnosticsSectionViewModel(AdminServices s, IProjectContext? project) : ObservableObject
{
    public ObservableCollection<DiagnosticResult> Results { get; } = [];

    [ObservableProperty] public partial string Summary { get; private set; } = "Run the checks to see the results.";
    [ObservableProperty] public partial string ConnectionStatus { get; private set; } = "";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RunCommand), nameof(ExportBundleCommand), nameof(TestConnectionCommand))]
    public partial bool IsBusy { get; private set; }

    public IReadOnlyList<string> ToolErrors => s.Catalog.Errors;
    public bool HasToolErrors => ToolErrors.Count > 0;

    private bool NotBusy() => !IsBusy;

    [RelayCommand(CanExecute = nameof(NotBusy))]
    public async Task RunAsync()
    {
        IsBusy = true;
        try
        {
            Summary = "Running…";
            var r = await s.Diagnostics.RunAsync(project);
            Results.Clear();
            foreach (var d in r) Results.Add(d);
            foreach (var e in s.Catalog.Errors) Results.Add(new DiagnosticResult("Tool load", false, e));
            var failed = Results.Count(x => !x.Ok);
            Summary = failed == 0 ? $"All {Results.Count} checks passed." : $"{failed} of {Results.Count} checks need attention.";
        }
        catch (Exception e) { Summary = "Diagnostics failed: " + e.Message; }
        finally { IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task TestConnectionAsync()
    {
        IsBusy = true;
        ConnectionStatus = "Testing…";
        try { ConnectionStatus = (await s.Connection.TestAsync()) is var r && r.Ok ? "OK: " + r.Message : "Error: " + r.Message; }
        finally { IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task ExportBundleAsync()
    {
        var target = s.Dialogs.SaveFile("Save support bundle", "Zip archive (*.zip)|*.zip",
            $"Toolbox support {Environment.UserName} {DateTime.Now:yyyy-MM-dd HHmm}.zip");
        if (target is null) return;
        if (Results.Count == 0) await RunAsync();
        IsBusy = true;
        try
        {
            var res = await SupportBundle.CreateAsync(target, s.Settings.FilePath, Path.Combine(AppPaths.LocalRoot, "logs"),
                Results.ToList(), s.Workspace, s.Writer);
            s.AdminLog.Record("admin.support-bundle");
            Summary = $"Support bundle saved: {res.TargetPath}" + (res.ArchivedTo is null ? "" : " (previous file archived)");
        }
        catch (Exception e) { Summary = "Support bundle not saved: " + e.Message; }
        finally { IsBusy = false; }
    }
}

/// <summary>Usage &amp; cost totals and the log viewer, both from the same run records.</summary>
public sealed partial class RunsViewModel : ObservableObject
{
    public const string Any = "(any)";
    private readonly AdminServices _s;
    private IReadOnlyList<RunRecord> _all = [];

    public RunsViewModel(AdminServices s)
    {
        _s = s;
        Refresh();
    }

    // ---- shared ----
    [ObservableProperty] public partial string Sources { get; private set; } = "";

    [RelayCommand]
    public void Refresh()
    {
        var settings = _s.Settings.Load();
        _all = RunLogReader.Collect(settings.RecentProjects, settings.CompanySharedFolder);
        Sources = $"{_all.Count} run(s) from the run logs of {settings.RecentProjects.Count} recent project(s)" +
                  (string.IsNullOrWhiteSpace(settings.CompanySharedFolder) ? "; admin log off (company shared folder not set)." : " and the company admin log.");
        Load(_all);
    }

    /// <summary>Replaces the records (tests; Refresh calls it).</summary>
    public void Load(IReadOnlyList<RunRecord> runs)
    {
        _all = runs;
        Reset(Months, UsageAggregator.Months(runs));
        if (SelectedMonth is null || !Months.Contains(SelectedMonth)) SelectedMonth = UsageAggregator.AllMonths;
        Reset(Tools, [Any, .. runs.Select(r => r.Tool).Distinct().Order()]);
        Reset(Users, [Any, .. runs.Select(r => r.User).Distinct(StringComparer.OrdinalIgnoreCase).Order()]);
        ToolFilter ??= Any; UserFilter ??= Any; StatusFilter ??= Any;
        Recompute();
    }

    private static void Reset<T>(ObservableCollection<T> c, IEnumerable<T> items)
    {
        c.Clear();
        foreach (var i in items) c.Add(i);
    }

    // ---- usage ----
    public ObservableCollection<string> Months { get; } = [];
    public IReadOnlyList<string> Groupings => UsageAggregator.Groupings;
    public ObservableCollection<UsageRow> UsageRows { get; } = [];
    [ObservableProperty] public partial string? SelectedMonth { get; set; }
    [ObservableProperty] public partial string Grouping { get; set; } = "User";
    [ObservableProperty] public partial string Total { get; private set; } = "";

    partial void OnSelectedMonthChanged(string? value) => Recompute();
    partial void OnGroupingChanged(string value) => Recompute();

    // ---- log viewer ----
    public ObservableCollection<string> Tools { get; } = [];
    public ObservableCollection<string> Users { get; } = [];
    public IReadOnlyList<string> Statuses { get; } = [Any, RunLogReader.StatusComplete, RunLogReader.StatusFailed, RunLogReader.StatusIncomplete];
    public ObservableCollection<RunRecord> Events { get; } = [];
    [ObservableProperty] public partial string? ToolFilter { get; set; }
    [ObservableProperty] public partial string? UserFilter { get; set; }
    [ObservableProperty] public partial string? StatusFilter { get; set; }
    [ObservableProperty] public partial DateTime? FromDate { get; set; }
    [ObservableProperty] public partial DateTime? ToDate { get; set; }
    [ObservableProperty] public partial string EventCount { get; private set; } = "";

    partial void OnToolFilterChanged(string? value) => Recompute();
    partial void OnUserFilterChanged(string? value) => Recompute();
    partial void OnStatusFilterChanged(string? value) => Recompute();
    partial void OnFromDateChanged(DateTime? value) => Recompute();
    partial void OnToDateChanged(DateTime? value) => Recompute();

    [RelayCommand]
    private void ClearFilters()
    {
        ToolFilter = Any; UserFilter = Any; StatusFilter = Any; FromDate = null; ToDate = null;
    }

    private void Recompute()
    {
        var inMonth = UsageAggregator.InMonth(_all, SelectedMonth).ToList();
        Reset(UsageRows, UsageAggregator.Summarize(inMonth, Grouping));
        Total = $"Total: {inMonth.Count} run(s), ${inMonth.Sum(r => r.CostUsd):0.00}, " +
                $"{inMonth.Sum(r => r.InputTokens + r.OutputTokens):N0} tokens";

        IEnumerable<RunRecord> ev = _all;
        if (ToolFilter is { } t && t != Any) ev = ev.Where(r => r.Tool == t);
        if (UserFilter is { } u && u != Any) ev = ev.Where(r => string.Equals(r.User, u, StringComparison.OrdinalIgnoreCase));
        if (StatusFilter is { } st && st != Any) ev = ev.Where(r => r.Status == st);
        if (FromDate is { } f) ev = ev.Where(r => r.LocalStart.Date >= f.Date);
        if (ToDate is { } to) ev = ev.Where(r => r.LocalStart.Date <= to.Date);
        Events.Clear();
        foreach (var r in ev) Events.Add(r);
        EventCount = $"{Events.Count} of {_all.Count} run(s)";
    }
}

public sealed partial class LibrarySectionViewModel(AdminServices s) : ObservableObject
{
    public string LibraryPath => s.Settings.Load().CutSheetLibrary;
    [ObservableProperty] public partial string Status { get; private set; } = "";

    // TODO(P2): wire to W2's LibraryImporter once it is merged into dev (not there at the time of writing).
    [RelayCommand]
    private void ImportOldLibrary() =>
        Status = "Import old cut sheet library: coming with the library importer (not in this build yet).";

    // TODO(P2): wire to W2's LibraryImporter / AI GEN scan once merged.
    [RelayCommand]
    private void FindAiGenSheets() =>
        Status = "Find AI GEN sheets needing a manufacturer PDF: coming with the library importer (not in this build yet).";
}

public sealed class FlagsSectionViewModel(AdminServices s)
{
    public string Channel => s.Settings.Load().Channel;
    public IReadOnlyList<string> ToolLines => s.Catalog.Tools
        .Select(t => $"{t.Info.Department} / {t.Info.Title}  [{t.Info.Id}]" + (ToolCatalog.IsPlaceholder(t) ? "  (placeholder)" : ""))
        .ToList();
}

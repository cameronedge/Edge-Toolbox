using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Toolbox.App.Services;
using Toolbox.App.Services.Updates;
using Toolbox.App.ViewModels.Admin;
using Toolbox.Core;
using Toolbox.Tools;

namespace Toolbox.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private const int MaxRecent = 10;
    private readonly ISettingsStore _settingsStore;
    private readonly IKeyStore _keys;
    private readonly IProjectContextFactory _projects;
    private readonly ThemeService _theme;
    private readonly ShellContext _shell;
    private readonly IReadOnlyList<ITool> _tools;
    private readonly AdminServices _admin;
    private readonly AdminAccess _access;
    private readonly IUpdateService _updates;
    private bool _suppressRecent;

    public MainViewModel(ISettingsStore settingsStore, IKeyStore keys, IProjectContextFactory projects,
        ThemeService theme, ShellContext shell, ReviewPresenter review, ToolCatalog tools, AdminServices admin,
        AdminAccess access, IUpdateService updates, ProjectFilesViewModel files)
    {
        Review = review;
        Files = files;
        _settingsStore = settingsStore;
        _keys = keys;
        _projects = projects;
        _theme = theme;
        _shell = shell;
        _tools = tools.Tools;
        _admin = admin;
        _access = access;
        _updates = updates;
        _updates.Checked += (_, r) => ShowUpdate(r);
        Settings = settingsStore.Load();
        IsAdmin = access.IsCurrentUserAdmin();
        ThemeName = theme.Current;
        foreach (var p in Settings.RecentProjects) RecentProjects.Add(p);
        BuildDepartments();
        RefreshStatus();
    }

    public AppSettings Settings { get; private set; }
    /// <summary>Status bar Claude spend meter and its breakdown flyout.</summary>
    public UsageMeterViewModel Usage => _shell.Usage;
    /// <summary>Resolved by <see cref="AdminAccess"/> (company admin list; local flag only without a company folder or in DEBUG).</summary>
    public bool IsAdmin { get; private set; }
    public ReviewPresenter Review { get; }
    /// <summary>The Project files side pane (linked inputs and outputs of the open project).</summary>
    public ProjectFilesViewModel Files { get; }
    public ObservableCollection<string> RecentProjects { get; } = [];
    public ObservableCollection<DepartmentViewModel> Departments { get; } = [];
    public string Version { get; } = "v" + (Assembly.GetExecutingAssembly()
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0");

    [ObservableProperty] public partial DepartmentViewModel? SelectedDepartment { get; set; }
    [ObservableProperty] public partial ObservableObject? CurrentPage { get; private set; }
    [ObservableProperty] public partial IProjectContext? Project { get; private set; }
    [ObservableProperty] public partial string? SelectedRecent { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string ThemeName { get; private set; } = ThemeService.Light;
    [ObservableProperty] public partial string KeyStatus { get; private set; } = "";
    [ObservableProperty] public partial bool KeyIsSet { get; private set; }
    [ObservableProperty] public partial string Channel { get; private set; } = "";
    [ObservableProperty] public partial string ProjectStatus { get; private set; } = "No project open";

    /// <summary>The toggle shows the theme it switches to (label and icon).</summary>
    public string ThemeTarget => ThemeService.Other(ThemeName);
    public string ThemeGlyph => ThemeTarget == ThemeService.Dark ? "\uE708" : "\uE706"; // moon : sun
    partial void OnThemeNameChanged(string value) { OnPropertyChanged(nameof(ThemeTarget)); OnPropertyChanged(nameof(ThemeGlyph)); }

    private void BuildDepartments()
    {
        Departments.Clear();
        var open = new RelayCommand<RibbonButtonViewModel>(b =>
        {
            if (b is ToolButtonViewModel t) OpenTool(t.Tool);
            else if (b is AdminButtonViewModel a) OpenAdmin(a.Section);
        }, _ => !IsBusy);
        IReadOnlySet<string> hidden;
        try { hidden = IsAdmin ? new HashSet<string>() : _access.HiddenToolsForCurrentUser(); }
        catch (Exception) { hidden = new HashSet<string>(); }
        var visible = ToolVisibility.Filter(_tools, t => t.Info.Id, hidden, IsAdmin);
        foreach (var dept in Enum.GetValues<Department>())
        {
            if (dept == Department.Admin && !IsAdmin) continue;
            var groups = visible.Where(t => t.Info.Department == dept)
                .GroupBy(t => t.Info.Group)
                .Select(g => new ToolGroupViewModel(g.Key, g.Select(t => (RibbonButtonViewModel)new ToolButtonViewModel(t, open)).ToList()))
                .ToList();
            if (dept == Department.Admin)
                groups.Insert(0, new ToolGroupViewModel("Admin toolbox",
                    AdminSections.All.Select(s => (RibbonButtonViewModel)new AdminButtonViewModel(s.Name, s.Icon, s.Description, open)).ToList()));
            Departments.Add(new DepartmentViewModel(dept, groups));
        }
        SelectedDepartment = Departments.FirstOrDefault(d => d.Department == Department.Engineering) ?? Departments.FirstOrDefault();
    }

    public void OpenTool(ITool tool)
    {
        if (IsBusy) return;
        var page = new ToolPageViewModel(tool, _shell);
        page.RunningChanged += (_, running) => { IsBusy = running; if (!running) { Usage.Refresh(); _ = Files.RefreshAsync(); } };
        page.SettingsSaved += (_, _) => RefreshAccess();
        CurrentPage = page;
        _ = page.SetProjectAsync(Project);
    }

    /// <summary>Opens the Admin page at a section (admins only).</summary>
    public void OpenAdmin(string section)
    {
        if (IsBusy || !IsAdmin) return;
        if (CurrentPage is AdminViewModel a) a.Select(section);
        else CurrentPage = new AdminViewModel(_admin, Project, section);
    }

    [RelayCommand]
    private void CloseTool() { if (!IsBusy) CurrentPage = null; }

    // ---- Project picker ----

    partial void OnSelectedRecentChanged(string? value)
    {
        if (_suppressRecent || value is null) return;
        _ = OpenProjectAsync(value);
    }

    [RelayCommand]
    private async Task BrowseProject()
    {
        if (IsBusy) return;
        var picked = _shell.Dialogs.BrowseFolder("Pick the project folder (the one that contains \"Drafting\")", Project?.Root);
        if (picked is not null) await OpenProjectAsync(picked);
    }

    public async Task OpenProjectAsync(string folder)
    {
        if (IsBusy) return;
        var root = InputLocator.FindProjectRoot(folder);
        if (root is null)
        {
            _shell.Dialogs.ShowMessage("Not a project folder",
                $"\"{folder}\" doesn't contain a \"Drafting\" folder, and neither does any folder above it.\n\n" +
                "Pick the project's top folder (the one that contains \"Drafting\").");
            SetSelectedRecentSilently(Project?.Root);
            return;
        }
        Project = _projects.Open(root);
        ProjectStatus = Project.Root;
        Files.SetProject(Project);
        AddRecent(Project.Root);
        _shell.AdminLog.Record("project.open", Project.Name);
        if (CurrentPage is ToolPageViewModel page) await page.SetProjectAsync(Project);
        else if (CurrentPage is AdminViewModel admin) CurrentPage = new AdminViewModel(_admin, Project, AdminSections.All[admin.SelectedIndex].Name);
    }

    private void AddRecent(string root)
    {
        var list = Settings.RecentProjects;
        list.RemoveAll(p => string.Equals(p, root, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, root);
        if (list.Count > MaxRecent) list.RemoveRange(MaxRecent, list.Count - MaxRecent);
        SaveSettings();
        _suppressRecent = true;
        RecentProjects.Clear();
        foreach (var p in list) RecentProjects.Add(p);
        SelectedRecent = root;
        _suppressRecent = false;
    }

    private void SetSelectedRecentSilently(string? value)
    {
        _suppressRecent = true;
        SelectedRecent = value;
        _suppressRecent = false;
    }

    // ---- Theme, settings, status ----

    [RelayCommand]
    private void ToggleTheme()
    {
        ThemeName = _theme.Toggle();
        Settings = _settingsStore.Load();
    }

    [RelayCommand]
    private void OpenSettings()
    {
        if (!_shell.Dialogs.ShowSettings()) { RefreshStatus(); return; }
        RefreshAccess();
    }

    /// <summary>Re-reads settings, admin status and tool visibility (after Settings or the setup wizard).</summary>
    public void RefreshAccess()
    {
        Settings = _settingsStore.Load();
        IsAdmin = _access.IsCurrentUserAdmin();
        if (!IsBusy) BuildDepartments();
        if (!IsAdmin && CurrentPage is AdminViewModel) CurrentPage = null;
        RefreshStatus();
    }

    // ---- What's new (once, after an update) ----

    [ObservableProperty] public partial string WhatsNewTitle { get; private set; } = "";
    [ObservableProperty] public partial string WhatsNewText { get; private set; } = "";

    public void ShowWhatsNew(string version, string notes)
    {
        WhatsNewTitle = $"What's new in {Brand.Name} {version}";
        WhatsNewText = notes;
    }

    [RelayCommand]
    private void DismissWhatsNew() => WhatsNewText = "";

    // ---- Updates ----

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ApplyUpdateCommand))]
    public partial bool UpdateAvailable { get; private set; }
    [ObservableProperty] public partial string UpdateText { get; private set; } = "";

    private void ShowUpdate(UpdateCheckResult r)
    {
        // Only a downloaded update shows; feed problems stay silent (retried later).
        if (r.IsAvailable) { UpdateAvailable = true; UpdateText = r.Message; }
        else if (_updates.ReadyVersion is null) { UpdateAvailable = false; UpdateText = ""; }
    }

    /// <summary>One background check (and download): silent unless an update is ready.</summary>
    public async Task<UpdateCheckResult?> CheckForUpdatesAsync()
    {
        try { return await _updates.CheckAsync(); }
        catch (Exception) { return null; /* never block startup on the update feed */ }
    }

    /// <summary>Checks at startup, then every 4 hours (30 minutes after the feed couldn't be reached).</summary>
    public async Task RunUpdateLoopAsync(Func<TimeSpan, CancellationToken, Task>? delay = null, CancellationToken ct = default)
    {
        delay ??= Task.Delay;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var r = await CheckForUpdatesAsync();
                await delay(UpdateSchedule.Next(r), ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private bool CanApplyUpdate() => UpdateAvailable && !IsBusy;

    /// <summary>Restarts into the downloaded update. Never while a tool is running.</summary>
    [RelayCommand(CanExecute = nameof(CanApplyUpdate))]
    private void ApplyUpdate()
    {
        if (IsBusy)
        {
            _shell.Dialogs.ShowMessage("Update", "A tool is running. Restart to update when it finishes.");
            return;
        }
        try { _updates.RestartToApply(); }
        catch (Exception e)
        {
            _shell.Dialogs.ShowMessage("Update", "The update couldn't be applied now: " + e.Message +
                "\n\nIt will be applied the next time " + Brand.Name + " starts.");
        }
    }

    /// <summary>On a normal exit, a downloaded update is applied silently (never while a tool runs).</summary>
    public void OnExiting()
    {
        if (!IsBusy && UpdateAvailable) _updates.ApplyOnExit();
    }

    public void RefreshStatus()
    {
        KeyIsSet = !string.IsNullOrEmpty(_keys.GetApiKey());
        KeyStatus = $"API key: {(KeyIsSet ? "set" : "not set")} ({_keys.KeySource})";
        Channel = "Channel: " + Settings.Channel;
        Usage.Refresh();
    }

    private void SaveSettings() => _settingsStore.Save(Settings);

    partial void OnIsBusyChanged(bool value)
    {
        ApplyUpdateCommand.NotifyCanExecuteChanged();
        foreach (var d in Departments)
            foreach (var g in d.Groups)
                foreach (var t in g.Tools) t.Open.NotifyCanExecuteChanged();
    }
}

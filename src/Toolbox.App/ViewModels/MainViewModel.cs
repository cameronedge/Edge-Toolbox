using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Toolbox.App.Services;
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
    private bool _suppressRecent;

    public MainViewModel(ISettingsStore settingsStore, IKeyStore keys, IProjectContextFactory projects,
        ThemeService theme, ShellContext shell, ReviewPresenter review, ToolCatalog tools, AdminServices admin)
    {
        Review = review;
        _settingsStore = settingsStore;
        _keys = keys;
        _projects = projects;
        _theme = theme;
        _shell = shell;
        _tools = tools.Tools;
        _admin = admin;
        Settings = settingsStore.Load();
        ThemeName = theme.Current;
        foreach (var p in Settings.RecentProjects) RecentProjects.Add(p);
        BuildDepartments();
        RefreshStatus();
    }

    public AppSettings Settings { get; private set; }
    public ReviewPresenter Review { get; }
    public ObservableCollection<string> RecentProjects { get; } = [];
    public ObservableCollection<DepartmentViewModel> Departments { get; } = [];
    public string Version { get; } = "v" + (Assembly.GetExecutingAssembly()
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0");

    [ObservableProperty] public partial DepartmentViewModel? SelectedDepartment { get; set; }
    [ObservableProperty] public partial ObservableObject? CurrentPage { get; private set; }
    [ObservableProperty] public partial IProjectContext? Project { get; private set; }
    [ObservableProperty] public partial string? SelectedRecent { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string ThemeName { get; private set; } = "System";
    [ObservableProperty] public partial string KeyStatus { get; private set; } = "";
    [ObservableProperty] public partial bool KeyIsSet { get; private set; }
    [ObservableProperty] public partial string Channel { get; private set; } = "";
    [ObservableProperty] public partial string ProjectStatus { get; private set; } = "No project open";

    public string ThemeGlyph => ThemeName switch { "Light" => "", "Dark" => "", _ => "" };
    partial void OnThemeNameChanged(string value) => OnPropertyChanged(nameof(ThemeGlyph));

    private void BuildDepartments()
    {
        Departments.Clear();
        var open = new RelayCommand<RibbonButtonViewModel>(b =>
        {
            if (b is ToolButtonViewModel t) OpenTool(t.Tool);
            else if (b is AdminButtonViewModel a) OpenAdmin(a.Section);
        }, _ => !IsBusy);
        foreach (var dept in Enum.GetValues<Department>())
        {
            if (dept == Department.Admin && !Settings.IsAdmin) continue;
            var groups = _tools.Where(t => t.Info.Department == dept)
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
        page.RunningChanged += (_, running) => IsBusy = running;
        CurrentPage = page;
        _ = page.SetProjectAsync(Project);
    }

    /// <summary>Opens the Admin page at a section (admins only).</summary>
    public void OpenAdmin(string section)
    {
        if (IsBusy || !Settings.IsAdmin) return;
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
    private void CycleTheme()
    {
        ThemeName = _theme.Cycle();
        Settings = _settingsStore.Load();
    }

    [RelayCommand]
    private void OpenSettings()
    {
        if (!_shell.Dialogs.ShowSettings()) { RefreshStatus(); return; }
        var wasAdmin = Settings.IsAdmin;
        Settings = _settingsStore.Load();
        if (wasAdmin != Settings.IsAdmin && !IsBusy) BuildDepartments();
        if (!Settings.IsAdmin && CurrentPage is AdminViewModel) CurrentPage = null;
        RefreshStatus();
    }

    public void RefreshStatus()
    {
        KeyIsSet = !string.IsNullOrEmpty(_keys.GetApiKey());
        KeyStatus = $"API key: {(KeyIsSet ? "set" : "not set")} ({_keys.KeySource})";
        Channel = "Channel: " + Settings.Channel;
    }

    private void SaveSettings() => _settingsStore.Save(Settings);

    partial void OnIsBusyChanged(bool value)
    {
        foreach (var d in Departments)
            foreach (var g in d.Groups)
                foreach (var t in g.Tools) t.Open.NotifyCanExecuteChanged();
    }
}

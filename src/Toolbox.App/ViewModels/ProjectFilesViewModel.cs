using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Toolbox.App.Services;
using Toolbox.Core;

namespace Toolbox.App.ViewModels;

/// <summary>One file in the Project files pane (a linked input, an output, or an archived version of an output).</summary>
public sealed partial class FileRowViewModel : ObservableObject
{
    internal FileRowViewModel(ProjectFilesViewModel owner, string path, string? projectRoot)
    {
        Owner = owner;
        Path = path;
        FileName = System.IO.Path.GetFileName(path);
        var folder = System.IO.Path.GetDirectoryName(path) ?? "";
        FolderText = projectRoot is not null && folder.StartsWith(projectRoot, StringComparison.OrdinalIgnoreCase)
            ? folder[projectRoot.Length..].TrimStart('\\', '/')
            : folder;
        if (FolderText.Length == 0) FolderText = folder;
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        IsPdf = ext == ".pdf";
        Glyph = ext switch
        {
            ".pdf" => "\uEA90",
            ".xlsx" or ".xlsm" or ".xls" or ".csv" => "\uE80A",
            ".dwg" or ".dxf" => "\uE8B9",
            _ => "\uE8A5",
        };
    }

    public ProjectFilesViewModel Owner { get; }
    public string Path { get; }
    public string FileName { get; }
    /// <summary>The folder, relative to the project root when it is inside it.</summary>
    public string FolderText { get; }
    public string Glyph { get; }
    public bool IsPdf { get; }
    public string Role { get; init; } = "";
    public bool IsMissing { get; init; }
    public DateTime? Modified { get; init; }
    public string ModifiedText => Modified is { } m ? ProjectFilesViewModel.When(m) : IsMissing ? "Missing" : "";
    /// <summary>"Role  ·  date" (either part may be empty).</summary>
    public string Caption => string.Join("  ·  ", new[] { Role, ModifiedText }.Where(s => s.Length > 0));
    /// <summary>Second caption line: the run that made an output, or how an input is known.</summary>
    public string Detail { get; init; } = "";
    public string Tooltip => IsMissing ? Path + "\nThe file is no longer there." : Path;
    public bool CanView => IsPdf && !IsMissing;

    // Output rows only.
    public ObservableCollection<FileRowViewModel> Archived { get; } = [];
    public bool HasArchived => Archived.Count > 0;
    public string ArchivedHeader => Archived.Count == 1 ? "1 older version" : $"{Archived.Count} older versions";
    [ObservableProperty] public partial bool IsExpanded { get; set; }
    partial void OnIsExpandedChanged(bool value) => Owner.RememberExpanded(Path, value);
}

public sealed class OutputGroupViewModel(string toolId, string title, IReadOnlyList<FileRowViewModel> files)
{
    public string ToolId { get; } = toolId;
    public string Title { get; } = title;
    public IReadOnlyList<FileRowViewModel> Files { get; } = files;
    public string CountText => Files.Count == 1 ? "1 file" : $"{Files.Count} files";
}

/// <summary>
/// The Project files pane: the project's linked input documents and everything Edge Kit produced, grouped by tool.
/// Rebuilt when the project changes, after each run, and (debounced) when files in Drafting change.
/// </summary>
public sealed partial class ProjectFilesViewModel : ObservableObject, IDisposable
{
    private static readonly Regex Parenthetical = new(@"\s*\([^)]*\)", RegexOptions.CultureInvariant);
    private readonly ProjectFilesService _service;
    private readonly IFileLauncher _launcher;
    private readonly Func<string, ProjectFolderWatcher?> _watcherFactory;
    private readonly HashSet<string> _expanded = new(StringComparer.OrdinalIgnoreCase);
    private ProjectFolderWatcher? _watcher;
    private CancellationTokenSource? _cts;
    private int _generation;

    public ProjectFilesViewModel(ProjectFilesService service, IFileLauncher launcher,
        Func<string, ProjectFolderWatcher?>? watcherFactory = null)
    {
        _service = service;
        _launcher = launcher;
        _watcherFactory = watcherFactory ?? (folder => new ProjectFolderWatcher(folder));
    }

    public ObservableCollection<FileRowViewModel> Linked { get; } = [];
    public ObservableCollection<OutputGroupViewModel> Outputs { get; } = [];

    [ObservableProperty] public partial IProjectContext? Project { get; private set; }
    [ObservableProperty] public partial bool IsLoading { get; private set; }
    [ObservableProperty] public partial string StatusText { get; private set; } = "";
    [ObservableProperty] public partial string? Error { get; private set; }
    [ObservableProperty] public partial bool IsOpen { get; set; } = true;
    /// <summary>The pane shows while a project is open and the user hasn't hidden it.</summary>
    public bool ShowPane => IsOpen && Project is not null;
    partial void OnIsOpenChanged(bool value) => OnPropertyChanged(nameof(ShowPane));
    partial void OnProjectChanged(IProjectContext? value) => OnPropertyChanged(nameof(ShowPane));
    public int OutputCount => Outputs.Sum(g => g.Files.Count);
    public bool HasLinked => Linked.Count > 0;
    public bool HasOutputs => Outputs.Count > 0;

    /// <summary>Opens a PDF in the in-app viewer (set by the shell). Null hides "Open in viewer".</summary>
    public Action<string>? OpenInViewer { get; set; }

    /// <summary>Completes when the latest refresh has been applied (tests).</summary>
    public Task Loaded { get; private set; } = Task.CompletedTask;

    public void SetProject(IProjectContext? project)
    {
        _watcher?.Dispose();
        _watcher = null;
        _expanded.Clear();
        Project = project;
        if (project is null)
        {
            _cts?.Cancel();
            Linked.Clear(); Outputs.Clear();
            StatusText = ""; Error = null;
            NotifyCounts();
            return;
        }
        try
        {
            _watcher = _watcherFactory(System.IO.Path.Combine(project.Root, ProjectLocator.MarkerFolder));
            if (_watcher is not null) _watcher.Changed += (_, _) => UiPost.Post(() => _ = RefreshAsync());
        }
        catch (Exception) { _watcher = null; }
        _ = RefreshAsync();
    }

    [RelayCommand]
    public Task RefreshAsync()
    {
        var project = Project;
        if (project is null) return Task.CompletedTask;
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        var gen = ++_generation;
        IsLoading = true;
        Loaded = Run();
        return Loaded;

        async Task Run()
        {
            ProjectFileIndex index;
            try { index = await _service.LoadAsync(project, cts.Token).ConfigureAwait(true); }
            catch (OperationCanceledException) { return; }
            catch (Exception e)
            {
                if (gen != _generation) return;
                Error = "The file lists couldn't be read: " + e.Message;
                IsLoading = false;
                return;
            }
            if (gen != _generation || !ReferenceEquals(project, Project)) return;
            Apply(project, index);
            IsLoading = false;
        }
    }

    private void Apply(IProjectContext project, ProjectFileIndex index)
    {
        Error = null;
        var root = project.Root;
        Linked.Clear();
        foreach (var f in index.Linked)
        {
            Linked.Add(new FileRowViewModel(this, f.Path, root)
            {
                Role = CleanLabel(f.Role),
                IsMissing = f.IsMissing,
                Modified = f.Modified,
                Detail = f.LastUsed is { } used
                    ? $"Used {When(used.LocalDateTime)} by {string.Join(", ", f.Tools.Select(_service.ToolTitle))}"
                    : f.Source == "found" ? "Found by the tools' input rules" : "From the saved narrative columns",
            });
        }

        Outputs.Clear();
        foreach (var g in index.Outputs)
        {
            var rows = new List<FileRowViewModel>();
            foreach (var f in g.Files)
            {
                var row = new FileRowViewModel(this, f.Path, root)
                {
                    Role = "",
                    IsMissing = f.IsMissing,
                    Modified = f.Modified ?? f.Written.LocalDateTime,
                    Detail = $"Run {f.RunId}" + f.RunStatus switch { "fail" => " · run failed", "running" => " · not finished", _ => "" },
                };
                foreach (var a in f.Archived)
                    row.Archived.Add(new FileRowViewModel(this, a.Path, root)
                    {
                        Role = "Older version",
                        Modified = a.Modified,
                        Detail = a.ArchivedOn is { } on ? "Archived " + When(on) : "Archived",
                    });
                row.IsExpanded = _expanded.Contains(f.Path);
                rows.Add(row);
            }
            Outputs.Add(new OutputGroupViewModel(g.ToolId, CleanLabel(_service.ToolTitle(g.ToolId)), rows));
        }
        StatusText = $"Updated {DateTime.Now:h:mm tt}";
        NotifyCounts();
    }

    private void NotifyCounts()
    {
        OnPropertyChanged(nameof(OutputCount));
        OnPropertyChanged(nameof(HasLinked));
        OnPropertyChanged(nameof(HasOutputs));
    }

    internal void RememberExpanded(string path, bool expanded)
    {
        if (expanded) _expanded.Add(path); else _expanded.Remove(path);
    }

    /// <summary>UI labels carry no "(text)" asides.</summary>
    internal static string CleanLabel(string s) => Parenthetical.Replace(s, "").Trim();

    internal static string When(DateTime t) =>
        t.Date == DateTime.Today ? "today " + t.ToString("h:mm tt", CultureInfo.CurrentCulture)
        : t.ToString("MMM d, yyyy h:mm tt", CultureInfo.CurrentCulture);

    // ------------------------------------------------------------------ actions

    [RelayCommand]
    private void Open(FileRowViewModel? row) => Try(row, p => _launcher.Open(p), needsFile: true);

    [RelayCommand]
    private void ShowInFolder(FileRowViewModel? row) => Try(row, p => _launcher.ShowInFolder(p), needsFile: false);

    [RelayCommand]
    private void CopyPath(FileRowViewModel? row) => Try(row, p => _launcher.CopyPath(p), needsFile: false);

    [RelayCommand]
    private void View(FileRowViewModel? row)
    {
        if (row is null) return;
        if (!row.IsPdf) { Open(row); return; }
        if (OpenInViewer is null) { Open(row); return; }
        Try(row, p => OpenInViewer(p), needsFile: true);
    }

    private void Try(FileRowViewModel? row, Action<string> action, bool needsFile)
    {
        if (row is null) return;
        if (needsFile && !File.Exists(row.Path))
        {
            Error = $"\"{row.FileName}\" is no longer at {row.FolderText}.";
            return;
        }
        try { action(row.Path); Error = null; }
        catch (Exception e) { Error = $"Couldn't open \"{row.FileName}\": {e.Message}"; }
    }

    [RelayCommand]
    private void TogglePane() => IsOpen = !IsOpen;

    public void Dispose()
    {
        _cts?.Cancel();
        _watcher?.Dispose();
    }
}

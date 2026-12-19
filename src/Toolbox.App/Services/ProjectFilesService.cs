using System.Diagnostics;
using System.Windows;
using Toolbox.Core;
using Toolbox.Tools;

namespace Toolbox.App.Services;

/// <summary>Builds a project's file lists: run logs + narrative map (core scanner) + the files each tool's input rules pick.</summary>
public sealed class ProjectFilesService
{
    /// <summary>Tool Id the in-app PDF viewer logs its markup saves under (a run with one output).</summary>
    public const string MarkupToolId = "pdf-markup";

    private readonly IReadOnlyList<ITool> _tools;
    private readonly Dictionary<string, string> _titles;

    public ProjectFilesService(ToolCatalog catalog) : this(catalog.Tools) { }

    public ProjectFilesService(IReadOnlyList<ITool> tools)
    {
        _tools = tools.Where(t => !ToolCatalog.IsPlaceholder(t)).ToList();
        _titles = tools.GroupBy(t => t.Info.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Info.Title, StringComparer.OrdinalIgnoreCase);
        _titles[MarkupToolId] = "Markups";
    }

    public string ToolTitle(string id) => _titles.TryGetValue(id, out var t) ? t : id.Length == 0 ? "Other" : id;

    /// <summary>The file each tool input rule would pre-select now (read-only enumeration).</summary>
    public IReadOnlyList<LinkedFileHint> Hints(IProjectContext project, CancellationToken ct = default)
    {
        var hints = new List<LinkedFileHint>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in _tools.SelectMany(t => t.Info.Inputs))
        {
            ct.ThrowIfCancellationRequested();
            if (spec.StandardFolder is null) continue;
            var rule = $"{spec.StandardFolder}|{spec.NamePattern}|{string.Join(",", spec.Extensions)}|{spec.PickLargestOrNewest}";
            if (!seen.Add(rule)) continue;
            LocateResult r;
            try { r = InputLocator.Locate(project.Root, spec, ct); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            if (r.Status == LocateStatus.Found && r.Path is not null) hints.Add(new LinkedFileHint(r.Path, spec.Label));
        }
        return hints;
    }

    public Task<ProjectFileIndex> LoadAsync(IProjectContext project, CancellationToken ct = default) =>
        Task.Run(() => ProjectFileScanner.Build(project, Hints(project, ct), ct), ct);
}

/// <summary>Opens files for the file lists (the shell implementation uses Explorer and the clipboard).</summary>
public interface IFileLauncher
{
    void Open(string path);
    void ShowInFolder(string path);
    void CopyPath(string path);
}

public sealed class ShellFileLauncher : IFileLauncher
{
    public void Open(string path) =>
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    public void ShowInFolder(string path)
    {
        var args = File.Exists(path) ? $"/select,\"{path}\"" : $"\"{Path.GetDirectoryName(path)}\"";
        Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
    }

    public void CopyPath(string path)
    {
        try { Clipboard.SetText(path); }
        catch (System.Runtime.InteropServices.ExternalException) { /* clipboard busy: try once more */ Clipboard.SetDataObject(path, true); }
    }
}

/// <summary>
/// Watches a project's Drafting folder (run logs included) and raises <see cref="Changed"/> once things settle
/// (debounced). SafeFileWriter's hidden staging files are ignored.
/// </summary>
public sealed class ProjectFolderWatcher : IDisposable
{
    private readonly FileSystemWatcher? _watcher;
    private readonly Timer _timer;
    private readonly TimeSpan _delay;
    private int _disposed;

    public ProjectFolderWatcher(string folder, TimeSpan? delay = null)
    {
        _delay = delay ?? TimeSpan.FromSeconds(1.5);
        _timer = new Timer(_ => { if (_disposed == 0) Changed?.Invoke(this, EventArgs.Empty); });
        if (!Directory.Exists(folder)) return;
        try
        {
            _watcher = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            _watcher.Created += OnEvent;
            _watcher.Deleted += OnEvent;
            _watcher.Changed += OnEvent;
            _watcher.Renamed += OnEvent;
            _watcher.Error += (_, _) => Poke();
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            _watcher = null; // a drive that can't be watched: the lists still refresh after each run
        }
    }

    public bool IsWatching => _watcher is not null;
    public event EventHandler? Changed;

    private void OnEvent(object sender, FileSystemEventArgs e)
    {
        if (Path.GetFileName(e.FullPath).StartsWith(".~tbx-", StringComparison.Ordinal)) return;
        Poke();
    }

    /// <summary>Restarts the debounce timer.</summary>
    public void Poke()
    {
        if (_disposed != 0) return;
        try { _timer.Change(_delay, Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _watcher?.Dispose();
        _timer.Dispose();
    }
}

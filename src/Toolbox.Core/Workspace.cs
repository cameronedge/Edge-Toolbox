using System.Globalization;

namespace Toolbox.Core;

/// <summary>
/// Scratch space outside project folders: %LOCALAPPDATA%\EdgeToolbox\work\&lt;toolId&gt;-&lt;timestamp&gt;\.
/// Deleting is allowed here (and only here). Run folders older than <see cref="MaxAge"/> are cleaned
/// the first time a run folder is created in a session.
/// </summary>
public sealed class Workspace : IWorkspace
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);
    private readonly Func<DateTime> _clock;
    private int _cleaned;

    /// <param name="root">Workspace root (tests inject a temp folder). Default %LOCALAPPDATA%\EdgeToolbox\work.</param>
    public Workspace(string? root = null, Func<DateTime>? clock = null)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root ?? AppPaths.WorkRoot));
        _clock = clock ?? (() => DateTime.Now);
    }

    public string Root { get; }

    public string NewRunFolder(string toolId)
    {
        Directory.CreateDirectory(Root);
        if (Interlocked.Exchange(ref _cleaned, 1) == 0) CleanupOld();

        var stamp = _clock().ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        var baseName = $"{AppPaths.SafeFileSegment(toolId)}-{stamp}";
        var path = Path.Combine(Root, baseName);
        for (var n = 2; Directory.Exists(path); n++) path = Path.Combine(Root, $"{baseName}-{n}");
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>A new, unused file path in the run folder (the file is not created).</summary>
    public string TempFile(string runFolder, string extension)
    {
        EnsureInside(runFolder);
        Directory.CreateDirectory(runFolder);
        var ext = string.IsNullOrEmpty(extension) ? "" : extension.StartsWith('.') ? extension : "." + extension;
        return Path.Combine(runFolder, $"{Guid.NewGuid():N}{ext}");
    }

    /// <summary>Deletes a run folder of this workspace. Refuses any path outside <see cref="Root"/>.</summary>
    public void DeleteRunFolder(string runFolder)
    {
        EnsureInside(runFolder);
        if (Directory.Exists(runFolder)) Directory.Delete(runFolder, recursive: true);
    }

    /// <summary>Deletes run folders whose last change is older than <paramref name="maxAge"/>. Returns how many.</summary>
    public int CleanupOld(TimeSpan? maxAge = null)
    {
        if (!Directory.Exists(Root)) return 0;
        var cutoff = _clock() - (maxAge ?? MaxAge);
        var removed = 0;
        foreach (var dir in new DirectoryInfo(Root).EnumerateDirectories())
        {
            try
            {
                if (dir.LastWriteTime >= cutoff || dir.CreationTime >= cutoff) continue;
                // A reparse point (junction/link) is unlinked, never followed.
                if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) dir.Delete();
                else dir.Delete(recursive: true);
                removed++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // In use (e.g. a run still going, or a file open in AutoCAD): try again next time.
            }
        }
        return removed;
    }

    private void EnsureInside(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"\"{full}\" is not inside the Toolbox workspace ({Root}).");
    }
}

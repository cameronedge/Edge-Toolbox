namespace Toolbox.Core;

/// <summary>An open project folder. A project root is a folder that contains "Drafting".</summary>
public sealed class ProjectContext : IProjectContext
{
    public ProjectContext(string root)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        Name = Path.GetFileName(Root);
    }

    public string Root { get; }
    public string Name { get; }

    public string PathOf(string standardKey)
    {
        if (!FolderStandard.RelativePaths.TryGetValue(standardKey, out var rel))
            throw new ArgumentException($"Unknown standard folder key '{standardKey}'.", nameof(standardKey));
        return Path.Combine(Root, rel);
    }

    /// <summary>Standard folders that don't exist yet (absolute paths, parents first). Creates nothing.</summary>
    public IReadOnlyList<string> MissingStandardFolders() =>
        FolderStandard.RelativePaths.Values
            .OrderBy(r => r.Length).ThenBy(r => r, StringComparer.OrdinalIgnoreCase)
            .Select(r => Path.Combine(Root, r))
            .Where(p => !Directory.Exists(p))
            .ToList();

    /// <summary>Creates only the missing standard folders and returns them. Never moves or renames anything.</summary>
    public IReadOnlyList<string> EnsureStandardFolders()
    {
        var created = new List<string>();
        foreach (var path in MissingStandardFolders())
        {
            if (Directory.Exists(path)) continue;
            Directory.CreateDirectory(path);
            created.Add(path);
        }

        // _Toolbox is app data: keep it out of the users' way.
        var toolbox = PathOf(FolderStandard.ToolboxData);
        if (created.Contains(toolbox))
        {
            try { File.SetAttributes(toolbox, File.GetAttributes(toolbox) | FileAttributes.Hidden); }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return created;
    }

    /// <summary>
    /// Early builds kept run logs and project rules in "&lt;project&gt;\_Toolbox". Moves that folder's contents to
    /// the current location under Drafting\1 Shop CAD Files\_Assets. Files are moved, never deleted; a file that
    /// already exists at the new location stays in the old folder. The old folder is removed only once it's empty.
    /// Returns true if the old folder is gone afterwards (or never existed).
    /// </summary>
    public bool MoveLegacyToolboxFolder()
    {
        var legacy = Path.Combine(Root, FolderStandard.LegacyToolboxRelative);
        if (!Directory.Exists(legacy)) return true;
        var target = PathOf(FolderStandard.ToolboxData);
        try
        {
            if (!Directory.Exists(target))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                Directory.Move(legacy, target);
                return true;
            }
            foreach (var file in Directory.EnumerateFiles(legacy, "*", SearchOption.AllDirectories).ToList())
            {
                var dest = Path.Combine(target, Path.GetRelativePath(legacy, file));
                if (File.Exists(dest)) continue; // keep both: never overwrite
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Move(file, dest);
            }
            if (Directory.EnumerateFiles(legacy, "*", SearchOption.AllDirectories).Any()) return false;
            Directory.Delete(legacy, recursive: true); // safe-write-ok: only empty folders remain (every file was moved above)
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public override string ToString() => Root;
}

public static class ProjectLocator
{
    public const string MarkerFolder = "Drafting";

    /// <summary>True if the folder is a project root (it contains "Drafting").</summary>
    public static bool IsProjectRoot(string folder) =>
        Directory.Exists(Path.Combine(folder, MarkerFolder));

    /// <summary>
    /// Opens the project that holds <paramref name="path"/>: the folder itself, or the nearest parent
    /// that contains "Drafting". A file path is accepted too. Returns null if no project root is found.
    /// </summary>
    public static ProjectContext? TryOpen(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string full;
        try { full = Path.GetFullPath(path.Trim().Trim('"')); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }

        var dir = Directory.Exists(full) ? new DirectoryInfo(full)
                : File.Exists(full) ? new FileInfo(full).Directory
                : null;
        for (; dir is not null; dir = dir.Parent)
        {
            // Walking up from inside "...\Drafting\x": the folder named Drafting is not itself a root.
            if (IsProjectRoot(dir.FullName))
            {
                var project = new ProjectContext(dir.FullName);
                project.MoveLegacyToolboxFolder();
                return project;
            }
        }
        return null;
    }
}

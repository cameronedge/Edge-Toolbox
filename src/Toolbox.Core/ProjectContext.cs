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
            if (IsProjectRoot(dir.FullName)) return new ProjectContext(dir.FullName);
        }
        return null;
    }
}

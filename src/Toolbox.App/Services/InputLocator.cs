using System.IO;
using Toolbox.Core;
using Toolbox.Tools;

namespace Toolbox.App.Services;

public enum LocateStatus { Found, NotFound, FolderMissing, Ambiguous, NoRule }

public sealed record LocateResult(LocateStatus Status, string? Path, int CandidateCount, string SearchedFolder, string Message);

/// <summary>
/// Pre-selects a file for an <see cref="InputSpec"/>: searches FolderStandard.RelativePaths[StandardFolder]
/// under the project root recursively (skipping Archive folders) for NamePattern + allowed extensions.
/// With PickLargestOrNewest the largest file wins (ties: newest); otherwise a single match is required.
/// Read-only: it only enumerates.
/// </summary>
public static class InputLocator
{
    public static LocateResult Locate(string projectRoot, InputSpec spec, CancellationToken ct = default)
    {
        if (spec.StandardFolder is null || !FolderStandard.RelativePaths.TryGetValue(spec.StandardFolder, out var rel))
            return new(LocateStatus.NoRule, null, 0, "", "Browse or drop a file.");

        var folder = Path.Combine(projectRoot, rel);
        if (!Directory.Exists(folder))
            return new(LocateStatus.FolderMissing, null, 0, folder, $"Folder not found: {rel}");

        var candidates = FindCandidates(folder, spec, ct);
        if (candidates.Count == 0)
            return new(LocateStatus.NotFound, null, 0, folder, $"No match for \"{spec.NamePattern ?? "*"}\" in {rel}");

        if (candidates.Count == 1)
            return new(LocateStatus.Found, candidates[0].FullName, 1, folder, $"Found in {rel}");

        if (spec.PickLargestOrNewest)
        {
            var best = candidates.OrderByDescending(f => f.Length).ThenByDescending(f => f.LastWriteTimeUtc).First();
            return new(LocateStatus.Found, best.FullName, candidates.Count, folder,
                $"Largest of {candidates.Count} matches in {rel}. Please confirm.");
        }

        return new(LocateStatus.Ambiguous, null, candidates.Count, folder,
            $"{candidates.Count} matches in {rel}. Pick one.");
    }

    public static List<FileInfo> FindCandidates(string folder, InputSpec spec, CancellationToken ct = default)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MatchCasing = MatchCasing.CaseInsensitive,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        };
        var result = new List<FileInfo>();
        foreach (var path in Directory.EnumerateFiles(folder, spec.NamePattern ?? "*", options))
        {
            ct.ThrowIfCancellationRequested();
            if (!HasAllowedExtension(path, spec.Extensions)) continue;
            if (IsInArchive(folder, path)) continue;
            result.Add(new FileInfo(path));
        }
        return result;
    }

    public static bool HasAllowedExtension(string path, IReadOnlyList<string> extensions) =>
        extensions.Count == 0 ||
        extensions.Any(e => path.EndsWith(e.StartsWith('.') ? e : "." + e, StringComparison.OrdinalIgnoreCase));

    private static bool IsInArchive(string root, string path)
    {
        var rel = Path.GetRelativePath(root, Path.GetDirectoryName(path)!);
        return rel.Split(Path.DirectorySeparatorChar)
            .Any(seg => seg.Equals("Archive", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The project root is the folder that contains "Drafting". Accepts the root itself, the Drafting
    /// folder, or any folder below it. Returns null if no ancestor contains "Drafting".
    /// </summary>
    public static string? FindProjectRoot(string picked)
    {
        var dir = new DirectoryInfo(Path.GetFullPath(picked));
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "Drafting"))) return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}

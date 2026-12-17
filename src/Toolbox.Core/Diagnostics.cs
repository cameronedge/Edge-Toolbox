using System.Text.RegularExpressions;

namespace Toolbox.Core;

/// <summary>Finds the AutoCAD Core Console of a full AutoCAD install (LT has none).</summary>
public static partial class AutoCadLocator
{
    public const string DefaultAutodeskRoot = @"C:\Program Files\Autodesk";

    [GeneratedRegex(@"^AutoCAD (20\d\d)$", RegexOptions.IgnoreCase)]
    private static partial Regex FullAutoCadFolder();

    /// <summary>
    /// Newest "AutoCAD 20xx\accoreconsole.exe" under <paramref name="autodeskRoot"/>, or null.
    /// "AutoCAD LT 20xx" folders never match (LT ships no Core Console).
    /// </summary>
    public static string? FindCoreConsole(string? autodeskRoot = null)
    {
        var root = autodeskRoot ?? DefaultAutodeskRoot;
        try
        {
            if (!Directory.Exists(root)) return null;
            return Directory.EnumerateDirectories(root)
                .Select(d => (Dir: d, M: FullAutoCadFolder().Match(Path.GetFileName(d))))
                .Where(x => x.M.Success)
                .OrderByDescending(x => int.Parse(x.M.Groups[1].Value))
                .Select(x => Path.Combine(x.Dir, "accoreconsole.exe"))
                .FirstOrDefault(File.Exists);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>"AutoCAD 2027" from a Core Console path.</summary>
    public static string? VersionName(string? accoreconsolePath) =>
        accoreconsolePath is null ? null : Path.GetFileName(Path.GetDirectoryName(accoreconsolePath));
}

public sealed class Diagnostics : IDiagnostics
{
    public const long MinFreeBytes = 2L * 1024 * 1024 * 1024;
    private const int FILE_ATTRIBUTE_OFFLINE = 0x1000;
    private const int FILE_ATTRIBUTE_RECALL_ON_OPEN = 0x40000;
    private const int FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS = 0x400000;
    private static readonly TimeSpan ReachTimeout = TimeSpan.FromSeconds(4);

    private readonly ISettingsStore _settings;
    private readonly IKeyStore _keys;
    private readonly string? _autodeskRoot;
    private readonly string _workRoot;

    public Diagnostics(ISettingsStore settings, IKeyStore keys, string? autodeskRoot = null, string? workRoot = null)
    {
        _settings = settings;
        _keys = keys;
        _autodeskRoot = autodeskRoot;
        _workRoot = workRoot ?? AppPaths.WorkRoot;
    }

    public bool IsFullAutoCadAvailable(out string? accoreconsolePath)
    {
        accoreconsolePath = AutoCadLocator.FindCoreConsole(_autodeskRoot);
        return accoreconsolePath is not null;
    }

    public bool IsOnlineOnly(string path)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return false;
            var a = (int)File.GetAttributes(path);
            return (a & (FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS | FILE_ATTRIBUTE_RECALL_ON_OPEN | FILE_ATTRIBUTE_OFFLINE)) != 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public bool IsLocked(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return false; } // a permission problem, not a lock
    }

    public async Task<IReadOnlyList<DiagnosticResult>> RunAsync(IProjectContext? project, CancellationToken ct = default)
    {
        var settings = _settings.Load();
        var results = new List<DiagnosticResult>();

        // API key
        try
        {
            var key = _keys.GetApiKey();
            results.Add(new("API key", key is not null,
                key is null ? "No API key saved. Ask your admin for one, or enter your own in Settings."
                            : $"Saved in Windows Credential Manager ({_keys.KeySource} key)."));
        }
        catch (Exception e) { results.Add(new("API key", false, $"Couldn't read Credential Manager: {e.Message}")); }

        // AutoCAD
        results.Add(IsFullAutoCadAvailable(out var acc)
            ? new("AutoCAD", true, $"{AutoCadLocator.VersionName(acc)} (full) found: CAD steps available.")
            : new("AutoCAD", false, "Full AutoCAD not found (AutoCAD LT has no Core Console). CAD steps are off; everything up to the Excel list works."));

        // Project folder standard
        if (project is not null)
        {
            var missing = project is ProjectContext pc ? pc.MissingStandardFolders()
                : FolderStandard.RelativePaths.Keys.Select(project.PathOf).Where(p => !Directory.Exists(p)).ToList();
            results.Add(new("Project folders", missing.Count == 0,
                missing.Count == 0 ? $"{project.Name}: all standard folders present."
                : $"{project.Name}: {missing.Count} standard folder(s) missing, the app can create them: " +
                  string.Join("; ", missing.Select(m => Path.GetRelativePath(project.Root, m)))));
        }

        // Cut sheet library + company folder (network/Egnyte drives can hang: time-boxed)
        results.Add(await ReachableAsync("Cut sheet library", settings.CutSheetLibrary, ct));
        results.Add(string.IsNullOrWhiteSpace(settings.CompanySharedFolder)
            ? new("Company shared folder", false, "Not set yet. Company house rules, templates and the admin log are off until it is.")
            : await ReachableAsync("Company shared folder", settings.CompanySharedFolder, ct));

        // Disk space: work folder drive + project drive
        var drives = new List<(string Label, string Path)> { ("Work folder", _workRoot) };
        if (project is not null) drives.Add(("Project drive", project.Root));
        foreach (var (label, p) in drives.DistinctBy(d => Path.GetPathRoot(Path.GetFullPath(d.Path)), StringComparer.OrdinalIgnoreCase))
            results.Add(FreeSpace(label, p));

        return results;
    }

    private static async Task<DiagnosticResult> ReachableAsync(string check, string? path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path)) return new(check, false, "Not set.");
        var probe = Task.Run(() => Directory.Exists(path), ct);
        var done = await Task.WhenAny(probe, Task.Delay(ReachTimeout, ct));
        if (done != probe) return new(check, false, $"{path}: no answer after {ReachTimeout.TotalSeconds:0} s (drive offline?).");
        return (await probe)
            ? new(check, true, $"{path}: reachable.")
            : new(check, false, $"{path}: not found. Is the drive mapped and Egnyte running?");
    }

    private static DiagnosticResult FreeSpace(string label, string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return new($"Disk space ({label})", false, "Unknown drive.");
            var d = new DriveInfo(root);
            var free = d.AvailableFreeSpace;
            return new($"Disk space ({label})", free >= MinFreeBytes,
                $"{root} {free / (1024.0 * 1024 * 1024):0.0} GB free" + (free >= MinFreeBytes ? "." : " (under 2 GB)."));
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return new($"Disk space ({label})", false, e.Message);
        }
    }
}

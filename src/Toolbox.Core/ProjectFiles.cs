using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Toolbox.Core;

/// <summary>One older version of a file, kept by <see cref="SafeFileWriter"/> in the "Archive" folder next to it.</summary>
public sealed record ArchivedVersion(string Path, DateTime? ArchivedOn, DateTime? Modified)
{
    public string FileName => System.IO.Path.GetFileName(Path);
}

/// <summary>An input document the app knows about for a project.</summary>
/// <param name="Role">What it is ("Arch drawings", "Scope narrative" ...).</param>
/// <param name="Source">"run" (a tool used it), "found" (a tool would pre-select it) or "narrative-map".</param>
/// <param name="LastUsed">When a run last used it, or null if no run has.</param>
/// <param name="Tools">Tool Ids of the runs that used it.</param>
public sealed record LinkedFile(string Path, string Role, string Source, DateTimeOffset? LastUsed,
    IReadOnlyList<string> Tools, bool Exists, DateTime? Modified)
{
    public string FileName => System.IO.Path.GetFileName(Path);
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? "";
    public bool IsMissing => !Exists;
}

/// <summary>A file a tool run produced. The newest run that wrote the path wins; older versions are in <see cref="Archived"/>.</summary>
public sealed record OutputFile(string Path, string ToolId, string RunId, DateTimeOffset Written, string RunStatus,
    bool Exists, DateTime? Modified, IReadOnlyList<ArchivedVersion> Archived, string? CopyOf = null)
{
    public string FileName => System.IO.Path.GetFileName(Path);
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? "";
    public bool IsMissing => !Exists;
}

public sealed record OutputGroup(string ToolId, IReadOnlyList<OutputFile> Files);

/// <summary>A file a tool would pick for an input today (from the tool's input rules), passed in by the shell.</summary>
public sealed record LinkedFileHint(string Path, string Role);

public sealed record ProjectFileIndex(IReadOnlyList<LinkedFile> Linked, IReadOnlyList<OutputGroup> Outputs)
{
    public static readonly ProjectFileIndex Empty = new([], []);
}

/// <summary>One parsed line of a run log (only the fields the file lists need).</summary>
public sealed record RunLogEvent(DateTimeOffset Ts, string Run, string Tool, string Event,
    string? Path, string? ArchivedTo, string? CopyOf, string? Role);

/// <summary>
/// Builds the project's linked-file and output-file lists from what Edge Kit already records: the per-user run logs
/// (&lt;project&gt;\Drafting\1 Shop CAD Files\_Assets\_Toolbox\runs\*.jsonl: each run's inputs and outputs), the saved
/// narrative column map, and the files the tools' input rules would pick. Read-only: it never writes or moves anything.
/// </summary>
public static class ProjectFileScanner
{
    public const string RunsFolderName = "runs";
    private static readonly Regex ArchiveStamp = new(@" \(archived (\d{4}-\d{2}-\d{2} \d{4})\)(?: \(\d+\))?$", RegexOptions.CultureInvariant);

    public static string RunsFolder(IProjectContext project) =>
        System.IO.Path.Combine(project.PathOf(FolderStandard.ToolboxData), RunsFolderName);

    /// <summary>Every readable event of every user's run log, oldest first. Bad lines are skipped.</summary>
    public static IReadOnlyList<RunLogEvent> ReadRunLogs(string runsFolder, CancellationToken ct = default)
    {
        var list = new List<RunLogEvent>();
        if (!Directory.Exists(runsFolder)) return list;
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(runsFolder, "*.jsonl").ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return list; }
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            string text;
            try
            {
                // Another user's Edge Kit (or Egnyte) may have the log open for append.
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs);
                text = sr.ReadToEnd();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                if (TryParse(line) is { } ev) list.Add(ev);
            }
        }
        list.Sort((a, b) => a.Ts.CompareTo(b.Ts));
        return list;
    }

    internal static RunLogEvent? TryParse(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            var evt = Str(r, "event");
            var run = Str(r, "run");
            if (evt is null || run is null) return null;
            var ts = DateTimeOffset.TryParse(Str(r, "ts"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : DateTimeOffset.MinValue;
            return new RunLogEvent(ts, run, Str(r, "tool") ?? "", evt, Str(r, "path"), Str(r, "archivedTo"), Str(r, "copyOf"), Str(r, "role"));
        }
        catch (JsonException) { return null; }

        static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    public static ProjectFileIndex Build(IProjectContext project, IEnumerable<LinkedFileHint>? hints = null, CancellationToken ct = default) =>
        Build(project, ReadRunLogs(RunsFolder(project), ct), hints, ct);

    public static ProjectFileIndex Build(IProjectContext project, IReadOnlyList<RunLogEvent> events,
        IEnumerable<LinkedFileHint>? hints = null, CancellationToken ct = default)
    {
        var status = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in events)
            if (e.Event is "complete" or "fail") status[e.Run] = e.Event;

        return new ProjectFileIndex(BuildLinked(project, events, hints, ct), BuildOutputs(events, status, ct));
    }

    // ------------------------------------------------------------------ linked (inputs)

    private sealed class LinkedAcc(string path)
    {
        public string Path = path;
        public string? Role;
        public string Source = "run";
        public DateTimeOffset? LastUsed;
        public readonly List<string> Tools = [];
    }

    private static List<LinkedFile> BuildLinked(IProjectContext project, IReadOnlyList<RunLogEvent> events,
        IEnumerable<LinkedFileHint>? hints, CancellationToken ct)
    {
        var byPath = new Dictionary<string, LinkedAcc>(StringComparer.OrdinalIgnoreCase);
        LinkedAcc Acc(string path)
        {
            var key = Normalize(path);
            if (!byPath.TryGetValue(key, out var a)) byPath[key] = a = new LinkedAcc(key);
            return a;
        }

        foreach (var e in events)
        {
            if (e.Event != "input" || string.IsNullOrWhiteSpace(e.Path)) continue;
            var a = Acc(e.Path);
            a.LastUsed = a.LastUsed is { } l && l > e.Ts ? l : e.Ts;
            if (!string.IsNullOrWhiteSpace(e.Role)) a.Role = e.Role; // newest role wins
            if (e.Tool.Length > 0 && !a.Tools.Contains(e.Tool, StringComparer.OrdinalIgnoreCase)) a.Tools.Add(e.Tool);
        }

        if (NarrativeFromMap(project) is { } narrative)
        {
            var a = Acc(narrative);
            a.Role ??= "Scope narrative";
            if (a.LastUsed is null) a.Source = "narrative-map";
        }

        foreach (var h in hints ?? [])
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(h.Path)) continue;
            var key = Normalize(h.Path);
            if (byPath.ContainsKey(key)) { byPath[key].Role ??= h.Role; continue; }
            var a = Acc(h.Path);
            a.Role = h.Role;
            a.Source = "found";
        }

        var list = new List<LinkedFile>();
        foreach (var a in byPath.Values)
        {
            ct.ThrowIfCancellationRequested();
            var (exists, modified) = Stat(a.Path);
            list.Add(new LinkedFile(a.Path, a.Role ?? GuessRole(project, a.Path), a.Source, a.LastUsed, a.Tools, exists, modified));
        }
        return list
            .OrderBy(f => RoleRank(f.Role))
            .ThenBy(f => f.Role, StringComparer.CurrentCultureIgnoreCase)
            .ThenByDescending(f => f.LastUsed ?? DateTimeOffset.MinValue)
            .ThenBy(f => f.FileName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>The narrative named in the saved narrative-map.json, if that file is in the Narratives folder.</summary>
    private static string? NarrativeFromMap(IProjectContext project)
    {
        var map = System.IO.Path.Combine(project.PathOf(FolderStandard.ToolboxData), "narrative-map.json");
        if (!File.Exists(map)) return null;
        try
        {
            using var fs = new FileStream(map, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            string? name = null;
            DateTime newest = DateTime.MinValue;
            foreach (var entry in doc.RootElement.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object) continue;
                var n = entry.Value.TryGetProperty("Narrative", out var nv) && nv.ValueKind == JsonValueKind.String ? nv.GetString() : null;
                var when = entry.Value.TryGetProperty("Confirmed", out var cv) && cv.ValueKind == JsonValueKind.String &&
                           DateTime.TryParse(cv.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d) ? d : DateTime.MinValue;
                if (!string.IsNullOrWhiteSpace(n) && when >= newest) { name = n; newest = when; }
            }
            if (name is null) return null;
            name = System.IO.Path.GetFileName(name);
            var folder = project.PathOf(FolderStandard.Narratives);
            if (Directory.Exists(folder))
            {
                var hit = Directory.EnumerateFiles(folder, name, new EnumerationOptions
                    {
                        RecurseSubdirectories = true, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive,
                    })
                    .FirstOrDefault(p => !IsInArchiveFolder(p));
                if (hit is not null) return hit;
            }
            return System.IO.Path.Combine(folder, name); // shown as missing
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>A role for a file whose run log line didn't record one (older logs): from its standard folder and name.</summary>
    public static string GuessRole(IProjectContext project, string path)
    {
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        var name = System.IO.Path.GetFileName(path);
        bool Under(string key)
        {
            var folder = project.PathOf(key) + System.IO.Path.DirectorySeparatorChar;
            return path.StartsWith(folder, StringComparison.OrdinalIgnoreCase);
        }
        bool NameHas(string s) => name.Contains(s, StringComparison.OrdinalIgnoreCase);

        if (Under(FolderStandard.Narratives) || NameHas("narrative")) return "Scope narrative";
        if (NameHas("takeoff") || NameHas("take off") || NameHas("take-off")) return "Takeoff";
        if (NameHas("door schedule")) return "Door schedule template";
        if (Under(FolderStandard.ShopPdf)) return "Shop drawings";
        if (Under(FolderStandard.ArchPdfs) || Under(FolderStandard.Architecturals)) return ext == ".pdf" ? "Arch drawings" : "Architectural document";
        if (NameHas("materials") && ext is ".xlsx" or ".xlsm") return "Materials list";
        if (ext == ".pdf") return "PDF document";
        if (ext is ".xlsx" or ".xlsm" or ".xls") return "Workbook";
        if (ext == ".dwg") return "Drawing";
        return "Document";
    }

    private static int RoleRank(string role) => role switch
    {
        "Arch drawings" => 0,
        "Scope narrative" => 1,
        "Takeoff" => 2,
        "Shop drawings" => 3,
        "Door schedule template" => 4,
        _ => 10,
    };

    // ------------------------------------------------------------------ outputs

    private static List<OutputGroup> BuildOutputs(IReadOnlyList<RunLogEvent> events, Dictionary<string, string> status, CancellationToken ct)
    {
        // Newest writer of each path wins; every archivedTo ever logged for it is kept.
        var latest = new Dictionary<string, RunLogEvent>(StringComparer.OrdinalIgnoreCase);
        var logged = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in events)
        {
            if (e.Event != "output" || string.IsNullOrWhiteSpace(e.Path)) continue;
            var key = Normalize(e.Path);
            if (!latest.TryGetValue(key, out var prev) || prev.Ts <= e.Ts) latest[key] = e;
            if (!string.IsNullOrWhiteSpace(e.ArchivedTo))
            {
                if (!logged.TryGetValue(key, out var l)) logged[key] = l = [];
                l.Add(e.ArchivedTo);
            }
        }

        var files = new List<OutputFile>();
        foreach (var (path, e) in latest)
        {
            ct.ThrowIfCancellationRequested();
            var (exists, modified) = Stat(path);
            files.Add(new OutputFile(path, e.Tool, e.Run, e.Ts, status.GetValueOrDefault(e.Run, "running"), exists, modified,
                ArchivedVersionsOf(path, logged.GetValueOrDefault(path)), e.CopyOf));
        }

        return files
            .GroupBy(f => f.ToolId, StringComparer.OrdinalIgnoreCase)
            .Select(g => new OutputGroup(g.Key, g.OrderByDescending(f => f.Written).ThenBy(f => f.FileName, StringComparer.CurrentCultureIgnoreCase).ToList()))
            .OrderByDescending(g => g.Files[0].Written)
            .ToList();
    }

    /// <summary>
    /// Older versions of <paramref name="path"/>: "&lt;folder&gt;\Archive\&lt;name&gt; (archived yyyy-MM-dd HHmm)[ (n)].&lt;ext&gt;"
    /// files that exist (plus any extra archive paths the run logs recorded), newest first.
    /// </summary>
    public static IReadOnlyList<ArchivedVersion> ArchivedVersionsOf(string path, IEnumerable<string>? loggedArchives = null)
    {
        var found = new Dictionary<string, ArchivedVersion>(StringComparer.OrdinalIgnoreCase);
        var dir = System.IO.Path.GetDirectoryName(path);
        var stem = System.IO.Path.GetFileNameWithoutExtension(path);
        var ext = System.IO.Path.GetExtension(path);
        if (dir is not null)
        {
            var archive = System.IO.Path.Combine(dir, SafeFileWriter.ArchiveFolderName);
            if (Directory.Exists(archive))
            {
                try
                {
                    foreach (var f in Directory.EnumerateFiles(archive, EscapePattern(stem) + " (archived *)*" + ext,
                                 new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive, IgnoreInaccessible = true }))
                    {
                        if (!System.IO.Path.GetExtension(f).Equals(ext, StringComparison.OrdinalIgnoreCase)) continue;
                        var fStem = System.IO.Path.GetFileNameWithoutExtension(f);
                        if (!fStem.StartsWith(stem, StringComparison.OrdinalIgnoreCase)) continue;
                        var m = ArchiveStamp.Match(fStem[stem.Length..]);
                        if (!m.Success || m.Index != 0) continue; // another file whose name only starts the same
                        found[f] = Version(f, m);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        foreach (var a in loggedArchives ?? [])
        {
            if (found.ContainsKey(a) || !File.Exists(a)) continue;
            found[a] = Version(a, ArchiveStamp.Match(System.IO.Path.GetFileNameWithoutExtension(a)));
        }
        return found.Values
            .OrderByDescending(v => v.ArchivedOn ?? v.Modified ?? DateTime.MinValue)
            .ThenByDescending(v => v.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        static ArchivedVersion Version(string f, Match m)
        {
            DateTime? on = m.Success && DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd HHmm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var d) ? d : null;
            var (_, mod) = Stat(f);
            return new ArchivedVersion(f, on, mod);
        }
    }

    // ------------------------------------------------------------------ helpers

    private static string EscapePattern(string s) => s.Replace("*", "?").Replace("[", "?");

    private static bool IsInArchiveFolder(string path) =>
        (System.IO.Path.GetDirectoryName(path) ?? "").Split(System.IO.Path.DirectorySeparatorChar)
            .Any(s => s.Equals(SafeFileWriter.ArchiveFolderName, StringComparison.OrdinalIgnoreCase));

    private static string Normalize(string path)
    {
        try { return System.IO.Path.GetFullPath(path.Trim()); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return path.Trim(); }
    }

    private static (bool Exists, DateTime? Modified) Stat(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? (true, fi.LastWriteTime) : (false, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (false, null);
        }
    }
}

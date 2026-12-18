using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Toolbox.Core;

namespace Toolbox.App.Services;

/// <summary>One tool run, rebuilt from a run log (or, if that isn't reachable, from the admin log).</summary>
public sealed record RunRecord(
    string RunId, string Tool, string User, string Project, DateTimeOffset Start, string Status,
    decimal CostUsd, long InputTokens, long OutputTokens, double? DurationSec, string? Error, string Source)
{
    public string Month => Start.ToLocalTime().ToString("yyyy-MM", CultureInfo.InvariantCulture);
    public DateTime LocalStart => Start.ToLocalTime().DateTime;
}

public sealed record UsageRow(string Key, int Runs, int Failed, decimal CostUsd, long Tokens);

/// <summary>
/// Reads run logs (&lt;project&gt;\Drafting\1 Shop CAD Files\_Assets\_Toolbox\runs\*.jsonl) and admin logs (&lt;Toolbox Admin&gt;\logs\*.jsonl). Read-only,
/// shared-read so Egnyte or a running tool can keep appending. Bad lines are skipped.
/// </summary>
public static partial class RunLogReader
{
    public const string StatusComplete = "complete";
    public const string StatusFailed = "fail";
    public const string StatusIncomplete = "incomplete";

    /// <summary>All runs from the given project roots' run logs plus the company admin log (deduped by run Id).</summary>
    public static IReadOnlyList<RunRecord> Collect(IEnumerable<string> projectRoots, string? companySharedFolder)
    {
        var runs = new Dictionary<string, RunRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in projectRoots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string dir;
            try { dir = Path.Combine(new ProjectContext(root).PathOf(FolderStandard.ToolboxData), "runs"); }
            catch (Exception) { continue; }
            foreach (var f in SafeFiles(dir))
                foreach (var r in ReadRunLog(f, Path.GetFileName(root)))
                    runs.TryAdd(r.RunId, r);
        }
        if (AppPaths.AdminFolder(companySharedFolder) is { } admin)
            foreach (var f in SafeFiles(Path.Combine(admin, "logs")))
                foreach (var r in ReadAdminLog(f))
                    runs.TryAdd(r.RunId, r);
        return runs.Values.OrderByDescending(r => r.Start).ToList();
    }

    private static IEnumerable<string> SafeFiles(string dir)
    {
        try { return Directory.Exists(dir) ? Directory.GetFiles(dir, "*.jsonl") : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    private static IEnumerable<JsonObject> Lines(string file)
    {
        string text;
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            text = sr.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var line in text.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonObject? o = null;
            try { o = JsonNode.Parse(line) as JsonObject; } catch (JsonException) { }
            if (o is not null) yield return o;
        }
    }

    private static string? Str(JsonObject o, string k) =>
        o[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static decimal Dec(JsonObject o, string k) =>
        o[k] is JsonValue v && (v.TryGetValue<decimal>(out var d) ||
            (v.TryGetValue<string>(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out d))) ? d : 0m;

    private static long Long(JsonObject o, string k) =>
        o[k] is JsonValue v && v.TryGetValue<long>(out var l) ? l : 0;

    private static DateTimeOffset Ts(JsonObject o) =>
        DateTimeOffset.TryParse(Str(o, "ts"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : DateTimeOffset.MinValue;

    /// <summary>Runs in one &lt;user&gt;.jsonl run log.</summary>
    public static IReadOnlyList<RunRecord> ReadRunLog(string file, string projectFallback)
    {
        var userFromFile = Path.GetFileNameWithoutExtension(file);
        var acc = new Dictionary<string, Acc>(StringComparer.OrdinalIgnoreCase);
        foreach (var o in Lines(file))
        {
            var id = Str(o, "run");
            if (id is null) continue;
            if (!acc.TryGetValue(id, out var a))
                acc[id] = a = new Acc { RunId = id, Tool = Str(o, "tool") ?? "?", User = userFromFile, Project = projectFallback, Start = Ts(o) };
            switch (Str(o, "event"))
            {
                case "start":
                    a.Start = Ts(o);
                    a.User = Str(o, "user") ?? a.User;
                    a.Project = Str(o, "project") ?? a.Project;
                    break;
                case "usage":
                    a.UsageCost += Dec(o, "costUsd");
                    a.UsageIn += Long(o, "inputTokens");
                    a.UsageOut += Long(o, "outputTokens");
                    break;
                case "complete":
                case "fail":
                    a.Status = Str(o, "event")!;
                    a.EndCost = Dec(o, "costUsd");
                    a.EndIn = Long(o, "inputTokens");
                    a.EndOut = Long(o, "outputTokens");
                    a.Duration = o["durationSec"] is JsonValue dv && dv.TryGetValue<double>(out var d) ? d : null;
                    a.Error = Str(o, "error");
                    break;
            }
        }
        return acc.Values.Select(a => new RunRecord(a.RunId, a.Tool, a.User, a.Project, a.Start, a.Status,
            a.Status == StatusIncomplete ? a.UsageCost : a.EndCost,
            a.Status == StatusIncomplete ? a.UsageIn : a.EndIn,
            a.Status == StatusIncomplete ? a.UsageOut : a.EndOut,
            a.Duration, a.Error, "run log")).ToList();
    }

    // "{tool} {runId} {secs}s ${cost:0.00}" + optional " (error)"  (see Toolbox.Core RunScope.End)
    [GeneratedRegex(@"^(?<tool>\S+) (?<run>\S+) (?<secs>[\d.,]+)s \$(?<cost>[\d.,]+)(?: \((?<err>.*)\))?$")]
    private static partial Regex AdminRunDetail();

    /// <summary>Runs recorded in one admin log (run.complete / run.fail entries).</summary>
    public static IReadOnlyList<RunRecord> ReadAdminLog(string file)
    {
        var list = new List<RunRecord>();
        foreach (var o in Lines(file))
        {
            var action = Str(o, "action");
            if (action is not ("run.complete" or "run.fail")) continue;
            var m = AdminRunDetail().Match(Str(o, "detail") ?? "");
            if (!m.Success) continue;
            decimal.TryParse(m.Groups["cost"].Value.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var cost);
            double? secs = double.TryParse(m.Groups["secs"].Value.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var s) ? s : null;
            var end = Ts(o);
            list.Add(new RunRecord(m.Groups["run"].Value, m.Groups["tool"].Value,
                Str(o, "user") ?? Path.GetFileNameWithoutExtension(file), Str(o, "project") ?? "?",
                secs is { } sec ? end.AddSeconds(-sec) : end,
                action == "run.complete" ? StatusComplete : StatusFailed, cost, 0, 0, secs,
                m.Groups["err"].Success ? m.Groups["err"].Value : null, "admin log"));
        }
        return list;
    }

    private sealed class Acc
    {
        public required string RunId, Tool, User, Project;
        public DateTimeOffset Start;
        public string Status = StatusIncomplete;
        public decimal UsageCost, EndCost;
        public long UsageIn, UsageOut, EndIn, EndOut;
        public double? Duration;
        public string? Error;
    }
}

/// <summary>Totals of runs per user, tool, project or month.</summary>
public static class UsageAggregator
{
    public const string AllMonths = "All months";

    public static readonly IReadOnlyList<string> Groupings = ["User", "Tool", "Project", "Month"];

    public static Func<RunRecord, string> KeyOf(string grouping) => grouping switch
    {
        "User" => r => r.User,
        "Tool" => r => r.Tool,
        "Project" => r => r.Project,
        "Month" => r => r.Month,
        _ => throw new ArgumentOutOfRangeException(nameof(grouping), grouping, null),
    };

    public static IEnumerable<RunRecord> InMonth(IEnumerable<RunRecord> runs, string? month) =>
        string.IsNullOrEmpty(month) || month == AllMonths ? runs : runs.Where(r => r.Month == month);

    public static IReadOnlyList<UsageRow> Summarize(IEnumerable<RunRecord> runs, string grouping) =>
        runs.GroupBy(KeyOf(grouping), StringComparer.OrdinalIgnoreCase)
            .Select(g => new UsageRow(g.Key, g.Count(), g.Count(r => r.Status != RunLogReader.StatusComplete),
                g.Sum(r => r.CostUsd), g.Sum(r => r.InputTokens + r.OutputTokens)))
            .OrderByDescending(r => grouping == "Month" ? 0 : r.CostUsd)
            .ThenByDescending(r => grouping == "Month" ? r.Key : "")
            .ThenBy(r => r.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static IReadOnlyList<string> Months(IEnumerable<RunRecord> runs) =>
        [AllMonths, .. runs.Select(r => r.Month).Distinct().OrderDescending()];
}

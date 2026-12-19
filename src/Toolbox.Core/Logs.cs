using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Toolbox.Core;

/// <summary>
/// Appends one JSON object per line. Log files are append-only (never truncated or replaced) and
/// one per user, so Egnyte never syncs two writers into one file. A logging failure never breaks a tool.
/// </summary>
public static class JsonLineAppender
{
    private static readonly object Gate = new();
    public static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    /// <summary>The last append error (for diagnostics), or null.</summary>
    public static string? LastError { get; private set; }

    public static bool TryAppend(string file, JsonObject entry)
    {
        var line = entry.ToJsonString(Options) + "\n";
        var bytes = Encoding.UTF8.GetBytes(line);
        lock (Gate)
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    // Append only: existing content is never rewritten.
                    using var fs = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    fs.Write(bytes);
                    return true;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    LastError = $"{file}: {e.Message}";
                    Thread.Sleep(50 * (attempt + 1));
                }
            }
        }
        Debug.WriteLine($"Toolbox log append failed: {LastError}");
        return false;
    }

    public static string Now() => DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz");
}

/// <summary>Per-project run log: &lt;project&gt;\Drafting\1 Shop CAD Files\_Assets\_Toolbox\runs\&lt;user&gt;.jsonl. Paths and messages only, never document content.</summary>
public sealed class RunLog : IRunLog
{
    private readonly IAdminLog? _admin;
    private readonly string _user;
    private readonly UsageLedger? _ledger;

    /// <param name="ledger">The user's local Claude spend ledger; each run that called Claude is added at its end.</param>
    public RunLog(IAdminLog? adminLog = null, string? userName = null, UsageLedger? ledger = null)
    {
        _admin = adminLog;
        _user = userName ?? Environment.UserName;
        _ledger = ledger;
    }

    public static string FileFor(IProjectContext project, string userName) =>
        Path.Combine(project.PathOf(FolderStandard.ToolboxData), "runs", AppPaths.SafeFileSegment(userName) + ".jsonl");

    public IRunScope Start(string toolId, IProjectContext project) =>
        new RunScope(FileFor(project, _user), toolId, project.Name, _user, _admin, _ledger);
}

public sealed class RunScope : IRunScope
{
    private readonly string _file;
    private readonly string _tool;
    private readonly string _project;
    private readonly string _user;
    private readonly IAdminLog? _admin;
    private readonly UsageLedger? _ledger;
    private readonly DateTimeOffset _started = DateTimeOffset.Now;
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private long _inTokens, _outTokens;
    private decimal _cost;
    private decimal? _estLow, _estHigh;
    private int _outputs, _archived, _warnings;
    private bool _ended;

    internal RunScope(string file, string tool, string project, string user, IAdminLog? admin, UsageLedger? ledger = null)
    {
        _file = file; _tool = tool; _project = project; _user = user; _admin = admin; _ledger = ledger;
        RunId = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        Write("start", new JsonObject
        {
            ["user"] = user,
            ["machine"] = Environment.MachineName,
            ["project"] = project,
            ["appVersion"] = AppPaths.AppVersion,
        });
    }

    public string RunId { get; }
    public string LogFile => _file;

    public void Input(string path) => Write("input", new JsonObject { ["path"] = path });

    public void Input(string path, string? role)
    {
        if (string.IsNullOrWhiteSpace(role)) { Input(path); return; }
        Write("input", new JsonObject { ["path"] = path, ["role"] = role });
    }

    public void Output(WriteResult result)
    {
        _outputs++;
        if (result.ArchivedTo is not null) _archived++;
        Write("output", new JsonObject { ["path"] = result.TargetPath, ["archivedTo"] = result.ArchivedTo, ["copyOf"] = result.CopyOf });
        if (result.CopyOf is not null)
            Warning($"\"{Path.GetFileName(result.CopyOf)}\" was open in another program, so it was left as is and the new " +
                    $"version was saved as \"{Path.GetFileName(result.TargetPath)}\" next to it.");
    }

    public void Gate(string gate, string decision) =>
        Write("gate", new JsonObject { ["gate"] = gate, ["decision"] = decision });

    public void Warning(string message)
    {
        _warnings++;
        Write("warning", new JsonObject { ["message"] = message });
    }

    public void Usage(string model, long inputTokens, long outputTokens, decimal costUsd)
    {
        _inTokens += inputTokens; _outTokens += outputTokens; _cost += costUsd;
        Write("usage", new JsonObject
        {
            ["model"] = model, ["inputTokens"] = inputTokens, ["outputTokens"] = outputTokens, ["costUsd"] = costUsd,
        });
    }

    public void Estimate(decimal lowUsd, decimal highUsd)
    {
        _estLow = lowUsd; _estHigh = highUsd;
        Write("estimate", new JsonObject { ["lowUsd"] = lowUsd, ["highUsd"] = highUsd });
    }

    public void Complete() => End("complete", null);

    public void Fail(Exception ex) =>
        End("fail", ex is OperationCanceledException ? "Cancelled" : $"{ex.GetType().Name}: {ex.Message}");

    public void Dispose()
    {
        if (!_ended) End("fail", "Run ended without completing");
    }

    private void End(string evt, string? error)
    {
        if (_ended) return;
        _ended = true;
        _sw.Stop();
        var secs = Math.Round(_sw.Elapsed.TotalSeconds, 1);
        Write(evt, new JsonObject
        {
            ["durationSec"] = secs,
            ["error"] = error,
            ["outputs"] = _outputs,
            ["archived"] = _archived,
            ["warnings"] = _warnings,
            ["inputTokens"] = _inTokens,
            ["outputTokens"] = _outTokens,
            ["costUsd"] = _cost,
            ["estimateLowUsd"] = _estLow,
            ["estimateHighUsd"] = _estHigh,
        });
        _admin?.Record($"run.{evt}", _project,
            $"{_tool} {RunId} {secs}s ${_cost:0.00}" + (error is null ? "" : $" ({error})"));
        if (_ledger is not null && (_cost > 0 || _inTokens > 0 || _outTokens > 0))
        {
            try { _ledger.Record(new UsageEntry(_started, _tool, _project, _inTokens, _outTokens, _cost, evt, RunId, _estLow, _estHigh)); }
            catch (Exception e) { Debug.WriteLine($"Toolbox usage ledger failed: {e.Message}"); }
        }
    }

    private void Write(string evt, JsonObject fields)
    {
        var o = new JsonObject
        {
            ["ts"] = JsonLineAppender.Now(),
            ["run"] = RunId,
            ["tool"] = _tool,
            ["event"] = evt,
        };
        foreach (var (k, v) in fields.ToList())
        {
            fields.Remove(k);
            o[k] = v;
        }
        JsonLineAppender.TryAppend(_file, o);
    }
}

/// <summary>
/// Company admin log: &lt;CompanySharedFolder&gt;\Toolbox Admin\logs\&lt;user&gt;.jsonl. High level only.
/// A silent no-op while the company shared folder isn't set (or isn't reachable).
/// </summary>
public sealed class AdminLog : IAdminLog
{
    private readonly Func<string?> _companyFolder;
    private readonly string _user;

    public AdminLog(Func<string?> companySharedFolder, string? userName = null)
    {
        _companyFolder = companySharedFolder;
        _user = userName ?? Environment.UserName;
    }

    public AdminLog(ISettingsStore settings, string? userName = null)
        : this(() => settings.Load().CompanySharedFolder, userName) { }

    public static string? FileFor(string? companySharedFolder, string userName) =>
        AppPaths.AdminFolder(companySharedFolder) is { } admin
            ? Path.Combine(admin, "logs", AppPaths.SafeFileSegment(userName) + ".jsonl")
            : null;

    public void Record(string action, string? project = null, string? detail = null)
    {
        string? file;
        try { file = FileFor(_companyFolder(), _user); }
        catch (Exception) { return; }
        if (file is null) return;
        // Don't create the company share itself if it's missing (drive not mapped / not synced).
        var company = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(file)));
        if (company is null || !Directory.Exists(company)) return;

        JsonLineAppender.TryAppend(file, new JsonObject
        {
            ["ts"] = JsonLineAppender.Now(),
            ["user"] = _user,
            ["machine"] = Environment.MachineName,
            ["appVersion"] = AppPaths.AppVersion,
            ["action"] = action,
            ["project"] = project,
            ["detail"] = detail,
        });
    }
}

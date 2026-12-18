using System.IO;
using Toolbox.Core;
using Velopack;
using Velopack.Sources;

namespace Toolbox.App.Services.Updates;

public enum UpdateState
{
    /// <summary>No feed configured (or a GitHub feed without its token).</summary>
    NotConfigured,
    /// <summary>A development copy (not installed with Setup.exe): updates don't apply.</summary>
    NotInstalled,
    UpToDate,
    /// <summary>The newer version is downloaded and is applied on restart (or on the next exit/start).</summary>
    Ready,
    /// <summary>The feed can't be reached (offline, Z: not mapped). Silent; retried later.</summary>
    Unreachable,
    Error,
}

public sealed record UpdateCheckResult(UpdateState State, string Message, string? Version = null)
{
    /// <summary>An update is downloaded and waiting for a restart.</summary>
    public bool IsAvailable => State == UpdateState.Ready;
}

/// <summary>
/// Finds and downloads updates in the background; the shell applies them on restart, never during a tool run.
/// Never throws for feed problems: an unreachable feed is reported as <see cref="UpdateState.Unreachable"/>.
/// </summary>
public interface IUpdateService
{
    UpdateCheckResult? Last { get; }
    /// <summary>Raised (on the caller's thread) after every check.</summary>
    event EventHandler<UpdateCheckResult>? Checked;
    /// <summary>Checks the channel feed and, if there is a newer version, downloads it (delta when possible).</summary>
    Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default);
    /// <summary>The downloaded version waiting for a restart, if any.</summary>
    string? ReadyVersion { get; }
    /// <summary>Applies the downloaded update and restarts the app (does not return on success).</summary>
    void RestartToApply();
    /// <summary>On a normal exit: apply a downloaded update silently once the app has closed (no restart).</summary>
    void ApplyOnExit();
}

/// <summary>The Velopack calls, behind an interface so the update logic can be tested with a fake feed.</summary>
public interface IUpdateEngine
{
    bool IsInstalled { get; }
    string? CurrentVersion { get; }
    /// <summary>A version downloaded earlier and not applied yet.</summary>
    string? PendingVersion { get; }
    /// <summary>The newer version on the plan's feed and channel, or null. Throws if the feed can't be read.</summary>
    Task<string?> FindNewerAsync(UpdatePlan plan, Func<string?> token, CancellationToken ct);
    /// <summary>Downloads what the last <see cref="FindNewerAsync"/> found.</summary>
    Task DownloadAsync(Action<int>? progress, CancellationToken ct);
    void ApplyAndRestart();
    void ApplyOnExit();
}

/// <summary>When to check again: every 4 hours, sooner (30 min) after the feed couldn't be reached.</summary>
public static class UpdateSchedule
{
    public static readonly TimeSpan Normal = TimeSpan.FromHours(4);
    public static readonly TimeSpan Retry = TimeSpan.FromMinutes(30);

    public static TimeSpan Next(UpdateCheckResult? r) => r?.State switch
    {
        UpdateState.Unreachable or UpdateState.Error => Retry,
        _ => Normal,
    };

    /// <summary>The status-bar text for a downloaded update.</summary>
    public static string ReadyText(string version) => $"Update {version} ready – restart to apply";
}

/// <summary>The update logic. The source and channel are re-read on every check (Settings may change them).</summary>
public sealed class UpdateService(ISettingsStore settings, CompanySettingsService company, UpdateTokenStore token, IUpdateEngine engine) : IUpdateService
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public UpdateCheckResult? Last { get; private set; }
    public event EventHandler<UpdateCheckResult>? Checked;
    public string? ReadyVersion { get; private set; }

    public UpdatePlan CurrentPlan() =>
        UpdateSourceSelector.Plan(company.UpdateSource(), settings.Load().Channel, token.IsSet);

    public async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
    {
        UpdateCheckResult r;
        if (!await _gate.WaitAsync(0, ct)) return Last ?? new(UpdateState.UpToDate, "Checking…"); // one check at a time
        try { r = await Task.Run(() => CheckCoreAsync(ct), ct); }
        finally { _gate.Release(); }
        Last = r;
        Checked?.Invoke(this, r);
        return r;
    }

    private async Task<UpdateCheckResult> CheckCoreAsync(CancellationToken ct)
    {
        var plan = CurrentPlan();
        if (!plan.Configured) return new(UpdateState.NotConfigured, plan.Message);
        if (!engine.IsInstalled) return new(UpdateState.NotInstalled, "Updates work in the installed app only (this is a development copy).");

        ReadyVersion ??= engine.PendingVersion;
        string? newer;
        try
        {
            newer = await engine.FindNewerAsync(plan, token.Get, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (ReadyVersion is { } pending) return Ready(pending);
            return IsUnreachable(e)
                ? new(UpdateState.Unreachable, $"Update feed not reachable ({plan.Message}). Will try again later.")
                : Fail(e, "Couldn't check for updates: ");
        }

        if (newer is null)
            return ReadyVersion is { } p ? Ready(p) : new(UpdateState.UpToDate, $"Up to date ({engine.CurrentVersion}, {plan.Channel}).");
        if (newer == ReadyVersion) return Ready(newer);

        try
        {
            await engine.DownloadAsync(null, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (ReadyVersion is { } pending) return Ready(pending);
            return IsUnreachable(e)
                ? new(UpdateState.Unreachable, "The update download was interrupted. Will try again later.")
                : Fail(e, "Couldn't download the update: ");
        }
        ReadyVersion = newer;
        return Ready(newer);
    }

    private static UpdateCheckResult Ready(string v) => new(UpdateState.Ready, UpdateSchedule.ReadyText(v), v);

    private UpdateCheckResult Fail(Exception e, string prefix)
    {
        App.WriteCrash(e);
        return new(UpdateState.Error, prefix + Redact(e.Message));
    }

    /// <summary>Offline, share not mapped, server down: expected, so silent.</summary>
    internal static bool IsUnreachable(Exception e) => e is IOException or UnauthorizedAccessException
        or System.Net.Http.HttpRequestException or TimeoutException
        || e.InnerException is { } inner && IsUnreachable(inner);

    public void RestartToApply()
    {
        if (ReadyVersion is null) throw new InvalidOperationException("No update has been downloaded yet.");
        engine.ApplyAndRestart();
    }

    public void ApplyOnExit()
    {
        if (ReadyVersion is null) return;
        try { engine.ApplyOnExit(); }
        catch (Exception e) { App.WriteCrash(e); } // it is applied on the next start instead
    }

    /// <summary>Never echo the token if a library error includes it.</summary>
    private string Redact(string message) =>
        token.Get() is { Length: > 0 } t ? message.Replace(t, "***", StringComparison.Ordinal) : message;
}

/// <summary>
/// Velopack. A folder feed holds one subfolder per channel (Releases\beta, Releases\stable), each written by
/// build\release.ps1. Downgrades are never offered: moving beta → stable waits for the next stable version.
/// </summary>
public sealed class VelopackEngine : IUpdateEngine
{
    private UpdateManager? _mgr;
    private UpdateInfo? _info;
    private UpdateManager? _local;

    /// <summary>A manager for local questions only (installed? pending?); its source is never read.</summary>
    private UpdateManager Local => _local ??= new UpdateManager(new SimpleFileSource(new DirectoryInfo(AppContext.BaseDirectory)));

    public bool IsInstalled
    {
        get { try { return Local.IsInstalled; } catch (Exception) { return false; } }
    }

    public string? CurrentVersion => Local.CurrentVersion?.ToString();

    public string? PendingVersion
    {
        get { try { return (_mgr ?? Local).UpdatePendingRestart?.Version.ToString(); } catch (Exception) { return null; } }
    }

    public async Task<string?> FindNewerAsync(UpdatePlan plan, Func<string?> token, CancellationToken ct)
    {
        _info = null;
        if (plan.Kind == UpdateSourceConfig.Folder && plan.Location is { } root
            && !Directory.Exists(UpdateSourceSelector.FeedFolder(root, plan.Channel)))
            throw new DirectoryNotFoundException("Update folder not reachable: " + UpdateSourceSelector.FeedFolder(root, plan.Channel));
        var source = UpdateSourceSelector.Create(plan, token);
        var mgr = new UpdateManager(source, new UpdateOptions { ExplicitChannel = plan.Channel, AllowVersionDowngrade = false });
        var info = await mgr.CheckForUpdatesAsync().ConfigureAwait(false);
        _mgr = mgr;
        if (info is null || info.IsDowngrade) return null;
        _info = info;
        return info.TargetFullRelease.Version.ToString();
    }

    public Task DownloadAsync(Action<int>? progress, CancellationToken ct)
    {
        if (_mgr is null || _info is null) throw new InvalidOperationException("Check for updates first.");
        return _mgr.DownloadUpdatesAsync(_info, progress, ct);
    }

    private (UpdateManager, VelopackAsset) Pending()
    {
        var mgr = _mgr ?? Local;
        var asset = mgr.UpdatePendingRestart ?? _info?.TargetFullRelease
            ?? throw new InvalidOperationException("No update has been downloaded yet.");
        return (mgr, asset);
    }

    public void ApplyAndRestart()
    {
        var (mgr, asset) = Pending();
        mgr.ApplyUpdatesAndRestart(asset);
    }

    public void ApplyOnExit()
    {
        var (mgr, asset) = Pending();
        mgr.WaitExitThenApplyUpdates(asset, silent: true, restart: false);
    }
}

/// <summary>
/// The GitHub update token (private repo, admin option only) in Windows Credential Manager,
/// "EdgeToolbox:GitHubUpdateToken". Never in settings or logs.
/// </summary>
public sealed class UpdateTokenStore(ISettingsStore settings)
{
    public const string Target = "EdgeToolbox:GitHubUpdateToken";
    private readonly CredentialKeyStore _cred = new(settings, Target);

    public string? Get()
    {
        try { return _cred.GetApiKey(); }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    public void Set(string token) => _cred.SetApiKey(token);
    public void Clear() => _cred.ClearApiKey();
    public bool IsSet => !string.IsNullOrEmpty(Get());
}

/// <summary>
/// "What's new" once after an update: release.ps1 puts WHATSNEW.md next to the exe; the last version that ran is
/// kept in settings. Nothing is shown on the first run of a fresh install or in a development copy.
/// </summary>
public static class WhatsNew
{
    public const string FileName = "WHATSNEW.md";
    public const string LastRunKey = "lastRunVersion";

    /// <summary>Returns the notes to show (once), or null.</summary>
    public static string? Take(JsonSettingsStore store, string currentVersion, string appFolder)
    {
        var last = store.GetExtra(LastRunKey);
        if (last == currentVersion) return null;
        store.SetExtra(LastRunKey, currentVersion);
        if (string.IsNullOrEmpty(last)) return null; // first run
        var path = Path.Combine(appFolder, FileName);
        try
        {
            var text = File.Exists(path) ? File.ReadAllText(path).Trim() : "";
            return text.Length > 0 ? text : null;
        }
        catch (IOException) { return null; }
    }
}

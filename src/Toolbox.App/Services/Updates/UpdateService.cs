using Toolbox.Core;
using Velopack;

namespace Toolbox.App.Services.Updates;

public enum UpdateState { NotConfigured, NotInstalled, UpToDate, Available, Error }

public sealed record UpdateCheckResult(UpdateState State, string Message, string? Version = null)
{
    public bool IsAvailable => State == UpdateState.Available;
}

/// <summary>Checks for, downloads and applies app updates. The shell never applies one while a tool runs.</summary>
public interface IUpdateService
{
    UpdateCheckResult? Last { get; }
    /// <summary>Raised (on the caller's thread) after every check.</summary>
    event EventHandler<UpdateCheckResult>? Checked;
    Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default);
    /// <summary>Downloads the update found by the last check, then restarts into it (does not return on success).</summary>
    Task DownloadAndRestartAsync(IProgress<int>? progress = null, CancellationToken ct = default);
}

/// <summary>
/// The GitHub update token (private repo) in Windows Credential Manager, "EdgeToolbox:GitHubUpdateToken".
/// Never in settings or logs. Reuses the Credential Manager store the API key uses.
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

/// <summary>Velopack implementation. The source and channel are re-read on every check (settings may change).</summary>
public sealed class VelopackUpdateService(ISettingsStore settings, CompanySettingsService company, UpdateTokenStore token) : IUpdateService
{
    private UpdateManager? _manager;
    private UpdateInfo? _info;

    public UpdateCheckResult? Last { get; private set; }
    public event EventHandler<UpdateCheckResult>? Checked;

    public UpdatePlan CurrentPlan() =>
        UpdateSourceSelector.Plan(company.UpdateSource(), settings.Load().Channel, token.IsSet);

    public async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
    {
        var r = await Task.Run(() => CheckCore(), ct);
        Last = r;
        Checked?.Invoke(this, r);
        return r;
    }

    private async Task<UpdateCheckResult> CheckCore()
    {
        _info = null;
        _manager = null;
        var plan = CurrentPlan();
        if (!plan.Configured) return new(UpdateState.NotConfigured, plan.Message);
        try
        {
            var source = UpdateSourceSelector.Create(plan, token.Get);
            // The app always follows its channel's latest release: switching to a more stable channel (or an admin
            // pulling a bad release) may mean a lower version number, so a "downgrade" is allowed.
            var mgr = new UpdateManager(source, new UpdateOptions { ExplicitChannel = plan.Channel, AllowVersionDowngrade = true });
            if (!mgr.IsInstalled) return new(UpdateState.NotInstalled, "Updates work in the installed app only (this is a development copy).");
            var info = await mgr.CheckForUpdatesAsync().ConfigureAwait(false);
            if (info is null) return new(UpdateState.UpToDate, $"Up to date ({mgr.CurrentVersion}, {plan.Channel}).");
            _manager = mgr;
            _info = info;
            var v = info.TargetFullRelease.Version.ToString();
            return new(UpdateState.Available, $"Update available: {v}", v);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            App.WriteCrash(e);
            return new(UpdateState.Error, "Couldn't check for updates: " + Redact(e.Message));
        }
    }

    public async Task DownloadAndRestartAsync(IProgress<int>? progress = null, CancellationToken ct = default)
    {
        if (_manager is null || _info is null) throw new InvalidOperationException("Check for updates first.");
        await _manager.DownloadUpdatesAsync(_info, p => progress?.Report(p), ct);
        _manager.ApplyUpdatesAndRestart(_info.TargetFullRelease);
    }

    /// <summary>Never echo the token if a library error includes it.</summary>
    private string Redact(string message) =>
        token.Get() is { Length: > 0 } t ? message.Replace(t, "***", StringComparison.Ordinal) : message;
}

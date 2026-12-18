using Velopack.Sources;

namespace Toolbox.App.Services.Updates;

/// <summary>
/// Where releases are published. Kind "folder": a local, mapped or UNC folder (likely a company Egnyte folder);
/// Kind "github": GitHub Releases of a (private) repo, which needs a token on each PC. Stored in company settings.
/// The default is the folder source with no location, which means "updates not configured yet".
/// </summary>
public sealed record UpdateSourceConfig(string Kind, string? Location)
{
    public const string Folder = "folder";
    public const string GitHub = "github";
    public const string DefaultGitHubRepo = "https://github.com/cameronedge/Edge-Toolbox";

    public static UpdateSourceConfig Default { get; } = new(Folder, null);
}

/// <summary>What the updater will use, decided without touching the network.</summary>
public sealed record UpdatePlan(bool Configured, string Kind, string? Location, string Channel, bool Prerelease, bool NeedsToken, string Message);

/// <summary>Maps the app's release channel to the Velopack channel the packages are built with (build\pack.ps1).</summary>
public static class UpdateChannels
{
    public const string Dev = "dev";
    public const string Beta = "beta";
    public const string Stable = "stable";
    public static readonly IReadOnlyList<string> All = [Dev, Beta, Stable];

    /// <summary>dev → dev, beta → beta, stable (or "main", "live") → stable; anything unknown → stable (safest).</summary>
    public static string ToVelopack(string? appChannel) => (appChannel ?? "").Trim().ToLowerInvariant() switch
    {
        Dev => Dev,
        Beta => Beta,
        Stable or "main" or "live" or "release" => Stable,
        _ => Stable,
    };

    /// <summary>GitHub releases for dev and beta are published as pre-releases.</summary>
    public static bool IsPrerelease(string velopackChannel) => velopackChannel != Stable;

    /// <summary>The git branch whose builds feed a channel (docs\RELEASING.md).</summary>
    public static string BranchFor(string channel) => ToVelopack(channel) switch
    {
        Dev => "dev",
        Beta => "beta",
        _ => "main",
    };
}

public static class UpdateSourceSelector
{
    public static UpdatePlan Plan(UpdateSourceConfig? config, string? appChannel, bool hasToken)
    {
        var channel = UpdateChannels.ToVelopack(appChannel);
        var c = config ?? UpdateSourceConfig.Default;
        var kind = (c.Kind ?? "").Trim().ToLowerInvariant();
        var location = string.IsNullOrWhiteSpace(c.Location) ? null : c.Location.Trim();
        var pre = UpdateChannels.IsPrerelease(channel);
        switch (kind)
        {
            case UpdateSourceConfig.GitHub:
                location ??= UpdateSourceConfig.DefaultGitHubRepo;
                if (!Uri.TryCreate(location, UriKind.Absolute, out var u) || !u.Host.EndsWith("github.com", StringComparison.OrdinalIgnoreCase))
                    return new(false, kind, location, channel, pre, true, $"The update source \"{location}\" isn't a GitHub repo URL.");
                return hasToken
                    ? new(true, kind, location, channel, pre, true, $"GitHub Releases ({u.AbsolutePath.Trim('/')}), channel {channel}")
                    : new(false, kind, location, channel, pre, true, "Updates come from a private GitHub repo: an admin needs to set the update token on this PC.");
            case UpdateSourceConfig.Folder or "":
                return location is null
                    ? new(false, UpdateSourceConfig.Folder, null, channel, pre, false, "Updates aren't set up yet (no update folder in company settings).")
                    : new(true, UpdateSourceConfig.Folder, location, channel, pre, false, $"Update folder {location}, channel {channel}");
            default:
                return new(false, kind, location, channel, pre, false, $"Unknown update source type \"{c.Kind}\".");
        }
    }

    /// <summary>Builds the Velopack source for a configured plan (no network until it is used).</summary>
    public static IUpdateSource Create(UpdatePlan plan, Func<string?> token)
    {
        if (!plan.Configured || plan.Location is null) throw new InvalidOperationException(plan.Message);
        return plan.Kind switch
        {
            UpdateSourceConfig.GitHub => new GithubSource(plan.Location, token(), plan.Prerelease),
            _ => new SimpleFileSource(new DirectoryInfo(plan.Location)),
        };
    }
}

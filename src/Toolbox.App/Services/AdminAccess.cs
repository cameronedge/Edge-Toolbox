using Toolbox.Core;

namespace Toolbox.App.Services;

/// <summary>
/// Who is an admin. With a company shared folder set, admins are the Windows user names in the company settings
/// file (<see cref="CompanySettingsService.Admins"/>). The local <see cref="AppSettings.IsAdmin"/> flag counts only
/// when no company folder is configured, or in a DEBUG build (developer convenience).
/// </summary>
public static class AdminResolver
{
#if DEBUG
    public const bool IsDebugBuild = true;
#else
    public const bool IsDebugBuild = false;
#endif

    public static bool IsAdmin(string userName, bool localFlag, bool companyFolderSet, IReadOnlyList<string>? companyAdmins,
        bool debugBuild = IsDebugBuild)
    {
        if (companyFolderSet && companyAdmins is not null && Contains(companyAdmins, userName)) return true;
        if (!companyFolderSet) return localFlag;
        return debugBuild && localFlag;
    }

    public static bool Contains(IEnumerable<string> userNames, string userName)
    {
        var me = NormalizeUser(userName);
        return me.Length > 0 && userNames.Any(u => string.Equals(NormalizeUser(u), me, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>"EDGE\jsmith", "jsmith@edge.com" and " JSmith " all become "jsmith".</summary>
    public static string NormalizeUser(string? userName)
    {
        var u = (userName ?? "").Trim();
        var slash = u.LastIndexOf('\\');
        if (slash >= 0) u = u[(slash + 1)..];
        var at = u.IndexOf('@');
        if (at >= 0) u = u[..at];
        return u.Trim().ToLowerInvariant();
    }
}

/// <summary>The current user's admin status and tool visibility (read fresh each call: the company file may change).</summary>
public sealed class AdminAccess(JsonSettingsStore store, CompanySettingsService company)
{
    public string UserName { get; init; } = Environment.UserName;

    public bool IsCurrentUserAdmin()
    {
        var s = store.Load();
        var folderSet = !string.IsNullOrWhiteSpace(s.CompanySharedFolder);
        return AdminResolver.IsAdmin(UserName, s.IsAdmin, folderSet, folderSet ? company.Admins() : null);
    }

    /// <summary>The local "Show Admin tab" checkbox is only offered when it actually counts.</summary>
    public bool LocalFlagCounts => AdminResolver.IsDebugBuild || !company.HasCompanyFolder;

    public string Explain()
    {
        if (!company.HasCompanyFolder) return "No company shared folder set: the admin flag in this PC's settings is used.";
        return company.Admins() is { } list
            ? $"Admins (company settings): {string.Join(", ", list)}" + (AdminResolver.IsDebugBuild ? ". Developer build: the local flag also counts." : ".")
            : "The company settings have no admin list yet (or the shared folder can't be read)." +
              (AdminResolver.IsDebugBuild ? " Developer build: the local flag counts." : "");
    }

    public IReadOnlySet<string> HiddenToolsForCurrentUser() => company.ToolVisibility().HiddenFor(UserName);
}

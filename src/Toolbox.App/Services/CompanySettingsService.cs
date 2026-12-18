using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Toolbox.App.Services.Updates;
using Toolbox.Core;

namespace Toolbox.App.Services;

/// <summary>
/// Company-wide settings that aren't in <see cref="AppSettings"/>: the monthly spend cap per key, the admin list,
/// per-user tool visibility (feature flags) and the update source.
/// Kept in &lt;CompanySharedFolder&gt;\Toolbox Admin\company-settings.json (written through ISafeFileWriter,
/// so the old file is archived). Until the shared folder is set, the cap and the update source live in the local
/// settings file; the admin list and feature flags need the shared folder.
/// Only admins may change any of it; everyone else sees it read-only.
/// </summary>
public sealed class CompanySettingsService(JsonSettingsStore store, ISafeFileWriter writer)
{
    public const string FileName = "company-settings.json";
    public const string CapKey = "monthlyCapUsd";
    public const string AdminsKey = "admins";
    public const string ToolVisibilityKey = "toolVisibility";
    public const string UpdateSourceKey = "updateSource";
    public const decimal DefaultMonthlyCapUsd = 20m;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static string? CompanyFile(string? companySharedFolder) =>
        AppPaths.AdminFolder(companySharedFolder) is { } a ? Path.Combine(a, FileName) : null;

    /// <summary>True when the company shared folder is set in this PC's settings.</summary>
    public bool HasCompanyFolder => !string.IsNullOrWhiteSpace(store.Load().CompanySharedFolder);

    // ---------------- Monthly cap ----------------

    public decimal MonthlyCapUsd()
    {
        if (ReadCompany() is { } o && o[CapKey] is JsonValue v && v.TryGetValue<decimal>(out var cap) && cap > 0) return cap;
        return decimal.TryParse(store.GetExtra(CapKey), NumberStyles.Number, CultureInfo.InvariantCulture, out var local) && local > 0
            ? local : DefaultMonthlyCapUsd;
    }

    /// <summary>Saves the cap (admins only; the caller checks). Returns where it was saved.</summary>
    public async Task<string> SaveMonthlyCapAsync(decimal capUsd, CancellationToken ct = default)
    {
        if (capUsd <= 0) throw new ArgumentOutOfRangeException(nameof(capUsd), "The cap must be more than $0.");
        if (CompanyFile(store.Load().CompanySharedFolder) is null)
        {
            store.SetExtra(CapKey, capUsd.ToString(CultureInfo.InvariantCulture));
            return "this PC (set the company shared folder to share it)";
        }
        return await UpdateCompanyAsync(o => o[CapKey] = capUsd, ct);
    }

    // ---------------- Admins ----------------

    /// <summary>
    /// The Windows user names listed as admins in the company file, or null when there is no company file / no list
    /// (folder not set, offline, or never saved).
    /// </summary>
    public IReadOnlyList<string>? Admins()
    {
        if (ReadCompany() is not { } o || o[AdminsKey] is not JsonArray a) return null;
        return a.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "")
            .Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Saves the admin list (needs the company shared folder). Returns the file written.</summary>
    public Task<string> SaveAdminsAsync(IEnumerable<string> userNames, CancellationToken ct = default)
    {
        var list = userNames.Select(u => u.Trim()).Where(u => u.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0) throw new ArgumentException("Keep at least one admin, or nobody can open the Admin tab.", nameof(userNames));
        return UpdateCompanyAsync(o => o[AdminsKey] = new JsonArray(list.Select(u => (JsonNode)JsonValue.Create(u)!).ToArray()), ct);
    }

    /// <summary>
    /// When an admin first points this PC at a company folder whose file has no admin list yet, seed the list with
    /// that admin so nobody gets locked out. Does nothing if a list already exists.
    /// </summary>
    public async Task<bool> SeedAdminIfMissingAsync(string userName, CancellationToken ct = default)
    {
        if (!HasCompanyFolder || Admins() is not null) return false;
        await SaveAdminsAsync([userName], ct);
        return true;
    }

    // ---------------- Feature flags ----------------

    public ToolVisibility ToolVisibility()
    {
        try
        {
            return ReadCompany()?[ToolVisibilityKey] is JsonObject o ? o.Deserialize<ToolVisibility>(Json)?.Normalized() ?? new() : new();
        }
        catch (JsonException) { return new(); }
    }

    public Task<string> SaveToolVisibilityAsync(ToolVisibility visibility, CancellationToken ct = default) =>
        UpdateCompanyAsync(o => o[ToolVisibilityKey] = JsonSerializer.SerializeToNode(visibility.Normalized(), Json), ct);

    // ---------------- Update source ----------------

    /// <summary>The configured update source; default: folder source with no location (= updates not configured).</summary>
    public UpdateSourceConfig UpdateSource()
    {
        try
        {
            if (ReadCompany()?[UpdateSourceKey] is JsonObject o && o.Deserialize<UpdateSourceConfig>(Json) is { } c) return c;
            if (store.GetExtra(UpdateSourceKey) is { Length: > 0 } local && JsonSerializer.Deserialize<UpdateSourceConfig>(local, Json) is { } l) return l;
        }
        catch (JsonException) { }
        return UpdateSourceConfig.Default;
    }

    /// <summary>Saves the update source (admins only). Without the company folder it is kept on this PC.</summary>
    public async Task<string> SaveUpdateSourceAsync(UpdateSourceConfig config, CancellationToken ct = default)
    {
        if (CompanyFile(store.Load().CompanySharedFolder) is null)
        {
            store.SetExtra(UpdateSourceKey, JsonSerializer.Serialize(config, Json));
            return "this PC (set the company shared folder to share it)";
        }
        return await UpdateCompanyAsync(o => o[UpdateSourceKey] = JsonSerializer.SerializeToNode(config, Json), ct);
    }

    // ---------------- File ----------------

    private async Task<string> UpdateCompanyAsync(Action<JsonObject> change, CancellationToken ct)
    {
        var file = CompanyFile(store.Load().CompanySharedFolder)
                   ?? throw new InvalidOperationException("Set the company shared folder in Settings first.");
        var o = ReadCompany() ?? new JsonObject();
        change(o);
        writer.EnsureFolder(Path.GetDirectoryName(file)!);
        await writer.WriteAllBytesAsync(file, Encoding.UTF8.GetBytes(o.ToJsonString(Json)), ct);
        return file;
    }

    private JsonObject? ReadCompany()
    {
        try
        {
            var file = CompanyFile(store.Load().CompanySharedFolder);
            return file is not null && File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file)) as JsonObject : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}

/// <summary>
/// Per-user tool visibility. <see cref="Users"/> maps a Windows user name to the tool Ids hidden for that user;
/// a user with no entry gets <see cref="DefaultHidden"/>. Admins always see every tool.
/// </summary>
public sealed class ToolVisibility
{
    public List<string> DefaultHidden { get; set; } = [];
    public Dictionary<string, List<string>> Users { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The tool Ids hidden for <paramref name="userName"/> (its own entry, else the default).</summary>
    public IReadOnlySet<string> HiddenFor(string userName)
    {
        var key = AdminResolver.NormalizeUser(userName);
        var list = Users.FirstOrDefault(kv => string.Equals(AdminResolver.NormalizeUser(kv.Key), key, StringComparison.OrdinalIgnoreCase)).Value
                   ?? DefaultHidden;
        return new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The tools a user sees: admins everything; everyone else minus the hidden Ids.</summary>
    public static IReadOnlyList<T> Filter<T>(IReadOnlyList<T> tools, Func<T, string> id, IReadOnlySet<string> hidden, bool isAdmin) =>
        isAdmin || hidden.Count == 0 ? tools : tools.Where(t => !hidden.Contains(id(t))).ToList();

    internal ToolVisibility Normalized()
    {
        static List<string> Clean(IEnumerable<string>? ids) =>
            (ids ?? []).Select(i => i.Trim()).Where(i => i.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var users = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (u, ids) in Users ?? [])
            if (!string.IsNullOrWhiteSpace(u)) users[AdminResolver.NormalizeUser(u)] = Clean(ids);
        return new ToolVisibility { DefaultHidden = Clean(DefaultHidden), Users = users };
    }
}

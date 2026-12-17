using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Toolbox.Core;

namespace Toolbox.App.Services;

/// <summary>
/// Company-wide settings that aren't in <see cref="AppSettings"/> yet. Today: the monthly spend cap per key.
/// Kept in &lt;CompanySharedFolder&gt;\Toolbox Admin\company-settings.json (written through ISafeFileWriter,
/// so the old file is archived). Until the shared folder is set, the value lives in the local settings file.
/// Only admins may change it; everyone else sees it read-only.
/// </summary>
public sealed class CompanySettingsService(JsonSettingsStore store, ISafeFileWriter writer)
{
    public const string FileName = "company-settings.json";
    public const string CapKey = "monthlyCapUsd";
    public const decimal DefaultMonthlyCapUsd = 20m;

    public static string? CompanyFile(string? companySharedFolder) =>
        AppPaths.AdminFolder(companySharedFolder) is { } a ? Path.Combine(a, FileName) : null;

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
        var file = CompanyFile(store.Load().CompanySharedFolder);
        if (file is null)
        {
            store.SetExtra(CapKey, capUsd.ToString(CultureInfo.InvariantCulture));
            return "this PC (set the company shared folder to share it)";
        }
        var o = ReadCompany() ?? new JsonObject();
        o[CapKey] = capUsd;
        writer.EnsureFolder(Path.GetDirectoryName(file)!);
        await writer.WriteAllBytesAsync(file, Encoding.UTF8.GetBytes(o.ToJsonString(new JsonSerializerOptions { WriteIndented = true })), ct);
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

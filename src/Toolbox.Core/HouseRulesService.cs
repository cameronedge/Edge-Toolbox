using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Toolbox.Core;

/// <summary>
/// House rules = company standard (&lt;CompanySharedFolder&gt;\Toolbox Admin\house-rules.json, else the
/// built-in defaults) merged with the project's Drafting\1 Shop CAD Files\_Assets\_Toolbox\rules.json. Only the properties present in
/// the project file override; <c>Extra</c> merges key by key. A broken file never blocks a run: it is
/// skipped and reported in <see cref="Warnings"/>.
/// </summary>
public sealed class HouseRulesService : IHouseRules
{
    public const string CompanyFileName = "house-rules.json";
    public const string ProjectFileName = "rules.json";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private readonly Func<string?> _companyFolder;
    private readonly List<string> _warnings = [];

    public HouseRulesService(Func<string?> companySharedFolder) => _companyFolder = companySharedFolder;

    public HouseRulesService(ISettingsStore settings) : this(() => settings.Load().CompanySharedFolder) { }

    /// <summary>Problems found by the last call (unreadable rule files that were skipped).</summary>
    public IReadOnlyList<string> Warnings => _warnings;

    public static string? CompanyFile(string? companySharedFolder) =>
        AppPaths.AdminFolder(companySharedFolder) is { } a ? Path.Combine(a, CompanyFileName) : null;

    public static string ProjectFile(IProjectContext project) =>
        Path.Combine(project.PathOf(FolderStandard.ToolboxData), ProjectFileName);

    /// <summary>The company standard (built-in defaults where the company file is missing or silent).</summary>
    public HouseRules Company()
    {
        _warnings.Clear();
        return Merge(Defaults(), ReadObject(CompanyFile(_companyFolder())));
    }

    public HouseRules ForProject(IProjectContext project)
    {
        var company = Company();
        return Merge(company, ReadObject(ProjectFile(project)));
    }

    /// <summary>The property names the project overrides (for the admin "who overrides what" view).</summary>
    public IReadOnlyList<string> ProjectOverrides(IProjectContext project) =>
        ReadObject(ProjectFile(project)) is { } o ? o.Select(p => p.Key).ToList() : [];

    /// <summary>
    /// Saves project overrides through the safe writer (the previous rules.json is archived).
    /// Only the given properties are written, so everything else keeps following the company standard.
    /// </summary>
    public Task<WriteResult> SaveProjectOverridesAsync(IProjectContext project, JsonObject overrides,
        ISafeFileWriter writer, CancellationToken ct = default) =>
        writer.WriteAllBytesAsync(ProjectFile(project), Encoding.UTF8.GetBytes(overrides.ToJsonString(Json)), ct);

    public static HouseRules Defaults() => new();

    /// <summary>Overlays the properties present in <paramref name="overrides"/> on <paramref name="baseRules"/>.</summary>
    public static HouseRules Merge(HouseRules baseRules, JsonObject? overrides)
    {
        var merged = JsonSerializer.SerializeToNode(baseRules, Json)!.AsObject();
        if (overrides is not null)
        {
            foreach (var (key, value) in overrides)
            {
                var existing = merged.Select(p => p.Key)
                    .FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) ?? key;
                if (merged[existing] is JsonObject baseObj && value is JsonObject overObj)
                {
                    foreach (var (k, v) in overObj) baseObj[k] = v?.DeepClone(); // Extra: key by key
                }
                else
                {
                    merged.Remove(existing);
                    merged[existing] = value?.DeepClone();
                }
            }
        }
        return merged.Deserialize<HouseRules>(Json) ?? Defaults();
    }

    private JsonObject? ReadObject(string? file)
    {
        if (file is null) return null;
        try
        {
            if (!File.Exists(file)) return null;
            if (JsonNode.Parse(File.ReadAllText(file), documentOptions: new JsonDocumentOptions
                    { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) is JsonObject o)
            {
                // Validate the types now so one bad value doesn't throw later.
                Merge(Defaults(), o);
                return o;
            }
            _warnings.Add($"{file}: not a JSON object; ignored.");
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _warnings.Add($"{file}: {e.Message} Ignored.");
        }
        return null;
    }
}

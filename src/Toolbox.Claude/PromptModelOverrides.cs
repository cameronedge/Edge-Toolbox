using System.Text.Json;

namespace Toolbox.Claude;

/// <summary>One prompt's override: a tier ("deep" / "standard" / "cheap") or a model id, and/or an effort.</summary>
/// <param name="Tier">Tier name; ignored when <paramref name="Model"/> is set.</param>
/// <param name="Model">Model id, e.g. "claude-sonnet-5-5".</param>
/// <param name="Effort">"low" | "medium" | "high" | "xhigh" | "max"; "default" = the model's own default; null = keep the prompt's.</param>
public sealed record PromptModelOverride(string? Tier, string? Model, string? Effort)
{
    public const string DefaultEffort = "default";
}

/// <summary>
/// Per-prompt model overrides, so a cheaper model can be switched on for one step without a release.
/// Files (both optional; when neither exists nothing changes):
///   &lt;app folder&gt;\model-overrides.json                 shipped default
///   %LOCALAPPDATA%\EdgeToolbox\model-overrides.json     this PC; wins per prompt id
/// Format: { "materials.extract-finish-schedule": { "model": "claude-sonnet-5-5", "effort": "medium" },
///           "doors.read-handing": { "tier": "standard" } }
/// Keys starting with "_" are comments. A bad entry is skipped with a warning, never a crash.
/// </summary>
public sealed class PromptModelOverrides
{
    public const string FileName = "model-overrides.json";

    private static readonly HashSet<string> Efforts = new(StringComparer.OrdinalIgnoreCase)
        { "low", "medium", "high", "xhigh", "max", PromptModelOverride.DefaultEffort };
    private static readonly HashSet<string> Tiers = new(StringComparer.OrdinalIgnoreCase)
        { ClaudeModelCatalog.TierDeep, ClaudeModelCatalog.TierStandard, ClaudeModelCatalog.TierCheap };

    private readonly Dictionary<string, PromptModelOverride> _entries;

    public static PromptModelOverrides Empty { get; } = new(new Dictionary<string, PromptModelOverride>(), []);

    private PromptModelOverrides(Dictionary<string, PromptModelOverride> entries, List<string> warnings)
    {
        _entries = entries;
        Warnings = warnings;
    }

    public IReadOnlyDictionary<string, PromptModelOverride> Entries => _entries;

    /// <summary>Problems found while loading (bad JSON, unknown effort...). Content-free: file names and prompt ids only.</summary>
    public IReadOnlyList<string> Warnings { get; }

    public bool IsEmpty => _entries.Count == 0;

    /// <summary>The shipped default next to the app, then the user's file in <paramref name="userFolder"/> (wins per prompt id).</summary>
    public static PromptModelOverrides LoadDefault(string userFolder) =>
        Load(Path.Combine(AppContext.BaseDirectory, FileName), Path.Combine(userFolder, FileName));

    /// <summary>Loads the files in order; a later file wins per prompt id. Missing files are skipped.</summary>
    public static PromptModelOverrides Load(params string?[] paths)
    {
        var entries = new Dictionary<string, PromptModelOverride>(StringComparer.Ordinal);
        var warnings = new List<string>();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
            string text;
            try { text = File.ReadAllText(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"{Path.GetFileName(path)}: could not be read ({ex.GetType().Name}).");
                continue;
            }
            foreach (var (id, o) in ParseEntries(text, path, warnings)) entries[id] = o;
        }
        return new PromptModelOverrides(entries, warnings);
    }

    /// <summary>Parses one file's JSON text (for tests and the eval kit).</summary>
    public static PromptModelOverrides Parse(string json, string source = FileName)
    {
        var warnings = new List<string>();
        var entries = new Dictionary<string, PromptModelOverride>(StringComparer.Ordinal);
        foreach (var (id, o) in ParseEntries(json, source, warnings)) entries[id] = o;
        return new PromptModelOverrides(entries, warnings);
    }

    private static IEnumerable<(string Id, PromptModelOverride O)> ParseEntries(string json, string source, List<string> warnings)
    {
        var name = Path.GetFileName(source);
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
        catch (JsonException ex)
        {
            warnings.Add($"{name}: not valid JSON (line {ex.LineNumber}); no overrides used from it.");
            yield break;
        }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                warnings.Add($"{name}: must be a JSON object of prompt id -> override.");
                yield break;
            }
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Name.StartsWith('_')) continue;
                if (p.Value.ValueKind != JsonValueKind.Object)
                {
                    warnings.Add($"{name}: {p.Name} must be an object like {{\"model\": \"...\", \"effort\": \"...\"}}.");
                    continue;
                }
                string? Str(string k) => p.Value.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { } s && s.Trim().Length > 0 ? s.Trim() : null;
                var tier = Str("tier");
                var model = Str("model");
                var effort = Str("effort");
                if (model is not null && !model.StartsWith("claude-", StringComparison.OrdinalIgnoreCase))
                {
                    warnings.Add($"{name}: {p.Name} model must be a Claude model id (claude-...); entry skipped.");
                    continue;
                }
                if (tier is not null && !Tiers.Contains(tier))
                {
                    warnings.Add($"{name}: {p.Name} tier must be deep, standard or cheap; entry skipped.");
                    continue;
                }
                if (effort is not null && !Efforts.Contains(effort))
                {
                    warnings.Add($"{name}: {p.Name} effort must be low, medium, high, xhigh, max or default; entry skipped.");
                    continue;
                }
                if (tier is null && model is null && effort is null)
                {
                    warnings.Add($"{name}: {p.Name} sets nothing; entry skipped.");
                    continue;
                }
                if (tier is not null && model is not null) warnings.Add($"{name}: {p.Name} sets both tier and model; the model is used.");
                yield return (p.Name, new PromptModelOverride(model is null ? tier?.ToLowerInvariant() : null, model?.ToLowerInvariant(), effort?.ToLowerInvariant()));
            }
        }
    }

    /// <summary>
    /// The request with this prompt's override applied (the same request when there is none). The model goes into
    /// <see cref="ClaudeRequest.Tier"/>, which <see cref="ClaudeModelCatalog.ModelFor"/> passes through as a model id.
    /// </summary>
    public ClaudeRequest Apply(ClaudeRequest request, out string? note)
    {
        note = null;
        if (!_entries.TryGetValue(request.PromptId, out var o)) return request;
        var tier = o.Model ?? o.Tier ?? request.Tier;
        var effort = o.Effort is null ? request.Effort
            : o.Effort == PromptModelOverride.DefaultEffort ? null : o.Effort;
        if (string.Equals(tier, request.Tier, StringComparison.OrdinalIgnoreCase) && string.Equals(effort, request.Effort, StringComparison.OrdinalIgnoreCase))
            return request;
        note = $"{(o.Model is not null ? "model" : "tier")}={tier} effort={effort ?? "default"} (prompt: tier={request.Tier} effort={request.Effort ?? "default"})";
        return request with { Tier = tier, Effort = effort };
    }

    /// <summary>What <see cref="Apply"/> would change for this request, or null.</summary>
    public string? Describe(ClaudeRequest request)
    {
        Apply(request, out var note);
        return note;
    }
}

/// <summary>Applies <see cref="PromptModelOverrides"/> to every request before it reaches the real client.</summary>
public sealed class PromptOverrideClient(IClaudeClient inner, PromptModelOverrides overrides) : IClaudeClient
{
    public IClaudeClient Inner { get; } = inner ?? throw new ArgumentNullException(nameof(inner));
    public PromptModelOverrides Overrides { get; } = overrides ?? PromptModelOverrides.Empty;

    public Task<ClaudeResult> AskAsync(ClaudeRequest request, CancellationToken ct = default) =>
        Inner.AskAsync(Overrides.Apply(request, out _), ct);
}

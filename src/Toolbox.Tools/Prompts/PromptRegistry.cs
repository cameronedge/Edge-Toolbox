using System.Reflection;
using System.Text.Json;
using Toolbox.Claude;

namespace Toolbox.Tools.Prompts;

/// <summary>One versioned prompt: system text + the JSON schema its answer must match.</summary>
public sealed record PromptDefinition(
    string Id,
    string Version,
    string Tier,
    int MaxTokens,
    bool CacheParts,
    string System,
    string JsonSchema,
    string? Effort = null,
    int? WebMaxUses = null)
{
    /// <summary>Builds the Claude request for this prompt (the run log records Id + Version).</summary>
    public ClaudeRequest ToRequest(IReadOnlyList<ClaudePart> parts, bool allowWebSearch = false, string? tierOverride = null) =>
        new(Id, Version, System, parts, JsonSchema, tierOverride ?? Tier, MaxTokens, allowWebSearch, CacheParts, Effort,
            allowWebSearch ? WebMaxUses : null);
}

/// <summary>
/// Prompts are embedded resources under Prompts\, two files per version:
///   &lt;id&gt;.v&lt;version&gt;.system.md   front matter (id, version, tier, max_tokens, cache_parts, optional effort and web_max_uses) + system text
///   &lt;id&gt;.v&lt;version&gt;.schema.json  JSON schema of the answer
/// A prompt is never edited in place once shipped: a change is a new version file, so every
/// output can be traced to the exact prompt text that produced it.
/// </summary>
public sealed class PromptRegistry
{
    private readonly Dictionary<string, SortedDictionary<int, PromptDefinition>> _prompts = new(StringComparer.Ordinal);

    public static PromptRegistry Default { get; } = LoadEmbedded(typeof(PromptRegistry).Assembly);

    public IReadOnlyCollection<string> Ids => _prompts.Keys;

    public IEnumerable<PromptDefinition> All => _prompts.Values.SelectMany(v => v.Values);

    /// <summary>The given version, or the latest when version is null.</summary>
    public PromptDefinition Get(string id, string? version = null)
    {
        if (!_prompts.TryGetValue(id, out var versions)) throw new KeyNotFoundException($"Unknown prompt '{id}'.");
        if (version == null) return versions.Values.Last();
        if (int.TryParse(version, out var v) && versions.TryGetValue(v, out var p)) return p;
        throw new KeyNotFoundException($"Prompt '{id}' has no version {version}.");
    }

    public static PromptRegistry LoadEmbedded(Assembly assembly)
    {
        var reg = new PromptRegistry();
        var names = assembly.GetManifestResourceNames();
        const string marker = ".Prompts.";
        foreach (var sysName in names.Where(n => n.Contains(marker) && n.EndsWith(".system.md", StringComparison.Ordinal)))
        {
            var schemaName = sysName[..^".system.md".Length] + ".schema.json";
            if (!names.Contains(schemaName)) throw new InvalidDataException($"Prompt resource {sysName} has no matching schema {schemaName}.");
            reg.Add(Parse(Read(assembly, sysName), Read(assembly, schemaName), sysName));
        }
        return reg;
    }

    public void Add(PromptDefinition p)
    {
        if (!int.TryParse(p.Version, out var v)) throw new InvalidDataException($"Prompt {p.Id}: version must be an integer.");
        if (!_prompts.TryGetValue(p.Id, out var versions)) _prompts[p.Id] = versions = new();
        if (!versions.TryAdd(v, p)) throw new InvalidDataException($"Prompt {p.Id} v{v} is defined twice.");
    }

    /// <summary>Parses the front matter + body of a .system.md file.</summary>
    public static PromptDefinition Parse(string systemFile, string schema, string sourceName = "")
    {
        var text = systemFile.Replace("\r\n", "\n");
        if (!text.StartsWith("---\n", StringComparison.Ordinal)) throw new InvalidDataException($"{sourceName}: missing front matter.");
        int end = text.IndexOf("\n---\n", 4, StringComparison.Ordinal);
        if (end < 0) throw new InvalidDataException($"{sourceName}: unterminated front matter.");
        var meta = text[4..end].Split('\n')
            .Select(l => l.Split(':', 2))
            .Where(kv => kv.Length == 2)
            .ToDictionary(kv => kv[0].Trim(), kv => kv[1].Trim(), StringComparer.OrdinalIgnoreCase);
        var body = text[(end + 5)..].Trim();

        string Req(string k) => meta.TryGetValue(k, out var v) && v.Length > 0 ? v : throw new InvalidDataException($"{sourceName}: front matter needs '{k}'.");
        using (var doc = JsonDocument.Parse(schema))
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"{sourceName}: schema must be an object.");

        return new PromptDefinition(
            Id: Req("id"),
            Version: Req("version"),
            Tier: meta.GetValueOrDefault("tier", "standard"),
            MaxTokens: int.TryParse(meta.GetValueOrDefault("max_tokens"), out var mt) ? mt : 8000,
            CacheParts: bool.TryParse(meta.GetValueOrDefault("cache_parts"), out var cp) && cp,
            System: body,
            JsonSchema: schema,
            Effort: meta.TryGetValue("effort", out var ef) && ef.Length > 0 ? ef : null,
            WebMaxUses: int.TryParse(meta.GetValueOrDefault("web_max_uses"), out var wm) && wm > 0 ? wm : null);
    }

    private static string Read(Assembly a, string name)
    {
        using var s = a.GetManifestResourceStream(name)!;
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }
}

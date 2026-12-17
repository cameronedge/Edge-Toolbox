using System.Text.Json;
using System.Text.Json.Serialization;
using Toolbox.Claude;
using Toolbox.Tools.Prompts;

namespace Toolbox.Tools.Materials;

public sealed record TakeoffMark(
    [property: JsonPropertyName("mark")] string Mark,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("evidence")] string Evidence);

public sealed record TakeoffScopeResult(
    [property: JsonPropertyName("marks")] IReadOnlyList<TakeoffMark> Marks,
    [property: JsonPropertyName("ve_substitutions")] IReadOnlyList<VeSubstitution> VeSubstitutions,
    [property: JsonPropertyName("notes")] IReadOnlyList<string> Notes)
{
    /// <summary>The takeoff's decisions as <see cref="ScopeDecisions"/> (one entry per mark, upper case).</summary>
    public ScopeDecisions ToDecisions()
    {
        var d = new ScopeDecisions();
        foreach (var m in Marks)
        {
            var key = m.Mark.Trim().ToUpperInvariant();
            if (key.Length == 0) continue;
            var s = ScopePrompts.ParseStatus(m.Status);
            // Two answers for one mark that disagree: a conflict, never silently chosen.
            d.Status[key] = d.Status.TryGetValue(key, out var prev) && prev != s ? ScopeStatus.Unknown : s;
        }
        foreach (var v in VeSubstitutions)
            d.VeSubstitutions.Add(v with { Mark = v.Mark.Trim().ToUpperInvariant() });
        return d;
    }
}

/// <summary>"materials.read-takeoff-scope": takeoff summary pages + TAKEOFF KEY crops -> scope per tag.</summary>
public static class ScopePrompts
{
    public const string ReadTakeoffScopeId = "materials.read-takeoff-scope";

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <param name="images">Low-resolution page images / TAKEOFF KEY crops, each labelled with page and sheet.</param>
    /// <param name="pageText">Extracted vector text of the same pages (helps exact tag spelling), or null.</param>
    public static ClaudeRequest ReadTakeoffScope(IReadOnlyList<(byte[] Png, string Label)> images, string? pageText = null,
        PromptRegistry? registry = null, string? version = null)
    {
        if (images.Count == 0 && string.IsNullOrWhiteSpace(pageText))
            throw new ArgumentException("At least one takeoff image or some page text is required.", nameof(images));
        var p = (registry ?? PromptRegistry.Default).Get(ReadTakeoffScopeId, version);
        var parts = new List<ClaudePart>();
        parts.AddRange(images.Select(i => (ClaudePart)new ImagePart(i.Png, i.Label)));
        var text = $"These {images.Count} images are the takeoff summary pages and TAKEOFF KEY boxes. " +
                   "Return the scope decision for every material and hardware tag mentioned.";
        if (!string.IsNullOrWhiteSpace(pageText)) text += "\n\nEXTRACTED_TEXT:\n" + pageText;
        parts.Add(new TextPart(text));
        return p.ToRequest(parts);
    }

    public static TakeoffScopeResult Parse(string json) =>
        JsonSerializer.Deserialize<TakeoffScopeResult>(json, Json) ?? throw new InvalidDataException("Empty scope result.");

    public static ScopeStatus ParseStatus(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "in_scope" => ScopeStatus.InScope,
        "ve_removed" => ScopeStatus.VeRemoved,
        "excluded" => ScopeStatus.Excluded,
        "by_others" => ScopeStatus.ByOthers,
        _ => ScopeStatus.Unknown,
    };
}

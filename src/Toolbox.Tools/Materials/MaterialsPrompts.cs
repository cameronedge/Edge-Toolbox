using System.Text.Json;
using System.Text.Json.Serialization;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents.Excel;
using Toolbox.Tools.Prompts;

namespace Toolbox.Tools.Materials;

public sealed record FinishScheduleRow(
    [property: JsonPropertyName("mark")] string Mark,
    [property: JsonPropertyName("manufacturer")] string? Manufacturer,
    [property: JsonPropertyName("product")] string? Product,
    [property: JsonPropertyName("color_finish")] string? ColorFinish,
    [property: JsonPropertyName("size")] string? Size,
    [property: JsonPropertyName("notes")] string? Notes,
    [property: JsonPropertyName("confidence")] double Confidence);

public sealed record FinishScheduleExtraction(
    [property: JsonPropertyName("sheet")] string? Sheet,
    [property: JsonPropertyName("rows")] IReadOnlyList<FinishScheduleRow> Rows,
    [property: JsonPropertyName("reviewer_notes")] IReadOnlyList<string> ReviewerNotes);

public enum ScopeStatus { InScope, VeRemoved, Excluded, ByOthers, Unknown }

public sealed record VeSubstitution(
    [property: JsonPropertyName("mark")] string Mark,
    [property: JsonPropertyName("product")] string Product,
    [property: JsonPropertyName("ve_number")] string VeNumber);

/// <summary>Scope decisions from the takeoff / narrative, plus answers the user already gave.</summary>
public sealed class ScopeDecisions
{
    public Dictionary<string, ScopeStatus> Status { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public List<VeSubstitution> VeSubstitutions { get; init; } = [];
    /// <summary>Mark -> answer text, e.g. "WD-1004" -> "WHITE OAK".</summary>
    public Dictionary<string, string> Answers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record RuledMaterial(
    [property: JsonPropertyName("tag")] string Tag,
    [property: JsonPropertyName("desc")] string Desc,
    [property: JsonPropertyName("flags")] IReadOnlyList<string> Flags);

public sealed record RuledHardware(
    [property: JsonPropertyName("tag")] string Tag,
    [property: JsonPropertyName("um")] string Um,
    [property: JsonPropertyName("desc")] string Desc,
    [property: JsonPropertyName("flags")] IReadOnlyList<string> Flags);

public sealed record OmittedTag(
    [property: JsonPropertyName("tag")] string Tag,
    [property: JsonPropertyName("reason")] string Reason);

public sealed record OpenQuestion(
    [property: JsonPropertyName("tag")] string Tag,
    [property: JsonPropertyName("question")] string Question,
    [property: JsonPropertyName("options")] IReadOnlyList<string> Options);

public sealed record HouseRulesResult(
    [property: JsonPropertyName("materials")] IReadOnlyList<RuledMaterial> Materials,
    [property: JsonPropertyName("hardware")] IReadOnlyList<RuledHardware> Hardware,
    [property: JsonPropertyName("omitted")] IReadOnlyList<OmittedTag> Omitted,
    [property: JsonPropertyName("questions")] IReadOnlyList<OpenQuestion> Questions)
{
    public MaterialsList ToMaterialsList() => new(
        Materials.Select(m => new MaterialRow(m.Tag, m.Desc)).ToList(),
        Hardware.Select(h => new HardwareRow(h.Tag, h.Um, h.Desc)).ToList());
}

/// <summary>Builds the two materials Claude steps from the prompt registry and parses their answers.</summary>
public static class MaterialsPrompts
{
    public const string ExtractId = "materials.extract-finish-schedule";
    public const string HouseRulesId = "materials.apply-house-rules";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>Tiles of ONE finish schedule sheet, in reading order, each labelled with its position.</summary>
    /// <summary>
    /// Pinned versions: v2 for an unscoped read (unchanged), v3 when the run is scoped to an allow-list of tags (same tier,
    /// effort and schema).
    /// </summary>
    public const string ExtractVersion = "2", ScopedExtractVersion = "3";

    public static ClaudeRequest ExtractFinishSchedule(IReadOnlyList<(byte[] Png, string Label)> tiles, string? sheetHint = null,
        PromptRegistry? registry = null, string? version = null, IReadOnlyCollection<string>? allow = null)
    {
        if (tiles.Count == 0) throw new ArgumentException("At least one tile is required.", nameof(tiles));
        var p = (registry ?? PromptRegistry.Default).Get(ExtractId, version ?? (allow is null ? ExtractVersion : ScopedExtractVersion));
        var parts = new List<ClaudePart>();
        parts.AddRange(tiles.Select(t => (ClaudePart)new ImagePart(t.Png, t.Label)));
        parts.Add(new TextPart(
            $"These {tiles.Count} tiles cover the finish schedule table{(sheetHint != null ? $" on sheet {sheetHint}" : "")}. " +
            (allow is null ? "Return every schedule entry as a row."
                : "Return a row for each allowed mark.\n\n" + DoorSchedule.DoorPrompts.AllowList(allow, "tags"))));
        return p.ToRequest(parts);
    }

    public static FinishScheduleExtraction ParseExtraction(string json) =>
        JsonSerializer.Deserialize<FinishScheduleExtraction>(json, Json) ?? throw new InvalidDataException("Empty extraction.");

    public static ClaudeRequest ApplyHouseRules(FinishScheduleExtraction extracted, ScopeDecisions scope, HouseRules rules,
        PromptRegistry? registry = null, string? version = null)
    {
        var p = (registry ?? PromptRegistry.Default).Get(HouseRulesId, version);
        var scopeJson = new
        {
            marks = scope.Status.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => new { mark = kv.Key, status = StatusName(kv.Value) }),
            ve_substitutions = scope.VeSubstitutions,
            answers = scope.Answers.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => new { mark = kv.Key, answer = kv.Value }),
        };
        var rulesJson = new
        {
            paint_by_others = rules.PaintByOthers,
            unknown_value = rules.UnknownValue,
            stain_tmas = rules.StainTmas,
            require_oak_species = rules.RequireOakSpecies,
            never_fill_matl_number = rules.NeverFillMatlNumber,
            extra = rules.Extra,
        };
        var text =
            "EXTRACTED_ROWS:\n" + JsonSerializer.Serialize(extracted.Rows, Json) +
            "\n\nSCOPE:\n" + JsonSerializer.Serialize(scopeJson, Json) +
            "\n\nRULES:\n" + JsonSerializer.Serialize(rulesJson, Json);
        return p.ToRequest([new TextPart(text)]);
    }

    public static HouseRulesResult ParseHouseRules(string json) =>
        JsonSerializer.Deserialize<HouseRulesResult>(json, Json) ?? throw new InvalidDataException("Empty house-rules result.");

    public static string StatusName(ScopeStatus s) => s switch
    {
        ScopeStatus.InScope => "in_scope",
        ScopeStatus.VeRemoved => "ve_removed",
        ScopeStatus.Excluded => "excluded",
        ScopeStatus.ByOthers => "by_others",
        _ => "unknown",
    };

    /// <summary>The materials template shipped with the app (embedded copy of the skill's template).</summary>
    public static Stream OpenTemplate() =>
        typeof(MaterialsPrompts).Assembly.GetManifestResourceStream("Toolbox.Tools.Templates.Materials Template.xlsx")
        ?? throw new InvalidOperationException("Materials template resource is missing.");
}

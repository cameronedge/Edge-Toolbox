using System.Text.Json;
using System.Text.Json.Serialization;
using Toolbox.Claude;
using Toolbox.Tools.Prompts;

namespace Toolbox.Tools.CutSheets;

public sealed record PdfCandidate(
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("is_manufacturer")] bool IsManufacturer,
    [property: JsonPropertyName("confidence")] double Confidence);

public sealed record PdfCandidates(
    [property: JsonPropertyName("candidates")] IReadOnlyList<PdfCandidate> Candidates,
    [property: JsonPropertyName("notes")] string Notes);

/// <summary>
/// AI GEN sheet content, the same JSON shape the skill keeps in the library's AI\&lt;Key&gt;.json:
/// {"title","manufacturer","description","specifications":[["Label","Value"]],"features","standards","finishes","sources"}.
/// </summary>
public sealed class AiSpec
{
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("manufacturer")] public string Manufacturer { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("specifications")] public List<List<string>> Specifications { get; set; } = [];
    [JsonPropertyName("features")] public List<string> Features { get; set; } = [];
    [JsonPropertyName("standards")] public List<string> Standards { get; set; } = [];
    [JsonPropertyName("finishes")] public string Finishes { get; set; } = "";
    [JsonPropertyName("sources")] public List<string> Sources { get; set; } = [];

    private static readonly JsonSerializerOptions Read = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions Write = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Parses library JSON (hand-edited files too: a string where a list is expected becomes one item).</summary>
    public static AiSpec Parse(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var r = doc.RootElement;
        var s = new AiSpec
        {
            Title = Str(r, "title"),
            Manufacturer = Str(r, "manufacturer"),
            Description = Str(r, "description"),
            Finishes = Str(r, "finishes"),
            Features = List(r, "features"),
            Standards = List(r, "standards"),
            Sources = List(r, "sources"),
        };
        if (Prop(r, "specifications") is { ValueKind: JsonValueKind.Array } specs)
        {
            foreach (var row in specs.EnumerateArray())
            {
                if (row.ValueKind == JsonValueKind.Array)
                {
                    var cells = row.EnumerateArray().Select(c => c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : c.ToString()).ToList();
                    if (cells.Count == 1) cells.Add("");
                    if (cells.Count >= 2) s.Specifications.Add([cells[0], string.Join(" ", cells.Skip(1))]);
                }
                else if (row.ValueKind == JsonValueKind.Object)
                    s.Specifications.Add([Str(row, "label"), Str(row, "value")]);
            }
        }
        return s;
    }

    public string ToJson() => JsonSerializer.Serialize(this, Write);

    private static JsonElement? Prop(JsonElement o, string name)
    {
        if (o.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in o.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return null;
    }

    private static string Str(JsonElement o, string name) => Prop(o, name) switch
    {
        { ValueKind: JsonValueKind.String } v => v.GetString() ?? "",
        { ValueKind: JsonValueKind.Array } v => string.Join(", ", v.EnumerateArray().Select(x => x.ToString())),
        { ValueKind: JsonValueKind.Null } or null => "",
        var v => v.Value.ToString(),
    };

    private static List<string> List(JsonElement o, string name) => Prop(o, name) switch
    {
        { ValueKind: JsonValueKind.Array } v => v.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : x.ToString())
                                                 .Where(x => x.Trim().Length > 0).ToList(),
        { ValueKind: JsonValueKind.String } v when (v.GetString() ?? "").Trim().Length > 0 => [v.GetString()!],
        _ => [],
    };
}

/// <summary>Builds the two cut sheet Claude steps from the prompt registry and parses their answers.</summary>
public static class CutSheetPrompts
{
    public const string FindPdfId = "cutsheets.find-manufacturer-pdf";
    public const string AiSpecId = "cutsheets.ai-spec";

    /// <summary>
    /// Web searches per call when the prompt's front matter sets no web_max_uses. A cut sheet search rarely needs more:
    /// each search also brings in about 12K input tokens of result pages (the live runs: about 59K input with 5 allowed).
    /// </summary>
    public const int FindPdfWebUses = 3, AiSpecWebUses = 2;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private static string ItemJson(CutSheetItem i) => JsonSerializer.Serialize(new
    {
        tag = i.Tag,
        category = CutSheetCategories.Normalize(i.Category),
        title = i.Title,
        manufacturer = i.Mfr,
        model = i.Model,
        finish = i.Finish,
    });

    public static ClaudeRequest FindManufacturerPdf(CutSheetItem item, PromptRegistry? registry = null, string? version = null)
    {
        var p = (registry ?? PromptRegistry.Default).Get(FindPdfId, version);
        return p.ToRequest([new TextPart("ITEM:\n" + ItemJson(item))], allowWebSearch: true) with { WebMaxUses = p.WebMaxUses ?? FindPdfWebUses };
    }

    public static PdfCandidates ParseCandidates(string json) =>
        JsonSerializer.Deserialize<PdfCandidates>(json, Json) ?? new PdfCandidates([], "");

    public static ClaudeRequest AiSpecSheet(CutSheetItem item, PromptRegistry? registry = null, string? version = null)
    {
        var p = (registry ?? PromptRegistry.Default).Get(AiSpecId, version);
        return p.ToRequest([new TextPart("ITEM:\n" + ItemJson(item))], allowWebSearch: true) with { WebMaxUses = p.WebMaxUses ?? AiSpecWebUses };
    }
}

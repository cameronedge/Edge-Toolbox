using System.Text.Json;
using System.Text.Json.Nodes;

namespace Toolbox.Claude;

/// <summary>
/// Structured outputs accept a subset of JSON Schema. Constraint keywords outside that subset
/// (numeric ranges, string lengths, item counts above 1, multipleOf) are removed from the copy
/// sent to the API and described in the field's "description" instead, the same way the
/// official SDKs' schema helpers do. The FULL schema is still enforced client-side by
/// <see cref="JsonSchemaValidator"/>, so prompts can keep their real constraints.
/// </summary>
public static class StructuredOutputSchema
{
    private static readonly string[] Stripped =
        ["minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "multipleOf", "minLength", "maxLength", "maxItems"];

    public static Dictionary<string, JsonElement> ForApi(string schema)
    {
        var node = JsonNode.Parse(schema) as JsonObject ?? throw new ArgumentException("JsonSchema must be a JSON object.");
        Strip(node);
        using var doc = JsonDocument.Parse(node.ToJsonString());
        return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
    }

    private static readonly string[] SchemaMaps = ["properties", "$defs", "definitions", "patternProperties"];
    private static readonly string[] SchemaValues = ["items", "additionalProperties", "not"];
    private static readonly string[] SchemaLists = ["anyOf", "allOf", "oneOf", "prefixItems"];

    /// <summary>Strips one schema object, then recurses only into sub-schema positions (never into property-name maps' keys).</summary>
    private static void Strip(JsonNode? node)
    {
        if (node is not JsonObject obj) return;
        var notes = new List<string>();
        foreach (var key in Stripped)
            if (obj.Remove(key, out var v)) notes.Add($"{key}: {v?.ToJsonString()}");
        if (obj["minItems"] is JsonValue mi && mi.TryGetValue<int>(out var n) && n > 1)
        {
            obj.Remove("minItems");
            notes.Add($"minItems: {n}");
        }
        if (notes.Count > 0)
        {
            var desc = obj["description"]?.GetValue<string>();
            obj["description"] = (string.IsNullOrEmpty(desc) ? "" : desc + " ") + "{" + string.Join(", ", notes) + "}";
        }
        foreach (var key in SchemaMaps)
            if (obj[key] is JsonObject map)
                foreach (var (_, child) in map.ToList()) Strip(child);
        foreach (var key in SchemaValues) Strip(obj[key]);
        foreach (var key in SchemaLists)
            if (obj[key] is JsonArray arr)
                foreach (var child in arr) Strip(child);
    }
}
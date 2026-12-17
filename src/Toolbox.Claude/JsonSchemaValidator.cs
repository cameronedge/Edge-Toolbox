using System.Text.Json;

namespace Toolbox.Claude;

/// <summary>
/// Small client-side JSON Schema validator for the subset the structured-outputs feature uses:
/// type (string or array), properties, required, additionalProperties, items, enum, const,
/// anyOf, minItems/maxItems, minLength/maxLength, minimum/maximum, $ref to "#/$defs/..." or
/// "#/definitions/...". Unknown keywords (description, title, format, ...) are ignored.
/// Messages name the failing JSON path only, never the value (so they are safe to log).
/// </summary>
public static class JsonSchemaValidator
{
    public static IReadOnlyList<string> Validate(string json, string schema)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException ex) { return [$"not valid JSON (line {ex.LineNumber}, byte {ex.BytePositionInLine})"]; }
        using (doc)
        using (var schemaDoc = JsonDocument.Parse(schema))
        {
            var errors = new List<string>();
            Check(doc.RootElement, schemaDoc.RootElement, schemaDoc.RootElement, "$", errors);
            return errors;
        }
    }

    public static bool IsValid(string json, string schema) => Validate(json, schema).Count == 0;

    private static void Check(JsonElement value, JsonElement schema, JsonElement root, string path, List<string> errors)
    {
        if (errors.Count > 20) return;
        if (schema.ValueKind == JsonValueKind.True) return;
        if (schema.ValueKind == JsonValueKind.False) { errors.Add($"{path}: not allowed"); return; }
        if (schema.ValueKind != JsonValueKind.Object) return;

        if (schema.TryGetProperty("$ref", out var refEl))
        {
            var target = Resolve(root, refEl.GetString());
            if (target is null) { errors.Add($"{path}: unresolved $ref"); return; }
            Check(value, target.Value, root, path, errors);
            return;
        }

        if (schema.TryGetProperty("anyOf", out var anyOf) && anyOf.ValueKind == JsonValueKind.Array)
        {
            bool ok = anyOf.EnumerateArray().Any(s =>
            {
                var e = new List<string>();
                Check(value, s, root, path, e);
                return e.Count == 0;
            });
            if (!ok) { errors.Add($"{path}: matches none of anyOf"); return; }
        }

        if (schema.TryGetProperty("type", out var typeEl) && !TypeMatches(value, typeEl))
        {
            errors.Add($"{path}: expected {typeEl.GetRawText()}, got {Kind(value)}");
            return;
        }

        if (schema.TryGetProperty("enum", out var en) && en.ValueKind == JsonValueKind.Array
            && !en.EnumerateArray().Any(e => JsonEquals(e, value)))
            errors.Add($"{path}: value not in enum");

        if (schema.TryGetProperty("const", out var cn) && !JsonEquals(cn, value))
            errors.Add($"{path}: value does not match const");

        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                CheckObject(value, schema, root, path, errors);
                break;
            case JsonValueKind.Array:
                var count = value.GetArrayLength();
                if (schema.TryGetProperty("minItems", out var minI) && count < minI.GetInt32()) errors.Add($"{path}: fewer than {minI.GetInt32()} items");
                if (schema.TryGetProperty("maxItems", out var maxI) && count > maxI.GetInt32()) errors.Add($"{path}: more than {maxI.GetInt32()} items");
                if (schema.TryGetProperty("items", out var items))
                {
                    int i = 0;
                    foreach (var item in value.EnumerateArray()) Check(item, items, root, $"{path}[{i++}]", errors);
                }
                break;
            case JsonValueKind.String:
                var len = value.GetString()!.Length;
                if (schema.TryGetProperty("minLength", out var minL) && len < minL.GetInt32()) errors.Add($"{path}: shorter than {minL.GetInt32()}");
                if (schema.TryGetProperty("maxLength", out var maxL) && len > maxL.GetInt32()) errors.Add($"{path}: longer than {maxL.GetInt32()}");
                break;
            case JsonValueKind.Number:
                var d = value.GetDouble();
                if (schema.TryGetProperty("minimum", out var mn) && d < mn.GetDouble()) errors.Add($"{path}: below minimum");
                if (schema.TryGetProperty("maximum", out var mx) && d > mx.GetDouble()) errors.Add($"{path}: above maximum");
                break;
        }
    }

    private static void CheckObject(JsonElement value, JsonElement schema, JsonElement root, string path, List<string> errors)
    {
        var props = schema.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object ? p : (JsonElement?)null;
        if (schema.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array)
            foreach (var r in req.EnumerateArray())
                if (!value.TryGetProperty(r.GetString()!, out _)) errors.Add($"{path}: missing required '{r.GetString()}'");

        schema.TryGetProperty("additionalProperties", out var addl);
        foreach (var prop in value.EnumerateObject())
        {
            var childPath = $"{path}.{prop.Name}";
            if (props is { } ps && ps.TryGetProperty(prop.Name, out var ps1)) Check(prop.Value, ps1, root, childPath, errors);
            else if (addl.ValueKind == JsonValueKind.False) errors.Add($"{path}: unexpected property '{prop.Name}'");
            else if (addl.ValueKind == JsonValueKind.Object) Check(prop.Value, addl, root, childPath, errors);
        }
    }

    private static JsonElement? Resolve(JsonElement root, string? reference)
    {
        if (reference is null || !reference.StartsWith("#/", StringComparison.Ordinal)) return reference == "#" ? root : null;
        var cur = root;
        foreach (var raw in reference[2..].Split('/'))
        {
            var seg = raw.Replace("~1", "/").Replace("~0", "~");
            if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(seg, out cur)) return null;
        }
        return cur;
    }

    private static bool TypeMatches(JsonElement value, JsonElement typeEl)
    {
        if (typeEl.ValueKind == JsonValueKind.Array) return typeEl.EnumerateArray().Any(t => TypeMatches(value, t));
        return typeEl.GetString() switch
        {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "string" => value.ValueKind == JsonValueKind.String,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "null" => value.ValueKind == JsonValueKind.Null,
            _ => true,
        };
    }

    private static string Kind(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.True or JsonValueKind.False => "boolean",
        _ => v.ValueKind.ToString().ToLowerInvariant(),
    };

    private static bool JsonEquals(JsonElement a, JsonElement b) =>
        a.ValueKind == b.ValueKind && a.GetRawText() == b.GetRawText()
        || a.ValueKind == JsonValueKind.Number && b.ValueKind == JsonValueKind.Number && a.GetDouble() == b.GetDouble();
}

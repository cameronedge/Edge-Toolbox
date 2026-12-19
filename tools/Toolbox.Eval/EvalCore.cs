
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Toolbox.Claude;

namespace Toolbox.Eval;

/// <summary>One model setting to try for a step. <see cref="Effort"/> null = the model's own default.</summary>
public sealed record Variant(string Name, string Model, string? Effort)
{
    /// <summary>The request as this variant sends it: the model id goes into Tier (ModelFor passes it through).</summary>
    public ClaudeRequest ApplyTo(ClaudeRequest r) => r with { Tier = Model, Effort = Effort };

    public string EffortText => Effort ?? "default";

    public static Variant Opus(string? effort = null) => new($"Opus {effort ?? "default"}", ClaudeModelCatalog.DefaultDeep, effort);
    public static Variant Sonnet(string? effort = null) => new($"Sonnet {effort ?? "default"}", ClaudeModelCatalog.DefaultStandard, effort);
    public static Variant Haiku() => new("Haiku default", ClaudeModelCatalog.DefaultCheap, null);
}

/// <summary>One scored number: <see cref="Value"/> of <see cref="OutOf"/>. Critical metrics decide pass / fail.</summary>
public sealed record Metric(string Name, int Value, int OutOf, bool Critical = true)
{
    public override string ToString() => $"{Name} {Value}/{OutOf}";
}

public sealed record StepScore(IReadOnlyList<Metric> Metrics, IReadOnlyList<string> Notes)
{
    public static StepScore Of(params Metric[] metrics) => new(metrics, []);
}

/// <summary>
/// Accuracy tolerance: a variant passes when, on every critical metric, it is never worse than the baseline (today's
/// setting), except that on a list of 20 or more items it may be at most 1 item worse.
/// </summary>
public static class PassRule
{
    public static int Allowance(int listSize) => listSize >= 20 ? 1 : 0;

    public static (bool Pass, string Why) Check(StepScore baseline, StepScore variant)
    {
        var why = new List<string>();
        foreach (var b in baseline.Metrics.Where(m => m.Critical))
        {
            var v = variant.Metrics.FirstOrDefault(m => m.Name == b.Name);
            if (v is null) { why.Add($"{b.Name} missing"); continue; }
            int allowed = Allowance(Math.Max(b.OutOf, v.OutOf));
            if (v.Value < b.Value - allowed)
                why.Add($"{b.Name} {v.Value} vs baseline {b.Value}" + (allowed > 0 ? $" (1 allowed on a {Math.Max(b.OutOf, v.OutOf)}-item list)" : ""));
        }
        return (why.Count == 0, why.Count == 0 ? "" : string.Join("; ", why));
    }
}

/// <summary>
/// Cost of one request before it is sent, on the shared <see cref="ClaudeCostEstimator"/> (the same math as the
/// estimate shown before Run). <see cref="Upper"/> is its upper bound of one attempt and is what the budget check uses;
/// <see cref="Expected"/> is the high end of its calibrated range (real runs cost 40-75% of the bound).
/// </summary>
public static class CostEstimator
{
    public static decimal Upper(ClaudeRequest r, string model) => ClaudeCostEstimator.UpperBound(r, model);

    public static decimal Expected(ClaudeRequest r, string model) =>
        Math.Round(Upper(r, model) * ClaudeCostEstimator.HighFactor, 4);
}

/// <summary>The hard dollar cap: a call is sent only when what is already spent plus its worst case fits.</summary>
public sealed class BudgetGuard(decimal budget)
{
    public decimal Budget { get; } = budget;
    public decimal Spent { get; private set; }
    public decimal Remaining => Budget - Spent;

    public bool Fits(decimal estimate) => Spent + estimate <= Budget;

    public void Add(decimal actual)
    {
        if (actual > 0) Spent += actual;
    }
}

/// <summary>An answer already paid for, saved so a re-run (after a stop or a crash) never pays for it twice.</summary>
public sealed record CachedAnswer(string Json, string Model, long InputTokens, long OutputTokens, decimal CostUsd, DateTime At);

/// <summary>Answers on disk under &lt;out&gt;\cache, keyed by a hash of everything sent (model, effort, prompt, parts).</summary>
public sealed class ResponseCache(string? folder)
{
    public static string Key(ClaudeRequest r, string model)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string? s) { h.AppendData(Encoding.UTF8.GetBytes(s ?? "")); h.AppendData([0]); }
        Add(model); Add(r.Effort); Add(r.PromptId); Add(r.PromptVersion); Add(r.System); Add(r.JsonSchema);
        Add(r.MaxTokens.ToString(CultureInfo.InvariantCulture)); Add(r.AllowWebSearch ? "web" : "");
        foreach (var p in r.Parts)
            switch (p)
            {
                case TextPart t: Add("T"); Add(t.Text); break;
                case ImagePart i: Add("I"); Add(i.Label); h.AppendData(i.Png); h.AppendData([0]); break;
            }
        return Convert.ToHexString(h.GetHashAndReset())[..32].ToLowerInvariant();
    }

    public CachedAnswer? Get(string key)
    {
        if (folder is null) return null;
        var f = Path.Combine(folder, key + ".json");
        if (!File.Exists(f)) return null;
        try { return JsonSerializer.Deserialize<CachedAnswer>(File.ReadAllText(f)); }
        catch (JsonException) { return null; }
    }

    public void Put(string key, CachedAnswer a)
    {
        if (folder is null) return;
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, key + ".json"), JsonSerializer.Serialize(a));
    }
}

/// <summary>The smallest JSON a schema accepts (empty arrays, first enum value, nulls where allowed): dry-run answers.</summary>
public static class SchemaSample
{
    public static string Minimal(string schema)
    {
        using var doc = JsonDocument.Parse(schema);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) Write(w, doc.RootElement, doc.RootElement, 0);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void Write(Utf8JsonWriter w, JsonElement s, JsonElement root, int depth)
    {
        if (depth > 32 || s.ValueKind != JsonValueKind.Object) { w.WriteNullValue(); return; }
        if (s.TryGetProperty("$ref", out var r) && r.GetString() is { } path)
        {
            var target = root;
            foreach (var seg in path.TrimStart('#', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
                if (!target.TryGetProperty(seg, out target)) { w.WriteNullValue(); return; }
            Write(w, target, root, depth + 1);
            return;
        }
        if (s.TryGetProperty("const", out var c)) { c.WriteTo(w); return; }
        if (s.TryGetProperty("enum", out var e) && e.GetArrayLength() > 0) { e[0].WriteTo(w); return; }
        if (s.TryGetProperty("anyOf", out var any) && any.GetArrayLength() > 0) { Write(w, any[0], root, depth + 1); return; }

        string type = "object";
        if (s.TryGetProperty("type", out var t))
        {
            if (t.ValueKind == JsonValueKind.String) type = t.GetString()!;
            else if (t.ValueKind == JsonValueKind.Array)
            {
                var types = t.EnumerateArray().Select(x => x.GetString()).ToList();
                type = types.Contains("null") ? "null" : types.FirstOrDefault() ?? "null";
            }
        }
        switch (type)
        {
            case "null": w.WriteNullValue(); break;
            case "boolean": w.WriteBooleanValue(false); break;
            case "integer":
            case "number":
                w.WriteNumberValue(s.TryGetProperty("minimum", out var min) ? min.GetDouble() : 0); break;
            case "string":
                int len = s.TryGetProperty("minLength", out var ml) ? ml.GetInt32() : 0;
                w.WriteStringValue(new string('x', len)); break;
            case "array":
                w.WriteStartArray();
                int n = s.TryGetProperty("minItems", out var mi) ? mi.GetInt32() : 0;
                for (int i = 0; i < n; i++)
                    if (s.TryGetProperty("items", out var items)) Write(w, items, root, depth + 1); else w.WriteNullValue();
                w.WriteEndArray();
                break;
            default:
                w.WriteStartObject();
                if (s.TryGetProperty("required", out var req) && s.TryGetProperty("properties", out var props))
                    foreach (var name in req.EnumerateArray().Select(x => x.GetString()!))
                    {
                        w.WritePropertyName(name);
                        if (props.TryGetProperty(name, out var ps)) Write(w, ps, root, depth + 1); else w.WriteNullValue();
                    }
                w.WriteEndObject();
                break;
        }
    }
}

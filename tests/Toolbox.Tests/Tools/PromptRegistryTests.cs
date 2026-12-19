using System.Text.Json;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Tests.Claude;
using Toolbox.Tools.Materials;
using Toolbox.Tools.Prompts;

namespace Toolbox.Tests.Tools;

public class PromptRegistryTests
{
    [Fact]
    public void Embedded_prompts_load_with_metadata()
    {
        var reg = PromptRegistry.Default;
        // unscoped reads stay pinned to v2; v3 (the allow-list version) keeps its tier, effort and schema
        var ex = reg.Get("materials.extract-finish-schedule", MaterialsPrompts.ExtractVersion);
        Assert.Equal("2", ex.Version);
        var scoped = reg.Get("materials.extract-finish-schedule");
        Assert.Equal(MaterialsPrompts.ScopedExtractVersion, scoped.Version);
        Assert.Equal((ex.Tier, ex.Effort, ex.MaxTokens, ex.CacheParts, ex.JsonSchema), (scoped.Tier, scoped.Effort, scoped.MaxTokens, scoped.CacheParts, scoped.JsonSchema));
        Assert.Equal("deep", ex.Tier);
        Assert.False(ex.CacheParts);
        Assert.Equal("low", ex.Effort);
        Assert.True(reg.Get("materials.extract-finish-schedule", "1").CacheParts);
        Assert.Null(reg.Get("materials.extract-finish-schedule", "1").Effort);
        Assert.Contains("FINISH SCHEDULE", ex.System);
        Assert.DoesNotContain("---", ex.System[..10]);

        var hr = reg.Get("materials.apply-house-rules", "1");
        Assert.Equal("standard", hr.Tier);
        Assert.Contains("PAINT BY OTHERS", hr.System);
        Assert.Contains("TMAS", hr.System);
        Assert.Contains("WHITE OAK", hr.System);
        Assert.Throws<KeyNotFoundException>(() => reg.Get("materials.apply-house-rules", "99"));
        Assert.Throws<KeyNotFoundException>(() => reg.Get("nope"));
    }

    [Fact]
    public void Every_prompt_schema_is_structured_output_ready()
    {
        foreach (var p in PromptRegistry.Default.All)
        {
            using var doc = JsonDocument.Parse(p.JsonSchema);
            CheckObjects(doc.RootElement, p.Id);
        }

        static void CheckObjects(JsonElement s, string id)
        {
            if (s.ValueKind != JsonValueKind.Object) return;
            if (s.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() == "object")
            {
                Assert.True(s.TryGetProperty("additionalProperties", out var ap) && ap.ValueKind == JsonValueKind.False, $"{id}: object without additionalProperties:false");
                var props = s.GetProperty("properties").EnumerateObject().Select(p => p.Name).OrderBy(x => x);
                var req = s.GetProperty("required").EnumerateArray().Select(x => x.GetString()!).OrderBy(x => x);
                Assert.Equal(props, req); // every property required (nullable types instead of optional)
            }
            foreach (var child in s.EnumerateObject()) CheckObjects(child.Value, id);
        }
    }

    [Fact]
    public void Newer_version_wins_unless_pinned()
    {
        var reg = new PromptRegistry();
        reg.Add(PromptRegistry.Parse("---\nid: x\nversion: 1\n---\nold", "{}"));
        reg.Add(PromptRegistry.Parse("---\nid: x\nversion: 2\ntier: deep\n---\nnew", "{}"));
        Assert.Equal("new", reg.Get("x").System);
        Assert.Equal("old", reg.Get("x", "1").System);
        Assert.Throws<InvalidDataException>(() => reg.Add(PromptRegistry.Parse("---\nid: x\nversion: 2\n---\ndup", "{}")));
        Assert.Throws<InvalidDataException>(() => PromptRegistry.Parse("no front matter", "{}"));
    }

    [Fact]
    public async Task Extract_request_round_trips_through_the_client()
    {
        var tiles = new List<(byte[], string)> { ([1, 2, 3], "A701 tile r0 c0"), ([4, 5, 6], "A701 tile r0 c1") };
        var req = MaterialsPrompts.ExtractFinishSchedule(tiles, "A701");
        Assert.Equal("materials.extract-finish-schedule", req.PromptId);
        Assert.False(req.CacheParts); Assert.Equal("low", req.Effort);
        Assert.Equal(3, req.Parts.Count);

        const string answer = """
            {"sheet":"A701","rows":[{"mark":"WD-1004","manufacturer":null,"product":"PLAIN SLICED WHITE OAK","color_finish":"DINESEN INVISIBLE OIL","size":null,"notes":null,"confidence":0.92}],"reviewer_notes":[]}
            """;
        var h = new FakeAnthropicHandler().EnqueueMessage(answer.Trim(), model: "claude-opus-5-5");
        using var c = new ClaudeClient(() => "sk-test", handler: h);
        var res = await c.AskAsync(req);
        var parsed = MaterialsPrompts.ParseExtraction(res.Json);
        Assert.Equal("WD-1004", parsed.Rows.Single().Mark);
        Assert.Contains("\"model\":\"claude-opus-5-5\"", h.Bodies[0]);
        // the API copy of the schema has no minimum/maximum, the client still enforces them
        Assert.DoesNotContain("\"minimum\"", h.Bodies[0]);
    }

    [Fact]
    public void House_rules_request_carries_rows_scope_and_rule_switches()
    {
        var ex = new FinishScheduleExtraction("A701",
            [new FinishScheduleRow("LQ-1000", "FORMICA", "7966-58", "NEW BURGUNDY", null, "VE-07 ALT", 0.9)], []);
        var scope = new ScopeDecisions
        {
            Status = { ["LQ-1000"] = ScopeStatus.InScope, ["MT-1002"] = ScopeStatus.Excluded },
            VeSubstitutions = { new VeSubstitution("LQ-1000", "FORMICA 7966-90 HIGH GLOSS LAMINATE", "VE-07") },
        };
        var req = MaterialsPrompts.ApplyHouseRules(ex, scope, new HouseRules { StainTmas = false });
        var text = ((TextPart)req.Parts.Single()).Text;
        Assert.Contains("\"mark\":\"LQ-1000\"", text);
        Assert.Contains("\"status\":\"excluded\"", text);
        Assert.Contains("\"ve_number\":\"VE-07\"", text);
        Assert.Contains("\"stain_tmas\":false", text);
        Assert.Contains("\"unknown_value\":\"PLEASE SPECIFY\"", text);

        var json = """{"materials":[{"tag":"LQ-1000","desc":"FORMICA 7966-90 HIGH GLOSS LAMINATE (VE-07)","flags":["VE_APPLIED"]}],"hardware":[],"omitted":[{"tag":"MT-1002","reason":"excluded"}],"questions":[]}""";
        Assert.Empty(JsonSchemaValidator.Validate(json, req.JsonSchema));
        var list = MaterialsPrompts.ParseHouseRules(json).ToMaterialsList();
        Assert.Equal("LQ-1000", list.Materials.Single().Tag);
    }
}

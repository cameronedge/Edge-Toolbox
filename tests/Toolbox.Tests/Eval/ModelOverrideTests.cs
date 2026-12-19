using Toolbox.Claude;
using Toolbox.Tests.Claude;
using Toolbox.Tests.Materials;
using Toolbox.Tools;

namespace Toolbox.Tests.Eval;

/// <summary>Per-prompt model overrides (model-overrides.json). Fakes only: no API call.</summary>
public class ModelOverrideTests
{
    private const string Schema = """{"type":"object","required":["ok"],"properties":{"ok":{"type":"boolean"}}}""";

    private static ClaudeRequest Req(string id = "materials.extract-finish-schedule", string tier = "deep", string? effort = "low") =>
        new(id, "2", "sys", [new TextPart("x")], Schema, Tier: tier, Effort: effort);

    private sealed class Recorder : IClaudeClient
    {
        public List<ClaudeRequest> Seen { get; } = [];
        public Task<ClaudeResult> AskAsync(ClaudeRequest request, CancellationToken ct = default)
        {
            Seen.Add(request);
            return Task.FromResult(new ClaudeResult("""{"ok":true}""", new ClaudeUsage("m", 1, 1, 0.01m)));
        }
    }

    [Fact]
    public void Missing_files_change_nothing()
    {
        var o = PromptModelOverrides.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "model-overrides.json"), null);
        Assert.True(o.IsEmpty);
        var r = Req();
        Assert.Same(r, o.Apply(r, out var note));
        Assert.Null(note);
    }

    [Fact]
    public void Model_and_effort_override_one_prompt_only()
    {
        var o = PromptModelOverrides.Parse("""
            { "_note": "comment",
              "materials.extract-finish-schedule": { "model": "claude-sonnet-5-5", "effort": "medium" } }
            """);
        Assert.Empty(o.Warnings);
        var r = o.Apply(Req(), out var note);
        Assert.Equal("claude-sonnet-5-5", r.Tier);
        Assert.Equal("medium", r.Effort);
        Assert.Contains("model=claude-sonnet-5-5", note);
        Assert.Contains("prompt: tier=deep effort=low", note);
        var other = Req("doors.read-handing");
        Assert.Same(other, o.Apply(other, out _));
        Assert.Null(o.Describe(Req("doors.read-handing")));
    }

    [Fact]
    public void Tier_override_keeps_effort_and_default_effort_clears_it()
    {
        var o = PromptModelOverrides.Parse("""
            { "doors.read-handing": { "tier": "standard" },
              "shopreview.review-sheet": { "effort": "default" } }
            """);
        var a = o.Apply(Req("doors.read-handing", effort: "low"), out _);
        Assert.Equal("standard", a.Tier);
        Assert.Equal("low", a.Effort);
        var b = o.Apply(Req("shopreview.review-sheet", effort: "high"), out var note);
        Assert.Equal("deep", b.Tier);
        Assert.Null(b.Effort);
        Assert.Contains("effort=default", note);
    }

    [Fact]
    public void Bad_entries_are_skipped_with_a_warning()
    {
        var o = PromptModelOverrides.Parse("""
            { "a": { "model": "gpt-9" }, "b": { "tier": "turbo" }, "c": { "effort": "huge" }, "d": {}, "e": "claude-x",
              "f": { "model": "claude-haiku-5-5" } }
            """);
        Assert.Equal(["f"], o.Entries.Keys.ToArray());
        Assert.Equal(5, o.Warnings.Count);
        Assert.Single(PromptModelOverrides.Parse("{ not json").Warnings);
    }

    [Fact]
    public void User_file_wins_over_the_shipped_default()
    {
        var dir = Path.Combine(Path.GetTempPath(), "w4-ovr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var shipped = Path.Combine(dir, "shipped.json");
            var user = Path.Combine(dir, "user.json");
            File.WriteAllText(shipped, """{ "p1": { "model": "claude-haiku-5-5" }, "p2": { "tier": "cheap" } }""");
            File.WriteAllText(user, """{ "p1": { "model": "claude-sonnet-5-5", "effort": "low" } }""");
            var o = PromptModelOverrides.Load(shipped, user);
            Assert.Equal("claude-sonnet-5-5", o.Entries["p1"].Model);
            Assert.Equal("cheap", o.Entries["p2"].Tier);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Catalog_passes_a_model_id_through()
    {
        var c = new ClaudeModelCatalog();
        Assert.Equal("claude-haiku-5-5", c.ModelFor("claude-haiku-5-5"));
        Assert.Equal("claude-opus-5-5", c.ModelFor("deep"));
        Assert.Equal("claude-sonnet-5-5", c.ModelFor("nonsense"));
    }

    [Fact]
    public async Task Override_client_rewrites_the_request_and_the_run_log_says_so()
    {
        var inner = new Recorder();
        var client = new PromptOverrideClient(inner, PromptModelOverrides.Parse("""{ "materials.extract-finish-schedule": { "model": "claude-sonnet-5-5" } }"""));
        var log = new FakeScope();
        await client.AskLoggedAsync(log, Req());
        await client.AskLoggedAsync(log, Req("doors.read-handing"));
        Assert.Equal("claude-sonnet-5-5", inner.Seen[0].Tier);
        Assert.Equal("low", inner.Seen[0].Effort);
        Assert.Equal("deep", inner.Seen[1].Tier);
        Assert.Single(log.Events, e => e.StartsWith("gate model override: materials.extract-finish-schedule: model=claude-sonnet-5-5", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Real_client_sends_the_overridden_model()
    {
        var h = new FakeAnthropicHandler().EnqueueMessage("""{"ok":true}""", model: "claude-sonnet-5-5");
        using var real = new ClaudeClient(() => "sk-test-not-real", new ClaudeModelCatalog(), new ClaudeClientOptions { MaxRetries = 0 }, h);
        var client = new PromptOverrideClient(real, PromptModelOverrides.Parse("""{ "materials.extract-finish-schedule": { "model": "claude-sonnet-5-5", "effort": "medium" } }"""));
        await client.AskAsync(Req());
        Assert.Contains("\"model\":\"claude-sonnet-5-5\"", h.Bodies[0]);
        Assert.Contains("\"effort\":\"medium\"", h.Bodies[0]);
    }
}

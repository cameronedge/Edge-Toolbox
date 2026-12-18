using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Toolbox.Claude;

namespace Toolbox.Tests.Claude;

public class ClaudeClientTests
{
    private const string Schema = """
        {"type":"object","additionalProperties":false,"required":["rows"],
         "properties":{"rows":{"type":"array","items":{"type":"object","additionalProperties":false,
           "required":["mark","confidence"],
           "properties":{"mark":{"type":"string"},"confidence":{"type":"number","minimum":0,"maximum":1}}}}}}
        """;

    private const string GoodJson = """{"rows":[{"mark":"WD-1004","confidence":0.9}]}""";

    private static ClaudeClient NewClient(FakeAnthropicHandler h, Dictionary<string, string>? overrides = null, ClaudeClientOptions? o = null) =>
        new(() => "sk-test-not-real", new ClaudeModelCatalog(overrides), o ?? new ClaudeClientOptions { MaxRetries = 3 }, h);

    private static ClaudeRequest Req(string tier = "standard", bool cache = false, bool web = false, int images = 2) =>
        new("test.prompt", "1", "You read schedules.",
            [.. Enumerable.Range(0, images).Select(i => (ClaudePart)new ImagePart([0x89, 0x50, 0x4E, 0x47, (byte)i], $"tile r0 c{i}")),
             new TextPart("Extract the rows.")],
            Schema, Tier: tier, CacheParts: cache, AllowWebSearch: web);

    [Fact]
    public async Task Request_shape_has_model_images_schema_and_cache_control_on_last_image()
    {
        var h = new FakeAnthropicHandler().EnqueueMessage(GoodJson, model: "claude-opus-5-5");
        using var c = NewClient(h);
        var r = await c.AskAsync(Req(tier: "deep", cache: true));

        Assert.Equal(GoodJson, r.Json);
        Assert.Single(h.Bodies);
        Assert.Equal("/v1/messages", h.Requests[0].RequestUri!.AbsolutePath);
        // The SDK (API version 2026-10-21) sends the key as a bearer credential; older versions used x-api-key.
        var hdrs = h.Requests[0].Headers;
        var sentKey = hdrs.TryGetValues("x-api-key", out var k) ? k.Single() : hdrs.Authorization?.Parameter;
        Assert.Equal("sk-test-not-real", sentKey);

        using var doc = JsonDocument.Parse(h.Bodies[0]);
        var root = doc.RootElement;
        Assert.Equal("claude-opus-5-5", root.GetProperty("model").GetString());
        Assert.Equal(8000, root.GetProperty("max_tokens").GetInt32());
        Assert.Equal("You read schedules.", root.GetProperty("system").GetString());

        var format = root.GetProperty("output_config").GetProperty("format");
        Assert.Equal("json_schema", format.GetProperty("type").GetString());
        Assert.Equal("object", format.GetProperty("schema").GetProperty("type").GetString());
        Assert.False(format.GetProperty("schema").GetProperty("additionalProperties").GetBoolean());

        var msg = root.GetProperty("messages")[0];
        Assert.Equal("user", msg.GetProperty("role").GetString());
        var blocks = msg.GetProperty("content").EnumerateArray().ToList();
        var images = blocks.Where(b => b.GetProperty("type").GetString() == "image").ToList();
        Assert.Equal(2, images.Count);
        foreach (var img in images)
        {
            var src = img.GetProperty("source");
            Assert.Equal("base64", src.GetProperty("type").GetString());
            Assert.Equal("image/png", src.GetProperty("media_type").GetString());
            Assert.Equal(Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47, 0]).Length, src.GetProperty("data").GetString()!.Length);
        }
        Assert.False(images[0].TryGetProperty("cache_control", out _));
        Assert.Equal("ephemeral", images[1].GetProperty("cache_control").GetProperty("type").GetString());
        Assert.Equal("[tile r0 c0]", blocks[0].GetProperty("text").GetString());
        Assert.Equal("Extract the rows.", blocks[^1].GetProperty("text").GetString());

        // Opus 5.5 gets server-side refusal fallbacks (claude-api skill default); no thinking override.
        Assert.Equal("default", root.GetProperty("fallbacks").GetString());
        Assert.Contains("server-side-fallback-2026-07-01", string.Join(",", h.Requests[0].Headers.GetValues("anthropic-beta")));
        Assert.False(root.TryGetProperty("thinking", out _));
        Assert.False(root.TryGetProperty("tools", out _));
    }

    [Fact]
    public async Task No_cache_control_when_CacheParts_is_false()
    {
        var h = new FakeAnthropicHandler().EnqueueMessage(GoodJson);
        using var c = NewClient(h);
        await c.AskAsync(Req(cache: false));
        Assert.DoesNotContain("cache_control", h.Bodies[0]);
    }

    [Fact]
    public async Task Web_search_tool_added_only_when_allowed()
    {
        var h = new FakeAnthropicHandler().EnqueueMessage(GoodJson);
        using var c = NewClient(h);
        await c.AskAsync(Req(web: true));
        using var doc = JsonDocument.Parse(h.Bodies[0]);
        var tool = doc.RootElement.GetProperty("tools")[0];
        Assert.Equal("web_search_20260318", tool.GetProperty("type").GetString());
        Assert.Equal("web_search", tool.GetProperty("name").GetString());
        Assert.Equal(5, tool.GetProperty("max_uses").GetInt32());
    }

    [Fact]
    public async Task Tier_maps_to_model_and_overrides_apply()
    {
        var h = new FakeAnthropicHandler().EnqueueMessage(GoodJson, model: "claude-haiku-5-5").EnqueueMessage(GoodJson);
        using var c = NewClient(h, new() { ["standard"] = "claude-haiku-5-5" });
        await c.AskAsync(Req(tier: "standard"));
        await c.AskAsync(Req(tier: "cheap"));
        Assert.Contains("\"model\":\"claude-haiku-5-5\"", h.Bodies[0]);
        Assert.Contains("\"model\":\"claude-haiku-5-5\"", h.Bodies[1]);
        // Haiku has no server-side fallback.
        Assert.DoesNotContain("fallbacks", h.Bodies[0]);
        Assert.Equal("claude-opus-5-5", new ClaudeModelCatalog().ModelFor("deep"));
        Assert.Equal("claude-sonnet-5-5", new ClaudeModelCatalog().ModelFor("nonsense"));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limit_error")]
    [InlineData(HttpStatusCode.InternalServerError, "api_error")]
    [InlineData((HttpStatusCode)529, "overloaded_error")]
    public async Task Retries_transient_status_then_succeeds(HttpStatusCode code, string type)
    {
        var h = new FakeAnthropicHandler()
            .EnqueueStatus(code, retryAfter: "0", errorType: type)
            .EnqueueStatus(code, retryAfter: "0", errorType: type)
            .EnqueueMessage(GoodJson);
        var events = new List<ClaudeEvent>();
        using var c = NewClient(h);
        c.Events = events.Add;
        var r = await c.AskAsync(Req());
        Assert.Equal(GoodJson, r.Json);
        Assert.Equal(3, h.Requests.Count);
        Assert.Equal(2, events.Count(e => e.Kind == "http" && e.Detail.StartsWith($"status={(int)code}")));
    }

    [Fact]
    public async Task Honors_retry_after_delay()
    {
        var h = new FakeAnthropicHandler().EnqueueStatus(HttpStatusCode.TooManyRequests, retryAfter: "2").EnqueueMessage(GoodJson);
        using var c = NewClient(h);
        await c.AskAsync(Req());
        Assert.Equal(2, h.Times.Count);
        Assert.True(h.Times[1] - h.Times[0] >= TimeSpan.FromSeconds(1.9), $"waited only {(h.Times[1] - h.Times[0]).TotalSeconds:0.00}s");
    }

    [Fact]
    public async Task Gives_up_after_max_retries()
    {
        var h = new FakeAnthropicHandler();
        for (int i = 0; i < 3; i++) h.EnqueueStatus((HttpStatusCode)529, retryAfter: "0", errorType: "overloaded_error");
        using var c = NewClient(h, o: new ClaudeClientOptions { MaxRetries = 2 });
        await Assert.ThrowsAnyAsync<Exception>(() => c.AskAsync(Req()));
        Assert.Equal(3, h.Requests.Count);
    }

    [Fact]
    public async Task Does_not_retry_bad_request()
    {
        var h = new FakeAnthropicHandler().EnqueueStatus(HttpStatusCode.BadRequest, errorType: "invalid_request_error");
        using var c = NewClient(h);
        await Assert.ThrowsAnyAsync<Exception>(() => c.AskAsync(Req()));
        Assert.Single(h.Requests);
    }

    [Fact]
    public async Task Invalid_json_is_retried_once_then_accepted()
    {
        var h = new FakeAnthropicHandler()
            .EnqueueMessage("""{"rows":[{"mark":"WD-1004"}]}""", input: 1000, output: 100) // missing confidence
            .EnqueueMessage(GoodJson, input: 1000, output: 100);
        var events = new List<ClaudeEvent>();
        using var c = NewClient(h);
        c.Events = events.Add;
        var r = await c.AskAsync(Req());
        Assert.Equal(GoodJson, r.Json);
        Assert.Equal(2, h.Requests.Count);
        Assert.Equal(2000, r.Usage.InputTokens); // both attempts are billed
        Assert.Single(events, e => e.Kind == "invalid-output");
        Assert.DoesNotContain(events, e => e.Detail.Contains("WD-1004")); // no content in events
    }

    [Fact]
    public async Task Invalid_json_twice_throws_with_usage()
    {
        var h = new FakeAnthropicHandler().EnqueueMessage("not json").EnqueueMessage("""{"rows":"x"}""");
        using var c = NewClient(h);
        var ex = await Assert.ThrowsAsync<ClaudeInvalidOutputException>(() => c.AskAsync(Req()));
        Assert.Equal(2, h.Requests.Count);
        Assert.NotEmpty(ex.Errors);
        Assert.True(ex.Usage.CostUsd > 0);
    }

    [Fact]
    public async Task Truncated_answer_retries_with_more_tokens()
    {
        var h = new FakeAnthropicHandler()
            .EnqueueMessage("""{"rows":[{"mark":"WD""", stopReason: "max_tokens")
            .EnqueueMessage(GoodJson);
        using var c = NewClient(h);
        await c.AskAsync(Req());
        Assert.Contains("\"max_tokens\":8000", h.Bodies[0]);
        Assert.Contains("\"max_tokens\":16000", h.Bodies[1]);
    }

    [Fact]
    public async Task Truncated_answer_at_the_retry_cap_is_not_retried()
    {
        var h = new FakeAnthropicHandler().EnqueueMessage("""{"rows":[{"mark":"WD""", stopReason: "max_tokens");
        using var c = NewClient(h);
        await Assert.ThrowsAsync<ClaudeInvalidOutputException>(() => c.AskAsync(Req() with { MaxTokens = 32_000 }));
        Assert.Single(h.Requests);
    }

    [Fact]
    public async Task Refusal_throws_without_retry()
    {
        var h = new FakeAnthropicHandler().EnqueueMessage("", stopReason: "refusal");
        using var c = NewClient(h);
        await Assert.ThrowsAsync<ClaudeRefusalException>(() => c.AskAsync(Req()));
        Assert.Single(h.Requests);
    }

    [Fact]
    public async Task Cancellation_is_honored()
    {
        var h = new FakeAnthropicHandler().EnqueueMessage(GoodJson);
        using var c = NewClient(h);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => c.AskAsync(Req(), cts.Token));
        Assert.Empty(h.Requests);
    }

    [Fact]
    public async Task Cancellation_during_retry_wait_stops()
    {
        var h = new FakeAnthropicHandler().EnqueueStatus(HttpStatusCode.TooManyRequests, retryAfter: "30").EnqueueMessage(GoodJson);
        using var c = NewClient(h);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => c.AskAsync(Req(), cts.Token));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Single(h.Requests);
    }

    [Fact]
    public async Task Missing_key_throws_not_configured_and_sends_nothing()
    {
        var saved = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        if (!string.IsNullOrEmpty(saved)) return; // a dev key is present; the fallback path is what we'd be testing
        var h = new FakeAnthropicHandler();
        using var c = new ClaudeClient(() => null, handler: h);
        await Assert.ThrowsAsync<ClaudeNotConfiguredException>(() => c.AskAsync(Req()));
        Assert.Empty(h.Requests);
    }

    [Fact]
    public async Task Usage_and_cost_reported_for_served_model()
    {
        var h = new FakeAnthropicHandler().EnqueueMessage(GoodJson, model: "claude-sonnet-5-5",
            input: 2_000, output: 1_000, cacheWrite: 10_000, cacheRead: 0);
        using var c = NewClient(h);
        var r = await c.AskAsync(Req());
        Assert.Equal("claude-sonnet-5-5", r.Usage.Model);
        Assert.Equal(12_000, r.Usage.InputTokens);
        Assert.Equal(1_000, r.Usage.OutputTokens);
        // 2000*2 + 1000*10 + 10000*2.5 = 4000 + 10000 + 25000 = 39000 / 1e6
        Assert.Equal(0.039m, r.Usage.CostUsd);
    }

    [Fact]
    public async Task Events_never_contain_bodies()
    {
        var h = new FakeAnthropicHandler().EnqueueStatus(HttpStatusCode.TooManyRequests, "0").EnqueueMessage(GoodJson);
        var events = new List<ClaudeEvent>();
        using var c = NewClient(h);
        c.Events = events.Add;
        await c.AskAsync(Req());
        Assert.NotEmpty(events);
        foreach (var e in events)
        {
            Assert.DoesNotContain("Extract the rows", e.Detail);
            Assert.DoesNotContain("WD-1004", e.Detail);
            Assert.DoesNotContain("scripted", e.Detail);
            Assert.DoesNotContain("sk-test", e.Detail);
        }
    }

    [Fact]
    public async Task Truncated_answer_says_so_and_keeps_the_partial_text_for_the_caller()
    {
        const string cut = """{"rows":[{"mark":"WD-1","confidence":0.9},{"mark":"WD""";
        var h = new FakeAnthropicHandler().EnqueueMessage(cut, stopReason: "max_tokens", input: 5000, output: 32_000);
        using var c = NewClient(h);
        var ex = await Assert.ThrowsAsync<ClaudeInvalidOutputException>(() => c.AskAsync(Req() with { MaxTokens = 32_000 }));
        Assert.True(ex.Truncated);
        Assert.Equal(cut, ex.PartialText);
        Assert.Equal(32_000, ex.Usage.OutputTokens);
        Assert.Contains("cut off", ex.Message);
        Assert.DoesNotContain("byte", ex.Message);
        Assert.Same(ex.Usage, ClaudeSpend.Of(ex));
    }

    [Fact]
    public async Task Off_schema_answer_is_not_marked_truncated()
    {
        var h = new FakeAnthropicHandler().EnqueueMessage("not json").EnqueueMessage("not json");
        using var c = NewClient(h);
        var ex = await Assert.ThrowsAsync<ClaudeInvalidOutputException>(() => c.AskAsync(Req()));
        Assert.False(ex.Truncated);
        Assert.Null(ex.PartialText);
    }

    [Fact]
    public async Task Refusal_carries_its_usage()
    {
        var h = new FakeAnthropicHandler().EnqueueMessage("", stopReason: "refusal", input: 3000, output: 10);
        using var c = NewClient(h);
        var ex = await Assert.ThrowsAsync<ClaudeRefusalException>(() => c.AskAsync(Req()));
        Assert.Equal(3000, ClaudeSpend.Of(ex)!.InputTokens);
    }

    [Fact]
    public async Task An_http_error_on_the_retry_still_reports_the_billed_first_attempt()
    {
        var h = new FakeAnthropicHandler()
            .EnqueueMessage("not json", input: 4000, output: 500)
            .EnqueueStatus(HttpStatusCode.BadRequest, errorType: "invalid_request_error");
        using var c = NewClient(h);
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => c.AskAsync(Req()));
        Assert.IsNotType<ClaudeInvalidOutputException>(ex);
        var spent = ClaudeSpend.Of(ex);
        Assert.NotNull(spent);
        Assert.Equal(4000, spent!.InputTokens);
        Assert.True(spent.CostUsd > 0);
    }

    [Fact]
    public async Task An_http_error_before_any_answer_reports_no_spend()
    {
        var h = new FakeAnthropicHandler().EnqueueStatus(HttpStatusCode.BadRequest, errorType: "invalid_request_error");
        using var c = NewClient(h);
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => c.AskAsync(Req()));
        Assert.Null(ClaudeSpend.Of(ex));
    }
}
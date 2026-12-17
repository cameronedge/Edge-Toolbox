using Toolbox.Claude;

namespace Toolbox.Tests.Claude;

public class PricingTests
{
    [Fact]
    public void Opus_cost_math()
    {
        // 1M in @ $4 + 1M out @ $20 = $24
        Assert.Equal(24m, ClaudePriceTable.Cost("claude-opus-5-5", 1_000_000, 1_000_000));
        // cache write 1M @ $5, cache read 1M @ $0.20
        Assert.Equal(5.20m, ClaudePriceTable.Cost("claude-opus-5-5", 0, 0, cacheWriteTokens: 1_000_000, cacheReadTokens: 1_000_000));
    }

    [Fact]
    public void Sonnet_cost_math_with_web_search()
    {
        // 10k in @ $2 = 0.02, 2k out @ $10 = 0.02, 3 searches @ $0.01 = 0.03
        Assert.Equal(0.07m, ClaudePriceTable.Cost("claude-sonnet-5-5", 10_000, 2_000, webSearches: 3));
    }

    [Fact]
    public void Haiku_uses_long_prompt_rate_above_100k()
    {
        Assert.Equal(0.01m + 0.0005m, ClaudePriceTable.Cost("claude-haiku-5-5", 100_000, 1_000));
        // 150k prompt -> $0.50 / $2.50 card
        Assert.Equal(0.075m + 0.0025m, ClaudePriceTable.Cost("claude-haiku-5-5", 150_000, 1_000));
        // cache tokens count toward the threshold
        Assert.Equal(50_000 * 0.50m / 1_000_000 + 60_000 * 0.05m / 1_000_000,
            ClaudePriceTable.Cost("claude-haiku-5-5", 50_000, 0, cacheReadTokens: 60_000));
    }

    [Fact]
    public void Unknown_model_is_priced_conservatively()
    {
        Assert.False(ClaudePriceTable.IsKnown("claude-future-9"));
        Assert.Equal(ClaudePriceTable.Cost("claude-opus-5", 1000, 1000), ClaudePriceTable.Cost("claude-future-9", 1000, 1000));
    }
}

public class JsonSchemaValidatorTests
{
    private const string Schema = """
        {"type":"object","additionalProperties":false,"required":["rows"],"$defs":{"row":{"type":"object",
          "additionalProperties":false,"required":["mark","size"],"properties":{
          "mark":{"type":"string","minLength":1},"size":{"type":["string","null"]},
          "kind":{"type":"string","enum":["finish","hardware"]}}}},
         "properties":{"rows":{"type":"array","items":{"$ref":"#/$defs/row"}}}}
        """;

    [Fact]
    public void Valid_document_passes() =>
        Assert.Empty(JsonSchemaValidator.Validate("""{"rows":[{"mark":"A","size":null,"kind":"finish"}]}""", Schema));

    [Theory]
    [InlineData("""{"rows":[{"mark":"A"}]}""", "missing required 'size'")]
    [InlineData("""{"rows":[{"mark":"","size":"x"}]}""", "shorter than 1")]
    [InlineData("""{"rows":[{"mark":"A","size":1}]}""", "expected")]
    [InlineData("""{"rows":[{"mark":"A","size":"x","kind":"other"}]}""", "not in enum")]
    [InlineData("""{"rows":[],"extra":1}""", "unexpected property 'extra'")]
    [InlineData("""{"rows":[""", "not valid JSON")]
    public void Invalid_documents_fail(string json, string expected)
    {
        var errors = JsonSchemaValidator.Validate(json, Schema);
        Assert.Contains(errors, e => e.Contains(expected));
    }

    [Fact]
    public void Errors_never_echo_values()
    {
        var errors = JsonSchemaValidator.Validate("""{"rows":[{"mark":"SECRET-PRICE-123","size":5}]}""", Schema);
        Assert.NotEmpty(errors);
        Assert.DoesNotContain(errors, e => e.Contains("SECRET"));
    }
}

public class StructuredOutputSchemaTests
{
    [Fact]
    public void Strips_unsupported_keywords_but_keeps_property_names()
    {
        const string s = """
            {"type":"object","additionalProperties":false,"required":["minimum","n"],
             "properties":{"minimum":{"type":"string","minLength":1},"n":{"type":"number","minimum":0,"maximum":1,"description":"score"}}}
            """;
        var api = StructuredOutputSchema.ForApi(s);
        var json = System.Text.Json.JsonSerializer.Serialize(api);
        Assert.Contains("\"minimum\":{\"type\":\"string\"", json);   // property named "minimum" survives
        Assert.DoesNotContain("\"minLength\"", json);
        Assert.DoesNotContain("\"maximum\"", json);
        Assert.Contains("score {minimum: 0, maximum: 1}", json);
    }
}

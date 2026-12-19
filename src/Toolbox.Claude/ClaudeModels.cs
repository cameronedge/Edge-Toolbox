namespace Toolbox.Claude;

/// <summary>
/// Tier -> model id. Defaults come from the claude-api skill (cached 2026-11-03).
/// Admins can override any tier through <c>AppSettings.ModelOverrides</c> (key = tier name,
/// e.g. "deep" -> "claude-opus-5-5"). A key that is itself a model id is ignored.
/// </summary>
public sealed class ClaudeModelCatalog
{
    public const string TierDeep = "deep";
    public const string TierStandard = "standard";
    public const string TierCheap = "cheap";

    public const string DefaultDeep = "claude-opus-5-5";
    public const string DefaultStandard = "claude-sonnet-5-5";
    public const string DefaultCheap = "claude-haiku-5-5";

    private readonly Dictionary<string, string> _map = new(StringComparer.OrdinalIgnoreCase)
    {
        [TierDeep] = DefaultDeep,
        [TierStandard] = DefaultStandard,
        [TierCheap] = DefaultCheap,
    };

    public ClaudeModelCatalog(IReadOnlyDictionary<string, string>? overrides = null)
    {
        if (overrides == null) return;
        foreach (var (tier, model) in overrides)
            if (!string.IsNullOrWhiteSpace(tier) && !string.IsNullOrWhiteSpace(model))
                _map[tier.Trim()] = model.Trim();
    }

    /// <summary>
    /// Model id for a tier. A value that is already a model id ("claude-...", set by a per-prompt
    /// <see cref="PromptModelOverrides"/> entry) is returned as is. Unknown tiers fall back to "standard".
    /// </summary>
    public string ModelFor(string? tier)
    {
        if (tier is not null && tier.Trim().StartsWith("claude-", StringComparison.OrdinalIgnoreCase)) return tier.Trim();
        return _map.TryGetValue(string.IsNullOrWhiteSpace(tier) ? TierStandard : tier.Trim(), out var m) ? m : _map[TierStandard];
    }
}

/// <summary>USD per million tokens for one model (one rate card).</summary>
public sealed record ModelPrice(
    decimal InputPerMTok,
    decimal OutputPerMTok,
    decimal CacheWritePerMTok,   // 5-minute cache writes (the only TTL this client uses)
    decimal CacheReadPerMTok,
    long? LongPromptThreshold = null,   // prompts above this many input tokens use LongPrompt
    ModelPrice? LongPrompt = null);

/// <summary>
/// The ONE place prices live. First-party Claude API list prices from the claude-api skill
/// (cached 2026-11-03). Update here when prices change; nothing else hard-codes a price.
/// </summary>
public static class ClaudePriceTable
{
    /// <summary>Server web search: $10 per 1,000 searches.</summary>
    public const decimal WebSearchPerRequest = 0.01m;

    private static readonly Dictionary<string, ModelPrice> Prices = new(StringComparer.OrdinalIgnoreCase)
    {
        // Opus 5.5: $4 / $20, 5m cache writes $5, cache reads $0.20
        ["claude-opus-5-5"] = new(4.00m, 20.00m, 5.00m, 0.20m),
        // Sonnet 5.5: $2 / $10, 5m cache writes $2.50, cache reads $0.10
        ["claude-sonnet-5-5"] = new(2.00m, 10.00m, 2.50m, 0.10m),
        // Haiku 5.5: $0.10 / $0.50 up to 100K prompt tokens, $0.50 / $2.50 above;
        // cache reads 0.1x input, 5m cache writes 1.25x input.
        ["claude-haiku-5-5"] = new(0.10m, 0.50m, 0.125m, 0.01m,
            LongPromptThreshold: 100_000, LongPrompt: new(0.50m, 2.50m, 0.625m, 0.05m)),
        // Fallback targets the server may route a refusal to (priced so the totals stay honest).
        ["claude-opus-5"] = new(5.00m, 25.00m, 6.25m, 0.50m),
        ["claude-opus-4-8"] = new(5.00m, 25.00m, 6.25m, 0.50m),
        ["claude-sonnet-5"] = new(2.00m, 10.00m, 2.50m, 0.20m),
    };

    /// <summary>Price for a model. Unknown models are priced at the Opus 5 rate (conservative, so spend caps hold).</summary>
    public static ModelPrice For(string model) =>
        Prices.TryGetValue(model, out var p) ? p : Prices["claude-opus-5"];

    public static bool IsKnown(string model) => Prices.ContainsKey(model);

    /// <summary>Cost of one response in USD, rounded to 6 decimals.</summary>
    public static decimal Cost(string model, long inputTokens, long outputTokens,
        long cacheWriteTokens = 0, long cacheReadTokens = 0, long webSearches = 0)
    {
        var p = For(model);
        long prompt = inputTokens + cacheWriteTokens + cacheReadTokens;
        if (p.LongPromptThreshold is { } t && p.LongPrompt != null && prompt > t) p = p.LongPrompt;
        const decimal M = 1_000_000m;
        decimal cost = inputTokens * p.InputPerMTok / M
                     + outputTokens * p.OutputPerMTok / M
                     + cacheWriteTokens * p.CacheWritePerMTok / M
                     + cacheReadTokens * p.CacheReadPerMTok / M
                     + webSearches * WebSearchPerRequest;
        return Math.Round(cost, 6, MidpointRounding.AwayFromZero);
    }
}

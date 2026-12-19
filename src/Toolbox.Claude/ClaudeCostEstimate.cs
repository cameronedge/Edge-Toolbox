using System.Buffers.Binary;
using System.Globalization;

namespace Toolbox.Claude;

/// <summary>
/// Local, upper-bound cost math for Claude requests (no API call). The bound prices every input token at the model's
/// input rate (cache writes at the write rate, cache reads at the read rate), max_tokens at the output rate, and each
/// allowed web search at the search fee plus the result pages it brings in. Real runs cost 40-70% of it (live audit:
/// the finish schedule bound $0.96, actual about $0.49), so a run estimate is shown as <see cref="LowFactor"/> to
/// <see cref="HighFactor"/> of the bound.
/// </summary>
public static class ClaudeCostEstimator
{
    public const decimal LowFactor = 0.40m, HighFactor = 0.75m;
    /// <summary>Input tokens one web search brings in (the live cut sheet calls: about 59K input with up to 5 searches).</summary>
    public const long TokensPerWebSearch = 12_000;
    /// <summary>Web searches allowed per call when a request sets none (the client default).</summary>
    public const int DefaultWebUses = 5;
    /// <summary>Per-request overhead: message framing and the structured output instructions.</summary>
    public const long RequestOverheadTokens = 600;
    /// <summary>Tokens for an image's text label and framing.</summary>
    public const long ImageOverheadTokens = 20;
    /// <summary>The largest image token count (high-resolution maximum).</summary>
    public const long MaxImageTokens = 4800;

    /// <summary>Image tokens for a picture of this size: width x height / 750, capped at the high-resolution maximum.</summary>
    public static long ImageTokens(int widthPx, int heightPx) =>
        widthPx <= 0 || heightPx <= 0 ? 0 : Math.Min((long)widthPx * heightPx / 750, MaxImageTokens);

    /// <summary>Image tokens from a PNG's header (1600 when it can't be read).</summary>
    public static long ImageTokens(byte[] png)
    {
        if (png.Length < 24) return 1600;
        int w = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)), h = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4));
        return ImageTokens(w, h);
    }

    /// <summary>Text tokens: about 3 characters a token for this kind of text (codes, numbers, short words).</summary>
    public static long TextTokens(long chars) => chars <= 0 ? 0 : chars / 3 + 10;

    /// <summary>Input tokens of a prompt's fixed part: system text + schema + overhead.</summary>
    public static long PromptTokens(string system, string schema) => (system.Length + schema.Length) / 3 + RequestOverheadTokens;

    /// <summary>
    /// Upper bound of one call. <paramref name="inputTokens"/> are billed at the input rate; cache tokens at their rates;
    /// <paramref name="maxTokens"/> at the output rate; each web search at the fee plus <see cref="TokensPerWebSearch"/>.
    /// </summary>
    public static decimal CallUpperBound(string model, long inputTokens, int maxTokens, int webUses = 0,
        long cacheWriteTokens = 0, long cacheReadTokens = 0) =>
        ClaudePriceTable.Cost(model, inputTokens + webUses * TokensPerWebSearch, maxTokens, cacheWriteTokens, cacheReadTokens, webUses);

    /// <summary>Upper bound of an actual request (what the live harness logs as est&lt;=).</summary>
    public static decimal UpperBound(ClaudeRequest r, string model)
    {
        long tokens = PromptTokens(r.System, r.JsonSchema);
        foreach (var part in r.Parts)
            tokens += part switch
            {
                TextPart t => TextTokens(t.Text.Length),
                ImagePart i => ImageTokens(i.Png) + ImageOverheadTokens,
                _ => 0,
            };
        int web = r.AllowWebSearch ? r.WebMaxUses ?? DefaultWebUses : 0;
        return Math.Round(CallUpperBound(model, tokens, r.MaxTokens, web), 4);
    }

    /// <summary>"Opus" / "Sonnet" / "Haiku" for a model id (the id itself when it is none of those).</summary>
    public static string FamilyName(string model) =>
        model.Contains("opus", StringComparison.OrdinalIgnoreCase) ? "Opus" :
        model.Contains("sonnet", StringComparison.OrdinalIgnoreCase) ? "Sonnet" :
        model.Contains("haiku", StringComparison.OrdinalIgnoreCase) ? "Haiku" :
        model.Contains("fable", StringComparison.OrdinalIgnoreCase) ? "Fable" : model;
}

/// <summary>
/// One Claude step of a run (one prompt, one or more calls), for the estimate shown before Run.
/// <see cref="UpperUsd"/> is the step's upper bound; <see cref="Rough"/> means a count it rests on isn't known until
/// the run (which pages hold the schedule, how many doors need handing).
/// </summary>
public sealed record CostStep
{
    /// <summary>Shown in the breakdown: "Finish schedule".</summary>
    public required string Name { get; init; }
    /// <summary>Lower-case phrase for the "Most of this is ..." line: "reading the finish schedule".</summary>
    public string? Focus { get; init; }
    public required string Model { get; init; }
    public int Calls { get; init; } = 1;
    /// <summary>Images sent over all calls of the step (an image re-sent in a later part counts again).</summary>
    public int Images { get; init; }
    /// <summary>What the images are, plural: "drawing sections", "plan crops", "pages".</summary>
    public string ImageUnit { get; init; } = "images";
    public bool Rough { get; init; }
    /// <summary>Allowed web searches per call (0 = none).</summary>
    public int WebUses { get; init; }
    public decimal UpperUsd { get; init; }

    public decimal LowUsd => UpperUsd * ClaudeCostEstimator.LowFactor;
    public decimal HighUsd => UpperUsd * ClaudeCostEstimator.HighFactor;

    /// <summary>
    /// A step of <paramref name="calls"/> identical calls. Each call sends <paramref name="textTokensPerCall"/> of text
    /// (system and schema included) and <paramref name="imageTokensPerCall"/> of images. With
    /// <paramref name="cachedImages"/> the first call writes the images to the prompt cache and the later calls read them.
    /// </summary>
    public static CostStep Of(string name, string model, int calls, long textTokensPerCall, int imagesPerCall,
        long imageTokensPerCall, int maxTokens, bool rough = false, string? focus = null, string imageUnit = "images",
        int webUses = 0, bool cachedImages = false)
    {
        calls = Math.Max(0, calls);
        long img = imageTokensPerCall + imagesPerCall * ClaudeCostEstimator.ImageOverheadTokens;
        decimal upper = 0;
        for (int i = 0; i < calls; i++)
        {
            upper += !cachedImages || calls == 1
                ? ClaudeCostEstimator.CallUpperBound(model, textTokensPerCall + img, maxTokens, webUses)
                : i == 0
                    ? ClaudeCostEstimator.CallUpperBound(model, textTokensPerCall, maxTokens, webUses, cacheWriteTokens: img)
                    : ClaudeCostEstimator.CallUpperBound(model, textTokensPerCall, maxTokens, webUses, cacheReadTokens: img);
        }
        return new CostStep
        {
            Name = name, Focus = focus, Model = model, Calls = calls, Images = imagesPerCall * calls, ImageUnit = imageUnit,
            Rough = rough, WebUses = webUses, UpperUsd = upper,
        };
    }

    /// <summary>Breakdown line: "Finish schedule: Opus, 42 images, 1 call, about $0.38-$0.72".</summary>
    public string Line()
    {
        var parts = new List<string> { ClaudeCostEstimator.FamilyName(Model) };
        if (Images > 0) parts.Add($"{Images} {(Images == 1 ? "image" : "images")}");
        parts.Add($"{Calls} {(Calls == 1 ? "call" : "calls")}");
        if (WebUses > 0) parts.Add($"up to {WebUses} web {(WebUses == 1 ? "search" : "searches")} a call");
        return $"{Name}: {string.Join(", ", parts)}, about {CostEstimate.Range(LowUsd, HighUsd)}{(Rough ? ", rough" : "")}";
    }
}

/// <summary>A run's estimated Claude cost: its steps, the calibrated range and the texts the tool page shows.</summary>
public sealed record CostEstimate(IReadOnlyList<CostStep> Steps)
{
    /// <summary>A step over this share of the total and over <see cref="DominantMinUsd"/> is named on the page.</summary>
    public const decimal DominantShare = 0.5m, DominantMinUsd = 1.00m;

    public decimal UpperUsd => Steps.Sum(s => s.UpperUsd);
    public decimal LowUsd => Round(UpperUsd * ClaudeCostEstimator.LowFactor);
    public decimal HighUsd => Round(UpperUsd * ClaudeCostEstimator.HighFactor);
    public bool Rough => Steps.Any(s => s.Rough);
    public bool IsEmpty => Steps.Count == 0 || Steps.All(s => s.Calls == 0);

    private static decimal Round(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);

    /// <summary>"Estimated Claude cost: about $0.38–$0.72" (or "Rough estimate of Claude cost: ..." when a count is a guess).</summary>
    public string Summary => (Scoped ? "Scoped: about " : Rough ? "Rough estimate of Claude cost: about " : "Estimated Claude cost: about ") + Range(LowUsd, HighUsd);

    /// <summary>The run is cut to the confirmed scope (only the in-scope rows, sets and tags are read).</summary>
    public bool Scoped { get; init; }

    /// <summary>One line per step, for the hover tooltip.</summary>
    public string Breakdown
    {
        get
        {
            var lines = Steps.Where(s => s.Calls > 0).Select(s => s.Line()).ToList();
            if (Rough) lines.Add("Rough: some counts aren't known until the run, so they are estimated from the pages.");
            return string.Join("\n", lines);
        }
    }

    /// <summary>The step that is over half the total and over $1, or null.</summary>
    public CostStep? Dominant
    {
        get
        {
            var top = Steps.OrderByDescending(s => s.UpperUsd).FirstOrDefault();
            if (top is null || UpperUsd <= 0) return null;
            return top.UpperUsd > UpperUsd * DominantShare && top.HighUsd > DominantMinUsd ? top : null;
        }
    }

    /// <summary>"Most of this is reading the finish schedule: 42 drawing sections on Opus", or null.</summary>
    public string? DominantText => Dominant is { } d
        ? $"Most of this is {d.Focus ?? d.Name.ToLowerInvariant()}" +
          (d.Images > 0 ? $": {d.Images} {d.ImageUnit} on {ClaudeCostEstimator.FamilyName(d.Model)}" : $": {d.Calls} {(d.Calls == 1 ? "call" : "calls")} on {ClaudeCostEstimator.FamilyName(d.Model)}")
        : null;

    /// <summary>"$0.38–$0.72"; tiny amounts read "less than $0.01".</summary>
    public static string Range(decimal low, decimal high)
    {
        if (high < 0.01m) return "less than $0.01";
        var lo = Math.Round(low, 2, MidpointRounding.AwayFromZero);
        var hi = Math.Round(high, 2, MidpointRounding.AwayFromZero);
        return lo == hi ? Money(hi) : $"{Money(lo)}–{Money(hi)}";
    }

    public static string Money(decimal usd) => "$" + usd.ToString("0.00", CultureInfo.InvariantCulture);

    public static CostEstimate Combine(params CostEstimate?[] parts) => new(parts.Where(p => p is not null).SelectMany(p => p!.Steps).ToList());
}

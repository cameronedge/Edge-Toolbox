using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Tools.Prompts;

namespace Toolbox.Tools;

/// <summary>What a tool's cost estimate may look at: the chosen documents, before anything runs.</summary>
public sealed class CostEstimateContext
{
    public IProjectContext? Project { get; init; }
    public required IReadOnlyDictionary<string, string> Inputs { get; init; } // InputSpec.Key -> path
    public IReadOnlyDictionary<string, string> Options { get; init; } = new Dictionary<string, string>();
}

/// <summary>
/// Optional: a tool that calls Claude says what a run will roughly cost before it starts, from local work only (page
/// counts, its own tile / part / batch planning, the prompts' tier and max_tokens, the price table). Never calls Claude.
/// A tool that doesn't implement it shows no estimate.
/// </summary>
public interface ICostEstimator
{
    /// <summary>The estimate for these inputs, or null when there is nothing to estimate (a required input is missing).</summary>
    Task<CostEstimate?> EstimateCostAsync(CostEstimateContext ctx, CancellationToken ct = default);
}

public static class ToolCostEstimates
{
    /// <summary>The tool's estimate, or null when it has none or the estimate itself failed (it never blocks a run).</summary>
    public static async Task<CostEstimate?> EstimateAsync(ITool tool, CostEstimateContext ctx, CancellationToken ct = default)
    {
        if (tool is not ICostEstimator e) return null;
        try
        {
            var est = await e.EstimateCostAsync(ctx, ct).ConfigureAwait(false);
            return est is null || est.IsEmpty ? null : est;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Tier -> model the way the client resolves it (the admin's overrides on the real client; defaults otherwise).</summary>
    public static Func<string, string> ModelResolver(IClaudeClient? claude)
    {
        if (claude is ClaudeClient c) return c.ModelFor;
        var catalog = new ClaudeModelCatalog();
        return catalog.ModelFor;
    }
}

/// <summary>Builds <see cref="CostStep"/>s from prompt definitions (tier, max_tokens, system + schema size, web cap).</summary>
public static class PromptCost
{
    /// <summary>
    /// A step of <paramref name="calls"/> calls of prompt <paramref name="p"/>, each sending <paramref name="textChars"/>
    /// characters of text and the images in <paramref name="imageSizes"/> (pixel sizes).
    /// </summary>
    public static CostStep Step(PromptDefinition p, Func<string, string> modelFor, string name, int calls,
        long textChars = 0, IReadOnlyList<(int W, int H)>? imageSizes = null, bool rough = false, string? focus = null,
        string imageUnit = "images", bool webSearch = false, int? webUses = null, bool cachedImages = false, string? tierOverride = null)
    {
        var images = imageSizes ?? [];
        long imageTokens = images.Sum(s => ClaudeCostEstimator.ImageTokens(s.W, s.H));
        long text = ClaudeCostEstimator.PromptTokens(p.System, p.JsonSchema) + ClaudeCostEstimator.TextTokens(textChars);
        int web = webSearch ? webUses ?? p.WebMaxUses ?? ClaudeCostEstimator.DefaultWebUses : 0;
        return CostStep.Of(name, modelFor(tierOverride ?? p.Tier), calls, text, images.Count, imageTokens, p.MaxTokens,
            rough, focus, imageUnit, web, cachedImages);
    }

    /// <summary>Several steps shown as one line (one sheet each, say): calls, images and bounds added up.</summary>
    public static CostStep Sum(string name, string? focus, IReadOnlyList<CostStep> steps, string imageUnit = "images")
    {
        if (steps.Count == 0) throw new ArgumentException("At least one step is needed.", nameof(steps));
        return steps[0] with
        {
            Name = name,
            Focus = focus,
            ImageUnit = imageUnit,
            Calls = steps.Sum(s => s.Calls),
            Images = steps.Sum(s => s.Images),
            Rough = steps.Any(s => s.Rough),
            UpperUsd = steps.Sum(s => s.UpperUsd),
        };
    }

    /// <summary>Pixel size of a render at <paramref name="widthPx"/> of a region <paramref name="w"/> x <paramref name="h"/> points.</summary>
    public static (int W, int H) RenderSize(int widthPx, double w, double h) =>
        (widthPx, Math.Max(1, (int)Math.Round(widthPx * h / Math.Max(1, w))));
}

using Toolbox.Claude;
using Toolbox.Core;

namespace Toolbox.Tools;

/// <summary>Every tool's Claude calls go through here so the run log records the spend of failed calls too.</summary>
public static class ClaudeRunLog
{
    /// <summary>
    /// Asks Claude and records the usage in the run log: on success, and also when the call fails after it was billed
    /// (an answer cut off or off-schema, a refusal, an HTTP error on the retry, a cancel), so a failed run's cost is not 0.
    /// </summary>
    public static async Task<ClaudeResult> AskLoggedAsync(this IClaudeClient claude, IRunScope log, ClaudeRequest request, CancellationToken ct = default)
    {
        // Per-prompt model override (model-overrides.json): say so in the run log.
        if (claude is PromptOverrideClient o && o.Overrides.Describe(request) is { } note)
            log.Gate("model override", $"{request.PromptId}: {note}");
        ClaudeResult res;
        try
        {
            res = await claude.AskAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ClaudeSpend.Of(ex) is { } spent)
        {
            Record(log, spent);
            throw;
        }
        Record(log, res.Usage);
        return res;
    }

    private static void Record(IRunScope log, ClaudeUsage u) => log.Usage(u.Model, u.InputTokens, u.OutputTokens, u.CostUsd);
}

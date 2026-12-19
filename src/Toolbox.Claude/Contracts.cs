// Shared contracts owned by the MANAGER.
namespace Toolbox.Claude;

public abstract record ClaudePart;
public sealed record TextPart(string Text) : ClaudePart;
public sealed record ImagePart(byte[] Png, string? Label = null) : ClaudePart;

/// <summary>One narrow, versioned question with a JSON-schema answer.</summary>
public sealed record ClaudeRequest(
    string PromptId,              // e.g. "materials.extract-finish-schedule"
    string PromptVersion,         // e.g. "1"
    string System,
    IReadOnlyList<ClaudePart> Parts,
    string JsonSchema,            // schema the answer must match
    string Tier = "standard",     // "standard" | "deep" -> model chosen by settings
    int MaxTokens = 8000,
    bool AllowWebSearch = false,
    bool CacheParts = false,      // prompt-cache the image parts (re-used across steps)
    string? Effort = null,        // "low" | "medium" | "high" | "xhigh" | "max"; null = model default
    int? WebMaxUses = null);      // web searches allowed per call when AllowWebSearch; null = the client default

public sealed record ClaudeUsage(string Model, long InputTokens, long OutputTokens, decimal CostUsd,
    long CacheReadTokens = 0, long CacheWriteTokens = 0, int WebSearches = 0);

public sealed record ClaudeResult(string Json, ClaudeUsage Usage);

public interface IClaudeClient
{
    /// <summary>Sends the request and returns schema-valid JSON (retries once on invalid JSON).</summary>
    Task<ClaudeResult> AskAsync(ClaudeRequest request, CancellationToken ct = default);
}

using System.Net;
using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta.Messages;

namespace Toolbox.Claude;

/// <summary>Options for <see cref="ClaudeClient"/>. Defaults are the production values.</summary>
public sealed class ClaudeClientOptions
{
    /// <summary>SDK retries on 408/409/429/5xx (incl. 529), with backoff that honors retry-after.</summary>
    public int MaxRetries { get; init; } = 3;
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>Override for tests or a proxy. Null = api.anthropic.com.</summary>
    public string? BaseUrl { get; init; }
    /// <summary>Max tokens for the one retry after a response was cut off at max_tokens.</summary>
    public int MaxTokensRetryCap { get; init; } = 32_000;
    /// <summary>Opt in to server-side refusal fallbacks on the models that support them (claude-api skill default).</summary>
    public bool RefusalFallbacks { get; init; } = true;
    /// <summary>Max web searches per request when AllowWebSearch is set.</summary>
    public int WebSearchMaxUses { get; init; } = 5;
}

/// <summary>High-level, content-free events for diagnostics (never bodies, prompts or answers).</summary>
public sealed record ClaudeEvent(string Kind, string PromptId, string Detail);

/// <summary>
/// <see cref="IClaudeClient"/> on the official Anthropic C# SDK (NuGet "Anthropic", Apache-2.0).
/// - Key comes from the injected provider (the app wires IKeyStore); dev fallback: env ANTHROPIC_API_KEY.
///   The SDK's own credential discovery (profiles, auth tokens) is never used.
/// - Structured outputs (output_config.format = json_schema) force the answer shape; the JSON is
///   validated again client-side and the request is retried once if it is invalid or cut off.
/// - Retries on 429/500/529 with backoff + retry-after are done by the SDK (MaxRetries).
/// - Nothing here logs request or response bodies; <see cref="Events"/> carries status codes,
///   model ids and token counts only.
/// </summary>
public sealed class ClaudeClient : IClaudeClient, IDisposable
{
    private const string FallbackBeta = "server-side-fallback-2026-07-01";
    private static readonly HashSet<string> FallbackModels = new(StringComparer.OrdinalIgnoreCase)
    {
        "claude-opus-5-5", "claude-sonnet-5-5", "claude-opus-5",
    };

    private readonly Func<string?> _keyProvider;
    private readonly ClaudeModelCatalog _models;
    private readonly ClaudeClientOptions _options;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    /// <summary>Optional sink for content-free events (retries, status codes, usage).</summary>
    public Action<ClaudeEvent>? Events { get; set; }

    public ClaudeClient(Func<string?> keyProvider, ClaudeModelCatalog? models = null,
        ClaudeClientOptions? options = null, HttpMessageHandler? handler = null)
    {
        _keyProvider = keyProvider ?? throw new ArgumentNullException(nameof(keyProvider));
        _models = models ?? new ClaudeModelCatalog();
        _options = options ?? new ClaudeClientOptions();
        var observer = new StatusObserver(this) { InnerHandler = handler ?? new SocketsHttpHandler() };
        _http = new HttpClient(observer) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        _ownsHttp = true;
    }

    public string ModelFor(string tier) => _models.ModelFor(tier);

    public async Task<ClaudeResult> AskAsync(ClaudeRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var schemaDict = ParseSchema(request.JsonSchema); // validates the JSON; the API copy drops unsupported keywords below
        var key = ResolveKey();
        var model = _models.ModelFor(request.Tier);

        var client = new AnthropicClient
        {
            ApiKey = key,
            HttpClient = _http,
            MaxRetries = _options.MaxRetries,
            Timeout = _options.Timeout,
            BaseUrl = _options.BaseUrl ?? "https://api.anthropic.com",
        };

        var usage = new UsageTotals();
        try
        {
            return await AskLoopAsync(client, request, model, schemaDict, usage, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not ClaudeException && usage.HasSpend)
        {
            // An HTTP / network / cancellation failure after a billed attempt: that money is spent, so say how much.
            ClaudeSpend.Attach(ex, usage.ToUsage(model));
            throw;
        }
    }

    private async Task<ClaudeResult> AskLoopAsync(AnthropicClient client, ClaudeRequest request, string model,
        Dictionary<string, JsonElement> schemaDict, UsageTotals usage, CancellationToken ct)
    {
        int maxTokens = request.MaxTokens;
        IReadOnlyList<string> lastErrors = [];
        string? lastStop = null, lastText = null;
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var parameters = BuildParams(request, model, maxTokens, schemaDict);
            BetaMessage message = await client.Beta.Messages.Create(parameters, ct).ConfigureAwait(false);

            var servedModel = string.IsNullOrEmpty(message.Model.Raw()) ? model : message.Model.Raw();
            usage.Add(servedModel, message.Usage);
            Emit("usage", request.PromptId, $"model={servedModel} in={message.Usage.InputTokens} out={message.Usage.OutputTokens} " +
                 $"cacheW={message.Usage.CacheCreationInputTokens ?? 0} cacheR={message.Usage.CacheReadInputTokens ?? 0} " +
                 $"ws={message.Usage.ServerToolUse?.WebSearchRequests ?? 0} stop={message.StopReason?.Raw()}");

            var stop = message.StopReason?.Raw();
            if (stop == "refusal")
                throw new ClaudeRefusalException(request.PromptId, message.StopDetails?.Category?.Raw(), usage.ToUsage(model));

            var text = string.Concat(message.Content
                .Select(b => b.TryPickText(out var t) ? t.Text : null)
                .Where(s => s != null));

            lastErrors = JsonSchemaValidator.Validate(text, request.JsonSchema);
            if (lastErrors.Count == 0)
                return new ClaudeResult(text.Trim(), usage.ToUsage(model));

            lastStop = stop;
            lastText = text;
            Emit("invalid-output", request.PromptId, $"attempt={attempt} stop={stop} errors={lastErrors.Count}");
            if (stop == "max_tokens")
            {
                // A retry with the same budget would be cut off again: pay for it only if the budget can grow.
                // Callers that can split the work (door schedule paging) send the cap and split instead.
                if (maxTokens >= _options.MaxTokensRetryCap) break;
                maxTokens = Math.Min(Math.Max(maxTokens * 2, maxTokens + 1), _options.MaxTokensRetryCap);
            }
        }
        bool truncated = lastStop == "max_tokens";
        throw new ClaudeInvalidOutputException(request.PromptId, lastErrors, usage.ToUsage(model), truncated, truncated ? lastText : null);
    }

    internal MessageCreateParams BuildParams(ClaudeRequest r, string model, int maxTokens, Dictionary<string, JsonElement> schema)
    {
        var content = new List<BetaContentBlockParam>();
        int lastImage = -1;
        for (int i = 0; i < r.Parts.Count; i++)
            if (r.Parts[i] is ImagePart) lastImage = i;
        for (int i = 0; i < r.Parts.Count; i++)
        {
            switch (r.Parts[i])
            {
                case TextPart t:
                    content.Add(new BetaTextBlockParam { Text = t.Text });
                    break;
                case ImagePart img:
                    if (!string.IsNullOrWhiteSpace(img.Label)) content.Add(new BetaTextBlockParam { Text = $"[{img.Label}]" });
                    var source = new BetaBase64ImageSource { Data = Convert.ToBase64String(img.Png), MediaType = MediaType.ImagePng };
                    // CacheParts: one breakpoint on the LAST image, so system + all images form the cached prefix.
                    content.Add(r.CacheParts && i == lastImage
                        ? new BetaImageBlockParam { Source = source, CacheControl = new BetaCacheControlEphemeral() }
                        : new BetaImageBlockParam { Source = source });
                    break;
                default:
                    throw new NotSupportedException($"Unsupported part type {r.Parts[i].GetType().Name}.");
            }
        }
        if (content.Count == 0) throw new ArgumentException("A request needs at least one part.");

        var p = new MessageCreateParams
        {
            Model = model,
            MaxTokens = maxTokens,
            System = r.System,
            Messages = [new BetaUserMessageParam { Content = content }],
            OutputConfig = string.IsNullOrWhiteSpace(r.Effort)
                ? new BetaOutputConfig { Format = new BetaJsonOutputFormat { Schema = schema } }
                : new BetaOutputConfig { Format = new BetaJsonOutputFormat { Schema = schema }, Effort = r.Effort.Trim().ToLowerInvariant() },
        };
        if (r.AllowWebSearch)
            p = p with { Tools = [new BetaToolUnion(new BetaWebSearchTool20260318 { MaxUses = WebUsesFor(r) })] };
        if (_options.RefusalFallbacks && FallbackModels.Contains(model))
            p = p with { Betas = [FallbackBeta], Fallbacks = new BetaFallbacksParam(new Default()) };
        return p;
    }

    /// <summary>
    /// Web searches allowed in one request: the request's own cap (prompt front matter or the caller's default) when set,
    /// never more than the client option. The tool is web_search_20260318 (dynamic filtering, Claude 4.6 and later).
    /// </summary>
    internal int WebUsesFor(ClaudeRequest r) =>
        r.WebMaxUses is { } n && n > 0 ? Math.Min(n, _options.WebSearchMaxUses) : _options.WebSearchMaxUses;

    private string ResolveKey()
    {
        string? key = null;
        try { key = _keyProvider(); } catch (Exception ex) { throw new ClaudeNotConfiguredException("The API key store could not be read.", ex); }
        if (string.IsNullOrWhiteSpace(key)) key = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        if (string.IsNullOrWhiteSpace(key))
            throw new ClaudeNotConfiguredException("No Anthropic API key is set. Ask an admin for a key or enter your own in Settings.");
        return key.Trim();
    }

    private static Dictionary<string, JsonElement> ParseSchema(string schema)
    {
        try
        {
            return StructuredOutputSchema.ForApi(schema);
        }
        catch (JsonException ex) { throw new ArgumentException("JsonSchema is not valid JSON.", nameof(schema), ex); }
    }

    private void Emit(string kind, string promptId, string detail)
    {
        try { Events?.Invoke(new ClaudeEvent(kind, promptId, detail)); } catch { /* diagnostics never break a run */ }
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }

    private sealed class UsageTotals
    {
        public long Input, Output, CacheRead, CacheWrite;
        public int Searches;
        public decimal Cost;
        public string? Model;

        public bool HasSpend => Input > 0 || Output > 0 || Cost > 0;

        public void Add(string model, BetaUsage u)
        {
            long cacheW = u.CacheCreationInputTokens ?? 0, cacheR = u.CacheReadInputTokens ?? 0;
            long searches = u.ServerToolUse?.WebSearchRequests ?? 0;
            Input += u.InputTokens + cacheW + cacheR;
            Output += u.OutputTokens;
            CacheRead += cacheR;
            CacheWrite += cacheW;
            Searches += (int)searches;
            Cost += ClaudePriceTable.Cost(model, u.InputTokens, u.OutputTokens, cacheW, cacheR, searches);
            Model = model;
        }

        public ClaudeUsage ToUsage(string requested) => new(Model ?? requested, Input, Output, Cost, CacheRead, CacheWrite, Searches);
    }

    /// <summary>Sees every HTTP attempt (including SDK retries) and reports status codes only.</summary>
    private sealed class StatusObserver(ClaudeClient owner) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var ra = response.Headers.RetryAfter?.Delta?.TotalSeconds;
                owner.Emit("http", "", $"status={(int)response.StatusCode}{(ra is { } s ? $" retry-after={s:0.#}s" : "")}");
            }
            return response;
        }
    }
}

public class ClaudeException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>No usable API key.</summary>
public sealed class ClaudeNotConfiguredException(string message, Exception? inner = null) : ClaudeException(message, inner);

/// <summary>The model declined the request (stop_reason "refusal"). <see cref="Usage"/> is what the request cost.</summary>
public sealed class ClaudeRefusalException(string promptId, string? category, ClaudeUsage? usage = null)
    : ClaudeException($"Claude declined the request for '{promptId}'{(category != null ? $" (category: {category})" : "")}.")
{
    public string PromptId { get; } = promptId;
    public string? Category { get; } = category;
    public ClaudeUsage? Usage { get; } = usage;
}

/// <summary>
/// The answer did not match the schema after the one retry. Errors name JSON paths only.
/// <see cref="Truncated"/>: the last answer was cut off at max_tokens (too long for one answer, not a reading problem);
/// then <see cref="PartialText"/> holds that cut-off answer so a caller can keep its complete rows. It is answer
/// content: never log it.
/// </summary>
public sealed class ClaudeInvalidOutputException(string promptId, IReadOnlyList<string> errors, ClaudeUsage usage,
    bool truncated = false, string? partialText = null)
    : ClaudeException(truncated
        ? $"Claude's answer for '{promptId}' was too long and was cut off before it finished."
        : $"Claude's answer for '{promptId}' did not match the schema after a retry: {string.Join("; ", errors.Take(5))}")
{
    public string PromptId { get; } = promptId;
    public IReadOnlyList<string> Errors { get; } = errors;
    public ClaudeUsage Usage { get; } = usage;
    public bool Truncated { get; } = truncated;
    public string? PartialText { get; } = partialText;
}

/// <summary>What a failed request had already cost, so the run log records the spend of failed runs too.</summary>
public static class ClaudeSpend
{
    private const string Key = "Toolbox.Claude.Usage";

    /// <summary>The usage billed before <paramref name="ex"/> was thrown, or null when nothing was billed.</summary>
    public static ClaudeUsage? Of(Exception? ex) => ex switch
    {
        null => null,
        ClaudeInvalidOutputException i => i.Usage,
        ClaudeRefusalException r => r.Usage,
        _ when ex.Data.Contains(Key) && ex.Data[Key] is ClaudeUsage u => u,
        _ => null,
    };

    /// <summary>Records on a non-Claude exception (HTTP, network, cancel) what the request had cost before it failed.</summary>
    public static void Attach(Exception ex, ClaudeUsage usage)
    {
        try { ex.Data[Key] = usage; } catch { /* Data can be read-only */ }
    }
}

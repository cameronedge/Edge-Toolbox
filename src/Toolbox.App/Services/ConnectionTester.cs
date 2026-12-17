using System.Net.Http;
using Toolbox.Claude;
using Toolbox.Core;

namespace Toolbox.App.Services;

public sealed record ConnectionTestResult(bool Ok, string Message);

/// <summary>
/// "Test connection": one tiny request on the cheap tier (max 1 output token) through IClaudeClient.
/// An answer cut off by the 1-token limit still proves the key and the network work, so it counts as OK.
/// The message never contains the key.
/// </summary>
public sealed class ConnectionTester(IClaudeClient claude, IKeyStore keys, IAdminLog adminLog)
{
    public const string PromptId = "settings.test-connection";
    private const string Schema = """{"type":"object","properties":{"ok":{"type":"boolean"}},"required":["ok"],"additionalProperties":false}""";

    public static ClaudeRequest Request() => new(
        PromptId, "1", "Connection test. Answer {\"ok\":true}.", [new TextPart("ping")], Schema,
        Tier: ClaudeModelCatalog.TierCheap, MaxTokens: 1);

    public async Task<ConnectionTestResult> TestAsync(CancellationToken ct = default)
    {
        ConnectionTestResult r;
        try
        {
            var res = await claude.AskAsync(Request(), ct);
            r = new(true, $"Connected. {res.Usage.Model} answered (cost ${res.Usage.CostUsd:0.0000}).");
        }
        catch (ClaudeInvalidOutputException e)
        {
            r = new(true, $"Connected. {e.Usage.Model} answered (cut off at 1 token, as expected).");
        }
        catch (ClaudeNotConfiguredException e) { r = new(false, e.Message); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { r = new(false, "Cancelled."); }
        catch (HttpRequestException e) { r = new(false, "Couldn't reach api.anthropic.com: " + Scrub(e.Message)); }
        catch (Exception e) { r = new(false, $"{e.GetType().Name}: {Scrub(e.Message)}"); }

        adminLog.Record("key.test", detail: (r.Ok ? "ok" : "failed") + $" ({SafeSource()})");
        return r;
    }

    private string SafeSource()
    {
        try { return keys.KeySource; } catch (Exception) { return "unknown"; }
    }

    /// <summary>Removes the key (and anything key-shaped) from an error text, and keeps it short.</summary>
    internal string Scrub(string message)
    {
        string? key = null;
        try { key = keys.GetApiKey(); } catch (Exception) { }
        if (!string.IsNullOrEmpty(key)) message = message.Replace(key, "[key]", StringComparison.Ordinal);
        message = System.Text.RegularExpressions.Regex.Replace(message, @"sk-ant-[A-Za-z0-9_\-]+", "[key]");
        return message.Length > 300 ? message[..300] + "…" : message;
    }
}

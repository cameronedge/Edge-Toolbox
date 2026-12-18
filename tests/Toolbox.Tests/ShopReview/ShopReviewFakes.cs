using System.Text.Json;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Tools;
using Toolbox.Tools.ShopReview;

namespace Toolbox.Tests.ShopReview;

/// <summary>Answers by prompt id; records every request. Validates answers against the prompt's schema.</summary>
internal sealed class SrFakeClaude(Func<ClaudeRequest, string> answer) : IClaudeClient
{
    public List<ClaudeRequest> Requests { get; } = [];
    public Action<ClaudeRequest>? OnAsk { get; init; }

    public Task<ClaudeResult> AskAsync(ClaudeRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (Requests) Requests.Add(request);
        OnAsk?.Invoke(request);
        ct.ThrowIfCancellationRequested();
        var json = answer(request);
        var errors = JsonSchemaValidator.Validate(json, request.JsonSchema);
        Assert.True(errors.Count == 0, $"{request.PromptId}: canned answer does not match the schema: {string.Join("; ", errors)}");
        return Task.FromResult(new ClaudeResult(json, new ClaudeUsage("fake", 1000, 200, 0.01m)));
    }

    /// <summary>The shop sheet a review-sheet request is about (from the marker line).</summary>
    public static string SheetOf(ClaudeRequest r)
    {
        var t = r.Parts.OfType<TextPart>().Select(p => p.Text).First(p => p.StartsWith(ShopReviewPrompts.ShopSheetMarker, StringComparison.Ordinal));
        return t[ShopReviewPrompts.ShopSheetMarker.Length..].Trim().Split(' ')[0];
    }
}

/// <summary>Approves gates (optionally editing the tables), records what it saw.</summary>
internal sealed class SrHost(Action<string, ReviewTable>? edit = null, string? rejectGate = null) : IToolHost
{
    public List<string> Messages { get; } = [];
    public List<(string Gate, ReviewTable Table)> Reviewed { get; } = [];
    public void Progress(string message, double? fraction = null) { lock (Messages) Messages.Add(message); }
    public Task<string> AskAsync(Question question, CancellationToken ct = default) => Task.FromResult(question.Options.FirstOrDefault() ?? "");
    public Task<ReviewResult> ReviewAsync(string gate, IReadOnlyList<ReviewTable> tables, CancellationToken ct = default)
    {
        foreach (var t in tables) { edit?.Invoke(gate, t); Reviewed.Add((gate, t)); }
        return Task.FromResult(new ReviewResult(gate != rejectGate, tables));
    }
    public Task<bool> ConfirmAsync(string message, CancellationToken ct = default) => Task.FromResult(true);
}

internal sealed class SrScope : IRunScope
{
    public string RunId => "test";
    public List<string> Entries { get; } = [];
    public void Input(string path) => Entries.Add("in " + path);
    public void Output(WriteResult result) => Entries.Add("out " + result.TargetPath);
    public void Gate(string gate, string decision) => Entries.Add($"gate {gate}={decision}");
    public void Warning(string message) => Entries.Add("warn " + message);
    public void Usage(string model, long inputTokens, long outputTokens, decimal costUsd) => Entries.Add($"usage {model} {inputTokens} {outputTokens}");
    public void Complete() => Entries.Add("complete");
    public void Fail(Exception ex) => Entries.Add("fail " + ex.Message);
    public void Dispose() { }
}

/// <summary>Canned JSON in the shape of the two prompts.</summary>
internal static class Canned
{
    public sealed record F(string Category, string Severity, string Title, string Detail, string? Anchor,
        double X = 100, double Y = 100, double W = 60, double H = 30, double Confidence = 0.9,
        string[]? ArchRefs = null, string[]? ScopeRefs = null, string? Fix = null);

    public static string Findings(params F[] findings) => JsonSerializer.Serialize(new
    {
        findings = findings.Select(f => new Dictionary<string, object?>
        {
            ["category"] = f.Category,
            ["severity"] = f.Severity,
            ["title"] = f.Title,
            ["detail"] = f.Detail,
            ["arch_refs"] = f.ArchRefs ?? ["A10.00"],
            ["scope_refs"] = f.ScopeRefs ?? Array.Empty<string>(),
            ["anchor_text"] = f.Anchor,
            ["box"] = new { x = f.X, y = f.Y, w = f.W, h = f.H },
            ["leader"] = null,
            ["suggested_fix"] = f.Fix,
            ["confidence"] = f.Confidence,
        }),
        reviewer_notes = Array.Empty<string>(),
    });

    public static string Pairs(params (int Page1, string Sheet, string Title, string[] Arch)[] sheets) => JsonSerializer.Serialize(new
    {
        shop_sheets = sheets.Select(s => new
        {
            page = s.Page1,
            sheet = s.Sheet,
            title = s.Title,
            arch = s.Arch.Select(a => new { sheet = a, why = "related" }),
        }),
        reviewer_notes = Array.Empty<string>(),
    });
}

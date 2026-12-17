using System.Net;
using System.Text;
using System.Text.Json;

namespace Toolbox.Tests.Claude;

/// <summary>Scripted HttpMessageHandler: records every request body and replays queued responses.</summary>
internal sealed class FakeAnthropicHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpResponseMessage>> _responses = new();
    public List<string> Bodies { get; } = [];
    public List<HttpRequestMessage> Requests { get; } = [];
    public List<DateTime> Times { get; } = [];

    public FakeAnthropicHandler Enqueue(Func<HttpResponseMessage> r) { _responses.Enqueue(r); return this; }

    public FakeAnthropicHandler EnqueueStatus(HttpStatusCode code, string? retryAfter = null, string errorType = "rate_limit_error") =>
        Enqueue(() =>
        {
            var m = new HttpResponseMessage(code)
            {
                Content = new StringContent($$$"""{"type":"error","error":{"type":"{{{errorType}}}","message":"scripted"}}""", Encoding.UTF8, "application/json"),
            };
            if (retryAfter != null) m.Headers.TryAddWithoutValidation("retry-after", retryAfter);
            return m;
        });

    public FakeAnthropicHandler EnqueueMessage(string text, string model = "claude-sonnet-5-5", string stopReason = "end_turn",
        long input = 1000, long output = 200, long cacheWrite = 0, long cacheRead = 0) =>
        Enqueue(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(MessageJson(text, model, stopReason, input, output, cacheWrite, cacheRead), Encoding.UTF8, "application/json"),
        });

    public static string MessageJson(string text, string model, string stopReason, long input, long output, long cacheWrite, long cacheRead) =>
        JsonSerializer.Serialize(new
        {
            id = "msg_test",
            type = "message",
            role = "assistant",
            model,
            content = new object[] { new { type = "text", text } },
            stop_reason = stopReason,
            stop_sequence = (string?)null,
            usage = new
            {
                input_tokens = input,
                output_tokens = output,
                cache_creation_input_tokens = cacheWrite,
                cache_read_input_tokens = cacheRead,
            },
        });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Requests.Add(request);
        Times.Add(DateTime.UtcNow);
        Bodies.Add(request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct));
        if (_responses.Count == 0) throw new InvalidOperationException("FakeAnthropicHandler: no scripted response left.");
        return _responses.Dequeue()();
    }
}

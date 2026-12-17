using System.Net;
using System.Text;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Tools;
using Toolbox.Tools.CutSheets;

namespace Toolbox.Tests.CutSheets;

/// <summary>Answers by prompt id; records every request.</summary>
internal sealed class FakeClaude : IClaudeClient
{
    public List<ClaudeRequest> Requests { get; } = [];
    public Func<ClaudeRequest, string> Answer { get; set; } = _ => "{}";

    public Task<ClaudeResult> AskAsync(ClaudeRequest request, CancellationToken ct = default)
    {
        Requests.Add(request);
        var json = Answer(request);
        var errors = JsonSchemaValidator.Validate(json, request.JsonSchema);
        if (errors.Count > 0) throw new InvalidOperationException("fake answer breaks schema: " + string.Join("; ", errors));
        return Task.FromResult(new ClaudeResult(json, new ClaudeUsage("fake-model", 100, 50, 0.001m)));
    }

    public static string Candidates(params string[] urls) =>
        "{\"candidates\":[" + string.Join(",", urls.Select(u => $"{{\"url\":\"{u}\",\"reason\":\"spec sheet\",\"is_manufacturer\":true,\"confidence\":0.9}}")) + "],\"notes\":\"\"}";

    public const string AiSpecJson = """
        {"title":"Blackened Steel - Satin","manufacturer":"Edge Construction Specialties (custom fabrication)",
         "description":"Carbon steel with a chemically blackened finish, sealed with a clear satin lacquer.",
         "specifications":[["Material","Carbon steel sheet (gauge per drawings)"],["Finish","Chemical blackening"],["Sealer","Clear satin lacquer (verify)"]],
         "features":["Natural variation in tone","Sealed to slow oxidation"],"standards":["Match approved finish sample"],
         "finishes":"Satin blackened","sources":[]}
        """;
}

/// <summary>Serves bytes per URL; counts requests and checks the user agent.</summary>
internal sealed class FakeHttp : HttpMessageHandler
{
    public Dictionary<string, (HttpStatusCode Code, byte[] Body)> Routes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Requested { get; } = [];
    public List<string> UserAgents { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri!.ToString();
        Requested.Add(url);
        UserAgents.Add(request.Headers.UserAgent.ToString());
        if (!Routes.TryGetValue(url, out var r)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        var resp = new HttpResponseMessage(r.Code) { Content = new ByteArrayContent(r.Body) };
        return Task.FromResult(resp);
    }
}

internal sealed class FakeHost : IToolHost
{
    public List<string> Messages { get; } = [];
    public List<ReviewTable> Reviewed { get; } = [];
    public Func<IReadOnlyList<ReviewTable>, ReviewResult>? OnReview { get; set; }

    public void Progress(string message, double? fraction = null) => Messages.Add(message);
    public Task<string> AskAsync(Question question, CancellationToken ct = default) => Task.FromResult(question.Options.FirstOrDefault() ?? "");
    public Task<bool> ConfirmAsync(string message, CancellationToken ct = default) => Task.FromResult(true);

    public Task<ReviewResult> ReviewAsync(string gate, IReadOnlyList<ReviewTable> tables, CancellationToken ct = default)
    {
        Reviewed.AddRange(tables);
        return Task.FromResult(OnReview?.Invoke(tables) ?? new ReviewResult(true, tables));
    }
}

internal sealed class FakeRunScope : IRunScope
{
    public string RunId => "test";
    public List<string> Outputs { get; } = [];
    public List<string> Warnings { get; } = [];
    public List<string> Gates { get; } = [];
    public decimal Cost { get; private set; }
    public void Input(string path) { }
    public void Output(WriteResult result) => Outputs.Add(result.TargetPath);
    public void Gate(string gate, string decision) => Gates.Add($"{gate}={decision}");
    public void Warning(string message) => Warnings.Add(message);
    public void Usage(string model, long inputTokens, long outputTokens, decimal costUsd) => Cost += costUsd;
    public void Complete() { }
    public void Fail(Exception ex) { }
    public void Dispose() { }
}

/// <summary>Small fixture PDFs built with base-14 Helvetica text.</summary>
internal static class CutSheetPdfs
{
    public static string Make(string path, params string[][] pageLines)
    {
        var specs = pageLines.Select(lines => new Toolbox.Tests.Pdf.TestPdf.PageSpec(Texts:
            lines.Select((l, i) =>
            {
                // "#24 TEXT" = 24 pt
                double size = 11;
                var t = l;
                if (l.StartsWith('#'))
                {
                    var sp = l.IndexOf(' ');
                    size = double.Parse(l[1..sp], System.Globalization.CultureInfo.InvariantCulture);
                    t = l[(sp + 1)..];
                }
                return new Toolbox.Tests.Pdf.TestPdf.Text(t, 72, 720 - i * 30, size);
            }).ToList())).ToArray();
        return Toolbox.Tests.Pdf.TestPdf.Create(path, specs);
    }

    public static string Library(string root, params (string Key, string Type, string Mfr, string Model, string Desc, string Cat, string File)[] rows)
    {
        Directory.CreateDirectory(root);
        var sb = new StringBuilder("\"Key\",\"Type\",\"Manufacturer\",\"Model\",\"Description\",\"Category\",\"File\",\"SourceUrl\",\"Pages\",\"Added\",\"Notes\"\r\n");
        foreach (var r in rows)
            sb.Append($"\"{r.Key}\",\"{r.Type}\",\"{r.Mfr}\",\"{r.Model}\",\"{r.Desc}\",\"{r.Cat}\",\"{r.File}\",\"\",\"\",\"2026-12-14\",\"\"\r\n");
        File.WriteAllText(Path.Combine(root, CutSheetLibrary.IndexFile), sb.ToString());
        return root;
    }
}

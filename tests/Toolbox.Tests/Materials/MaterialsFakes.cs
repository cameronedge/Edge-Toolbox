using System.Text.RegularExpressions;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Tools;
using Toolbox.Tools.CutSheets;
using Toolbox.Tools.Materials;

namespace Toolbox.Tests.Materials;

/// <summary>Fake Claude: routes by prompt id to canned JSON, validates it against the request's schema, records requests.</summary>
internal sealed class FakeClaude(Func<ClaudeRequest, string> answer) : IClaudeClient
{
    public List<ClaudeRequest> Requests { get; } = [];

    public Task<ClaudeResult> AskAsync(ClaudeRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Requests.Add(request);
        var json = answer(request);
        var errors = JsonSchemaValidator.Validate(json, request.JsonSchema);
        if (errors.Count > 0) throw new InvalidOperationException($"canned JSON for {request.PromptId} breaks its schema: {string.Join("; ", errors)}");
        return Task.FromResult(new ClaudeResult(json, new ClaudeUsage("claude-fake", 1000, 100, 0.01m, CacheReadTokens: request.CacheParts ? 500 : 0)));
    }

    public static string TextOf(ClaudeRequest r) => string.Join("\n", r.Parts.OfType<TextPart>().Select(t => t.Text));
}

/// <summary>Canned WACC answers for the three materials prompts.</summary>
internal static class WaccCanned
{
    public const string Scope = """
        {"marks":[
          {"mark":"WD-1000","status":"in_scope","evidence":"p1 scope summary"},
          {"mark":"WD-1002","status":"in_scope","evidence":"p1 scope summary"},
          {"mark":"WD-1004","status":"in_scope","evidence":"p1 scope summary"},
          {"mark":"LQ-1000","status":"in_scope","evidence":"p5 VE cross-reference"},
          {"mark":"MT-1000","status":"in_scope","evidence":"p1 scope summary"},
          {"mark":"MT-1002","status":"excluded","evidence":"A701 takeoff key: EXCLUDED"},
          {"mark":"PT-1000","status":"by_others","evidence":"p1: paint by others"},
          {"mark":"UP-01","status":"in_scope","evidence":"p2 proposal lines"},
          {"mark":"AHD-01","status":"in_scope","evidence":"A700 takeoff key"},
          {"mark":"AHD-02","status":"in_scope","evidence":"A700 takeoff key"}],
         "ve_substitutions":[{"mark":"LQ-1000","product":"FORMICA 7966-90 NEW BURGUNDY HIGH GLOSS","ve_number":"VE-07"}],
         "notes":[]}
        """;

    public const string ExtractA701 = """
        {"sheet":"A701","rows":[
          {"mark":"WD-1000","manufacturer":null,"product":"PLAIN SLICED HEART PINE","color_finish":"LIGHT WHITE WASH","size":null,"notes":null,"confidence":0.95},
          {"mark":"WD-1002","manufacturer":null,"product":"PLAIN SLICED WHITE OAK","color_finish":"CUSTOM STAIN - LIGHT","size":null,"notes":null,"confidence":0.9},
          {"mark":"WD-1004","manufacturer":"DINESEN","product":"PLAIN SLICED OAK","color_finish":"INVISIBLE OIL","size":null,"notes":null,"confidence":0.9},
          {"mark":"LQ-1000","manufacturer":"FORMICA","product":"LACQUER","color_finish":"BURGUNDY","size":null,"notes":"VE-07","confidence":0.85},
          {"mark":"MT-1000","manufacturer":null,"product":"BLACKENED STEEL","color_finish":"SATIN","size":null,"notes":null,"confidence":0.6},
          {"mark":"MT-1002","manufacturer":null,"product":"BRONZE","color_finish":null,"size":null,"notes":null,"confidence":0.9},
          {"mark":"PT-1000","manufacturer":"SHERWIN WILLIAMS","product":"SW 7006","color_finish":"EGGSHELL","size":null,"notes":null,"confidence":0.9},
          {"mark":"UP-01","manufacturer":null,"product":"BANQUETTE FABRIC","color_finish":null,"size":null,"notes":null,"confidence":0.8},
          {"mark":"TL-2000","manufacturer":"DALTILE","product":"FLOOR TILE","color_finish":null,"size":"24x24","notes":null,"confidence":0.9}],
         "reviewer_notes":["one highlight hides part of a row"]}
        """;

    public const string ExtractA700 = """
        {"sheet":"A700","rows":[
          {"mark":"AHD-01","manufacturer":null,"product":"CABINET HARDWARE","color_finish":null,"size":null,"notes":null,"confidence":0.8},
          {"mark":"AHD-02","manufacturer":"MOCKETT","product":"DP3A TAB PULL 3\"","color_finish":"MATTE BLACK","size":null,"notes":null,"confidence":0.9}],
         "reviewer_notes":[]}
        """;

    public const string RulesFirst = """
        {"materials":[
          {"tag":"WD-1000","desc":"PLAIN SLICED HEART PINE - LIGHT WHITE WASH TMAS","flags":[]},
          {"tag":"WD-1002","desc":"PLAIN SLICED WHITE OAK - CUSTOM STAIN TMAS - LIGHT","flags":[]},
          {"tag":"WD-1004","desc":"PLAIN SLICED OAK - DINESEN INVISIBLE OIL FINISH TMAS","flags":["OAK_SPECIES_UNKNOWN"]},
          {"tag":"LQ-1000","desc":"FORMICA 7966-90 NEW BURGUNDY HIGH GLOSS LAMINATE (VE-07)","flags":["VE_APPLIED"]},
          {"tag":"MT-1000","desc":"BLACKENED STEEL - SATIN","flags":["LOW_CONFIDENCE"]},
          {"tag":"UP-01","desc":"BANQUETTE FABRIC - PLEASE SPECIFY","flags":["PLEASE_SPECIFY"]}],
         "hardware":[
          {"tag":"AHD-01","um":"EA","desc":"CABINET HARDWARE - PLEASE SPECIFY","flags":["PLEASE_SPECIFY"]},
          {"tag":"AHD-02","um":"EA","desc":"MOCKETT DP3A 3\" TAB PULL - MATTE BLACK","flags":[]}],
         "omitted":[{"tag":"MT-1002","reason":"excluded"},{"tag":"PT-1000","reason":"by_others"},{"tag":"TL-2000","reason":"excluded"}],
         "questions":[{"tag":"WD-1004","question":"Is WD-1004 white oak or red oak?","options":["WHITE OAK","RED OAK"]}]}
        """;

    public static readonly string RulesAnswered = RulesFirst
        .Replace("PLAIN SLICED OAK - DINESEN", "PLAIN SLICED WHITE OAK - DINESEN")
        .Replace("""["OAK_SPECIES_UNKNOWN"]""", "[]")
        .Replace("""[{"tag":"WD-1004","question":"Is WD-1004 white oak or red oak?","options":["WHITE OAK","RED OAK"]}]""", "[]");

    public static string Answer(ClaudeRequest r)
    {
        var text = FakeClaude.TextOf(r);
        return r.PromptId switch
        {
            ScopePrompts.ReadTakeoffScopeId => Scope,
            MaterialsPrompts.ExtractId => text.Contains("A700") ? ExtractA700 : ExtractA701,
            MaterialsPrompts.HouseRulesId => text.Contains("\"answers\":[]") ? RulesFirst : RulesAnswered,
            _ => throw new InvalidOperationException("unexpected prompt " + r.PromptId),
        };
    }
}

/// <summary>Host that approves everything, answers with the first option (or a scripted answer) and records what it saw.</summary>
internal sealed class FakeHost : IToolHost
{
    public List<string> Progresses { get; } = [];
    public List<Question> Questions { get; } = [];
    public List<(string Gate, IReadOnlyList<ReviewTable> Tables)> Reviews { get; } = [];
    public Dictionary<string, string> Answers { get; } = [];
    public Func<string, IReadOnlyList<ReviewTable>, ReviewResult>? OnReview { get; set; }
    public bool ConfirmAnswer { get; set; } = true;
    public List<string> Confirms { get; } = [];
    public Action<string>? OnProgress { get; set; }

    public void Progress(string message, double? fraction = null) { Progresses.Add(message); OnProgress?.Invoke(message); }

    public Task<string> AskAsync(Question question, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Questions.Add(question);
        var a = Answers.FirstOrDefault(kv => question.Id.StartsWith(kv.Key, StringComparison.OrdinalIgnoreCase)).Value;
        return Task.FromResult(a ?? question.Options.FirstOrDefault() ?? "");
    }

    public Task<ReviewResult> ReviewAsync(string gate, IReadOnlyList<ReviewTable> tables, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Reviews.Add((gate, tables));
        return Task.FromResult(OnReview?.Invoke(gate, tables) ?? new ReviewResult(true, tables));
    }

    public Task<bool> ConfirmAsync(string message, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Confirms.Add(message);
        return Task.FromResult(ConfirmAnswer);
    }
}

internal sealed class FakeScope : IRunScope
{
    public List<string> Events { get; } = [];
    public string RunId => "test";
    public void Input(string path) => Events.Add("input " + path);
    public void Output(WriteResult result) => Events.Add("output " + result.TargetPath + (result.ArchivedTo is null ? "" : " archived " + result.ArchivedTo));
    public void Gate(string gate, string decision) => Events.Add($"gate {gate}: {decision}");
    public void Warning(string message) => Events.Add("warning " + message);
    public void Usage(string model, long inputTokens, long outputTokens, decimal costUsd) => Events.Add($"usage {model} {inputTokens} {outputTokens} {costUsd}");
    public void Complete() => Events.Add("complete");
    public void Fail(Exception ex) => Events.Add("fail " + ex.Message);
    public void Dispose() { }
}

internal sealed class FixedRules(HouseRules? rules = null) : IHouseRules
{
    public HouseRules ForProject(IProjectContext project) => rules ?? new HouseRules();
}

internal sealed class NoCadRunner : ICadRunner
{
    public bool IsAvailable => false;
    public Task<CadRunResult> RunScriptAsync(string? dwg, string scriptText, string workFolder, CancellationToken ct = default) =>
        throw new InvalidOperationException("CAD must not run when it is unavailable.");
}

/// <summary>
/// Simulated Core Console: for entry scripts it writes each SAVEAS target (content = the script's attribute line);
/// for populate scripts it touches the schedule and reports every row OK.
/// </summary>
internal sealed class FakeCadRunner : ICadRunner
{
    public bool IsAvailable => true;
    public List<string> Scripts { get; } = [];

    public Task<CadRunResult> RunScriptAsync(string? dwg, string scriptText, string workFolder, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Scripts.Add(scriptText);
        var outputs = new List<string>();
        var log = new System.Text.StringBuilder();
        if (scriptText.Contains("_.SAVEAS"))
        {
            string? lastSet = null;
            foreach (var line in scriptText.Split('\n'))
            {
                if (line.StartsWith("(s2d-set")) lastSet = line.Trim();
                var m = Regex.Match(line, "\\(command \"_\\.SAVEAS\" \"\" \"((?:[^\"\\\\]|\\\\.)*)\"\\)");
                if (!m.Success) continue;
                var path = m.Groups[1].Value.Replace("\\\"", "\"").Replace("\\\\", "\\").Replace('/', '\\');
                File.WriteAllText(path, lastSet ?? "");
                outputs.Add(path);
            }
        }
        else if (scriptText.Contains("-XREF"))
        {
            int rows = Regex.Matches(scriptText, "\"_Attach\"").Count;
            log.Append("PSC#detached 0\n");
            for (int i = 1; i <= rows; i++) log.Append($"PSC#row {i} OK\n");
            Thread.Sleep(20);
            File.AppendAllText(dwg!, "\npopulated " + rows);
        }
        return Task.FromResult(new CadRunResult(true, log.ToString(), outputs));
    }
}

/// <summary>A writer without archive-only support (uses the interface default, which throws NotSupported).</summary>
internal sealed class NonArchivingWriter : ISafeFileWriter
{
    private readonly SafeFileWriter _inner = new();
    public Task<WriteResult> CommitAsync(string tempFile, string targetPath, CancellationToken ct = default) => _inner.CommitAsync(tempFile, targetPath, ct);
    public Task<WriteResult> WriteAllBytesAsync(string targetPath, byte[] data, CancellationToken ct = default) => _inner.WriteAllBytesAsync(targetPath, data, ct);
    public void EnsureFolder(string path) => _inner.EnsureFolder(path);
}

/// <summary>SafeFileWriter with an archive-only move that records what it archived (tests only).</summary>
internal sealed class ArchivingWriter : ISafeFileWriter
{
    private readonly SafeFileWriter _inner = new();
    public List<string> Archived { get; } = [];
    public Task<WriteResult> CommitAsync(string tempFile, string targetPath, CancellationToken ct = default) => _inner.CommitAsync(tempFile, targetPath, ct);
    public Task<WriteResult> WriteAllBytesAsync(string targetPath, byte[] data, CancellationToken ct = default) => _inner.WriteAllBytesAsync(targetPath, data, ct);
    public void EnsureFolder(string path) => _inner.EnsureFolder(path);

    public Task<WriteResult> ArchiveAsync(string path, CancellationToken ct = default)
    {
        var dest = _inner.ArchivePathFor(path);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.Move(path, dest);
        Archived.Add(path);
        return Task.FromResult(new WriteResult(dest, dest));
    }
}

internal sealed class FakeCutSheets : ICutSheetBuilder
{
    public List<CutSheetItem> Items { get; } = [];
    public Task<CutSheetRunResult> BuildAsync(ToolRunContext ctx, IReadOnlyList<CutSheetItem> items, string projectName, CancellationToken ct = default)
    {
        Items.AddRange(items);
        return Task.FromResult(new CutSheetRunResult([], items.Select(i => i.Tag).ToList(), [], [], []));
    }
}

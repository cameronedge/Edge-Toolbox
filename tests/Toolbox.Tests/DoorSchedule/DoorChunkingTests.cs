using System.Text.Json.Nodes;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents.Excel;
using Toolbox.Tests.Core;
using Toolbox.Tests.Materials;
using Toolbox.Tools;
using Toolbox.Tools.DoorSchedule;

namespace Toolbox.Tests.DoorSchedule;

/// <summary>A fake Claude whose answers may throw (cut-off or malformed answers), with the usage the real client reports.</summary>
internal sealed class ScriptedClaude(Func<ClaudeRequest, int, string> answer) : IClaudeClient
{
    public static readonly ClaudeUsage FailedUsage = new("claude-opus-5-5", 90_000, 32_000, 1.00m);
    public List<ClaudeRequest> Requests { get; } = [];

    public Task<ClaudeResult> AskAsync(ClaudeRequest request, CancellationToken ct = default)
    {
        Requests.Add(request);
        var json = answer(request, Requests.Count(r => r.PromptId == request.PromptId));
        var errors = JsonSchemaValidator.Validate(json, request.JsonSchema);
        if (errors.Count > 0) throw new InvalidOperationException($"canned JSON for {request.PromptId} breaks its schema: {string.Join("; ", errors)}");
        return Task.FromResult(new ClaudeResult(json, new ClaudeUsage("claude-opus-5-5", 1000, 100, 0.01m)));
    }

    public static ClaudeInvalidOutputException CutOff(string promptId, string? partial) =>
        new(promptId, ["not valid JSON (line 0, byte 54913)"], FailedUsage, truncated: true, partialText: partial);

    public static ClaudeInvalidOutputException Malformed(string promptId) =>
        new(promptId, ["not valid JSON (line 0, byte 54913)"], FailedUsage);
}

public sealed class DoorChunkingTests
{
    private static (DoorScheduleTool Tool, ToolRunContext Ctx, FakeHost Host, FakeScope Log, DoorScheduleData Golden, ScriptedClaude Claude)
        NewRun(string root, Func<DoorScheduleData, ClaudeRequest, int, string?> doors, IRunScope? log = null)
    {
        var run = DoorScheduleToolTests.NewRun(root, scope: false);
        var g = run.Golden;
        var canned = GoldenCanned.Answer(g);
        var claude = new ScriptedClaude((r, n) => r.PromptId == DoorPrompts.ExtractDoorsId ? doors(g, r, n) ?? canned(r) : canned(r));
        var tool = new DoorScheduleTool(claude, new FakePdfService(GoldenCanned.Pdf(g)), new ExcelService());
        var ctx = new ToolRunContext
        {
            Project = run.Ctx.Project, Inputs = run.Ctx.Inputs, Host = run.Host, Log = log ?? run.Log, Writer = run.Ctx.Writer,
            WorkFolder = run.Ctx.WorkFolder, Options = run.Ctx.Options,
        };
        run.Host.Answers["handing"] = DoorScheduleTool.HandingVif;
        return (tool, ctx, run.Host, run.Log, g, claude);
    }

    private static List<DoorOpening> Approved(FakeHost host, DoorScheduleData g) =>
        DoorReview.FromTables(host.Reviews[1].Tables, new DoorScheduleData { Project = g.Project, Date = g.Date }).Doors;

    [Fact]
    public async Task A_cut_off_first_answer_keeps_its_complete_rows_and_reads_the_rest_in_smaller_parts()
    {
        using var tmp = new TempDir("doors-cutoff");
        string? partial = null;
        var t = NewRun(Path.Combine(tmp.Path, "P"), (g, r, n) =>
        {
            if (n > 1) return null; // later parts: the canned answer honors the limit and the rows already read
            var full = GoldenCanned.Doors(g);
            int cut = full.IndexOf("\"door\":\"" + g.Doors[12].Door + "\"", StringComparison.Ordinal) + 30; // inside door 13
            partial = full[..cut];
            throw ScriptedClaude.CutOff(r.PromptId, partial);
        });

        var outcome = await t.Tool.RunAsync(t.Ctx);
        Assert.True(outcome.Ok, outcome.Summary);

        var parts = t.Claude.Requests.Where(r => r.PromptId == DoorPrompts.ExtractDoorsId).ToList();
        Assert.Equal(2, parts.Count);
        var (limit1, read1) = GoldenCanned.Paging(parts[0]);
        var (limit2, read2) = GoldenCanned.Paging(parts[1]);
        Assert.Equal(DoorScheduleTool.DoorPartSize, limit1);
        Assert.Empty(read1);
        Assert.Equal(DoorScheduleTool.DoorPartSize / 2, limit2); // split further, not the same whole request again
        Assert.Equal(t.Golden.Doors.Take(12).Select(d => d.Door), read2); // the 12 complete rows of the cut-off answer
        Assert.False(parts[0].CacheParts);
        Assert.True(parts[1].CacheParts); // the second part re-reads the same tiles from the cache

        // every opening once, in schedule order, with its description and frame from door_types
        var doors = Approved(t.Host, t.Golden);
        Assert.Equal(t.Golden.Doors.Select(d => d.Door), doors.Select(d => d.Door));
        Assert.Equal(t.Golden.Doors.Select(d => d.Description), doors.Select(d => d.Description));
        Assert.Equal(t.Golden.Doors.Select(d => d.Frame), doors.Select(d => d.Frame));

        // the cut-off part's spend is in the run log, and it says what happened
        Assert.Contains(t.Log.Events, e => e == $"usage claude-opus-5-5 90000 32000 {1.00m}");
        Assert.Contains(t.Log.Events, e => e.StartsWith("warning door schedule on A10.00: part 1") && e.Contains("kept 12 complete row(s)"));
    }

    [Fact]
    public async Task A_part_that_says_more_is_followed_by_the_next_part()
    {
        using var tmp = new TempDir("doors-more");
        // the model returns only 10 openings per answer whatever the limit
        var t = NewRun(Path.Combine(tmp.Path, "P"), (g, r, n) =>
        {
            var (_, read) = GoldenCanned.Paging(r);
            var rest = g.Doors.Where(d => !read.Contains(d.Door)).ToList();
            return GoldenCanned.Doors(g, rest.Take(10).ToList(), more: rest.Count > 10, first: read.Count == 0);
        });
        var outcome = await t.Tool.RunAsync(t.Ctx);
        Assert.True(outcome.Ok, outcome.Summary);
        var parts = t.Claude.Requests.Where(r => r.PromptId == DoorPrompts.ExtractDoorsId).ToList();
        Assert.Equal(4, parts.Count); // 32 openings: 10 + 10 + 10 + 2
        Assert.Equal(30, GoldenCanned.Paging(parts[3]).Read.Count);
        Assert.All(parts.Skip(1), p => Assert.True(p.CacheParts));
        Assert.Equal(t.Golden.Doors.Count, Approved(t.Host, t.Golden).Count);
    }

    [Fact]
    public async Task A_schedule_too_large_even_in_small_parts_fails_with_a_plain_message_and_logs_the_spend()
    {
        using var tmp = new TempDir("doors-toolarge");
        var root = Path.Combine(tmp.Path, "P");
        new ProjectContext(root).EnsureStandardFolders();
        var runLog = new RunLog(null, "tester");
        Exception? ex;
        using (var scope = runLog.Start(DoorScheduleTool.ToolId, new ProjectContext(root)))
        {
            var t = NewRun(root, (_, r, _) => throw ScriptedClaude.CutOff(r.PromptId, null), scope);
            ex = await Record.ExceptionAsync(() => t.Tool.RunAsync(t.Ctx));
            scope.Fail(ex!); // what the tool page does with an error

            var limits = t.Claude.Requests.Where(r => r.PromptId == DoorPrompts.ExtractDoorsId).Select(r => GoldenCanned.Paging(r).Limit);
            Assert.Equal([60, 30, 15, 8], limits);
        }
        var e = Assert.IsType<DoorScheduleReadException>(ex);
        Assert.StartsWith("The door schedule on A10.00 is too large to read in one pass", e.Message);
        Assert.Contains("Run it again", e.Message);
        Assert.DoesNotContain("byte", e.Message);
        Assert.DoesNotContain("JSON", e.Message);

        // the run log's fail line carries the money spent on the four cut-off answers
        var file = Path.Combine(new ProjectContext(root).PathOf(FolderStandard.ToolboxData), "runs", "tester.jsonl");
        var lines = File.ReadAllLines(file).Where(l => l.Length > 0).Select(l => JsonNode.Parse(l)!.AsObject()).ToList();
        Assert.Equal(4, lines.Count(l => (string)l["event"]! == "usage"));
        var fail = lines.Single(l => (string)l["event"]! == "fail");
        Assert.Equal(4 * 90_000, (long)fail["inputTokens"]!);
        Assert.Equal(4 * 32_000, (long)fail["outputTokens"]!);
        Assert.Equal(4.00m, (decimal)fail["costUsd"]!);
        Assert.Contains("too large", (string)fail["error"]!);
    }

    [Fact]
    public async Task A_malformed_answer_fails_with_a_plain_message_and_its_spend_is_logged()
    {
        using var tmp = new TempDir("doors-malformed");
        var t = NewRun(Path.Combine(tmp.Path, "P"), (_, r, _) => throw ScriptedClaude.Malformed(r.PromptId));
        var e = await Assert.ThrowsAsync<DoorScheduleReadException>(() => t.Tool.RunAsync(t.Ctx));
        Assert.Contains("door schedule on A10.00 came back malformed", e.Message);
        Assert.DoesNotContain("byte", e.Message);
        Assert.Single(t.Claude.Requests, r => r.PromptId == DoorPrompts.ExtractDoorsId); // the client already retried once
        Assert.Contains(t.Log.Events, x => x == $"usage claude-opus-5-5 90000 32000 {1.00m}");
    }

    [Fact]
    public void Door_parts_merge_and_dedupe_by_opening_number()
    {
        var m = new DoorPartMerger("A610");
        static string Row(string door, string type, double conf, string unit = "101") =>
            $$"""{"door":"{{door}}","unit":"{{unit}}","unit_type":"","level":"L1","area":"","location":"Unit Entry","width":"3'-0\"","height":"7'-0\"","thickness":"1-3/4\"","slabs":1,"rating":"20 MIN","type":"{{type}}","hardware_set":"1","handing":"","comments":"","confidence":{{conf}}}""";
        var part1 = $$"""{"sheet":"A610","door_types":[{"key":"A","description":"SCWD flush - Type A","frame":"HM frame, PT"}],"doors":[{{Row("101A", "A", 0.9)}},{{Row("102A", "A", 0.5)}}],"more":true,"general_notes":["All levers RV"],"reviewer_notes":[]}""";
        var part2 = $$"""{"sheet":"A610","door_types":[{"key":"B","description":"Bifold - Type B","frame":"WD frame"}],"doors":[{{Row("102a", "A", 0.8, "102")}},{{Row("103A", "B", 0.9)}},{{Row("104A", "Z", 0.9)}}],"more":false,"general_notes":["All levers RV"],"reviewer_notes":["103A crossed out?"]}""";

        Assert.Equal(2, m.Accept(part1, out var more1));
        Assert.True(more1);
        Assert.Equal(2, m.Accept(part2, out var more2)); // 102A is not new
        Assert.False(more2);
        Assert.Equal(["101A", "102A", "103A", "104A"], m.Keys);

        var x = m.ToExtraction();
        Assert.Equal("A610", x.Sheet);
        Assert.Equal(["101A", "102A", "103A", "104A"], x.Doors.Select(d => d.Door));
        var d102 = x.Doors[1];
        Assert.Equal((0.8, "102"), (d102.Confidence, d102.Unit)); // the surer reading of the row read twice
        Assert.Equal(("SCWD flush - Type A", "HM frame, PT"), (d102.Description, d102.Frame)); // type from an earlier part
        Assert.Equal("Bifold - Type B", x.Doors[2].Description);
        Assert.Equal("", x.Doors[3].Description);
        Assert.Single(x.GeneralNotes);
        Assert.Contains(x.ReviewerNotes, n => n.Contains("104A") && n.Contains("\"Z\""));

        // and across sheets the assembled schedule still has one row per opening
        var w = DoorScheduleLogic.Assemble("P", "1/1/2027", [x, x], []);
        Assert.Equal(4, w.Data.Doors.Count);
    }

    [Fact]
    public void Set_parts_merge_and_dedupe_by_set_number()
    {
        var m = new SetPartMerger();
        const string item = """{"qty":"3","desc":"Hinge","catalog":"","finish":"","mfr":"","note":""}""";
        var part1 = $$"""{"sets":[{"label":"HARDWARE SET #1","number":"1","subtitle":"ENTRY","sheet_tally":4,"items":[{{item}}]},{"label":"HW SET 2","number":"2","subtitle":"","sheet_tally":null,"items":[]}],"more":true,"general_notes":["note"],"extra_blocks":[{"title":"EXISTING DOORS","subtitle":"","items":[]}],"reviewer_notes":[]}""";
        var part2 = $$"""{"sets":[{"label":"SET 2","number":"2","subtitle":"","sheet_tally":null,"items":[]},{"label":"PASSAGE SET","number":null,"subtitle":"","sheet_tally":null,"items":[{{item}}]}],"more":false,"general_notes":[],"extra_blocks":[{"title":"Existing doors","subtitle":"","items":[]}],"reviewer_notes":[]}""";
        Assert.Equal(2, m.Accept(part1, out _));
        Assert.Equal(1, m.Accept(part2, out _));
        Assert.Equal(["HARDWARE SET #1", "HW SET 2", "PASSAGE SET"], m.Keys);
        var x = m.ToExtraction();
        Assert.Equal(3, x.Sets.Count);
        Assert.Single(x.ExtraBlocks);
        var w = DoorScheduleLogic.Assemble("P", "1/1/2027", [], [x]);
        Assert.Equal(["#1", "#2", "PASSAGE SET"], w.Data.Sets.Select(s => s.Set));
        Assert.DoesNotContain(w.ReviewerNotes, n => n.Contains("read twice"));
    }

    [Fact]
    public void Partial_json_keeps_only_the_complete_rows()
    {
        const string text = """{"sheet":"A610","door_types":[{"key":"A","description":"3'-0\" \"flush\" {x}","frame":"HM"}],"doors":[{"door":"1","w":"3'-0\""},{"door":"2","n":[1,{"a":2}]},{"door":"3","w":"7'-""";
        Assert.Single(PartialJson.CompleteItems(text, "door_types"));
        var doors = PartialJson.CompleteItems(text, "doors");
        Assert.Equal(2, doors.Count);
        Assert.Equal("""{"door":"2","n":[1,{"a":2}]}""", doors[1]);
        Assert.Empty(PartialJson.CompleteItems(text, "missing"));
        Assert.Empty(PartialJson.CompleteItems("""{"sheet":"A6""", "doors"));
        Assert.Empty(PartialJson.CompleteItems(null, "doors"));
        // a nested "doors" key is not the top-level array
        Assert.Empty(PartialJson.CompleteItems("""{"x":{"doors":[{"door":"1"}]}}""", "doors"));
    }
}

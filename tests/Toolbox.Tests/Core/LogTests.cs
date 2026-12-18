using System.Text.Json.Nodes;
using Toolbox.Core;

namespace Toolbox.Tests.Core;

public sealed class LogTests : IDisposable
{
    private readonly TempDir _dir = new("logs");
    public void Dispose() => _dir.Dispose();

    private ProjectContext NewProject()
    {
        Directory.CreateDirectory(_dir.Combine("Proj", "Drafting"));
        return new ProjectContext(_dir.Combine("Proj"));
    }

    private static List<JsonObject> ReadLines(string file) =>
        File.ReadAllLines(file).Where(l => l.Length > 0).Select(l => JsonNode.Parse(l)!.AsObject()).ToList();

    [Fact]
    public void RunScope_WritesAllEvents_ToPerUserFile()
    {
        var project = NewProject();
        var admin = new RecordingAdminLog();
        var log = new RunLog(admin, userName: "jdoe");

        string runId;
        using (var run = log.Start("finish-hardware", project))
        {
            runId = run.RunId;
            run.Input(@"C:\p\arch.pdf");
            run.Output(new WriteResult(@"C:\p\out.xlsx", @"C:\p\Archive\out (archived 2026-12-17 1405).xlsx"));
            run.Gate("review", "approved");
            run.Warning("2 rows flagged");
            run.Usage("claude-x", 1000, 200, 0.05m);
            run.Usage("claude-x", 500, 100, 0.02m);
            run.Complete();
        }

        var file = Path.Combine(project.PathOf(FolderStandard.ToolboxData), "runs", "jdoe.jsonl");
        var lines = ReadLines(file);
        Assert.Equal(["start", "input", "output", "gate", "warning", "usage", "usage", "complete"],
            lines.Select(l => (string)l["event"]!).ToArray());
        Assert.All(lines, l => Assert.Equal(runId, (string)l["run"]!));
        Assert.Equal("jdoe", (string)lines[0]["user"]!);
        Assert.Equal("Proj", (string)lines[0]["project"]!);
        Assert.EndsWith("(archived 2026-12-17 1405).xlsx", (string)lines[2]["archivedTo"]!);
        var end = lines[^1];
        Assert.Equal(1500, (long)end["inputTokens"]!);
        Assert.Equal(0.07m, (decimal)end["costUsd"]!);
        Assert.Equal(1, (int)end["archived"]!);
        Assert.NotNull(end["durationSec"]);

        var rec = Assert.Single(admin.Records);
        Assert.Equal("run.complete", rec.Action);
        Assert.Equal("Proj", rec.Project);
    }

    [Fact]
    public void RunScope_DisposeWithoutComplete_LogsFail_Once()
    {
        var project = NewProject();
        var log = new RunLog(null, "u1");
        using (var run = log.Start("t", project)) run.Fail(new InvalidOperationException("boom"));
        using (log.Start("t", project)) { }

        var lines = ReadLines(Path.Combine(project.PathOf(FolderStandard.ToolboxData), "runs", "u1.jsonl"));
        var fails = lines.Where(l => (string)l["event"]! == "fail").ToList();
        Assert.Equal(2, fails.Count);
        Assert.Contains("boom", (string)fails[0]["error"]!);
        Assert.Equal(4, lines.Count); // start, fail, start, fail
    }

    [Fact]
    public void RunLog_AppendsAcrossRuns()
    {
        var project = NewProject();
        var log = new RunLog(null, "u2");
        using (var r = log.Start("a", project)) r.Complete();
        using (var r = log.Start("b", project)) r.Complete();
        Assert.Equal(4, ReadLines(Path.Combine(project.PathOf(FolderStandard.ToolboxData), "runs", "u2.jsonl")).Count);
    }

    [Fact]
    public void AdminLog_NoCompanyFolder_IsSilentNoOp()
    {
        var log = new AdminLog(() => null, "u");
        log.Record("settings.changed", null, "x"); // no throw, nothing written
        var missing = new AdminLog(() => _dir.Combine("not-there"), "u");
        missing.Record("x");
        Assert.False(Directory.Exists(_dir.Combine("not-there")));
    }

    [Fact]
    public void AdminLog_WritesToCompanyFolder()
    {
        var company = Directory.CreateDirectory(_dir.Combine("Company")).FullName;
        var log = new AdminLog(() => company, "jdoe");
        log.Record("key.set", "WACC", "personal");

        var line = Assert.Single(ReadLines(Path.Combine(company, "Toolbox Admin", "logs", "jdoe.jsonl")));
        Assert.Equal("key.set", (string)line["action"]!);
        Assert.Equal("WACC", (string)line["project"]!);
        Assert.NotNull(line["appVersion"]);
    }

    private sealed class RecordingAdminLog : IAdminLog
    {
        public List<(string Action, string? Project, string? Detail)> Records { get; } = [];
        public void Record(string action, string? project = null, string? detail = null) => Records.Add((action, project, detail));
    }
}

using System.Text;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Documents.Cad;
using Toolbox.Documents.Excel;
using Toolbox.Documents.Pdf;
using Toolbox.Tools;
using Toolbox.Tools.Materials;
using Xunit.Abstractions;

namespace Toolbox.Tests.Materials;

/// <summary>Runs only when TOOLBOX_W4P1_RUN=1 (copies ~25 MB of the WACC fixture into _out\w4p1).</summary>
public sealed class W4P1RunFactAttribute : FactAttribute
{
    public W4P1RunFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("TOOLBOX_W4P1_RUN") != "1") Skip = "Set TOOLBOX_W4P1_RUN=1 to run the pipeline on a WACC copy.";
        else if (!File.Exists(FinishHardwarePackageTests.TakeoffPdf)) Skip = "WACC fixture not found.";
    }
}

/// <summary>
/// The whole Finish &amp; Hardware Package on a COPY of WACC in C:\dev\Toolbox-fixtures\_out\w4p1\project, with canned
/// Claude answers and a host that approves everything. CAD runs through the real Core Console when TOOLBOX_CAD_SPIKE=1
/// and AutoCAD is installed. Writes a report to _out\w4p1\report.txt. The fixture stays read-only.
/// </summary>
public sealed class WaccPipelineRunTests(ITestOutputHelper output)
{
    private const string OutRoot = @"C:\dev\Toolbox-fixtures\_out\w4p1";

    [W4P1RunFact]
    public async Task Pipeline_on_a_WACC_copy()
    {
        var root = Path.Combine(OutRoot, "project");
        if (Directory.Exists(root)) Directory.Delete(root, true); // test output folder only
        var fx = FinishHardwarePackageTests.Fixture;
        CopyFile(FinishHardwarePackageTests.TakeoffPdf, root, fx);
        CopyFile(FinishHardwarePackageTests.Narrative, root, fx);
        CopyTree(Path.Combine(fx, @"Drafting\1 Shop CAD Files\_Assets"), Path.Combine(root, @"Drafting\1 Shop CAD Files\_Assets"), ["Cut Sheets"]);

        bool useCad = Environment.GetEnvironmentVariable("TOOLBOX_CAD_SPIKE") == "1" && AutoCadLocator.FindCoreConsole() is not null;
        ICadRunner cad = useCad ? new CoreConsoleRunner() : new NoCadRunner();
        var workspace = new Workspace(Path.Combine(OutRoot, "work"));
        var takeoff = Path.Combine(root, Path.GetRelativePath(fx, FinishHardwarePackageTests.TakeoffPdf));
        var narrative = Path.Combine(root, Path.GetRelativePath(fx, FinishHardwarePackageTests.Narrative));
        var run = FinishHardwarePackageTests.NewRun(root, cad, new SafeFileWriter(), new Dictionary<string, string>
        {
            [FinishHardwarePackageTool.InputPdf] = takeoff,
            [FinishHardwarePackageTool.InputNarrative] = narrative,
        }, new FakeCutSheets(), "w4p1");
        var ctx = new ToolRunContext
        {
            Project = run.Ctx.Project, Inputs = run.Ctx.Inputs, Host = run.Host, Log = run.Log, Writer = run.Ctx.Writer,
            WorkFolder = workspace.NewRunFolder("w4p1"),
        };

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var outcome = await run.Tool.RunAsync(ctx);
        var report = new StringBuilder();
        report.AppendLine($"Finish & Hardware Package on {root}  ({sw.Elapsed.TotalSeconds:0.0}s, CAD: {(useCad ? "Core Console" : "not available")})");
        report.AppendLine($"Outcome: {(outcome.Ok ? "OK" : "FAILED")}: {outcome.Summary}");
        report.AppendLine("Progress:");
        foreach (var p in run.Host.Progresses) report.AppendLine("  " + p);
        report.AppendLine("Questions asked:");
        foreach (var q in run.Host.Questions) report.AppendLine($"  {q.Text} -> {q.Options.FirstOrDefault()}");
        report.AppendLine("Sheet gate:");
        foreach (var r in run.Host.Reviews[0].Tables[0].Rows) report.AppendLine($"  p{r["Page"]} {r["Sheet"]} use={r["Use"]} {r["Title"]}");
        report.AppendLine("Outputs:");
        foreach (var o in outcome.Outputs) report.AppendLine($"  {Path.GetRelativePath(root, o.TargetPath)}" + (o.ArchivedTo is null ? "" : $"  (archived old -> {Path.GetRelativePath(root, o.ArchivedTo)})"));
        report.AppendLine("Workbook rows:");
        var wb = Path.Combine(root, @"Drafting\6 Materials & Hardware", "project Millwork Materials.xlsx");
        foreach (var r in MaterialsWorkbookReader.Read(new ExcelService(), wb))
            report.AppendLine($"  {r.Kind,-8} {r.Tag,-8} {r.Um,-4} {r.Desc}");
        report.AppendLine("Log:");
        foreach (var e in run.Log.Events) report.AppendLine("  " + e);
        output.WriteLine(report.ToString());
        Directory.CreateDirectory(OutRoot);
        await File.WriteAllTextAsync(Path.Combine(OutRoot, "report.txt"), report.ToString());

        Assert.True(outcome.Ok, outcome.Summary);
        Assert.True(File.Exists(wb));
        if (useCad)
        {
            var fin = SchedulePopulator.EntryFiles(Path.Combine(root, @"Drafting\1 Shop CAD Files\_Assets\Finishes"));
            Assert.Contains(fin, f => Path.GetFileName(f).StartsWith("LQ-1000 FORMICA 7966-90"));
        }
    }

    private static void CopyFile(string file, string root, string fixture)
    {
        var dst = Path.Combine(root, Path.GetRelativePath(fixture, file));
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        File.Copy(file, dst);
    }

    private static void CopyTree(string from, string to, string[] skipTopFolders)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.EnumerateFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
        foreach (var d in Directory.EnumerateDirectories(from))
        {
            if (skipTopFolders.Contains(Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)) continue;
            CopyTree(d, Path.Combine(to, Path.GetFileName(d)), []);
        }
    }
}

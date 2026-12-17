using System.Text;
using Toolbox.Core;
using Toolbox.Documents.Excel;
using Toolbox.Documents.Pdf;
using Toolbox.Tools;
using Toolbox.Tools.Narrative;
using Toolbox.Tools.WoPackages;
using Xunit.Abstractions;

namespace Toolbox.Tests.WoPackages;

/// <summary>
/// Regression runs on the WACC fixture (read-only). Outputs go to C:\dev\Toolbox-fixtures\_out\w3p1.
/// Pass trivially when the fixtures are missing.
/// </summary>
[Trait("Category", "Slow")]
public class WaccWoPackageTests(ITestOutputHelper output)
{
    private const string Root = @"C:\dev\Toolbox-fixtures\WACC";
    private const string Narrative = Root + @"\Drafting\8 Narratives\Waldorf Astoria Narrative.xlsx";
    private const string PdfsDir = Root + @"\Drafting\0 Architecturals\PDFs";
    private const string Asi003 = PdfsDir + @"\Drawings\2026.10.09_-_WACC_ASI-003_DRAWINGS.pdf";
    private const string ArchAsi002 = PdfsDir + @"\WACC ASI #2 ,_01 Construction Plans\WACC - Arch - ASI 002.pdf";
    private const string Out = @"C:\dev\Toolbox-fixtures\_out\w3p1";

    private static async Task<(NarrativeReadResult Narr, SheetIndex Index, List<WoPlan> Plans)> PlanAll(string set)
    {
        var narr = new NarrativeReader(new ExcelService()).Read(Narrative);
        using var doc = new PdfService().Open(set);
        var index = await SheetIndex.BuildAsync(doc);
        var plans = narr.WorkOrders.Select(w => WoPlanner.Plan(w, index)).ToList();
        var narrNos = narr.WorkOrders.Select(w => w.DwgNo).ToHashSet();
        plans.AddRange(narr.BuilderList.Where(b => !narrNos.Contains(b.DwgNo)).Select(b => WoPlanner.PlanFromDescription(b, index)));
        return (narr, index, plans);
    }

    private string Report(string set, List<WoPlan> plans)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"== {Path.GetFileName(set)}");
        int full = plans.Count(p => p.Unresolved.Count == 0 && p.Sheets.Count > 0);
        sb.AppendLine($"{full} of {plans.Count} WOs fully resolved; {plans.Sum(p => p.Unresolved.Count)} unresolved refs");
        foreach (var p in plans)
            sb.AppendLine($"{p.DwgNo,-5} {p.SheetListText,-40} {(p.Unresolved.Count > 0 ? "UNRESOLVED: " + string.Join("; ", p.Unresolved) : "")}");
        output.WriteLine(sb.ToString());
        return sb.ToString();
    }

    [Fact]
    public async Task Asi003_set_resolves_only_the_sheets_it_reissued()
    {
        if (!File.Exists(Narrative) || !File.Exists(Asi003)) return;
        var (_, index, plans) = await PlanAll(Asi003);
        Directory.CreateDirectory(Out);
        File.WriteAllText(Path.Combine(Out, "resolution-ASI-003.txt"), Report(Asi003, plans));

        Assert.Equal([26], index.Resolve("A714").Pages); // p27
        Assert.Equal([27], index.Resolve("A720").Pages); // p28
        Assert.Equal([14], index.Resolve("A-105").Pages); // p15
        Assert.False(index.Resolve("A730").Resolved);    // not reissued in ASI-003
        // ASI-003 is a partial set: most enlarged plans/elevations (A726-A762) are missing.
        Assert.True(plans.Count(p => p.Unresolved.Count > 0) >= 15);
    }

    [Fact]
    public async Task Arch_asi002_set_resolves_every_narrative_ref_and_level_floor_plans()
    {
        if (!File.Exists(Narrative) || !File.Exists(ArchAsi002)) return;
        var (_, index, plans) = await PlanAll(ArchAsi002);
        Directory.CreateDirectory(Out);
        File.WriteAllText(Path.Combine(Out, "resolution-Arch-ASI-002.txt"), Report(ArchAsi002, plans));

        var narrPlans = plans.Where(p => !p.FromBuilderOnly).ToList();
        Assert.Equal(22, narrPlans.Count);
        Assert.All(narrPlans, p => Assert.Empty(p.Unresolved));
        var a04 = narrPlans.Single(p => p.DwgNo == "A-04");
        Assert.Equal(["A710", "A730", "A757", "A760"], a04.Sheets.Select(s => s.Sheet));
        Assert.Equal([77, 91, 114, 117], a04.Sheets.Select(s => s.SourcePage));

        // Builder-only floor plan WOs: "Level n FP" -> A10n, found from the title block.
        var f = plans.Where(p => p.FromBuilderOnly).ToDictionary(p => p.DwgNo, p => p.SheetListText);
        Assert.Equal("A101", f["F-01"]);
        Assert.Equal("A102", f["F-02"]);
        Assert.Equal("A105", f["F-05"]);
    }

    /// <summary>End to end on a copy of the project (narrative + one arch set) with a host that approves everything.</summary>
    [Fact]
    public async Task End_to_end_on_a_copy_of_wacc()
    {
        if (!File.Exists(Narrative) || !File.Exists(ArchAsi002)) return;
        var root = Path.Combine(Out, "project", "Waldorf Astoria Cherry Creek");
        var project = new ProjectContext(root);
        Directory.CreateDirectory(Path.Combine(root, "Drafting"));
        project.EnsureStandardFolders();
        var narr = CopyIfChanged(Narrative, Path.Combine(project.PathOf(FolderStandard.Narratives), Path.GetFileName(Narrative)));
        var arch = CopyIfChanged(ArchAsi002, Path.Combine(project.PathOf(FolderStandard.ArchPdfs), Path.GetFileName(ArchAsi002)));

        var host = new FakeHost();
        var log = new FakeScope();
        var work = Path.Combine(Path.GetTempPath(), "w3p1-work", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var ctx = new ToolRunContext
        {
            Project = project,
            Inputs = new Dictionary<string, string> { [WoPackageBuilderTool.InputNarrative] = narr, [WoPackageBuilderTool.InputArch] = arch },
            Host = host, Log = log, Writer = new SafeFileWriter(), WorkFolder = work,
        };
        var outcome = await new WoPackageBuilderTool().RunAsync(ctx);
        output.WriteLine(outcome.Summary);
        Assert.True(outcome.Ok, outcome.Summary);
        Assert.Equal(27, outcome.Outputs.Count); // A-01..A-22 + F-01..F-05
        Assert.Contains("27 fully resolved", outcome.Summary);

        var a04 = outcome.Outputs.Single(o => Path.GetFileName(o.TargetPath) == "A-04 - Concierge - G100.pdf").TargetPath;
        using (var doc = new PdfService().Open(a04))
        {
            Assert.Equal(5, doc.PageCount);
            Assert.Equal(["A710", "A730", "A757", "A760"], Enumerable.Range(1, 4).Select(i => doc.SheetNumber(i)));
            var png = await doc.RenderPngAsync(0, 1275);
            File.WriteAllBytes(Path.Combine(Out, "wacc-A-04-cover.png"), png);
        }
        var a21 = outcome.Outputs.Single(o => o.TargetPath.Contains("A-21 - ")).TargetPath;
        Assert.Equal("A-21 - Women's G502 and Men's G503 Rest Rooms.pdf", Path.GetFileName(a21));
        try { Directory.Delete(work, true); } catch (IOException) { }
    }

    private static string CopyIfChanged(string src, string dest)
    {
        var fi = new FileInfo(dest);
        if (!fi.Exists || fi.Length != new FileInfo(src).Length) File.Copy(src, dest, overwrite: true);
        return dest;
    }
}

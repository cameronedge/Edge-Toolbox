using ClosedXML.Excel;
using Toolbox.Core;
using Toolbox.Documents.Pdf;
using Toolbox.Tools;
using Toolbox.Tools.Narrative;
using Toolbox.Tools.WoPackages;
using static Toolbox.Tests.Pdf.TestPdf;

namespace Toolbox.Tests.WoPackages;

/// <summary>Approves every gate; records what it was shown; optionally edits the review table.</summary>
internal sealed class FakeHost(string answer = WoPackageBuilderTool.AnswerBuild, Action<ReviewTable>? edit = null, bool approve = true) : IToolHost
{
    public List<string> Messages { get; } = [];
    public List<Question> Questions { get; } = [];
    public List<ReviewTable> Reviewed { get; } = [];
    public void Progress(string message, double? fraction = null) { lock (Messages) Messages.Add(message); }
    public Task<string> AskAsync(Question question, CancellationToken ct = default) { Questions.Add(question); return Task.FromResult(answer); }
    public Task<ReviewResult> ReviewAsync(string gate, IReadOnlyList<ReviewTable> tables, CancellationToken ct = default)
    {
        Reviewed.AddRange(tables);
        foreach (var t in tables) edit?.Invoke(t);
        return Task.FromResult(new ReviewResult(approve, tables));
    }
    public Task<bool> ConfirmAsync(string message, CancellationToken ct = default) => Task.FromResult(true);
}

internal sealed class FakeScope : IRunScope
{
    public string RunId => "test";
    public List<string> Entries { get; } = [];
    public void Input(string path) => Entries.Add("in " + path);
    public void Output(WriteResult result) => Entries.Add("out " + result.TargetPath);
    public void Gate(string gate, string decision) => Entries.Add($"gate {gate}={decision}");
    public void Warning(string message) => Entries.Add("warn " + message);
    public void Usage(string model, long inputTokens, long outputTokens, decimal costUsd) { }
    public void Complete() => Entries.Add("complete");
    public void Fail(Exception ex) => Entries.Add("fail " + ex.Message);
    public void Dispose() { }
}

public class WoCoverPageTests
{
    private static NarrativeLine Line(int i, string desc) =>
        new(10 + i, "A-04", null, desc, i % 7 == 0 ? $"Section {i / 7}" : null, "A710", "1/A730", [], [], [],
            "Edge", i % 2 == 0 ? "Edge" : "Others", "G100", "WD-1000 Wall Paneling", "SF", (770 + i).ToString());

    private static WoPlan Plan(int lines)
    {
        var wo = new WorkOrder("A-04", "Concierge - G100", "Lobby - East", 9, [], Enumerable.Range(0, lines).Select(i => Line(i, $"WD-1000 Plain Sawn Heart Pine paneling, line {i}, with a long description that wraps")).ToList());
        var p = new WoPlan { DwgNo = "A-04", Description = "Concierge - G100", WorkOrder = wo };
        p.Sheets.Add(new PackageSheet("A710", 77, [], null));
        p.Sheets.Add(new PackageSheet("A730", 91, ["1", "2", "3", "4"], null));
        p.Unresolved.Add("1/A757 (sheet A757 is not in the set)");
        return p;
    }

    [Fact]
    public async Task Cover_shows_scope_quantities_sheets_and_unresolved()
    {
        var dir = TempDir();
        var path = Path.Combine(dir, "cover.pdf");
        int pages = WoCoverPage.Save(new WoCoverData("Waldorf Astoria Cherry Creek", new DateTime(2026, 12, 17), "set.pdf", Plan(3)), path);
        Assert.Equal(1, pages);
        using var doc = new PdfService().Open(path);
        var text = string.Join(" ", doc.Words(0).Select(w => w.Text));
        foreach (var s in new[] { "A-04", "Concierge", "Waldorf", "770", "771", "SF", "A710", "A730", "A757", "UNRESOLVED", "December" })
            Assert.Contains(s, text);
        Assert.DoesNotContain("$", text);
        // Sheet rows list their page in the package: cover is page 1, A710 is page 2.
        Assert.Matches(@"\b2 A710\b", text);
        var png = await doc.RenderPngAsync(0, 1275);
        Assert.Equal(1275, PngSize(png).W);
        File.WriteAllBytes(Path.Combine(OutDir(), "cover-sample.png"), png);
        File.Copy(path, Path.Combine(OutDir(), "cover-sample.pdf"), true);
    }

    [Fact]
    public void Long_scope_flows_onto_more_cover_pages_and_page_numbers_follow()
    {
        var dir = TempDir();
        var path = Path.Combine(dir, "cover.pdf");
        int pages = WoCoverPage.Save(new WoCoverData("P", DateTime.Today, "set.pdf", Plan(60)), path);
        Assert.True(pages >= 2);
        using var doc = new PdfService().Open(path);
        Assert.Equal(pages, doc.PageCount);
        var all = string.Join(" ", Enumerable.Range(0, pages).SelectMany(i => doc.Words(i)).Select(w => w.Text));
        Assert.Matches($@"\b{pages + 1} A710\b", all);
        Assert.Contains($"Cover {pages} of {pages}", string.Join(" ", doc.Words(pages - 1).Select(w => w.Text)).Replace("  ", " "));
    }

    internal static string OutDir()
    {
        var d = @"C:\dev\Toolbox-fixtures\_out\w3p1";
        if (!Directory.Exists(@"C:\dev\Toolbox-fixtures")) d = Path.Combine(Path.GetTempPath(), "w3p1");
        Directory.CreateDirectory(d);
        return d;
    }
}

public class WoPackageBuilderToolTests
{
    /// <summary>A tiny arch set: sheet number large in the lower right, a title above it.</summary>
    private static string ArchSet(string path, params (string Sheet, string Title)[] sheets) =>
        Create(path, sheets.Select(s => new PageSpec(1224, 792, Texts:
        [
            new(s.Title, 900, 110, 14),
            new(s.Sheet, 1050, 40, 40),
            new("GENERAL NOTES", 60, 700, 10),
        ])).ToArray());

    private static string Narrative(string path)
    {
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet(NarrativeReader.NarrativeSheet);
        ws.Cell("F6").Value = "Floor Plan Page";
        ws.Cell("G6").Value = "Elevation, Detail, Section Plan";
        ws.Cell("H6").Value = "Furnished";
        ws.Cell("I6").Value = "Installed";
        ws.Cell("J6").Value = "Total All Bldgs";
        ws.Cell("K6").Value = "Area";
        ws.Cell("L6").Value = "Edge Scope Codes";
        ws.Cell("M6").Value = "EDGE -UNIT OF MEASURE";
        ws.Cell("N6").Value = "TOTAL UNIT COUNT";
        ws.Cell("A13").Value = "Dwg No";
        void Row(int r, string a, string c, string f = "", string g = "", string qty = "", string j = "")
        {
            ws.Cell(r, 1).Value = a; ws.Cell(r, 3).Value = c; ws.Cell(r, 6).Value = f; ws.Cell(r, 7).Value = g;
            if (f.Length + g.Length + qty.Length > 0)
            {
                ws.Cell(r, 8).Value = "Edge"; ws.Cell(r, 9).Value = "Edge"; ws.Cell(r, 11).Value = "G100";
                ws.Cell(r, 12).Value = "WD-1000 Wall Paneling"; ws.Cell(r, 13).Value = "SF"; ws.Cell(r, 14).Value = qty;
            }
            if (j.Length > 0) ws.Cell(r, 10).Value = j;
        }
        Row(14, "A-04", "Concierge - G100");
        Row(15, "A-04", "Paneling", "A7.10", "1-2/A730", "770", j: "$12,345.00");
        Row(16, "A-04", "Desk", "A710", "4/A760", "1", j: "$99,999.00");
        Row(17, "A-05", "Front Desk");
        Row(18, "A-05", "Desk top", "A710", "2/A999\n4/A760", "12");
        var b = wb.AddWorksheet(NarrativeReader.BuilderSheet);
        b.Cell("A1").Value = "Dwg No"; b.Cell("B1").Value = "Description";
        b.Cell("A2").Value = "F-01"; b.Cell("B2").Value = "Level 1 FP";
        b.Cell("A3").Value = "F-02"; b.Cell("B3").Value = "Level 2 FP";
        b.Cell("A4").Value = "A-04"; b.Cell("B4").Value = "Concierge - G100";
        b.Cell("A5").Value = "A-05"; b.Cell("B5").Value = "Front Desk";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        wb.SaveAs(path);
        return path;
    }

    private static (ToolRunContext Ctx, FakeHost Host, FakeScope Log, string Root) Setup(FakeHost host)
    {
        var root = Path.Combine(TempDir(), "Test Project");
        var project = new ProjectContext(root);
        project.EnsureStandardFolders();
        var narr = Narrative(Path.Combine(project.PathOf(FolderStandard.Narratives), "Test Narrative.xlsx"));
        var arch = ArchSet(Path.Combine(project.PathOf(FolderStandard.ArchPdfs), "SET.pdf"),
            ("A101", "FLOOR PLAN - LEVEL 01"), ("A700", "FINISH SCHEDULE"), ("A7.10", "ENLARGED LOBBY PLAN"),
            ("A730", "CONCIERGE ELEVATIONS"), ("A760", "MILLWORK DETAILS"));
        var log = new FakeScope();
        var work = Path.Combine(TempDir(), "work");
        Directory.CreateDirectory(work);
        var ctx = new ToolRunContext
        {
            Project = project,
            Inputs = new Dictionary<string, string> { [WoPackageBuilderTool.InputNarrative] = narr, [WoPackageBuilderTool.InputArch] = arch },
            Host = host, Log = log, Writer = new SafeFileWriter(), WorkFolder = work,
        };
        return (ctx, host, log, root);
    }

    [Fact]
    public async Task Builds_one_package_per_wo_with_cover_and_only_referenced_pages()
    {
        var (ctx, host, log, _) = Setup(new FakeHost());
        var outcome = await new WoPackageBuilderTool().RunAsync(ctx);
        Assert.True(outcome.Ok, outcome.Summary);

        // Builder-only WOs were asked about once; F-01 found its floor plan by title, F-02 has none.
        var q = Assert.Single(host.Questions);
        Assert.Contains("F-01", q.Text);
        var table = Assert.Single(host.Reviewed);
        Assert.Equal(["F-01", "F-02", "A-04", "A-05"], table.Rows.Select(r => r["WO"]));
        Assert.Equal("A101", table.Rows[0][WoPlanner.ColSheets]);
        Assert.Equal("N", table.Rows[1][WoPlanner.ColInclude]);
        Assert.Equal("A710, A730, A760", table.Rows[2][WoPlanner.ColSheets]);
        Assert.Contains("A999", table.Rows[3][WoPlanner.ColUnresolved]);
        Assert.True(table.Flags.ContainsKey(3)); // A-05 unresolved
        Assert.True(table.Flags.ContainsKey(1)); // F-02 builder-only, no sheet

        Assert.Equal(3, outcome.Outputs.Count);
        var folder = ctx.Project.PathOf(FolderStandard.WoPackages);
        var a04 = Path.Combine(folder, "A-04 - Concierge - G100.pdf");
        Assert.Contains(outcome.Outputs, o => o.TargetPath == a04);
        using (var doc = new PdfService().Open(a04))
        {
            Assert.Equal(4, doc.PageCount); // cover + A710, A730, A760
            Assert.Equal(["A710", "A730", "A760"], Enumerable.Range(1, 3).Select(i => SheetKey.Normalize(doc.SheetNumber(i))));
            var cover = string.Join(" ", doc.Words(0).Select(w => w.Text));
            Assert.Contains("770", cover);
            Assert.DoesNotContain("12,345", cover); // column J (pricing) never reaches the cover
            Assert.DoesNotContain("$", cover);
        }
        Assert.True(outcome.Summary.Contains("1 with unresolved"), outcome.Summary);
        Assert.Contains(log.Entries, e => e.StartsWith("gate wo-pages=approved"));
        Assert.DoesNotContain(log.Entries, e => e.Contains("770")); // no document text in the log
    }

    [Fact]
    public async Task Edited_sheet_list_and_exclusions_are_honoured_and_rerun_archives()
    {
        var host = new FakeHost(WoPackageBuilderTool.AnswerSkip, t =>
        {
            t.Rows.Single(r => r["WO"] == "A-04")[WoPlanner.ColSheets] = "A730, p2";   // reorder + add by page number
            t.Rows.Single(r => r["WO"] == "A-05")[WoPlanner.ColInclude] = "N";
        });
        var (ctx, _, _, _) = Setup(host);
        var outcome = await new WoPackageBuilderTool().RunAsync(ctx);
        Assert.True(outcome.Ok, outcome.Summary);
        var o = Assert.Single(outcome.Outputs);
        using (var doc = new PdfService().Open(o.TargetPath))
            Assert.Equal(["A730", "A700"], Enumerable.Range(1, 2).Select(i => SheetKey.Normalize(doc.SheetNumber(i))));
        Assert.Null(o.ArchivedTo);

        var again = await new WoPackageBuilderTool().RunAsync(ctx);
        Assert.NotNull(Assert.Single(again.Outputs).ArchivedTo);
    }

    [Fact]
    public async Task Cancelled_review_writes_nothing()
    {
        var (ctx, _, _, _) = Setup(new FakeHost(approve: false));
        var outcome = await new WoPackageBuilderTool().RunAsync(ctx);
        Assert.False(outcome.Ok);
        Assert.Empty(Directory.EnumerateFiles(ctx.Project.PathOf(FolderStandard.WoPackages)));
    }
}

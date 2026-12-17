using System.IO;
using Toolbox.App.Services;
using Toolbox.Core;
using Toolbox.Tools;

namespace Toolbox.Tests.Shell;

/// <summary>Read-only tests against the WACC fixture (skipped when the fixture isn't on this PC).</summary>
public class InputLocatorTests
{
    private const string Wacc = @"C:\dev\Toolbox-fixtures\WACC";

    private static bool HaveFixture => Directory.Exists(Path.Combine(Wacc, "Drafting"));

    [Fact]
    public void Finds_largest_pdf_under_arch_pdfs_recursively()
    {
        if (!HaveFixture) return;
        var spec = new InputSpec("arch", "Arch set", [".pdf"], FolderStandard.ArchPdfs, "*.pdf");

        var r = InputLocator.Locate(Wacc, spec);

        var folder = Path.Combine(Wacc, FolderStandard.RelativePaths[FolderStandard.ArchPdfs]);
        var expected = Directory.EnumerateFiles(folder, "*.pdf", SearchOption.AllDirectories)
            .Where(p => !p.Contains(@"\Archive\", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => new FileInfo(p).Length).First();
        Assert.Equal(LocateStatus.Found, r.Status);
        Assert.Equal(expected, r.Path);
        Assert.True(r.CandidateCount > 1);
        // It is deeper than the top level (recursive search).
        Assert.NotEqual(folder, Path.GetDirectoryName(r.Path));
    }

    [Fact]
    public void Name_pattern_narrows_the_search()
    {
        if (!HaveFixture) return;
        var spec = new InputSpec("takeoff", "Takeoff", [".pdf"], FolderStandard.ArchPdfs, "*Takeoff*.pdf");
        var r = InputLocator.Locate(Wacc, spec);
        Assert.Equal(LocateStatus.Found, r.Status);
        Assert.Contains("Takeoff", Path.GetFileName(r.Path!), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Finds_the_narrative_workbook()
    {
        if (!HaveFixture) return;
        var spec = new InputSpec("narrative", "Narrative", [".xlsx", ".xlsm"], FolderStandard.Narratives, "*Narrative*.xls*");
        var r = InputLocator.Locate(Wacc, spec);
        Assert.Equal(LocateStatus.Found, r.Status);
        Assert.EndsWith("Narrative.xlsx", r.Path);
    }

    [Fact]
    public void Ambiguous_when_not_picking_largest()
    {
        if (!HaveFixture) return;
        var spec = new InputSpec("arch", "Arch set", [".pdf"], FolderStandard.ArchPdfs, "*.pdf", PickLargestOrNewest: false);
        var r = InputLocator.Locate(Wacc, spec);
        Assert.Equal(LocateStatus.Ambiguous, r.Status);
        Assert.Null(r.Path);
    }

    [Fact]
    public void Extension_filter_applies_after_pattern()
    {
        if (!HaveFixture) return;
        var spec = new InputSpec("x", "X", [".nope"], FolderStandard.ArchPdfs, "*");
        Assert.Equal(LocateStatus.NotFound, InputLocator.Locate(Wacc, spec).Status);
    }

    [Fact]
    public void Missing_folder_and_no_rule_are_reported()
    {
        var tmp = Directory.CreateTempSubdirectory("tbx-loc-");
        try
        {
            var missing = InputLocator.Locate(tmp.FullName,
                new InputSpec("a", "A", [".pdf"], FolderStandard.ArchPdfs, "*.pdf"));
            Assert.Equal(LocateStatus.FolderMissing, missing.Status);
            var noRule = InputLocator.Locate(tmp.FullName, new InputSpec("b", "B", [".pdf"], null, null));
            Assert.Equal(LocateStatus.NoRule, noRule.Status);
        }
        finally { tmp.Delete(true); }
    }

    [Fact]
    public void Skips_archive_folders_and_picks_largest()
    {
        var tmp = Directory.CreateTempSubdirectory("tbx-loc-");
        try
        {
            var pdfs = Path.Combine(tmp.FullName, FolderStandard.RelativePaths[FolderStandard.ArchPdfs]);
            Directory.CreateDirectory(Path.Combine(pdfs, "Archive"));
            Directory.CreateDirectory(Path.Combine(pdfs, "Drawings"));
            File.WriteAllBytes(Path.Combine(pdfs, "Archive", "huge.pdf"), new byte[5000]);
            File.WriteAllBytes(Path.Combine(pdfs, "Drawings", "set.PDF"), new byte[2000]);
            File.WriteAllBytes(Path.Combine(pdfs, "small.pdf"), new byte[100]);

            var r = InputLocator.Locate(tmp.FullName, new InputSpec("a", "A", [".pdf"], FolderStandard.ArchPdfs, "*.pdf"));

            Assert.Equal(LocateStatus.Found, r.Status);
            Assert.Equal("set.PDF", Path.GetFileName(r.Path));
            Assert.Equal(2, r.CandidateCount);
        }
        finally { tmp.Delete(true); }
    }

    [Fact]
    public void Project_root_is_the_folder_containing_Drafting()
    {
        if (!HaveFixture) return;
        Assert.Equal(Wacc, InputLocator.FindProjectRoot(Wacc));
        Assert.Equal(Wacc, InputLocator.FindProjectRoot(Path.Combine(Wacc, "Drafting", "8 Narratives")));
        Assert.Null(InputLocator.FindProjectRoot(Path.GetPathRoot(Path.GetTempPath())!));
    }
}

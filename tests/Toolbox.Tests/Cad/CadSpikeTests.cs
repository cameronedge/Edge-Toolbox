using System.Diagnostics;
using System.Text;
using Toolbox.Core;
using Toolbox.Documents.Cad;
using Xunit.Abstractions;

namespace Toolbox.Tests.Cad;

/// <summary>Runs only when TOOLBOX_CAD_SPIKE=1 and full AutoCAD is installed (it takes ~1 minute).</summary>
public sealed class CadSpikeFactAttribute : FactAttribute
{
    public CadSpikeFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("TOOLBOX_CAD_SPIKE") != "1")
            Skip = "Set TOOLBOX_CAD_SPIKE=1 to run the AutoCAD Core Console spike.";
        else if (AutoCadLocator.FindCoreConsole() is null)
            Skip = "Full AutoCAD (accoreconsole.exe) not installed.";
    }
}

/// <summary>
/// P0 CAD spike: on a COPY of the WACC _Assets (C:\dev\Toolbox-fixtures\_out\w2\cad\_Assets), write 3 finish +
/// 3 hardware entry DWGs, commit them with SafeFileWriter, XREF all entries into the copied schedules, commit the
/// schedules, then verify with a second Core Console run (XREF list + attributes). The fixture stays read-only.
/// </summary>
public sealed class CadSpikeTests(ITestOutputHelper output)
{
    private const string FixtureAssets = @"C:\dev\Toolbox-fixtures\WACC\Drafting\1 Shop CAD Files\_Assets";
    private const string OutRoot = @"C:\dev\Toolbox-fixtures\_out\w2\cad";

    private static readonly ScheduleEntryRow[] Finishes =
    [
        new("MT-1000", "BLACKENED STEEL - SATIN"),                                        // replaces an existing entry (archive)
        new("WD-1006", "RIFT CUT WHITE OAK - NATURAL CLEAR TMAS - 1/2\" REVEAL, 90° EDGE"), // new; " / , and a non-ASCII char
        new("PL-1000", "WILSONART 4796-60 PEWTER BRUSH LAMINATE (VE-03)"),                  // new
    ];

    private static readonly ScheduleEntryRow[] Hardware =
    [
        new("HW-01", "BERENSON 6131-2SC-P WIRE PULL - 96MM CTC - SATIN CHROME", "EA"),   // replaces an existing entry
        new("HW-2A", "BLUM 71B3550 CLIP TOP BLUMOTION HINGE - 110° - NICKEL", "EA"),      // new, sorts between HW-02 and HW-03
        new("HW-40", "HAFELE 422.15.300 CONCEALED SHELF SUPPORT", "PR", "M-123456"),     // new, with MAT'L #
    ];

    [CadSpikeFact]
    public async Task Spike_WriteEntries_PopulateSchedules_Verify()
    {
        var report = new StringBuilder();
        void Say(string s) { output.WriteLine(s); report.AppendLine(s); }
        var total = Stopwatch.StartNew();

        // 1. fresh copy of _Assets (without the 26 MB Cut Sheets folder)
        var assets = Path.Combine(OutRoot, "_Assets");
        if (Directory.Exists(assets)) Directory.Delete(assets, true); // test output folder only
        CopyTree(FixtureAssets, assets, skipTopFolders: ["Cut Sheets"]);
        var finishDir = Path.Combine(assets, "Finishes");
        var hardwareDir = Path.Combine(assets, "Hardware");
        var finishBefore = SchedulePopulator.EntryFiles(finishDir).Count;
        var hardwareBefore = SchedulePopulator.EntryFiles(hardwareDir).Count;
        Say($"Copied _Assets: {finishBefore} finish + {hardwareBefore} hardware entries.");

        var runner = new CoreConsoleRunner();
        var workspace = new Workspace(Path.Combine(OutRoot, "..", "work"));
        var writer = new SafeFileWriter();
        Say($"Core Console: {runner.ExecutablePath}");

        // 2. entry DWGs into the work folder, then commit through SafeFileWriter
        var entryWriter = new ScheduleEntryWriter(runner);
        var committedEntries = new List<WriteResult>();
        foreach (var (kind, rows, dir) in new[] { (ScheduleKind.Finish, Finishes, finishDir), (ScheduleKind.Hardware, Hardware, hardwareDir) })
        {
            var run = workspace.NewRunFolder("spike-entries-" + kind);
            var template = Path.Combine(dir, kind == ScheduleKind.Finish ? "_Template Finish Schedule Entry.dwg" : "_Template Hardware Schedule Entry.dwg");
            var batch = await entryWriter.WriteAsync(kind, rows, template, run);
            Say($"{kind} entries: {batch.Files.Count(f => f.Ok)}/{batch.Files.Count} written in {batch.Elapsed.TotalSeconds:0.0}s (work: {run})");
            foreach (var f in batch.Files) Say($"   {(f.Ok ? "OK  " : "MISS")} {f.FileName}");
            Assert.True(batch.AllOk, "Entry DWGs missing; log:\n" + batch.Log);
            foreach (var f in batch.Files)
            {
                var r = await writer.CommitAsync(f.WorkPath, Path.Combine(dir, f.FileName));
                committedEntries.Add(r);
                if (r.ArchivedTo is not null) Say($"   archived old: {Path.GetFileName(r.ArchivedTo)}");
            }
        }
        Assert.Equal(2, committedEntries.Count(r => r.ArchivedTo is not null));

        // 3. populate both schedules (work copy), commit, verify
        var populator = new SchedulePopulator(runner);
        foreach (var (kind, dir, before) in new[] { (ScheduleKind.Finish, finishDir, finishBefore + 2), (ScheduleKind.Hardware, hardwareDir, hardwareBefore + 2) })
        {
            var run = workspace.NewRunFolder("spike-populate-" + kind);
            var res = await populator.PopulateAsync(kind, assets, run);
            Say($"{SchedulePopulator.ScheduleFileName(kind)}: detached {res.Detached}, attached {res.Rows.Count(r => r.Ok)}/{res.Rows.Count} in {res.Elapsed.TotalSeconds:0.0}s");
            foreach (var w in res.Warnings) Say("   warning: " + w);
            foreach (var r in res.Rows.Where(r => !r.Ok)) Say($"   FAIL row {r.Row}: {r.FileName}");
            Assert.Equal(before, res.Rows.Count);
            Assert.True(res.AllOk, "Populate failed; log:\n" + res.Log);

            var committed = await writer.CommitAsync(res.WorkSchedulePath, res.TargetSchedulePath);
            Say($"   committed; old schedule archived to {Path.GetFileName(committed.ArchivedTo)}");
            Assert.NotNull(committed.ArchivedTo);

            // verification: second Core Console run on the committed schedule (in the copy)
            var sw = Stopwatch.StartNew();
            var xrefs = await SchedulePopulator.ListXrefsAsync(runner, committed.TargetPath, workspace.NewRunFolder("spike-verify-" + kind));
            var folderName = ScheduleEntryWriter.FolderName(kind);
            var entryXrefs = xrefs.Where(x => x.Path.Contains(folderName + "\\", StringComparison.OrdinalIgnoreCase)).ToList();
            Say($"   verify ({sw.Elapsed.TotalSeconds:0.0}s): {entryXrefs.Count} entry XREFs, {entryXrefs.Count(x => x.Resolved)} resolved, " +
                $"relative: {entryXrefs.All(x => x.Path.StartsWith(@".\"))}; other XREFs: {xrefs.Count - entryXrefs.Count}");
            foreach (var x in entryXrefs.Take(3)) Say($"     {x.Name} -> {x.Path}");
            Assert.Equal(before, entryXrefs.Count);
            Assert.All(entryXrefs, x => Assert.True(x.Resolved, $"unresolved: {x.Name} {x.Path}"));
            Assert.All(entryXrefs, x => Assert.StartsWith(@".\" + folderName + @"\", x.Path, StringComparison.OrdinalIgnoreCase));
            Assert.Equal(entryXrefs.Count, entryXrefs.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }

        // 4. attributes of two new entries
        foreach (var (dir, row, kind) in new[] { (finishDir, Finishes[1], ScheduleKind.Finish), (hardwareDir, Hardware[2], ScheduleKind.Hardware) })
        {
            var name = entryWriter.FileNames([row])[0];
            var sw = Stopwatch.StartNew();
            var atts = await ScheduleEntryWriter.ReadAttributesAsync(runner, Path.Combine(dir, name), workspace.NewRunFolder("spike-atts"));
            Say($"Attributes of {name} ({sw.Elapsed.TotalSeconds:0.0}s): " + string.Join(" | ", atts.Select(a => $"{a.Key}={a.Value}")));
            var dict = atts.GroupBy(a => a.Key).ToDictionary(g => g.Key, g => g.First().Value);
            Assert.Equal(row.Tag, dict["TAG"]);
            Assert.StartsWith(row.Description[..20], dict["DESCRIPTION"]);
            if (kind == ScheduleKind.Hardware)
            {
                Assert.Equal("PR.", dict["U/M"]);
                Assert.Equal("M-123456", dict["M-CODE"]);
            }
        }

        // 5. re-run populate on the finish schedule: must detach the old set and not duplicate
        {
            var run = workspace.NewRunFolder("spike-repopulate");
            var res = await populator.PopulateAsync(ScheduleKind.Finish, assets, run);
            Say($"Re-run Finish Schedule: detached {res.Detached}, attached {res.Rows.Count(r => r.Ok)}/{res.Rows.Count} in {res.Elapsed.TotalSeconds:0.0}s");
            Assert.Equal(res.Rows.Count, res.Detached);
            Assert.True(res.AllOk);
            await writer.CommitAsync(res.WorkSchedulePath, res.TargetSchedulePath);
        }

        Say($"Total spike time: {total.Elapsed.TotalSeconds:0.0}s");
        Directory.CreateDirectory(OutRoot);
        await File.WriteAllTextAsync(Path.Combine(OutRoot, "spike-report.txt"), report.ToString());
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

using System.Text.Json.Nodes;
using Toolbox.App.Services;
using Toolbox.App.ViewModels;
using Toolbox.Core;
using Toolbox.Tests.Core;

namespace Toolbox.Tests.Shell;

/// <summary>Project files pane: linked inputs and outputs discovered from run logs, missing state, grouping, archive versions.</summary>
public class ProjectFilesTests
{
    private sealed class Project : IDisposable
    {
        public readonly TempDir Dir = new("pf");
        public readonly ProjectContext Ctx;
        public Project()
        {
            Directory.CreateDirectory(Dir.Combine("Drafting"));
            Ctx = new ProjectContext(Dir.Path);
        }
        public string In(string key, string name) => Path.Combine(Ctx.PathOf(key), name);
        public string Touch(string key, string name, string content = "x")
        {
            var p = In(key, name);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, content);
            return p;
        }
        public string RunsFolder => ProjectFileScanner.RunsFolder(Ctx);
        public void Line(string user, JsonObject o)
        {
            Directory.CreateDirectory(RunsFolder);
            File.AppendAllText(Path.Combine(RunsFolder, user + ".jsonl"), o.ToJsonString() + "\n");
        }
        public void Dispose() => Dir.Dispose();
    }

    private static JsonObject Ev(string ts, string run, string tool, string evt, string? path = null, string? archivedTo = null) => new()
    {
        ["ts"] = ts, ["run"] = run, ["tool"] = tool, ["event"] = evt, ["path"] = path, ["archivedTo"] = archivedTo,
    };

    [Fact]
    public void Discovers_inputs_from_old_and_new_run_logs_with_roles()
    {
        using var p = new Project();
        var arch = p.Touch(FolderStandard.ArchPdfs, "Golden Hotel Drawings.pdf");
        var narr = p.Touch(FolderStandard.Narratives, "Golden Hotel Narrative.xlsx");
        var shop = p.Touch(FolderStandard.ShopPdf, "Units.pdf");

        // An older log line: no role recorded (guessed from the folder).
        p.Line("alice", Ev("2026-12-01T09:00:00.000-07:00", "r1", "wo-setup", "start"));
        p.Line("alice", Ev("2026-12-01T09:00:01.000-07:00", "r1", "wo-setup", "input", narr));
        p.Line("alice", Ev("2026-12-01T09:00:05.000-07:00", "r1", "wo-setup", "complete"));
        // A new-format line written by RunLog with the input's label.
        using (var scope = new RunLog(userName: "bob").Start("shop-drawing-review", p.Ctx))
        {
            scope.Input(arch, "Arch drawings");
            scope.Input(shop, "Shop drawings");
            scope.Input(narr);
            scope.Complete();
        }
        File.AppendAllText(Path.Combine(p.RunsFolder, "alice.jsonl"), "not json\n{\"half\":\n");

        var index = ProjectFileScanner.Build(p.Ctx);

        Assert.Equal(3, index.Linked.Count);
        var a = Assert.Single(index.Linked, f => f.Path == arch);
        Assert.Equal("Arch drawings", a.Role);
        Assert.Equal(["shop-drawing-review"], a.Tools);
        Assert.False(a.IsMissing);
        Assert.NotNull(a.Modified);
        var n = Assert.Single(index.Linked, f => f.Path == narr);
        Assert.Equal("Scope narrative", n.Role);
        Assert.Equal(2, n.Tools.Count);
        Assert.Equal("Shop drawings", Assert.Single(index.Linked, f => f.Path == shop).Role);
        Assert.Equal(arch, index.Linked[0].Path); // arch drawings first
    }

    [Fact]
    public void Input_with_role_is_an_optional_field_in_the_run_log()
    {
        using var p = new Project();
        using (var scope = new RunLog(userName: "u").Start("t", p.Ctx))
        {
            scope.Input(@"C:\x\a.pdf", "Arch drawings");
            scope.Input(@"C:\x\b.pdf");
            scope.Complete();
        }
        var inputs = ProjectFileScanner.ReadRunLogs(p.RunsFolder).Where(e => e.Event == "input").ToList();
        Assert.Equal("Arch drawings", inputs[0].Role);
        Assert.Null(inputs[1].Role);
    }

    [Fact]
    public void Missing_files_are_flagged_not_dropped()
    {
        using var p = new Project();
        var gone = p.In(FolderStandard.ArchPdfs, "Old set.pdf");
        var outGone = p.In(FolderStandard.MaterialsHardware, "Materials List.xlsx");
        p.Line("u", Ev("2026-12-02T10:00:00.000-07:00", "r1", "finish-hardware-package", "input", gone));
        p.Line("u", Ev("2026-12-02T10:01:00.000-07:00", "r1", "finish-hardware-package", "output", outGone));
        p.Line("u", Ev("2026-12-02T10:02:00.000-07:00", "r1", "finish-hardware-package", "complete"));

        var index = ProjectFileScanner.Build(p.Ctx);

        var linked = Assert.Single(index.Linked);
        Assert.True(linked.IsMissing);
        Assert.Null(linked.Modified);
        var output = Assert.Single(Assert.Single(index.Outputs).Files);
        Assert.True(output.IsMissing);
        Assert.Equal("complete", output.RunStatus);
    }

    [Fact]
    public void Outputs_are_grouped_by_tool_and_the_newest_run_wins()
    {
        using var p = new Project();
        var mats = p.Touch(FolderStandard.MaterialsHardware, "Materials List.xlsx");
        var doors = p.Touch(FolderStandard.MaterialsHardware, "Door Schedule.xlsx");
        var wo = p.Touch(FolderStandard.WoPackages, "WO 101.pdf");
        p.Line("u", Ev("2026-12-03T08:00:00.000-07:00", "m1", "finish-hardware-package", "output", mats));
        p.Line("u", Ev("2026-12-03T08:00:01.000-07:00", "m1", "finish-hardware-package", "output", mats)); // logged twice in one run
        p.Line("u", Ev("2026-12-03T08:01:00.000-07:00", "m1", "finish-hardware-package", "complete"));
        p.Line("v", Ev("2026-12-04T08:00:00.000-07:00", "d1", "door-schedule", "output", doors));
        p.Line("v", Ev("2026-12-04T08:05:00.000-07:00", "d1", "door-schedule", "fail"));
        p.Line("u", Ev("2026-12-05T08:00:00.000-07:00", "m2", "finish-hardware-package", "output", mats));
        p.Line("u", Ev("2026-12-05T08:00:00.000-07:00", "w1", "wo-package-builder", "output", wo));

        var index = ProjectFileScanner.Build(p.Ctx);

        Assert.Equal(3, index.Outputs.Count);
        var m = Assert.Single(index.Outputs, g => g.ToolId == "finish-hardware-package");
        var file = Assert.Single(m.Files);
        Assert.Equal("m2", file.RunId);
        Assert.Equal("running", file.RunStatus); // m2 never logged an end
        Assert.Equal("fail", Assert.Single(Assert.Single(index.Outputs, g => g.ToolId == "door-schedule").Files).RunStatus);
        Assert.Equal("door-schedule", index.Outputs[^1].ToolId); // oldest group last
    }

    [Fact]
    public async Task Archived_versions_are_listed_newest_first_under_each_output()
    {
        using var p = new Project();
        var target = p.In(FolderStandard.MaterialsHardware, "Materials List.xlsx");
        var times = new Queue<DateTime>([new(2026, 12, 1, 9, 0, 0), new(2026, 12, 2, 9, 0, 0), new(2026, 12, 3, 9, 0, 0)]);
        var now = times.Peek();
        var writer = new SafeFileWriter(() => now);
        var results = new List<WriteResult>();
        foreach (var t in times.ToList())
        {
            now = t;
            results.Add(await writer.WriteAllBytesAsync(target, [1, 2, (byte)t.Day]));
        }
        // Not a version of this file: a name that only starts the same.
        p.Touch(FolderStandard.MaterialsHardware, @"Archive\Materials List Rev B (archived 2026-12-02 0900).xlsx");
        var run = 0;
        foreach (var r in results)
            p.Line("u", new JsonObject
            {
                ["ts"] = $"2026-12-0{++run}T09:00:00.000-07:00", ["run"] = $"r{run}", ["tool"] = "finish-hardware-package",
                ["event"] = "output", ["path"] = r.TargetPath, ["archivedTo"] = r.ArchivedTo,
            });

        var index = ProjectFileScanner.Build(p.Ctx);

        var file = Assert.Single(Assert.Single(index.Outputs).Files);
        Assert.Equal("r3", file.RunId);
        Assert.Equal(2, file.Archived.Count);
        Assert.Equal(new DateTime(2026, 12, 3, 9, 0, 0), file.Archived[0].ArchivedOn);
        Assert.Equal(new DateTime(2026, 12, 2, 9, 0, 0), file.Archived[1].ArchivedOn);
        Assert.All(file.Archived, a => Assert.True(File.Exists(a.Path)));
        Assert.Equal(results[2].ArchivedTo, file.Archived[0].Path);
    }

    [Fact]
    public void Narrative_map_and_input_rule_hints_add_linked_files()
    {
        using var p = new Project();
        var narr = p.Touch(FolderStandard.Narratives, @"Rev 2\Hotel Narrative.xlsx");
        p.Touch(FolderStandard.ToolboxData, "narrative-map.json",
            """{"abc":{"Narrative":"Hotel Narrative.xlsx","Columns":{},"Confirmed":"2026-12-01T09:00:00"}}""");
        var arch = p.Touch(FolderStandard.ArchPdfs, "Set.pdf");

        var index = ProjectFileScanner.Build(p.Ctx, [new LinkedFileHint(arch, "Arch drawings"), new LinkedFileHint(narr, "Scope narrative")]);

        Assert.Equal(2, index.Linked.Count);
        var n = Assert.Single(index.Linked, f => f.Path == narr);
        Assert.Equal("narrative-map", n.Source);
        Assert.Equal("found", Assert.Single(index.Linked, f => f.Path == arch).Source);
    }

    // ------------------------------------------------------------------ view model

    private sealed class FakeLauncher : IFileLauncher
    {
        public readonly List<string> Calls = [];
        public void Open(string path) => Calls.Add("open " + path);
        public void ShowInFolder(string path) => Calls.Add("folder " + path);
        public void CopyPath(string path) => Calls.Add("copy " + path);
    }

    [Fact]
    public async Task View_model_builds_rows_groups_and_actions()
    {
        using var p = new Project();
        var arch = p.Touch(FolderStandard.ArchPdfs, "Set.pdf");
        var gone = p.In(FolderStandard.ArchPdfs, "Gone.pdf");
        var mats = p.Touch(FolderStandard.MaterialsHardware, "Materials List.xlsx");
        p.Touch(FolderStandard.MaterialsHardware, @"Archive\Materials List (archived 2026-12-01 0900).xlsx");
        p.Line("u", Ev("2026-12-03T08:00:00.000-07:00", "m1", "finish-hardware-package", "input", arch));
        p.Line("u", Ev("2026-12-03T08:00:00.000-07:00", "m1", "finish-hardware-package", "input", gone));
        p.Line("u", Ev("2026-12-03T08:01:00.000-07:00", "m1", "finish-hardware-package", "output", mats));
        p.Line("u", Ev("2026-12-03T08:02:00.000-07:00", "m1", "finish-hardware-package", "complete"));

        var launcher = new FakeLauncher();
        string? viewed = null;
        using var vm = new ProjectFilesViewModel(new ProjectFilesService([]), launcher, _ => null) { OpenInViewer = s => viewed = s };
        vm.SetProject(p.Ctx);
        await vm.Loaded;

        Assert.True(vm.ShowPane);
        Assert.Equal(2, vm.Linked.Count);
        var archRow = Assert.Single(vm.Linked, r => r.Path == arch);
        Assert.Equal(@"Drafting\0 Architecturals\PDFs", archRow.FolderText);
        Assert.True(archRow.CanView);
        var goneRow = Assert.Single(vm.Linked, r => r.IsMissing);
        Assert.False(goneRow.CanView);
        Assert.Equal("Missing", goneRow.ModifiedText);

        var group = Assert.Single(vm.Outputs);
        Assert.Equal("finish-hardware-package", group.Title); // no catalog: the Id
        var outRow = Assert.Single(group.Files);
        Assert.Equal("1 older version", outRow.ArchivedHeader);
        Assert.Contains("m1", outRow.Detail);

        vm.ViewCommand.Execute(archRow);
        Assert.Equal(arch, viewed);
        vm.OpenCommand.Execute(goneRow);
        Assert.Empty(launcher.Calls);
        Assert.NotNull(vm.Error);
        vm.CopyPathCommand.Execute(goneRow);
        vm.ShowInFolderCommand.Execute(outRow.Archived[0]);
        vm.OpenCommand.Execute(outRow); // not a PDF: default app
        Assert.Equal(["copy " + gone, "folder " + outRow.Archived[0].Path, "open " + mats], launcher.Calls);

        vm.TogglePaneCommand.Execute(null);
        Assert.False(vm.ShowPane);
        vm.SetProject(null);
        Assert.Empty(vm.Linked);
    }

    [Fact]
    public void Labels_drop_parenthetical_text()
    {
        Assert.Equal("Arch drawing set", ProjectFilesViewModel.CleanLabel("Arch drawing set (combined PDF)"));
    }

    [Fact]
    public async Task Folder_watcher_raises_one_debounced_change()
    {
        using var dir = new TempDir("pfw");
        using var w = new ProjectFolderWatcher(dir.Path, TimeSpan.FromMilliseconds(300));
        Assert.True(w.IsWatching);
        var count = 0;
        var fired = new TaskCompletionSource();
        w.Changed += (_, _) => { Interlocked.Increment(ref count); fired.TrySetResult(); };
        for (var i = 0; i < 5; i++) dir.File($"sub\\f{i}.txt", "x");
        await Task.WhenAny(fired.Task, Task.Delay(5000));
        Assert.True(fired.Task.IsCompleted);
        await Task.Delay(600);
        Assert.Equal(1, count);
    }
}

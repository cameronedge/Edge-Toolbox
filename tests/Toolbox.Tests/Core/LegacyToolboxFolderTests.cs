using Toolbox.Core;

namespace Toolbox.Tests.Core;

public class LegacyToolboxFolderTests
{
    private static string NewProject()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"tbx-legacy-{Guid.NewGuid():N}", "P")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "Drafting"));
        return root;
    }

    [Fact]
    public void AppData_lives_under_Assets_not_the_project_root()
    {
        var p = new ProjectContext(@"C:\Jobs\X");
        Assert.Equal(@"C:\Jobs\X\Drafting\1 Shop CAD Files\_Assets\_Toolbox", p.PathOf(FolderStandard.ToolboxData));
    }

    [Fact]
    public void Opening_a_project_moves_the_old_root_Toolbox_folder()
    {
        var root = NewProject();
        try
        {
            var old = Path.Combine(root, "_Toolbox");
            Directory.CreateDirectory(Path.Combine(old, "runs"));
            File.WriteAllText(Path.Combine(old, "runs", "me.jsonl"), "{}");
            File.WriteAllText(Path.Combine(old, "rules.json"), "{\"a\":1}");

            var project = ProjectLocator.TryOpen(root)!;

            Assert.False(Directory.Exists(old));
            var now = project.PathOf(FolderStandard.ToolboxData);
            Assert.Equal("{}", File.ReadAllText(Path.Combine(now, "runs", "me.jsonl")));
            Assert.Equal("{\"a\":1}", File.ReadAllText(Path.Combine(now, "rules.json")));
        }
        finally { Directory.Delete(Path.GetDirectoryName(root)!, true); }
    }

    [Fact]
    public void Merge_never_overwrites_and_keeps_the_old_folder_when_a_file_clashes()
    {
        var root = NewProject();
        try
        {
            var project = new ProjectContext(root);
            var now = project.PathOf(FolderStandard.ToolboxData);
            Directory.CreateDirectory(Path.Combine(now, "runs"));
            File.WriteAllText(Path.Combine(now, "runs", "me.jsonl"), "new");
            var old = Path.Combine(root, "_Toolbox");
            Directory.CreateDirectory(Path.Combine(old, "runs"));
            File.WriteAllText(Path.Combine(old, "runs", "me.jsonl"), "old");
            File.WriteAllText(Path.Combine(old, "runs", "you.jsonl"), "yours");

            Assert.False(project.MoveLegacyToolboxFolder());

            Assert.Equal("new", File.ReadAllText(Path.Combine(now, "runs", "me.jsonl")));
            Assert.Equal("yours", File.ReadAllText(Path.Combine(now, "runs", "you.jsonl")));
            Assert.Equal("old", File.ReadAllText(Path.Combine(old, "runs", "me.jsonl"))); // left in place, not lost
        }
        finally { Directory.Delete(Path.GetDirectoryName(root)!, true); }
    }
}

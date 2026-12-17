using Toolbox.App.ViewModels;
using Toolbox.Tools;

namespace Toolbox.Tests.Shell;

public class ReviewViewModelTests
{
    private static ReviewTable Hardware() => new()
    {
        Title = "Hardware",
        Columns = ["TAG", "QTY", "U/M", "DESC", "MAT'L #"],
        ReadOnlyColumns = ["MAT'L #"],
        Rows =
        [
            new() { ["TAG"] = "HW-1", ["QTY"] = "2", ["U/M"] = "EA", ["DESC"] = "PULL", ["MAT'L #"] = "" },
            new() { ["TAG"] = "HW-2", ["QTY"] = "1", ["U/M"] = "PR", ["DESC"] = "PLEASE SPECIFY", ["MAT'L #"] = "" },
        ],
        Flags = { [1] = "PLEASE SPECIFY" },
    };

    [Fact]
    public async Task Edits_deletes_and_flags_round_trip()
    {
        var vm = new ReviewViewModel("materials-review", [Hardware()]);
        Assert.Single(vm.FlagItems);

        var t = vm.Tables[0];
        t.Table.Rows[1][3] = "GROMMET, 2\" BLACK";       // edit DESC
        vm.DeleteRowsCommand.Execute(new System.Collections.ArrayList { t.View[0] }); // delete HW-1
        vm.AddRowCommand.Execute(null);
        vm.ApproveCommand.Execute(null);

        var r = await vm.Result;
        Assert.True(r.Approved);
        var outT = Assert.Single(r.Tables);
        Assert.Equal(2, outT.Rows.Count);
        Assert.Equal("HW-2", outT.Rows[0]["TAG"]);
        Assert.Equal("GROMMET, 2\" BLACK", outT.Rows[0]["DESC"]);
        Assert.Equal("PLEASE SPECIFY", outT.Flags[0]);      // the flag followed its row
        Assert.Equal("", outT.Rows[1]["U/M"]);
    }

    [Fact]
    public async Task Cancel_returns_not_approved()
    {
        var vm = new ReviewViewModel("g", [Hardware()]);
        vm.CancelCommand.Execute(null);
        Assert.False((await vm.Result).Approved);
    }
}

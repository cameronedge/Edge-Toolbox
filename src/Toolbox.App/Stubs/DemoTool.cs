using Toolbox.Tools;

namespace Toolbox.App.Stubs;

#if DEBUG

/// <summary>Exercises the UI side of the tool contract: Progress, AskAsync, ConfirmAsync, ReviewAsync. Writes nothing.</summary>
public sealed class DemoTool : ITool
{
    public ToolInfo Info { get; } = new(
        ToolIds.Demo, Department.Engineering, "Developer", "Demo Tool",
        "Walks through progress, a question, a confirmation and a two-table review gate with sample data. " +
        "Writes no files.",
        "demo", NeedsFullAutoCad: false, []);

    public async Task<ToolOutcome> RunAsync(ToolRunContext ctx, CancellationToken ct = default)
    {
        var host = ctx.Host;
        for (int i = 1; i <= 5; i++)
        {
            ct.ThrowIfCancellationRequested();
            host.Progress($"Reading sample page {i} of 5…", i / 10.0);
            await Task.Delay(250, ct);
        }

        var species = await host.AskAsync(new Question(
            "oak-species", "WD-1 is called out as \"OAK\" with no species. Which species should the list use?",
            ["WHITE OAK", "RED OAK"], AllowOther: true), ct);
        host.Progress($"Oak species: {species}", 0.6);
        ctx.Log.Gate("oak-species", species);

        var tables = new List<ReviewTable>
        {
            new()
            {
                Title = "Materials",
                Columns = ["TAG", "DESC"],
                ReadOnlyColumns = ["TAG"],
                Rows =
                [
                    Row(("TAG", "PL-1"), ("DESC", "PLASTIC LAMINATE, WILSONART 7981-60 \"KENSINGTON MAPLE\"")),
                    Row(("TAG", "WD-1"), ("DESC", $"{species} VENEER, PLAIN SLICED, STAIN TMAS")),
                    Row(("TAG", "PT-1"), ("DESC", "PAINT, SW 7006 \"EXTRA WHITE\" (PAINT BY OTHERS)")),
                    Row(("TAG", "SS-1"), ("DESC", "SOLID SURFACE, PLEASE SPECIFY")),
                ],
                Flags = { [3] = "Manufacturer and color not found on A7.01: PLEASE SPECIFY." },
            },
            new()
            {
                Title = "Hardware",
                Columns = ["TAG", "QTY", "U/M", "DESC", "MAT'L #"],
                ReadOnlyColumns = ["MAT'L #"],
                Rows =
                [
                    Row(("TAG", "HW-1"), ("QTY", "24"), ("U/M", "EA"), ("DESC", "PULL, 4\" CC, SATIN NICKEL"), ("MAT'L #", "")),
                    Row(("TAG", "HW-2"), ("QTY", "12"), ("U/M", "PR"), ("DESC", "HINGE, CONCEALED, 110°, SOFT CLOSE"), ("MAT'L #", "")),
                    Row(("TAG", "HW-3"), ("QTY", "8"), ("U/M", "EA"), ("DESC", "GROMMET, PLEASE SPECIFY"), ("MAT'L #", "")),
                ],
                Flags = { [2] = "Grommet size/finish not specified: PLEASE SPECIFY." },
            },
        };

        host.Progress("Waiting for review…", 0.7);
        var review = await host.ReviewAsync("materials-review", tables, ct);
        ctx.Log.Gate("materials-review", review.Approved ? "approved" : "cancelled");
        if (!review.Approved)
            return new ToolOutcome(false, "Review cancelled. Nothing was written.", []);

        var rows = review.Tables.Sum(t => t.Rows.Count);
        host.Progress($"Review approved: {rows} rows in {review.Tables.Count} tables.", 0.85);

        if (!await host.ConfirmAsync($"Approved {rows} rows. Pretend to write the workbook?", ct))
            return new ToolOutcome(false, "Stopped before writing. Nothing was written.", []);

        host.Progress("Done (demo: nothing written).", 1.0);
        return new ToolOutcome(true,
            $"Demo complete. Approved {rows} rows; flagged rows left: {review.Tables.Sum(t => t.Flags.Count)}. No files were written.",
            []);
    }

    private static Dictionary<string, string> Row(params (string Key, string Value)[] cells) =>
        cells.ToDictionary(c => c.Key, c => c.Value);
}
#endif

using Toolbox.Core;
using Toolbox.Tools;

namespace Toolbox.App.Stubs;

/// <summary>Stand-in for a beta-1 tool with no real implementation in Toolbox.Tools yet. ToolCatalog drops it once a real ITool with the same Id is found.</summary>
public abstract class PlaceholderTool : ITool
{
    public abstract ToolInfo Info { get; }

    public Task<ToolOutcome> RunAsync(ToolRunContext ctx, CancellationToken ct = default)
    {
        ctx.Host.Progress($"{Info.Title}: not implemented yet.", 1.0);
        return Task.FromResult(new ToolOutcome(false, $"{Info.Title} is not implemented yet (placeholder).", []));
    }

    protected static InputSpec ArchSet() => new(
        "arch", "Arch drawing set (combined PDF)", [".pdf"], FolderStandard.ArchPdfs, "*.pdf");
    protected static InputSpec Narrative() => new(
        "narrative", "Scope narrative workbook", [".xlsx", ".xlsm"], FolderStandard.Narratives, "*Narrative*.xls*");
}

public sealed class FinishHardwarePackagePlaceholder : PlaceholderTool
{
    public override ToolInfo Info { get; } = new(
        ToolIds.FinishHardwarePackage, Department.Engineering, "Materials", "Finish & Hardware Package",
        "Reads the arch finish schedules, takeoff and narrative into a reviewed Materials / Hardware list, " +
        "then builds the schedule entry DWGs, populates the schedules in CAD and gathers cut sheets. " +
        "CAD stages run only where full AutoCAD is installed.",
        "materials", NeedsFullAutoCad: false,
        [
            ArchSet(),
            new("takeoff", "Millwork takeoff PDF", [".pdf"], FolderStandard.ArchPdfs, "*Takeoff*.pdf"),
            Narrative(),
        ]);
}

public sealed class DoorSchedulePlaceholder : PlaceholderTool
{
    public override ToolInfo Info { get; } = new(
        ToolIds.DoorSchedule, Department.Engineering, "Schedules", "Door Schedule",
        "Fills the Edge Door Schedule Template (openings, hardware sets, rough openings, counts) from the " +
        "arch door schedule and hardware sets, with handing read off the enlarged plans.",
        "door", NeedsFullAutoCad: false,
        [ArchSet(), Narrative()]);
}

public sealed class ShopDrawingReviewPlaceholder : PlaceholderTool
{
    public override ToolInfo Info { get; } = new(
        ToolIds.ShopDrawingReview, Department.Engineering, "Review", "Shop Drawing Review",
        "Checks a shop drawing set against the arch drawings and the scope, and writes a redlined copy with " +
        "editable Bluebeam markups to 3 Internal Redlines.",
        "review", NeedsFullAutoCad: false,
        [
            new("shop", "Shop drawing set (PDF)", [".pdf"], FolderStandard.ShopPdf, "*.pdf"),
            ArchSet(),
            Narrative(),
        ]);
}

public sealed class WoPackageBuilderPlaceholder : PlaceholderTool
{
    public override ToolInfo Info { get; } = new(
        ToolIds.WoPackageBuilder, Department.Engineering, "Packages", "WO Package Builder",
        "Builds one PDF per work order: a scope cover page from the narrative (with quantities, no pricing) " +
        "followed by only the arch pages that work order references.",
        "package", NeedsFullAutoCad: false,
        [ArchSet(), Narrative()]);
}

public sealed class DrawingHyperlinkerPlaceholder : PlaceholderTool
{
    public override ToolInfo Info { get; } = new(
        ToolIds.DrawingHyperlinker, Department.Engineering, "Packages", "Drawing Hyperlinker",
        "Adds highlighted, clickable boxes on detail/section/elevation callouts that jump to the exact area " +
        "of the target sheet, within the arch set, the shop set, or across both.",
        "link", NeedsFullAutoCad: false,
        [
            ArchSet(),
            new("shop", "Shop drawing set (PDF, optional)", [".pdf"], FolderStandard.ShopPdf, "*.pdf", Required: false),
        ]);
}

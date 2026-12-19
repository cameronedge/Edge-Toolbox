namespace Toolbox.App;

/// <summary>
/// The agreed tool Ids (ToolInfo.Id). A real tool found in Toolbox.Tools replaces the shell's placeholder
/// with the same Id; the ribbon order follows <see cref="Order"/>.
/// </summary>
public static class ToolIds
{
    public const string FinishHardwarePackage = "finish-hardware-package";
    public const string DoorSchedule = "door-schedule";
    public const string ShopDrawingReview = "shop-drawing-review";
    public const string WoSetup = "wo-setup";
    public const string WoPackageBuilder = "wo-package-builder";
    public const string DrawingHyperlinker = "drawing-hyperlinker";
    public const string Demo = "demo";

    /// <summary>Ribbon order. Tools not listed come after these, by title.</summary>
    public static readonly IReadOnlyList<string> Order =
        [FinishHardwarePackage, DoorSchedule, ShopDrawingReview, WoSetup, WoPackageBuilder, DrawingHyperlinker, Demo];
}

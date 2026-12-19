namespace Toolbox.App.Services;

/// <summary>
/// Segoe Fluent Icons / Segoe MDL2 Assets glyphs (on every Windows 10/11 PC, nothing to license).
/// Tools get a glyph by Id first (one consistent set for the ribbon), then by ToolInfo.Icon name.
/// A single-character icon is used as-is.
/// </summary>
public static class Icons
{
    private static readonly Dictionary<string, string> ByToolId = new(StringComparer.OrdinalIgnoreCase)
    {
        [ToolIds.FinishHardwarePackage] = "\uE8EC", // Tag (finish / hardware tags)
        [ToolIds.DoorSchedule] = "\uE8FD",          // BulletedList (schedule)
        [ToolIds.ShopDrawingReview] = "\uE70F",     // Edit (redline)
        [ToolIds.WoPackageBuilder] = "\uE7B8",      // Package
        [ToolIds.DrawingHyperlinker] = "\uE71B",    // Link
        [ToolIds.Demo] = "\uE768",                  // Play
    };

    private static readonly Dictionary<string, string> ByName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["materials"] = "\uE8EC",
        ["door"] = "\uE8FD",
        ["review"] = "\uE70F",
        ["package"] = "\uE7B8",
        ["list"] = "\uEA37",       // List
        ["link"] = "\uE71B",
        ["demo"] = "\uE768",
        ["schedule"] = "\uE787",   // Calendar
        ["settings"] = "\uE713",
        ["tool"] = "\uE90F",       // Repair
    };

    public static string Glyph(string? icon) =>
        icon is { Length: 1 } ? icon : icon is not null && ByName.TryGetValue(icon, out var g) ? g : ByName["tool"];

    public static string ForTool(string id, string? icon) => ByToolId.TryGetValue(id, out var g) ? g : Glyph(icon);
}

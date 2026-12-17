namespace Toolbox.App.Services;

/// <summary>Maps ToolInfo.Icon names to Segoe Fluent Icons / MDL2 glyphs. A single-character icon is used as-is.</summary>
public static class Icons
{
    private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["materials"] = "",  // Color
        ["door"] = "",       // Home
        ["review"] = "",     // Page / redline
        ["package"] = "",    // Package
        ["link"] = "",       // Link
        ["demo"] = "",       // Play
        ["schedule"] = "",   // Calendar
        ["settings"] = "",
        ["tool"] = "",       // Repair
    };

    public static string Glyph(string? icon) =>
        icon is { Length: 1 } ? icon : icon is not null && Map.TryGetValue(icon, out var g) ? g : Map["tool"];
}

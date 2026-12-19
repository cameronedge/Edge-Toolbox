namespace Toolbox.App;

/// <summary>
/// Display-only product branding. The assembly (Toolbox.exe), the Velopack packId (EdgeToolbox.App), the install
/// folder, %LOCALAPPDATA%\EdgeToolbox, the Credential Manager target and the _Toolbox / Toolbox Admin data
/// folders keep their old names so updates and settings keep working. See docs\RELEASING.md.
/// </summary>
public static class Brand
{
    /// <summary>The product name shown in the UI (window title, header, dialogs).</summary>
    public const string Name = "Edge Kit";

    /// <summary>The multi-size app icon (16-256 px), also the exe's ApplicationIcon.</summary>
    public const string IconUri = "pack://application:,,,/Toolbox;component/Assets/Branding/EdgeKit.ico";
}

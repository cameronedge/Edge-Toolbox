using System.Windows;
using Microsoft.Win32;
using Toolbox.Core;

namespace Toolbox.App.Services;

/// <summary>
/// Applies WPF's built-in Fluent theme (Light or Dark; there is no "System" mode: a saved or default "System"
/// becomes whichever theme Windows uses now) plus the Toolbox palette (slate chrome, blue-gray
/// accent: Views\Palette.Light.xaml / Palette.Dark.xaml) and persists the choice.
/// </summary>
public sealed class ThemeService(ISettingsStore store)
{
    public const string Light = "Light";
    public const string Dark = "Dark";
    public static readonly string[] Modes = [Light, Dark];
    private const string PaletteMarker = "/Views/Palette.";

    public string Current { get; private set; } = Light;

    /// <summary>Light or Dark as saved; anything else (the old "System", blank, first run) → the Windows theme now.</summary>
    public static string Normalize(string? name, Func<bool>? windowsUsesDark = null) =>
        string.Equals(name, Dark, StringComparison.OrdinalIgnoreCase) ? Dark
        : string.Equals(name, Light, StringComparison.OrdinalIgnoreCase) ? Light
        : (windowsUsesDark ?? SystemUsesDark)() ? Dark : Light;

    /// <summary>The theme the toggle switches to.</summary>
    public static string Other(string current) => current == Dark ? Light : Dark;

    public static ThemeMode ToThemeMode(string name) => Normalize(name) == Dark ? ThemeMode.Dark : ThemeMode.Light;

    public static bool IsDark(string name) => Normalize(name) == Dark;

    public static bool SystemUsesDark()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch (Exception) { return false; }
    }

    public static Uri PaletteUri(bool dark) =>
        new($"pack://application:,,,/Toolbox;component/Views/Palette.{(dark ? "Dark" : "Light")}.xaml", UriKind.Absolute);

    /// <summary>Applies Light or Dark (anything else is normalized to the Windows theme now).</summary>
    public void Apply(string? name)
    {
        Current = Normalize(name);
        if (Application.Current is not { } app) return;
        app.ThemeMode = ToThemeMode(Current);
        ApplyPalette(app, Current == Dark);
    }

    /// <summary>
    /// Startup: applies the saved theme. First run, or a saved "System" from older versions, takes the Windows
    /// theme now and saves it, so the toggle only ever switches between Light and Dark.
    /// </summary>
    public string ApplySaved()
    {
        var s = store.Load();
        var theme = Normalize(s.Theme);
        if (s.Theme != theme)
        {
            s.Theme = theme;
            store.Save(s);
        }
        Apply(theme);
        return theme;
    }

    /// <summary>Replaces the palette dictionary; added last so it wins over the Fluent theme's accent keys.</summary>
    private static void ApplyPalette(Application app, bool dark)
    {
        var merged = app.Resources.MergedDictionaries;
        foreach (var old in merged.Where(d => d.Source?.OriginalString.Contains(PaletteMarker, StringComparison.OrdinalIgnoreCase) == true).ToList())
            merged.Remove(old);
        merged.Add(new ResourceDictionary { Source = PaletteUri(dark) });
    }

    /// <summary>Switches Light ⇄ Dark, applies and saves it.</summary>
    public string Toggle()
    {
        var next = Other(Current);
        Apply(next);
        var s = store.Load();
        s.Theme = next;
        store.Save(s);
        return next;
    }
}

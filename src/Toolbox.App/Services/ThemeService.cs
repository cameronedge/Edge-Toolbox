using System.Windows;
using Microsoft.Win32;
using Toolbox.Core;

namespace Toolbox.App.Services;

/// <summary>
/// Applies WPF's built-in Fluent theme (Light / Dark / System) plus the Toolbox palette (slate chrome, blue-gray
/// accent: Views\Palette.Light.xaml / Palette.Dark.xaml) and persists the choice.
/// </summary>
public sealed class ThemeService(ISettingsStore store)
{
    public static readonly string[] Modes = ["System", "Light", "Dark"];
    private const string PaletteMarker = "/Views/Palette.";
    private bool _watching;

    public string Current { get; private set; } = "System";

    public static ThemeMode ToThemeMode(string name) => name switch
    {
        "Light" => ThemeMode.Light,
        "Dark" => ThemeMode.Dark,
        _ => ThemeMode.System,
    };

    /// <summary>Whether a mode renders dark (System follows the Windows app setting).</summary>
    public static bool IsDark(string name) => name switch
    {
        "Dark" => true,
        "Light" => false,
        _ => SystemUsesDark(),
    };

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

    public void Apply(string name)
    {
        Current = Modes.Contains(name) ? name : "System";
        if (Application.Current is not { } app) return;
        app.ThemeMode = ToThemeMode(Current);
        ApplyPalette(app, IsDark(Current));
        if (!_watching)
        {
            _watching = true;
            SystemEvents.UserPreferenceChanged += (_, e) =>
            {
                if (e.Category == UserPreferenceCategory.General && Current == "System")
                    app.Dispatcher.BeginInvoke(() => ApplyPalette(app, IsDark(Current)));
            };
        }
    }

    /// <summary>Replaces the palette dictionary; added last so it wins over the Fluent theme's accent keys.</summary>
    private static void ApplyPalette(Application app, bool dark)
    {
        var merged = app.Resources.MergedDictionaries;
        foreach (var old in merged.Where(d => d.Source?.OriginalString.Contains(PaletteMarker, StringComparison.OrdinalIgnoreCase) == true).ToList())
            merged.Remove(old);
        merged.Add(new ResourceDictionary { Source = PaletteUri(dark) });
    }

    /// <summary>Cycles System → Light → Dark, applies and saves it.</summary>
    public string Cycle()
    {
        var next = Modes[(Array.IndexOf(Modes, Current) + 1) % Modes.Length];
        Apply(next);
        var s = store.Load();
        s.Theme = next;
        store.Save(s);
        return next;
    }
}

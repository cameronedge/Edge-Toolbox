using System.Windows;
using Toolbox.Core;

namespace Toolbox.App.Services;

/// <summary>Applies WPF's built-in Fluent theme (Light / Dark / System) and persists the choice.</summary>
public sealed class ThemeService(ISettingsStore store)
{
    public static readonly string[] Modes = ["System", "Light", "Dark"];

    public string Current { get; private set; } = "System";

    public static ThemeMode ToThemeMode(string name) => name switch
    {
        "Light" => ThemeMode.Light,
        "Dark" => ThemeMode.Dark,
        _ => ThemeMode.System,
    };

    public void Apply(string name)
    {
        Current = Modes.Contains(name) ? name : "System";
        if (Application.Current is { } app)
            app.ThemeMode = ToThemeMode(Current);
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

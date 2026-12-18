using Toolbox.App.Services;
using Toolbox.Core;
using Xunit;

namespace Toolbox.Tests.Shell;

public class ThemeToggleTests
{
    [Theory]
    [InlineData("Light", false, "Light")]
    [InlineData("Dark", false, "Dark")]
    [InlineData("dark", false, "Dark")]
    [InlineData("System", false, "Light")]
    [InlineData("System", true, "Dark")]
    [InlineData(null, true, "Dark")]
    [InlineData("", false, "Light")]
    public void Only_light_or_dark_and_system_becomes_the_windows_theme(string? saved, bool windowsDark, string expected) =>
        Assert.Equal(expected, ThemeService.Normalize(saved, () => windowsDark));

    [Fact]
    public void Toggle_switches_between_light_and_dark_and_saves_it()
    {
        using var t = new P2Temp();
        var store = new JsonSettingsStore(t.Sub("settings"));
        store.Save(new AppSettings { Theme = "Light" });
        var theme = new ThemeService(store);
        Assert.Equal("Light", theme.ApplySaved());
        Assert.Equal("Dark", ThemeService.Other(theme.Current));

        Assert.Equal("Dark", theme.Toggle());
        Assert.Equal("Dark", store.Load().Theme);
        Assert.Equal("Light", theme.Toggle());
        Assert.DoesNotContain("System", ThemeService.Modes);
    }

    [Fact]
    public void A_saved_system_value_is_migrated_on_startup()
    {
        using var t = new P2Temp();
        var store = new JsonSettingsStore(t.Sub("settings"));
        store.Save(new AppSettings { Theme = "System" });
        var applied = new ThemeService(store).ApplySaved();
        Assert.Contains(applied, ThemeService.Modes);
        Assert.Equal(applied, store.Load().Theme);
        Assert.Equal(ThemeService.SystemUsesDark() ? "Dark" : "Light", applied);
    }
}

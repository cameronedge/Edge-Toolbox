using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Toolbox.App.Services;
using Toolbox.App.ViewModels;
using Toolbox.Core;

namespace Toolbox.App;

public partial class App : Application
{
    public ServiceProvider? Services { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, a) => WriteCrash(a.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, a) => { WriteCrash(a.Exception); a.SetObserved(); };

#if DEBUG
        // Developer hook: run against a throwaway settings folder (e.g. to try the Admin tab).
        var settingsRoot = Environment.GetEnvironmentVariable("TOOLBOX_SETTINGS_ROOT");
        Services = AppServices.Build(string.IsNullOrWhiteSpace(settingsRoot) ? null : new JsonSettingsStore(settingsRoot));
#else
        Services = AppServices.Build();
#endif
        var settings = Services.GetRequiredService<ISettingsStore>().Load();
        Services.GetRequiredService<ThemeService>().Apply(settings.Theme);

        var window = Services.GetRequiredService<MainWindow>();
        MainWindow = window;
        window.Show();

        // First launch (or the library path is missing): short, skippable setup wizard.
        if (FirstRunViewModel.ShouldShow(Services.GetRequiredService<JsonSettingsStore>()))
        {
            var wizard = new Views.FirstRunWindow(Services.GetRequiredService<FirstRunViewModel>()) { Owner = window };
            wizard.ShowDialog();
            window.ViewModel.RefreshAccess();
        }

        // Update check in the background: shows "Update available: x.y.z" in the status bar if there is one.
        _ = window.ViewModel.CheckForUpdatesAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Services?.Dispose();
        base.OnExit(e);
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteCrash(e.Exception);
        MessageBox.Show(MainWindow, "Something went wrong:\n\n" + e.Exception.Message +
            "\n\nDetails were saved to %LOCALAPPDATA%\\EdgeToolbox\\logs\\crash.log.", "Toolbox",
            MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    /// <summary>App-level crash log (outside project folders; no document content).</summary>
    internal static void WriteCrash(Exception? ex)
    {
        if (ex is null) return;
        try
        {
            var dir = Path.Combine(Toolbox.Core.AppPaths.LocalRoot, "logs");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "crash.log"), $"{DateTime.Now:O} {ex}\n\n"); // safe-write-ok: app crash log in %LOCALAPPDATA%\EdgeToolbox\logs, never a project folder
        }
        catch (Exception) { }
    }
}

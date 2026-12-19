using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Toolbox.App.Services;
using Updates = Toolbox.App.Services.Updates;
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
        Services.GetRequiredService<ThemeService>().ApplySaved(); // first run or old "System": the Windows theme now

        var window = Services.GetRequiredService<MainWindow>();
        MainWindow = window;
        _window = window;
        window.Show();

        // First launch (or the library path is missing): short, skippable setup wizard.
        if (FirstRunViewModel.ShouldShow(Services.GetRequiredService<JsonSettingsStore>()))
        {
            var wizard = new Views.FirstRunWindow(Services.GetRequiredService<FirstRunViewModel>()) { Owner = window };
            wizard.ShowDialog();
            window.ViewModel.RefreshAccess();
        }

        // Once after an update: the release notes that came with it.
        ShowWhatsNew(window);

        // Updates: check now and every 4 hours, download in the background, "Update x.y.z ready – restart to apply".
        _ = window.ViewModel.RunUpdateLoopAsync(ct: _updateLoop.Token);
    }

    private readonly CancellationTokenSource _updateLoop = new();
    private MainWindow? _window; // Application.MainWindow is already null by OnExit

    private void ShowWhatsNew(MainWindow window)
    {
        try
        {
            var version = window.ViewModel.Version.TrimStart('v');
            if (Services is null
                || Updates.WhatsNew.Take(Services.GetRequiredService<JsonSettingsStore>(), version, AppContext.BaseDirectory) is not { } notes)
                return;
            window.ViewModel.ShowWhatsNew(version, notes); // inline panel, not a modal box: never blocks startup
        }
        catch (Exception ex) { WriteCrash(ex); }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _updateLoop.Cancel();
        // A downloaded update the user didn't restart for is applied now, after the app closes.
        try { _window?.ViewModel.OnExiting(); }
        catch (Exception ex) { WriteCrash(ex); }
        Services?.Dispose();
        base.OnExit(e);
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteCrash(e.Exception);
        MessageBox.Show(MainWindow, "Something went wrong:\n\n" + e.Exception.Message +
            "\n\nDetails were saved to %LOCALAPPDATA%\\EdgeToolbox\\logs\\crash.log.", Brand.Name,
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

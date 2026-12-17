using Microsoft.Extensions.DependencyInjection;
using Toolbox.App.Services;
using Toolbox.App.Stubs;
using Toolbox.App.ViewModels;
using Toolbox.Core;
using Toolbox.Tools;

namespace Toolbox.App;

/// <summary>DI composition root. Core services are the real W2 implementations.</summary>
public static class AppServices
{
    /// <param name="settingsStore">Tests pass a store rooted in a temp folder.</param>
    public static ServiceProvider Build(JsonSettingsStore? settingsStore = null)
    {
        var s = new ServiceCollection();

        // ---- Core services (W2) ----
        var settings = settingsStore ?? new JsonSettingsStore();
        s.AddSingleton(settings);
        s.AddSingleton<ISettingsStore>(settings);
        s.AddSingleton<IKeyStore>(sp => new CredentialKeyStore(settings));
        s.AddSingleton<IDiagnostics>(sp => new Diagnostics(settings, sp.GetRequiredService<IKeyStore>()));
        s.AddSingleton<IHouseRules>(sp => new HouseRulesService(settings));
        s.AddSingleton<IProjectContextFactory, ProjectContextFactory>();
        s.AddSingleton<IAdminLog>(sp => new AdminLog(settings));
        s.AddSingleton<IRunLog>(sp => new RunLog(sp.GetRequiredService<IAdminLog>()));
        s.AddSingleton<IWorkspace>(sp => new Workspace());
        s.AddSingleton<ISafeFileWriter>(sp => new SafeFileWriter());

        // ---- Tools (W4) : placeholders until the recipes land ----
        s.AddSingleton<ITool, FinishHardwarePackageTool>();
        s.AddSingleton<ITool, DoorScheduleTool>();
        s.AddSingleton<ITool, ShopDrawingReviewTool>();
        s.AddSingleton<ITool, WoPackageBuilderTool>();
        s.AddSingleton<ITool, DrawingHyperlinkerTool>();
        s.AddSingleton<ITool, DemoTool>();

        // ---- Shell (W1) ----
        s.AddSingleton<ThemeService>();
        s.AddSingleton<ReviewPresenter>();
        s.AddSingleton<IReviewPresenter>(sp => sp.GetRequiredService<ReviewPresenter>());
        s.AddSingleton<IDialogService, WpfDialogService>();
        s.AddSingleton<ShellContext>();
        s.AddSingleton<MainViewModel>();
        s.AddTransient<MainWindow>();

        return s.BuildServiceProvider();
    }
}

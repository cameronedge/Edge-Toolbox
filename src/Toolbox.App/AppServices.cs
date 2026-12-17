using Microsoft.Extensions.DependencyInjection;
using Toolbox.App.Services;
using Toolbox.App.Stubs;
using Toolbox.App.ViewModels;
using Toolbox.Core;
using Toolbox.Tools;

namespace Toolbox.App;

/// <summary>
/// DI composition root. Every Stub* registration below is a placeholder for a service another
/// worker is building; the manager swaps the real implementation in here.
/// </summary>
public static class AppServices
{
    public static ServiceProvider Build(ISettingsStore? settingsStore = null)
    {
        var s = new ServiceCollection();

        // ---- Core services (W2) : STUBS ----
        s.AddSingleton(settingsStore ?? new StubSettingsStore());
        s.AddSingleton<IKeyStore, StubKeyStore>();
        s.AddSingleton<IDiagnostics, StubDiagnostics>();
        s.AddSingleton<IProjectContextFactory, StubProjectContextFactory>();
        s.AddSingleton<IRunLog, StubRunLog>();
        s.AddSingleton<IAdminLog, StubAdminLog>();
        s.AddSingleton<IWorkspace, StubWorkspace>();
        s.AddSingleton<ISafeFileWriter, StubSafeFileWriter>();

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

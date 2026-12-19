using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Toolbox.App.Services;
using Toolbox.App.Services.Updates;
using Toolbox.App.ViewModels;
using Toolbox.App.ViewModels.Admin;
using Toolbox.App.ViewModels.PdfViewer;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Documents.Cad;
using Toolbox.Documents.Excel;
using Toolbox.Documents.Pdf;
using Toolbox.Tools;
using Toolbox.Tools.CutSheets;
using Toolbox.Tools.Narrative;
using Toolbox.Tools.Prompts;

namespace Toolbox.App;

/// <summary>DI composition root: real Core, Documents, Claude and Tools services, discovered tools, shell.</summary>
public static class AppServices
{
    /// <param name="settingsStore">Tests pass a store rooted in a temp folder.</param>
    /// <param name="configure">Tests may add or replace registrations (applied last).</param>
    public static ServiceProvider Build(JsonSettingsStore? settingsStore = null, Action<IServiceCollection>? configure = null)
    {
        var s = new ServiceCollection();

        // ---- Core ----
        var settings = settingsStore ?? new JsonSettingsStore();
        s.AddSingleton(settings);
        s.AddSingleton<ISettingsStore>(settings);
        s.AddTransient(_ => settings.Load()); // AppSettings snapshot for tools that want paths (library, company folder)
        s.AddSingleton<IKeyStore>(sp => new CredentialKeyStore(settings));
        s.AddSingleton<Diagnostics>(sp => new Diagnostics(settings, sp.GetRequiredService<IKeyStore>()));
        s.AddSingleton<IDiagnostics>(sp => sp.GetRequiredService<Diagnostics>());
        s.AddSingleton(sp => new HouseRulesService(settings));
        s.AddSingleton<IHouseRules>(sp => sp.GetRequiredService<HouseRulesService>());
        s.AddSingleton<IProjectContextFactory, ProjectContextFactory>();
        s.AddSingleton<IAdminLog>(sp => new AdminLog(settings));
        // The user's Claude spend ledger sits next to settings.json (%LOCALAPPDATA%\EdgeToolbox; a temp folder in tests).
        s.AddSingleton(_ => new UsageLedger(settings.Root));
        s.AddSingleton<IRunLog>(sp => new RunLog(sp.GetRequiredService<IAdminLog>(), ledger: sp.GetRequiredService<UsageLedger>()));
        s.AddSingleton<IWorkspace>(sp => new Workspace());
        s.AddSingleton<ISafeFileWriter>(sp => new SafeFileWriter());

        // ---- Documents ----
        s.AddSingleton<PdfService>();
        s.AddSingleton<IPdfService>(sp => sp.GetRequiredService<PdfService>());
        s.AddSingleton<IPdfMarkupWriter>(_ => new PdfMarkupWriter());
        s.AddSingleton<IPdfLinkWriter>(_ => new PdfLinkWriter());
        s.AddSingleton<IOcrService, LazyOcrService>();
        s.AddSingleton<IExcelService, ExcelService>();
        s.AddSingleton<MaterialsWorkbookWriter>();
        s.AddSingleton<ICadRunner>(sp =>
        {
            sp.GetRequiredService<IDiagnostics>().IsFullAutoCadAvailable(out var accoreconsole);
            return new CoreConsoleRunner(accoreconsole); // null path: IsAvailable = false (LT / no AutoCAD)
        });
        s.AddSingleton<ScheduleEntryWriter>();
        s.AddSingleton<SchedulePopulator>();

        // ---- Claude ----
        s.AddSingleton(sp => new ClaudeModelCatalog(settings.Load().ModelOverrides));
        s.AddSingleton(sp =>
        {
            var keys = sp.GetRequiredService<IKeyStore>();
            return new ClaudeClient(() => keys.GetApiKey(), sp.GetRequiredService<ClaudeModelCatalog>())
            {
                Events = e => Debug.WriteLine($"Claude {e.Kind} {e.PromptId} {e.Detail}"), // content-free
            };
        });
        // Per-prompt model overrides (model-overrides.json next to the app and in settings.Root); none = no change.
        s.AddSingleton<IClaudeClient>(sp => new PromptOverrideClient(sp.GetRequiredService<ClaudeClient>(), PromptModelOverrides.LoadDefault(settings.Root)));
        s.AddSingleton(_ => PromptRegistry.Default);
        s.AddSingleton<NarrativeReader>();

        // ---- Cut sheets (W2): constructor needs an HttpClient + options ----
        s.AddSingleton(_ => CutSheetDownloader.CreateHttpClient());
        s.AddSingleton(_ => new CutSheetBuilderOptions { LibraryRoot = () => settings.Load().CutSheetLibrary });

        // ---- Tools: discovered in Toolbox.Tools; placeholders only for agreed Ids nobody implements yet ----
        var toolTypes = ToolCatalog.Discover<ITool>(typeof(ITool).Assembly).ToList();
#if DEBUG
        toolTypes.Add(typeof(Stubs.DemoTool));
#endif
        ToolCatalog.Register(s, toolTypes, ToolCatalog.Discover<ICutSheetBuilder>(typeof(ITool).Assembly));

        // ---- Shell ----
        s.AddSingleton<ConnectionTester>();
        s.AddSingleton<CompanySettingsService>();
        s.AddSingleton<AdminAccess>();
        s.AddSingleton<UpdateTokenStore>(_ => new UpdateTokenStore(settings));
        s.AddSingleton<IUpdateEngine, VelopackEngine>();
        s.AddSingleton<UpdateService>();
        s.AddSingleton<IUpdateService>(sp => sp.GetRequiredService<UpdateService>());
        s.AddTransient<FirstRunViewModel>();
        s.AddSingleton<ThemeService>();
        s.AddSingleton<ReviewPresenter>();
        s.AddSingleton<IReviewPresenter>(sp => sp.GetRequiredService<ReviewPresenter>());
        s.AddSingleton<IDialogService, WpfDialogService>();
        s.AddSingleton(sp =>
        {
            var titles = sp.GetRequiredService<ToolCatalog>().Tools.ToDictionary(t => t.Info.Id, t => t.Info.Title, StringComparer.OrdinalIgnoreCase);
            return new UsageMeterViewModel(sp.GetRequiredService<UsageLedger>(), settings)
            {
                ToolTitle = id => titles.TryGetValue(id, out var t) ? t : id,
            };
        });
        s.AddSingleton<ShellContext>();
        s.AddSingleton<AdminServices>();
        s.AddSingleton<ProjectFilesService>();
        s.AddSingleton<IFileLauncher, ShellFileLauncher>();
        s.AddSingleton(sp => new PdfViewerServices(sp.GetRequiredService<ISafeFileWriter>(), sp.GetRequiredService<IPdfMarkupWriter>(),
            sp.GetRequiredService<IWorkspace>(), sp.GetRequiredService<IRunLog>(), path => sp.GetRequiredService<PdfService>().Open(path)));
        s.AddSingleton<PdfViewerLauncher>();
        s.AddSingleton(sp => new ProjectFilesViewModel(sp.GetRequiredService<ProjectFilesService>(), sp.GetRequiredService<IFileLauncher>())
        {
            OpenInViewer = sp.GetRequiredService<PdfViewerLauncher>().Open,
        });
        s.AddSingleton<MainViewModel>();
        s.AddTransient<MainWindow>();

        configure?.Invoke(s);
        return s.BuildServiceProvider();
    }
}

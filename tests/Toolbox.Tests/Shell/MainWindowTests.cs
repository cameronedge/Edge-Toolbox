using System.IO;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Toolbox.App;
using Toolbox.Core;
using Toolbox.App.ViewModels;
using Toolbox.Tools;

namespace Toolbox.Tests.Shell;

public class MainWindowTests
{
    private static void RunSta(Action action)
    {
        ExceptionDispatchInfo? error = null;
        var t = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        error?.Throw();
    }

    private static string TempSettings() => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"tbx-settings-{Guid.NewGuid():N}")).FullName;

    [Fact]
    public void MainWindow_constructs_on_STA_thread()
    {
        RunSta(() =>
        {
            var path = TempSettings();
            try
            {
                using var sp = AppServices.Build(new JsonSettingsStore(path));
                var window = sp.GetRequiredService<MainWindow>();
                Assert.NotNull(window.ViewModel);
                window.Close();
            }
            finally { Directory.Delete(path, true); }
        });
    }

    [Fact]
    public void Ribbon_shows_engineering_tools_and_hides_admin_by_default()
    {
        var path = TempSettings();
        try
        {
            using var sp = AppServices.Build(new JsonSettingsStore(path));
            var vm = sp.GetRequiredService<MainViewModel>();
            Assert.DoesNotContain(vm.Departments, d => d.Department == Department.Admin);
            var eng = Assert.Single(vm.Departments, d => d.Department == Department.Engineering);
            Assert.Equal(eng, vm.SelectedDepartment);
#if DEBUG
            Assert.Equal(7, eng.Groups.Sum(g => g.Tools.Count)); // 5 beta-1 tools + WO Setup + Demo
#else
            Assert.Equal(5, eng.Groups.Sum(g => g.Tools.Count));
#endif
            Assert.All(vm.Departments.Where(d => d.Department != Department.Engineering), d => Assert.True(d.IsPlaceholder));
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public void Admin_tab_appears_for_admins()
    {
        var path = TempSettings();
        try
        {
            var store = new JsonSettingsStore(path);
            store.Save(new AppSettings { IsAdmin = true });
            using var sp = AppServices.Build(store);
            Assert.Contains(sp.GetRequiredService<MainViewModel>().Departments, d => d.Department == Department.Admin);
        }
        finally { Directory.Delete(path, true); }
    }
}

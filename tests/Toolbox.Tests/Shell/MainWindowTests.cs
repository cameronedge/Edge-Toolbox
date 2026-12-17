using System.IO;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Toolbox.App;
using Toolbox.App.Stubs;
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

    private static string TempSettings() => Path.Combine(Path.GetTempPath(), $"tbx-settings-{Guid.NewGuid():N}.json");

    [Fact]
    public void MainWindow_constructs_on_STA_thread()
    {
        RunSta(() =>
        {
            var path = TempSettings();
            try
            {
                using var sp = AppServices.Build(new StubSettingsStore(path));
                var window = sp.GetRequiredService<MainWindow>();
                Assert.NotNull(window.ViewModel);
                window.Close();
            }
            finally { File.Delete(path); }
        });
    }

    [Fact]
    public void Ribbon_shows_engineering_tools_and_hides_admin_by_default()
    {
        var path = TempSettings();
        try
        {
            using var sp = AppServices.Build(new StubSettingsStore(path));
            var vm = sp.GetRequiredService<MainViewModel>();
            Assert.DoesNotContain(vm.Departments, d => d.Department == Department.Admin);
            var eng = Assert.Single(vm.Departments, d => d.Department == Department.Engineering);
            Assert.Equal(eng, vm.SelectedDepartment);
            Assert.Equal(6, eng.Groups.Sum(g => g.Tools.Count));
            Assert.All(vm.Departments.Where(d => d.Department != Department.Engineering), d => Assert.True(d.IsPlaceholder));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Admin_tab_appears_for_admins()
    {
        var path = TempSettings();
        try
        {
            var store = new StubSettingsStore(path);
            store.Save(new Toolbox.Core.AppSettings { IsAdmin = true });
            using var sp = AppServices.Build(store);
            Assert.Contains(sp.GetRequiredService<MainViewModel>().Departments, d => d.Department == Department.Admin);
        }
        finally { File.Delete(path); }
    }
}

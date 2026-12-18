using Velopack;

namespace Toolbox.App;

/// <summary>
/// Entry point. Velopack must run first: during install, update and uninstall the installer starts the exe with
/// hook arguments, and <see cref="VelopackApp.Run"/> handles them and exits before any window is created.
/// </summary>
public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        VelopackApp.Build().Run();
        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}

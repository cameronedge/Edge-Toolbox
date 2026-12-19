using System.Windows;
using Toolbox.App.ViewModels.PdfViewer;
using Toolbox.App.Views;

namespace Toolbox.App.Services;

/// <summary>Opens PDFs in the in-app viewer window (one window per file; opening it again brings it to the front).</summary>
public sealed class PdfViewerLauncher(PdfViewerServices services)
{
    private readonly Dictionary<string, PdfViewerWindow> _open = new(StringComparer.OrdinalIgnoreCase);

    public void Open(string path)
    {
        var key = Path.GetFullPath(path);
        if (_open.TryGetValue(key, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }
        var vm = new PdfViewerViewModel(services);
        var window = new PdfViewerWindow(vm);
        if (Application.Current?.MainWindow is { IsLoaded: true } main && !ReferenceEquals(main, window)) window.Owner = main;
        _open[key] = window;
        window.Closed += (_, _) => _open.Remove(key);
        window.Show();
        _ = vm.OpenAsync(key);
    }
}

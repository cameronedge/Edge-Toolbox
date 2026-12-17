using System.Windows;
using Toolbox.App.ViewModels;

namespace Toolbox.App;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        FitToWorkArea();
    }

    public MainViewModel ViewModel => (MainViewModel)DataContext;

    /// <summary>
    /// At 150% scaling a 1080p screen is 1280x720 logical pixels, smaller than the default 1280x820:
    /// start no bigger than the work area (MinWidth/MinHeight 900x600 still fit).
    /// </summary>
    private void FitToWorkArea()
    {
        var area = SystemParameters.WorkArea;
        if (area.Width <= 0 || area.Height <= 0) return;
        if (Width > area.Width) Width = Math.Max(MinWidth, area.Width);
        if (Height > area.Height) Height = Math.Max(MinHeight, area.Height);
    }
}

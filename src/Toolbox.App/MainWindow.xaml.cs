using System.Windows;
using Toolbox.App.ViewModels;

namespace Toolbox.App;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    public MainViewModel ViewModel => (MainViewModel)DataContext;
}

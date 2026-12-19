using System.Windows;
using Toolbox.App.ViewModels;

namespace Toolbox.App.Views;

/// <summary>First-run setup wizard. The key goes from the PasswordBox straight to the key store and the box is cleared.</summary>
public partial class FirstRunWindow : Window
{
    public FirstRunWindow(FirstRunViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        vm.RequestClose += (_, _) => Close();
        Closed += (_, _) => vm.Dismissed();
        MaxHeight = SystemParameters.WorkArea.Height;
    }

    private FirstRunViewModel Vm => (FirstRunViewModel)DataContext;

    /// <summary>Moves a typed key into the key store and clears the box. False if it couldn't be saved.</summary>
    private bool SaveTypedKey()
    {
        if (KeyBox.SecurePassword.Length == 0) return true;
        try { Vm.EnterKey(KeyBox.Password); return true; }
        catch (Exception ex) { MessageBox.Show(this, "The key couldn't be saved: " + ex.Message, "Set up " + Brand.Name); return false; }
        finally { KeyBox.Clear(); }
    }

    private async void OnTestConnection(object sender, RoutedEventArgs e)
    {
        if (!SaveTypedKey()) return;
        ((FrameworkElement)sender).IsEnabled = false;
        try { await Vm.TestConnectionAsync(); }
        finally { ((FrameworkElement)sender).IsEnabled = true; }
    }

    private void OnNext(object sender, RoutedEventArgs e)
    {
        if (Vm.Step == FirstRunViewModel.KeyStep && !SaveTypedKey()) return;
        if (Vm.NextCommand.CanExecute(null)) Vm.NextCommand.Execute(null);
    }
}

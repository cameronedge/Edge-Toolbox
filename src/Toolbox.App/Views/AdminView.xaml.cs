using System.Windows;
using System.Windows.Controls;
using Toolbox.App.ViewModels.Admin;

namespace Toolbox.App.Views;

/// <summary>Admin toolbox page (Diagnostics, Usage &amp; cost, House rules, Log viewer, Library, Feature flags).</summary>
public partial class AdminView : UserControl
{
    public AdminView() => InitializeComponent();

    /// <summary>The GitHub update token goes from the PasswordBox to Credential Manager; the box is cleared.</summary>
    private void OnSaveToken(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not FlagsSectionViewModel vm) return;
        try { vm.SetToken(TokenBox.Password); }
        catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), "The token couldn't be saved: " + ex.Message, Brand.Name); }
        finally { TokenBox.Clear(); }
    }
}

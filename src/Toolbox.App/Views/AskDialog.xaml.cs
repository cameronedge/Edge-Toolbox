using System.Windows;
using System.Windows.Controls;
using Toolbox.Tools;

namespace Toolbox.App.Views;

public partial class AskDialog : Window
{
    public AskDialog(Question question)
    {
        InitializeComponent();
        QuestionText.Text = question.Text;
        OptionList.ItemsSource = question.Options;
        OtherPanel.Visibility = question.AllowOther ? Visibility.Visible : Visibility.Collapsed;
    }

    public string? Answer { get; private set; }

    private void OnOption(object sender, RoutedEventArgs e)
    {
        Answer = (string)((Button)sender).Content;
        DialogResult = true;
    }

    private void OnOther(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(OtherBox.Text)) { OtherBox.Focus(); return; }
        Answer = OtherBox.Text.Trim();
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}

using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Toolbox.App.ViewModels;

namespace Toolbox.App.Views;

public partial class ToolPageView : UserControl
{
    private ToolPageViewModel? _vm;

    public ToolPageView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach(DataContext as ToolPageViewModel);
    }

    private void Attach(ToolPageViewModel? vm)
    {
        if (_vm is not null)
        {
            _vm.Log.CollectionChanged -= OnLogChanged;
            _vm.PropertyChanged -= OnVmChanged;
        }
        _vm = vm;
        if (vm is null) return;
        vm.Log.CollectionChanged += OnLogChanged;
        vm.PropertyChanged += OnVmChanged;
        UpdateResultIcon();
    }

    private void OnLogChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Deferred: scrolling inside CollectionChanged re-enters the ListBox before it has seen the add.
        if (e.Action == NotifyCollectionChangedAction.Add)
            Dispatcher.BeginInvoke(() =>
            {
                if (LogList.Items.Count > 0) LogList.ScrollIntoView(LogList.Items[^1]);
            }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ToolPageViewModel.ResultOk)) UpdateResultIcon();
    }

    private void UpdateResultIcon()
    {
        var ok = _vm?.ResultOk == true;
        ResultIcon.Text = ok ? "" : "";
        ResultIcon.SetResourceReference(TextBlock.ForegroundProperty,
            ok ? "SystemFillColorSuccessBrush" : "SystemFillColorCautionBrush");
    }

    private void OnInputDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnInputDrop(object sender, DragEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: InputRowViewModel row } &&
            e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
            row.TryDrop(files[0]);
        e.Handled = true;
    }
}

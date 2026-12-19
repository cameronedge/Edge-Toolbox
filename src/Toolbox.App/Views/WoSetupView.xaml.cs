using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Toolbox.App.ViewModels;

namespace Toolbox.App.Views;

/// <summary>WO Setup assignment panel. Lines can be dragged onto a WO row.</summary>
public partial class WoSetupView : UserControl
{
    private const string DragFormat = "Toolbox.WoLines";
    private Point? _dragStart;

    public WoSetupView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is WoSetupViewModel vm)
            {
                TypeColumn.ItemsSource = vm.Types;
                TypeColumn.Visibility = vm.HasWoType ? Visibility.Visible : Visibility.Collapsed;
            }
        };
    }

    private WoSetupViewModel? Vm => DataContext as WoSetupViewModel;

    private void OnLinesMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = FindParent<CheckBox>(e.OriginalSource as DependencyObject) is null ? e.GetPosition(LineList) : null;
    }

    private void OnLinesMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStart is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
        var d = e.GetPosition(LineList) - start;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _dragStart = null;
        if (LineList.SelectedItems.Count == 0) return;
        DragDrop.DoDragDrop(LineList, new DataObject(DragFormat, LineList.SelectedItems.Cast<object>().ToList()), DragDropEffects.Link);
    }

    private void OnWoDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DragFormat) && RowUnder(e) is not null ? DragDropEffects.Link : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnWoDrop(object sender, DragEventArgs e)
    {
        if (Vm is null || !e.Data.GetDataPresent(DragFormat) || RowUnder(e) is not WoItem wo) return;
        var lines = (System.Collections.IList)e.Data.GetData(DragFormat);
        Vm.AssignTo(wo, lines);
        Vm.SelectedWo = wo;
    }

    private WoItem? RowUnder(DragEventArgs e) =>
        FindParent<DataGridRow>(WoGrid.InputHitTest(e.GetPosition(WoGrid)) as DependencyObject)?.Item as WoItem;

    private static T? FindParent<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null and not T) d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }
}

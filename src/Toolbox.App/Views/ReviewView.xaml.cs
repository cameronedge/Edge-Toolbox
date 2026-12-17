using System.Data;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Toolbox.App.ViewModels;

namespace Toolbox.App.Views;

/// <summary>Full-window review gate: one editable DataGrid per ReviewTable plus a flag list.</summary>
public partial class ReviewView : UserControl
{
    private DataGrid? _grid;

    public ReviewView() => InitializeComponent();

    private ReviewViewModel? Vm => DataContext as ReviewViewModel;

    private void OnGridLoaded(object sender, RoutedEventArgs e)
    {
        _grid = (DataGrid)sender;
        BuildColumns(_grid);
    }

    private void OnGridDataContextChanged(object sender, DependencyPropertyChangedEventArgs e) => BuildColumns((DataGrid)sender);

    private static void BuildColumns(DataGrid grid)
    {
        if (grid.DataContext is not ReviewTableViewModel t) return;
        if (grid.Tag == t) return;
        grid.Tag = t;
        grid.Columns.Clear();
        var wrap = new Style(typeof(TextBlock));
        wrap.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
        wrap.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        for (int i = 0; i < t.Columns.Count; i++)
        {
            var name = t.Columns[i];
            var ro = t.ReadOnlyColumns.Contains(name);
            var isLong = name.Contains("DESC", StringComparison.OrdinalIgnoreCase) || t.Columns.Count == 1;
            grid.Columns.Add(new DataGridTextColumn
            {
                Header = ro ? name + " (locked)" : name,
                Binding = new Binding(ReviewTableViewModel.Key(i)) { UpdateSourceTrigger = UpdateSourceTrigger.LostFocus },
                IsReadOnly = ro,
                ElementStyle = wrap,
                Width = isLong ? new DataGridLength(1, DataGridLengthUnitType.Star) : DataGridLength.SizeToHeader,
                MinWidth = isLong ? 240 : 70,
            });
        }
    }

    private void CommitEdits()
    {
        _grid?.CommitEdit(DataGridEditingUnit.Row, true);
        foreach (var t in Vm?.Tables ?? []) t.View.Cast<DataRowView>().Where(r => r.IsEdit).ToList().ForEach(r => r.EndEdit());
    }

    private void OnApprove(object sender, RoutedEventArgs e)
    {
        CommitEdits();
        Vm?.ApproveCommand.Execute(null);
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        _grid?.CancelEdit();
        Vm?.CancelCommand.Execute(null);
    }

    private void OnFlagSelected(object sender, SelectionChangedEventArgs e)
    {
        if (FlagList.SelectedItem is not FlagItem f || Vm is null) return;
        Vm.SelectedTable = f.Table;
        Dispatcher.BeginInvoke(() =>
        {
            if (_grid is null) return;
            var rv = f.Table.View.Cast<DataRowView>().FirstOrDefault(r => r.Row == f.Row);
            if (rv is null) return;
            _grid.SelectedItem = rv;
            _grid.ScrollIntoView(rv);
            _grid.Focus();
        }, System.Windows.Threading.DispatcherPriority.Background);
    }
}

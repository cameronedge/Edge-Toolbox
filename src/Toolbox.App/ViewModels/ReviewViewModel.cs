using System.Collections.ObjectModel;
using System.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Toolbox.Tools;

namespace Toolbox.App.ViewModels;

/// <summary>
/// One ReviewTable as an editable DataTable. Columns are stored as c0..cN (so names like "U/M" or
/// "MAT'L #" don't break WPF binding paths) plus a hidden flag column.
/// </summary>
public sealed class ReviewTableViewModel
{
    public const string FlagColumn = "__flag";

    public ReviewTableViewModel(ReviewTable source)
    {
        Title = source.Title;
        Columns = source.Columns;
        ReadOnlyColumns = new HashSet<string>(source.ReadOnlyColumns, StringComparer.OrdinalIgnoreCase);
        Table = new DataTable(source.Title);
        for (int i = 0; i < Columns.Count; i++)
            Table.Columns.Add(Key(i), typeof(string)).Caption = Columns[i];
        Table.Columns.Add(FlagColumn, typeof(string));
        for (int r = 0; r < source.Rows.Count; r++)
        {
            var row = Table.NewRow();
            for (int i = 0; i < Columns.Count; i++)
                row[i] = source.Rows[r].TryGetValue(Columns[i], out var v) ? v : "";
            row[FlagColumn] = source.Flags.TryGetValue(r, out var f) ? f : "";
            Table.Rows.Add(row);
        }
    }

    public string Title { get; }
    public IReadOnlyList<string> Columns { get; }
    public ISet<string> ReadOnlyColumns { get; }
    public DataTable Table { get; }
    public DataView View => Table.DefaultView;

    public static string Key(int i) => "c" + i;

    public IEnumerable<DataRow> LiveRows => Table.Rows.Cast<DataRow>().Where(r => r.RowState != DataRowState.Deleted);

    public ReviewTable ToReviewTable()
    {
        var rows = new List<Dictionary<string, string>>();
        var flags = new Dictionary<int, string>();
        foreach (var r in LiveRows)
        {
            var d = new Dictionary<string, string>();
            for (int i = 0; i < Columns.Count; i++) d[Columns[i]] = r[i] as string ?? "";
            if (r[FlagColumn] is string f && f.Length > 0) flags[rows.Count] = f;
            rows.Add(d);
        }
        return new ReviewTable { Title = Title, Columns = Columns, Rows = rows, Flags = flags, ReadOnlyColumns = [.. ReadOnlyColumns] };
    }
}

public sealed record FlagItem(ReviewTableViewModel Table, DataRow Row, string Text)
{
    public string Where => $"{Table.Title}, row {Table.LiveRows.ToList().IndexOf(Row) + 1}";
    public string RowLabel => Table.Columns.Count > 0 ? Row[0] as string ?? "" : "";
}

/// <summary>Full-window review gate. Completes <see cref="Result"/> on Approve / Cancel.</summary>
public sealed partial class ReviewViewModel : ObservableObject
{
    private readonly TaskCompletionSource<ReviewResult> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly Stack<(DataRow Row, int Column, object Old)> _undo = new();
    private bool _undoing;

    public ReviewViewModel(string gate, IReadOnlyList<ReviewTable> tables)
    {
        Gate = gate;
        foreach (var t in tables)
        {
            var vm = new ReviewTableViewModel(t);
            vm.Table.ColumnChanging += OnCellChanging;
            Tables.Add(vm);
        }
        SelectedTable = Tables.FirstOrDefault();
        RefreshFlags();
    }

    /// <summary>Cell edits that Ctrl+Z can take back (newest first). Flag column changes aren't recorded.</summary>
    public int UndoCount => _undo.Count;

    private void OnCellChanging(object sender, DataColumnChangeEventArgs e)
    {
        if (_undoing || e.Column is null || e.Column.ColumnName == ReviewTableViewModel.FlagColumn) return;
        var old = e.Row.RowState == DataRowState.Detached ? DBNull.Value : e.Row[e.Column];
        if (Equals(old, e.ProposedValue) || (old is DBNull && e.ProposedValue is "")) return;
        _undo.Push((e.Row, e.Column.Ordinal, old));
        UndoCommand.NotifyCanExecuteChanged();
    }

    private bool CanUndo() => _undo.Count > 0;

    /// <summary>Takes back the last cell edit (skips edits on rows deleted since).</summary>
    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo()
    {
        while (_undo.Count > 0)
        {
            var (row, col, old) = _undo.Pop();
            if (row.RowState is DataRowState.Deleted or DataRowState.Detached) continue;
            _undoing = true;
            try { row[col] = old; }
            finally { _undoing = false; }
            SelectedTable = Tables.FirstOrDefault(t => t.Table == row.Table) ?? SelectedTable;
            break;
        }
        UndoCommand.NotifyCanExecuteChanged();
    }

    public string Gate { get; }
    public string Title => "Review: " + Humanize(Gate);
    public ObservableCollection<ReviewTableViewModel> Tables { get; } = [];
    public ObservableCollection<FlagItem> FlagItems { get; } = [];
    public Task<ReviewResult> Result => _tcs.Task;

    [ObservableProperty] public partial ReviewTableViewModel? SelectedTable { get; set; }
    [ObservableProperty] public partial string FlagSummary { get; private set; } = "";

    public void RefreshFlags()
    {
        FlagItems.Clear();
        foreach (var t in Tables)
            foreach (var r in t.LiveRows)
                if (r[ReviewTableViewModel.FlagColumn] is string f && f.Length > 0)
                    FlagItems.Add(new FlagItem(t, r, f));
        FlagSummary = FlagItems.Count == 0 ? "No flagged rows." : $"{FlagItems.Count} flagged row(s) to check.";
    }

    [RelayCommand]
    private void AddRow()
    {
        if (SelectedTable is null) return;
        var row = SelectedTable.Table.NewRow();
        for (int i = 0; i < SelectedTable.Columns.Count; i++) row[i] = "";
        row[ReviewTableViewModel.FlagColumn] = "";
        SelectedTable.Table.Rows.Add(row);
    }

    [RelayCommand]
    private void DeleteRows(System.Collections.IList? selected)
    {
        if (selected is null) return;
        foreach (var rv in selected.OfType<DataRowView>().ToList()) rv.Row.Delete(); // safe-write-ok: removes an in-memory grid row, not a file
        RefreshFlags();
    }

    [RelayCommand]
    private void ResolveFlag(FlagItem? item)
    {
        if (item is null) return;
        item.Row[ReviewTableViewModel.FlagColumn] = "";
        RefreshFlags();
    }

    [RelayCommand]
    private void Approve() =>
        _tcs.TrySetResult(new ReviewResult(true, Tables.Select(t => t.ToReviewTable()).ToList()));

    [RelayCommand]
    private void Cancel() =>
        _tcs.TrySetResult(new ReviewResult(false, Tables.Select(t => t.ToReviewTable()).ToList()));

    internal void Abort() => _tcs.TrySetCanceled();

    private static string Humanize(string s) =>
        System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(s.Replace('-', ' ').Replace('_', ' '));
}

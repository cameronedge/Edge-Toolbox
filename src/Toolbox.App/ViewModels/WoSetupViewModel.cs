using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Toolbox.Tools.WoSetup;

namespace Toolbox.App.ViewModels;

/// <summary>One narrative row in the assignment panel (headings are shown as group titles).</summary>
public sealed partial class WoLineItem : ObservableObject
{
    public WoLineItem(WoLine line, string wo)
    {
        Line = line;
        Wo = wo;
    }

    public WoLine Line { get; }
    public int Row => Line.Row;
    public bool IsHeading => Line.IsHeading;
    public string Description => Line.Description.Length > 0 ? Line.Description : "No description";
    public string Area => Line.Area;
    public string ScopeCode => Line.ScopeCode;
    public string Uom => Line.Uom;
    public string Quantity => Line.Quantity;
    public string Section => Line.Section;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsUnassigned), nameof(IsNa))]
    public partial string Wo { get; set; }

    [ObservableProperty] public partial bool IsChecked { get; set; }

    public bool IsUnassigned => !IsHeading && Wo.Trim().Length == 0;
    public bool IsNa => WoSetupRules.IsNa(Wo);
}

/// <summary>One WO in the right-hand list.</summary>
public sealed partial class WoItem : ObservableObject
{
    [ObservableProperty] public partial string Number { get; set; } = "";

    /// <summary>Raised when the number is edited (old, new) so the lines that use it follow.</summary>
    public event Action<WoItem, string, string>? Renamed;

    partial void OnNumberChanged(string oldValue, string newValue)
    {
        if (!string.Equals(oldValue?.Trim(), newValue?.Trim(), StringComparison.OrdinalIgnoreCase) && oldValue is { Length: > 0 })
            Renamed?.Invoke(this, oldValue.Trim(), (newValue ?? "").Trim().ToUpperInvariant());
    }

    [ObservableProperty] public partial string Description { get; set; } = "";
    [ObservableProperty] public partial string Type { get; set; } = "";
    [ObservableProperty] public partial bool FloorPlan { get; set; }
    [ObservableProperty] public partial int LineCount { get; set; }
    [ObservableProperty] public partial string Problem { get; set; } = "";

    /// <summary>Adj Eng Hours to write; editable. Starts as the builder's typed value for an existing WO.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HoursTip))] public partial double? AdjHours { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HoursTip))] public partial string AdjBasis { get; set; } = "";
    /// <summary>The hours came from Estimate hours and have not been edited since.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HoursTip))] public partial bool IsEstimate { get; set; }

    private bool _settingEstimate;

    partial void OnAdjHoursChanged(double? value)
    {
        if (_settingEstimate) return;
        IsEstimate = false; // the user typed or cleared it
        if (value is null) AdjBasis = "";
    }

    public void SetEstimate(double hours, string basis)
    {
        _settingEstimate = true;
        try { AdjHours = hours; } finally { _settingEstimate = false; }
        AdjBasis = basis;
        IsEstimate = true;
    }

    public string? HoursTip => AdjBasis.Length == 0 ? null : (IsEstimate ? "Estimate: " : "Edited. Estimate basis: ") + AdjBasis;

    public WoSpec ToSpec() => new(Number.Trim().ToUpperInvariant(), Description.Trim(), Type.Trim(), FloorPlan, AdjHours, AdjBasis);
}

/// <summary>
/// The WO assignment gate: scope lines on the left (grouped under their headings), WOs on the right. Lines can be
/// assigned in bulk, marked NA, quick-filled one WO per section, or grouped by Claude's suggestion. Writing is blocked
/// until every line is assigned or NA and the WO numbers are unique.
/// </summary>
public sealed partial class WoSetupViewModel : ObservableObject
{
    private readonly WoSetupSession _session;
    private readonly TaskCompletionSource<WoAssignment?> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public WoSetupViewModel(WoSetupSession session)
    {
        _session = session;
        foreach (var l in session.Lines)
            Lines.Add(new WoLineItem(l, session.Assignments.TryGetValue(l.Row, out var a) ? a : l.IsHeading ? l.ExistingWo : ""));
        foreach (var w in session.WorkOrders) { var it = FromSpec(w); Hook(it); WorkOrders.Add(it); }
        Style = session.Style;
        NumberHeadings = session.Style == WoGroupingStyle.ByRoom;
        LevelsText = string.Join(", ", session.DetectedLevels);
        NewType = session.HasWoType ? WoTypes.DraftAndProd : "";
        foreach (var l in Lines) l.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(WoLineItem.Wo)) Refresh(); };
        WorkOrders.CollectionChanged += (_, _) => Refresh();
        Refresh();
    }

    public string Title => "WO Setup: " + _session.NarrativeName;
    public ObservableCollection<WoLineItem> Lines { get; } = [];
    public ObservableCollection<WoItem> WorkOrders { get; } = [];
    public ObservableCollection<string> Problems { get; } = [];
    public ObservableCollection<string> SuggestionNotes { get; } = [];
    public IReadOnlyList<string> Types => _session.HasWoType ? WoTypes.All : [];
    public bool HasWoType => _session.HasWoType;
    public bool CanSuggest => _session.Suggest is not null;
    public bool CanEstimate => _session.Estimate is not null;

    private const string SuggestHelp = "Claude proposes WOs for the lines that have none. Descriptions, areas, scope codes and drawing refs only; no pricing.";
    private const string EstimateHelp = "Claude estimates drafting hours for the WOs that have none, from their scope lines only. Edit or clear any before writing.";
    /// <summary>The Suggest button's tooltip, with its estimated Claude cost for the lines that still need a WO.</summary>
    [ObservableProperty] public partial string SuggestTip { get; private set; } = SuggestHelp;
    /// <summary>The Estimate hours button's tooltip, with its estimated Claude cost for the WOs without hours.</summary>
    [ObservableProperty] public partial string EstimateTip { get; private set; } = EstimateHelp;

    private void UpdateCostTips(IReadOnlyDictionary<int, string> a)
    {
        SuggestTip = WithCost(SuggestHelp, () => _session.SuggestCost?.Invoke(Style, Specs, a));
        EstimateTip = WithCost(EstimateHelp, () => _session.EstimateCost?.Invoke(
            WorkOrders.Where(w => w.Number.Trim().Length > 0 && (w.AdjHours is null || w.IsEstimate)).Select(w => w.ToSpec()).ToList(), a));
    }

    private static string WithCost(string help, Func<Toolbox.Claude.CostEstimate?> cost)
    {
        try { return cost() is { IsEmpty: false } e ? help + "\n" + e.Summary + "\n" + e.Breakdown : help; }
        catch (Exception) { return help; }
    }
    public IReadOnlyList<WoGroupingStyle> Styles { get; } = [WoGroupingStyle.ByRoom, WoGroupingStyle.ByElement];
    public IReadOnlyList<string> Prefixes { get; } = ["A", "U", "F"];
    public Task<WoAssignment?> Result => _tcs.Task;

    [ObservableProperty] public partial WoItem? SelectedWo { get; set; }
    [ObservableProperty] public partial WoGroupingStyle Style { get; set; }
    partial void OnStyleChanged(WoGroupingStyle value) => UpdateCostTips(Assignments());
    [ObservableProperty] public partial bool NumberHeadings { get; set; }
    [ObservableProperty] public partial string LevelsText { get; set; } = "";
    [ObservableProperty] public partial string NewPrefix { get; set; } = "A";
    [ObservableProperty] public partial string NewType { get; set; } = "";
    [ObservableProperty] public partial int UnassignedCount { get; private set; }
    [ObservableProperty] public partial string Status { get; private set; } = "";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(WriteCommand))] public partial bool CanWrite { get; private set; }
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SuggestCommand), nameof(EstimateHoursCommand))] public partial bool IsBusy { get; private set; }

    private static WoItem FromSpec(WoSpec w) =>
        new() { Number = w.Number, Description = w.Description, Type = w.Type, FloorPlan = w.FloorPlan, AdjHours = w.AdjHours, AdjBasis = w.AdjBasis };

    public IReadOnlyList<WoSpec> Specs => WorkOrders.Select(w => w.ToSpec()).ToList();

    public Dictionary<int, string> Assignments() =>
        Lines.Where(l => !l.IsHeading && l.Wo.Trim().Length > 0).ToDictionary(l => l.Row, l => l.IsNa ? WoSetupRules.NoWo : l.Wo.Trim().ToUpperInvariant());

    /// <summary>Recounts lines, flags duplicates and unassigned lines, and decides whether Write is allowed.</summary>
    public void Refresh()
    {
        var a = Assignments();
        var check = _session.Validate(Specs, a);
        UnassignedCount = check.Unassigned.Count;
        UpdateCostTips(a);
        foreach (var w in WorkOrders)
        {
            var no = w.Number.Trim();
            w.LineCount = a.Values.Count(v => v.Equals(no, StringComparison.OrdinalIgnoreCase));
            w.Problem = check.Duplicates.Contains(no, StringComparer.OrdinalIgnoreCase) ? "Duplicate number"
                : check.BadNumbers.Contains(no.Length == 0 ? "a blank number" : no) ? "Not a WO number"
                : check.MissingDescriptions.Contains(w.Number) ? "Needs a description"
                : check.EmptyWorkOrders.Contains(w.Number) ? "No lines yet" : "";
        }
        Problems.Clear();
        foreach (var p in check.Problems()) Problems.Add(p);
        CanWrite = check.CanWrite;
        Status = UnassignedCount == 0 ? "Every line has a WO or NA." : $"{UnassignedCount} line(s) still need a WO or NA.";
    }

    private IEnumerable<WoLineItem> Targets(System.Collections.IList? selected)
    {
        var set = new HashSet<WoLineItem>(Lines.Where(l => l.IsChecked));
        foreach (var x in selected?.OfType<WoLineItem>() ?? []) set.Add(x);
        // A checked/selected heading stands for every line under it.
        foreach (var h in set.Where(x => x.IsHeading).ToList())
            foreach (var l in LinesUnder(h)) set.Add(l);
        return set.Where(x => !x.IsHeading);
    }

    public IEnumerable<WoLineItem> LinesUnder(WoLineItem heading)
    {
        int i = Lines.IndexOf(heading);
        for (int j = i + 1; j < Lines.Count && !Lines[j].IsHeading; j++) yield return Lines[j];
    }

    private void Uncheck() { foreach (var l in Lines) l.IsChecked = false; }

    /// <summary>Assigns the checked/selected lines to <paramref name="wo"/> (or the selected WO).</summary>
    [RelayCommand]
    public void AssignSelected(System.Collections.IList? selected) => AssignTo(SelectedWo, selected);

    public void AssignTo(WoItem? wo, System.Collections.IList? selected)
    {
        if (wo is null || wo.Number.Trim().Length == 0) return;
        foreach (var l in Targets(selected)) l.Wo = wo.Number.Trim().ToUpperInvariant();
        Uncheck();
    }

    [RelayCommand]
    public void MarkNa(System.Collections.IList? selected)
    {
        foreach (var l in Targets(selected)) l.Wo = WoSetupRules.NoWo;
        Uncheck();
    }

    [RelayCommand]
    public void ClearAssignment(System.Collections.IList? selected)
    {
        foreach (var l in Targets(selected)) l.Wo = "";
        Uncheck();
    }

    [RelayCommand]
    public void SelectUnassigned()
    {
        foreach (var l in Lines) l.IsChecked = l.IsUnassigned;
    }

    [RelayCommand]
    public void AddWo()
    {
        var prefix = (NewPrefix ?? "A").Trim().ToUpperInvariant();
        if (prefix.Length == 0) prefix = "A";
        var item = new WoItem { Number = WoSetupRules.Next(prefix, WorkOrders.Select(w => w.Number)), Type = NewType, FloorPlan = prefix == "F" };
        Hook(item);
        WorkOrders.Add(item);
        SelectedWo = item;
    }

    /// <summary>Adds a level run: prefix-L1.. (U-21 style) for the level typed in the levels box (the first one).</summary>
    [RelayCommand]
    public void AddLevelWo()
    {
        var level = WoSetupRules.ParseLevels(LevelsText).FirstOrDefault();
        if (level <= 0 || level > 9) return;
        var prefix = (NewPrefix ?? "U").Trim().ToUpperInvariant();
        var item = new WoItem { Number = WoSetupRules.Next(prefix, WorkOrders.Select(w => w.Number), level), Description = $"@ Level {level}", Type = NewType };
        Hook(item);
        WorkOrders.Add(item);
        SelectedWo = item;
    }

    private void Hook(WoItem item)
    {
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(WoItem.LineCount) or nameof(WoItem.Problem)) return;
            Refresh();
        };
        item.Renamed += (_, old, now) =>
        {
            foreach (var l in Lines.Where(l => l.Wo.Trim().Equals(old, StringComparison.OrdinalIgnoreCase))) l.Wo = now;
        };
    }

    /// <summary>Deletes the selected WO; its lines become unassigned.</summary>
    [RelayCommand]
    public void DeleteWo()
    {
        if (SelectedWo is not { } w) return;
        foreach (var l in Lines.Where(l => l.Wo.Trim().Equals(w.Number.Trim(), StringComparison.OrdinalIgnoreCase))) l.Wo = "";
        WorkOrders.Remove(w);
        SelectedWo = WorkOrders.FirstOrDefault();
    }

    /// <summary>Renames a WO number everywhere it is used.</summary>
    public void Rename(WoItem wo, string newNumber)
    {
        wo.Number = newNumber.Trim().ToUpperInvariant(); // the Renamed event moves the lines along
        Refresh();
    }

    /// <summary>Renumbers the new-prefix WOs in narrative order (level runs keep their level digit).</summary>
    [RelayCommand]
    public void Renumber()
    {
        var prefix = (NewPrefix ?? "A").Trim().ToUpperInvariant();
        var map = WoSetupRules.Renumber(prefix, Specs, Assignments());
        // Two passes so A-02 -> A-01 and A-01 -> A-02 don't collide.
        var items = WorkOrders.Where(w => map.ContainsKey(w.Number.Trim())).ToList();
        var tmp = items.ToDictionary(w => w, w => "~" + w.Number.Trim());
        foreach (var w in items) Rename(w, tmp[w]);
        foreach (var w in items) Rename(w, map[tmp[w][1..]]);
        SortWos();
    }

    [RelayCommand]
    public void SortWos()
    {
        var sorted = WoSetupRules.SortForBuilder(Specs).ToList();
        var items = sorted.Select(s => WorkOrders.First(w => w.ToSpec() == s)).ToList();
        for (int i = 0; i < items.Count; i++)
        {
            int at = WorkOrders.IndexOf(items[i]);
            if (at != i) WorkOrders.Move(at, i);
        }
    }

    /// <summary>One WO per section/room heading for the lines that have none.</summary>
    [RelayCommand]
    public void QuickFill()
    {
        var prefix = (NewPrefix ?? "A").Trim().ToUpperInvariant();
        var (added, a) = WoSetupRules.OnePerSection(_session.Lines, Specs, Assignments(), prefix.Length == 0 ? "A" : prefix, NewType);
        foreach (var w in added) { var it = FromSpec(w); Hook(it); WorkOrders.Add(it); }
        foreach (var l in Lines.Where(l => !l.IsHeading && l.IsUnassigned && a.ContainsKey(l.Row))) l.Wo = a[l.Row];
    }

    /// <summary>F-01.. "Level N FP" for the levels in the box (found in the narrative, or typed).</summary>
    [RelayCommand]
    public void AddFloorPlans()
    {
        foreach (var w in WoSetupRules.FloorPlanWos(WoSetupRules.ParseLevels(LevelsText), Specs, HasWoType ? WoTypes.Draft : ""))
        {
            var it = FromSpec(w);
            Hook(it);
            WorkOrders.Add(it);
        }
        SortWos();
    }

    private bool CanSuggestNow() => CanSuggest && !IsBusy;

    /// <summary>Asks Claude to group the lines that have no WO yet. Nothing already assigned is changed.</summary>
    [RelayCommand(CanExecute = nameof(CanSuggestNow))]
    public async Task SuggestAsync()
    {
        if (_session.Suggest is null) return;
        IsBusy = true;
        SuggestionNotes.Clear();
        Status = "Claude is grouping the lines that have no WO...";
        try
        {
            var s = await _session.Suggest(Style, Specs, Assignments(), CancellationToken.None);
            ApplySuggestion(s);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SuggestionNotes.Add("The suggestion failed: " + ex.Message);
        }
        finally { IsBusy = false; Refresh(); }
    }

    public void ApplySuggestion(WoSuggestion s)
    {
        foreach (var w in s.WorkOrders.Where(w => !WorkOrders.Any(x => x.Number.Trim().Equals(w.Number, StringComparison.OrdinalIgnoreCase))))
        {
            var it = FromSpec(_session.HasWoType ? w : w with { Type = "" });
            Hook(it);
            WorkOrders.Add(it);
        }
        foreach (var l in Lines.Where(l => l.IsUnassigned && s.Assignments.ContainsKey(l.Row))) l.Wo = s.Assignments[l.Row];
        foreach (var n in s.Notes) SuggestionNotes.Add(n);
        if (s.DroppedCells > 0) SuggestionNotes.Add($"{s.DroppedCells} cell(s) holding '$' were not sent to Claude.");
    }

    private bool CanEstimateNow() => CanEstimate && !IsBusy;

    /// <summary>
    /// Asks Claude for drafting hours of the WOs that have none (or only an unedited estimate). Typed hours, the
    /// builder's existing values and the user's edits are never replaced. The results stay editable before writing.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanEstimateNow))]
    public async Task EstimateHoursAsync()
    {
        if (_session.Estimate is null) return;
        var targets = WorkOrders.Where(w => w.Number.Trim().Length > 0 && (w.AdjHours is null || w.IsEstimate)).ToList();
        SuggestionNotes.Clear();
        if (targets.Count == 0)
        {
            SuggestionNotes.Add("Every WO already has hours. Clear a WO's hours to estimate it again.");
            return;
        }
        IsBusy = true;
        Status = $"Claude is estimating drafting hours for {targets.Count} WO(s)...";
        try
        {
            var r = await _session.Estimate(targets.Select(t => t.ToSpec()).ToList(), Assignments(), CancellationToken.None);
            ApplyEstimates(r, targets);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SuggestionNotes.Add("The hours estimate failed: " + ex.Message);
        }
        finally { IsBusy = false; Refresh(); }
    }

    public void ApplyEstimates(WoEstimateResult r, IReadOnlyList<WoItem>? targets = null)
    {
        int n = 0;
        foreach (var w in targets ?? WorkOrders.Where(w => w.AdjHours is null || w.IsEstimate).ToList())
            if (r.Estimates.TryGetValue(w.Number.Trim(), out var e)) { w.SetEstimate(e.Hours, e.Basis); n++; }
        SuggestionNotes.Add($"Hours estimated for {n} WO(s). Check them in the Adj Eng Hours column; edit or clear any before writing.");
        foreach (var x in r.Notes) SuggestionNotes.Add(x);
        if (r.DroppedCells > 0) SuggestionNotes.Add($"{r.DroppedCells} cell(s) holding '$' were not sent to Claude.");
    }

    /// <summary>Clears the hours that came from Estimate hours and were not edited.</summary>
    [RelayCommand]
    public void ClearEstimates()
    {
        foreach (var w in WorkOrders.Where(w => w.IsEstimate)) w.AdjHours = null;
    }

    [RelayCommand(CanExecute = nameof(CanWrite))]
    public void Write()
    {
        Refresh();
        if (!CanWrite) return;
        _tcs.TrySetResult(new WoAssignment(Specs, Assignments(), NumberHeadings));
    }

    [RelayCommand]
    public void Cancel() => _tcs.TrySetResult(null);

    internal void Abort() => _tcs.TrySetCanceled();
}

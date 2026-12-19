using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Toolbox.Core;
using Toolbox.Tools.Scope;

namespace Toolbox.App.ViewModels;

/// <summary>One tick box of the scope checklist.</summary>
public sealed partial class ScopeItemViewModel : ObservableObject
{
    public ScopeItemViewModel(ScopeKind kind, string key, ScopeItem? item, string? sheet)
    {
        Kind = kind;
        Key = key;
        Item = item;
        Sheet = sheet;
        IsChecked = item?.InScope == true;
    }

    public ScopeKind Kind { get; }
    public string Key { get; }
    public ScopeItem? Item { get; }
    /// <summary>The schedule sheet that prints it, or null when the schedule doesn't show it.</summary>
    public string? Sheet { get; }
    public bool OnSchedule => Sheet is not null;

    [ObservableProperty] public partial bool IsChecked { get; set; }

    public bool Changed => IsChecked != (Item?.InScope == true);

    /// <summary>"narrative", "takeoff", "schedule", "added".</summary>
    public string SourceText => Changed ? "you" : Item?.Source switch
    {
        ScopeSource.Narrative => "narrative",
        ScopeSource.Takeoff => "takeoff",
        ScopeSource.User => "you",
        ScopeSource.Schedule => "schedule",
        _ => "schedule",
    };

    public string Tooltip
    {
        get
        {
            var parts = new List<string> { $"Source: {SourceText}" };
            if (Item is not null && !Item.InScope) parts.Add("Status: " + OutOfScope.StatusLabel(Item.Status));
            parts.Add(OnSchedule ? $"On sheet {Sheet}" : "Not found on the schedule");
            if (Item?.Evidence is { Length: > 0 } e) parts.Add(e);
            return string.Join("\n", parts);
        }
    }

    partial void OnIsCheckedChanged(bool value)
    {
        OnPropertyChanged(nameof(SourceText));
        OnPropertyChanged(nameof(Tooltip));
    }

    /// <summary>The item to save: ticked = in scope; unticked keeps an excluded / VE / by-others status, else excluded.</summary>
    public ScopeItem ToItem()
    {
        if (!Changed && Item is not null) return Item;
        var status = IsChecked ? ScopeItemStatus.InScope
            : Item is { InScope: false } i ? i.Status : ScopeItemStatus.Excluded;
        var source = Changed ? ScopeSource.User : Item?.Source ?? ScopeSource.Schedule;
        var evidence = Changed ? (IsChecked ? "ticked on the scope panel" : "unticked on the scope panel")
            : Item?.Evidence ?? (OnSchedule ? $"on sheet {Sheet}" : "");
        return new ScopeItem(Kind, Key, status, source, evidence);
    }
}

/// <summary>A group of the checklist (Doors, Hardware sets, Materials).</summary>
public sealed partial class ScopeGroupViewModel(string title, ScopeKind kind) : ObservableObject
{
    public string Title { get; } = title;
    public ScopeKind Kind { get; } = kind;
    public ObservableCollection<ScopeItemViewModel> Items { get; } = [];
    [ObservableProperty] public partial string CountText { get; set; } = "";

    public void Recount() => CountText = $"{Items.Count(i => i.IsChecked)} of {Items.Count} in scope";
}

/// <summary>
/// The Scope panel on a tool page, beside the cost estimate: the proposed scope (narrative + schedule, built locally,
/// free), the user's ticks, what the schedule shows outside the scope and the reverse, typed additions and Confirm.
/// Confirm saves scope.json through the safe writer; "Use the saved scope" scopes the run and the estimate.
/// </summary>
public sealed partial class ScopePanelViewModel : ObservableObject
{
    private readonly ISafeFileWriter _writer;
    private ScopeProposal? _proposal;

    public ScopePanelViewModel(ScopeDomain domain, ISafeFileWriter writer)
    {
        Domain = domain;
        _writer = writer;
        KindOptions = domain == ScopeDomain.Doors ? ["Door", "Hardware set"] : ["Tag"];
        NewItemKind = KindOptions[0];
    }

    public ScopeDomain Domain { get; }
    public IProjectContext? Project { get; set; }
    public ObservableCollection<ScopeGroupViewModel> Groups { get; } = [];
    public ObservableCollection<string> NotInScope { get; } = [];
    public ObservableCollection<string> NotFound { get; } = [];
    public ObservableCollection<string> Notes { get; } = [];
    public IReadOnlyList<string> KindOptions { get; }

    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial bool HasProposal { get; private set; }
    [ObservableProperty] public partial bool IsConfirmed { get; private set; }
    /// <summary>A scope.json exists for the project (confirmed here or in another tool).</summary>
    [ObservableProperty] public partial bool HasSaved { get; private set; }
    [ObservableProperty] public partial bool UseSaved { get; set; }
    [ObservableProperty] public partial string StatusText { get; private set; } = "";
    [ObservableProperty] public partial string NewItemText { get; set; } = "";
    [ObservableProperty] public partial string NewItemKind { get; set; }
    [ObservableProperty] public partial string? Error { get; private set; }

    public bool HasNotInScope => NotInScope.Count > 0;
    public bool HasNotFound => NotFound.Count > 0;
    public bool HasNotes => Notes.Count > 0;

    /// <summary>Raised when the scope was confirmed or "Use the saved scope" changed (the page re-estimates).</summary>
    public event EventHandler? ScopeChanged;

    partial void OnUseSavedChanged(bool value) => ScopeChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>The run / estimate options for the current state.</summary>
    public IReadOnlyDictionary<string, string> Options =>
        UseSaved && IsConfirmed ? new Dictionary<string, string> { [ScopeOptions.Key] = ScopeOptions.UseSaved } : new Dictionary<string, string>();

    public void Clear()
    {
        _proposal = null;
        Groups.Clear(); NotInScope.Clear(); NotFound.Clear(); Notes.Clear();
        HasProposal = false;
        IsConfirmed = false;
        UseSaved = false;
        StatusText = "";
        Raise();
    }

    public void SetBusy(bool busy)
    {
        IsBusy = busy;
        if (busy) StatusText = "Checking the scope…";
    }

    /// <summary>Shows a proposal (from the tool's local scope check).</summary>
    public void Show(ScopeProposal? p)
    {
        IsBusy = false;
        Groups.Clear(); NotInScope.Clear(); NotFound.Clear(); Notes.Clear();
        _proposal = p;
        HasProposal = p is not null;
        if (p is null)
        {
            IsConfirmed = false;
            StatusText = "";
            Raise();
            return;
        }
        foreach (var kind in p.Kinds)
        {
            var g = new ScopeGroupViewModel(GroupTitle(kind), kind);
            var inv = p.Inventory.Of(kind);
            var keys = inv.Keys.Concat(p.Scope.Of(kind).Select(i => i.Key)).Distinct(StringComparer.OrdinalIgnoreCase).Order(KeyOrder.Instance);
            foreach (var k in keys)
                Add(g, new ScopeItemViewModel(kind, k, p.Scope.Find(kind, k), inv.TryGetValue(k, out var s) ? s : null));
            g.Recount();
            Groups.Add(g);
        }
        foreach (var n in p.Notes) Notes.Add(n);
        bool confirmed = p.Scope.IsConfirmedFor(Domain);
        IsConfirmed = confirmed;
        HasSaved = Project is not null && File.Exists(ScopeStore.PathFor(Project));
        UseSaved = confirmed;
        StatusText = confirmed ? $"Confirmed {p.Scope.Confirmed:M/d/yyyy}" : HasSaved ? "Saved scope loaded; confirm it for this tool" : "Not confirmed";
        Recalc();
    }

    private void Add(ScopeGroupViewModel g, ScopeItemViewModel item)
    {
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ScopeItemViewModel.IsChecked)) return;
            g.Recount();
            if (IsConfirmed) { IsConfirmed = false; UseSaved = false; StatusText = "Changed; confirm to save"; }
            Recalc();
        };
        g.Items.Add(item);
    }

    private static string GroupTitle(ScopeKind k) => k switch
    {
        ScopeKind.Door => "Doors",
        ScopeKind.HardwareSet => "Hardware sets",
        _ => "Materials and hardware",
    };

    private void Recalc()
    {
        NotInScope.Clear(); NotFound.Clear();
        foreach (var g in Groups)
        {
            var outside = g.Items.Where(i => i.OnSchedule && !i.IsChecked).Select(i => i.Key).ToList();
            var missing = g.Items.Where(i => !i.OnSchedule && i.IsChecked).Select(i => i.Key).ToList();
            if (outside.Count > 0) NotInScope.Add($"{g.Title}: {string.Join(", ", outside)}");
            if (missing.Count > 0) NotFound.Add($"{g.Title}: {string.Join(", ", missing)}");
        }
        Raise();
    }

    private void Raise()
    {
        OnPropertyChanged(nameof(HasNotInScope));
        OnPropertyChanged(nameof(HasNotFound));
        OnPropertyChanged(nameof(HasNotes));
    }

    /// <summary>Adds the typed items ("210C, 211A") to the group of the chosen kind, ticked.</summary>
    [RelayCommand]
    private void AddItem()
    {
        if (_proposal is null) return;
        var kind = NewItemKind == "Hardware set" ? ScopeKind.HardwareSet : NewItemKind == "Door" ? ScopeKind.Door : ScopeKind.Tag;
        var g = Groups.FirstOrDefault(x => x.Kind == kind);
        if (g is null) return;
        foreach (var raw in NewItemText.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            var key = ProjectScope.Normalize(kind, raw);
            if (key.Length == 0) continue;
            var existing = g.Items.FirstOrDefault(i => i.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (existing is not null) { existing.IsChecked = true; continue; }
            var item = new ScopeItemViewModel(kind, key, null, _proposal.Inventory.Of(kind).TryGetValue(key, out var s) ? s : null) { IsChecked = true };
            Add(g, item);
        }
        NewItemText = "";
        g.Recount();
        if (IsConfirmed) { IsConfirmed = false; UseSaved = false; StatusText = "Changed; confirm to save"; }
        Recalc();
    }

    /// <summary>The scope as ticked: every row of the checklist plus the proposal's other items (rooms, work orders, counts).</summary>
    public ProjectScope BuildScope()
    {
        var p = _proposal ?? throw new InvalidOperationException("There is no scope to confirm.");
        var scope = p.Scope.Clone();
        var kinds = Groups.Select(g => g.Kind).ToHashSet();
        scope.Items.RemoveAll(i => kinds.Contains(i.Kind));
        foreach (var g in Groups)
            foreach (var i in g.Items) scope.Items.Add(i.ToItem());
        scope.Confirm(Domain, Environment.UserName);
        return scope;
    }

    [RelayCommand]
    private async Task ConfirmAsync()
    {
        if (_proposal is null || Project is null) return;
        Error = null;
        try
        {
            var scope = BuildScope();
            await ScopeStore.SaveAsync(Project, _writer, scope);
            _proposal = new ScopeProposal { Domain = Domain, Scope = scope, Inventory = _proposal.Inventory };
            foreach (var n in Notes.ToList()) _proposal.Notes.Add(n);
            Show(_proposal);
            UseSaved = true;
            ScopeChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SafeWriteException or InvalidOperationException)
        {
            Error = "The scope could not be saved: " + e.Message;
        }
    }
}

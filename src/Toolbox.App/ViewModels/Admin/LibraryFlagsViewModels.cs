using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Toolbox.App.Services;
using Toolbox.App.Services.Updates;
using Toolbox.Core;
using Toolbox.Tools.CutSheets;

namespace Toolbox.App.ViewModels.Admin;

/// <summary>
/// Admin › Library: import an old-format cut sheet library (dry run first, then import on confirm) and list the
/// AI GEN entries that still need a manufacturer PDF.
/// </summary>
public sealed partial class LibrarySectionViewModel(AdminServices s) : ObservableObject
{
    public string LibraryPath => s.Settings.Load().CutSheetLibrary;
    public ObservableCollection<AiGenEntry> AiGen { get; } = [];

    [ObservableProperty] public partial string Status { get; private set; } = "";
    [ObservableProperty] public partial string DryRunText { get; private set; } = "";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ConfirmImportCommand), nameof(CancelImportCommand))]
    public partial LibraryImportPlan? PendingPlan { get; private set; }
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ImportOldLibraryCommand), nameof(ConfirmImportCommand), nameof(FindAiGenSheetsCommand))]
    public partial bool IsBusy { get; private set; }

    private bool NotBusy() => !IsBusy;
    private bool CanConfirm() => !IsBusy && PendingPlan is { HasWork: true };
    private bool HasPlan() => PendingPlan is not null;

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task ImportOldLibraryAsync()
    {
        var source = s.Dialogs.BrowseFolder("Pick the old cut sheet library (the folder with library.csv)", null);
        if (source is not null) await PreviewImportAsync(source);
    }

    /// <summary>Dry run: shows what would be added, conflicts and missing files. Nothing is written.</summary>
    public async Task PreviewImportAsync(string source)
    {
        IsBusy = true;
        PendingPlan = null;
        DryRunText = "";
        try
        {
            var target = LibraryPath;
            var plan = await Task.Run(() => LibraryMaintenance.PlanImport(source, target));
            PendingPlan = plan;
            DryRunText = plan.Details();
            Status = $"Dry run of \"{source}\" into \"{target}\": {plan.Summary}" +
                     (plan.HasWork ? " Nothing has been copied yet: click Import to go ahead." : " Nothing to import.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Status = "Can't import: " + e.Message;
        }
        finally { IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    public async Task ConfirmImportAsync()
    {
        if (PendingPlan is not { } plan) return;
        IsBusy = true;
        try
        {
            Status = "Importing…";
            var r = await LibraryImporter.ImportAsync(plan.SourceRoot, plan.TargetRoot, s.Writer);
            s.AdminLog.Record("admin.library-import", detail: $"{r.Added.Count} added, {r.Conflicts.Count} conflicts, {r.MissingFiles.Count} missing");
            Status = $"Imported {r.Added.Count} entr{(r.Added.Count == 1 ? "y" : "ies")}; {r.SkippedExisting.Count} already there, " +
                     $"{r.Conflicts.Count} conflict(s), {r.MissingFiles.Count} missing. Nothing was overwritten.";
            PendingPlan = null;
            DryRunText = "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or SafeWriteException)
        {
            Status = "Import stopped: " + e.Message;
        }
        finally { IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(HasPlan))]
    private void CancelImport()
    {
        PendingPlan = null;
        DryRunText = "";
        Status = "Import cancelled. Nothing was copied.";
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    public async Task FindAiGenSheetsAsync()
    {
        IsBusy = true;
        try
        {
            var root = LibraryPath;
            var list = await Task.Run(() => LibraryMaintenance.AiGenNeedingPdf(root));
            AiGen.Clear();
            foreach (var e in list) AiGen.Add(e);
            Status = list.Count == 0
                ? "No AI GEN sheets are waiting for a manufacturer PDF."
                : $"{list.Count} AI GEN sheet(s) have no manufacturer PDF in the library yet.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Status = "Couldn't read the library: " + e.Message;
        }
        finally { IsBusy = false; }
    }
}

public sealed partial class ToolFlagRow(string id, string title, string department, bool placeholder) : ObservableObject
{
    public string Id { get; } = id;
    public string Title { get; } = title;
    public string Department { get; } = department;
    public bool IsPlaceholder { get; } = placeholder;
    [ObservableProperty] public partial bool Visible { get; set; } = true;
}

/// <summary>Admin › Feature flags: per-user tool visibility, the admin list, and the update source.</summary>
public sealed partial class FlagsSectionViewModel : ObservableObject
{
    public const string Everyone = "(everyone else: default)";
    private readonly AdminServices _s;
    private ToolVisibility _visibility;

    public FlagsSectionViewModel(AdminServices s)
    {
        _s = s;
        _visibility = s.Company.ToolVisibility();
        foreach (var t in s.Catalog.Tools)
            Tools.Add(new ToolFlagRow(t.Info.Id, t.Info.Title, t.Info.Department.ToString(), ToolCatalog.IsPlaceholder(t)));
        ReloadUsers(Everyone);
        AdminsText = string.Join(Environment.NewLine, s.Company.Admins() ?? []);
        var src = s.Company.UpdateSource();
        UpdateKind = src.Kind == UpdateSourceConfig.GitHub ? UpdateSourceConfig.GitHub : UpdateSourceConfig.Folder;
        UpdateLocation = src.Location ?? "";
        RefreshUpdateInfo();
    }

    public bool CanEditCompany => _s.Company.HasCompanyFolder;
    public string CompanyNote => CanEditCompany
        ? "Saved in the company settings file in the shared folder (the old file is archived)."
        : "Set the company shared folder in Settings first: tool visibility and the admin list are company settings.";
    public string Channel => _s.Settings.Load().Channel;
    public string AdminExplain => _s.Access.Explain();
    public IReadOnlyList<string> UpdateKinds { get; } = [UpdateSourceConfig.Folder, UpdateSourceConfig.GitHub];

    // ---- tool visibility ----
    public ObservableCollection<ToolFlagRow> Tools { get; } = [];
    public ObservableCollection<string> Users { get; } = [];
    [ObservableProperty] public partial string? SelectedUser { get; set; }
    [ObservableProperty] public partial string NewUser { get; set; } = "";
    [ObservableProperty] public partial string FlagsStatus { get; private set; } = "";

    partial void OnSelectedUserChanged(string? value) => LoadRows();

    private void ReloadUsers(string? select)
    {
        Users.Clear();
        Users.Add(Everyone);
        foreach (var u in _visibility.Users.Keys.Order(StringComparer.OrdinalIgnoreCase)) Users.Add(u);
        SelectedUser = select is not null && Users.Contains(select, StringComparer.OrdinalIgnoreCase)
            ? Users.First(u => string.Equals(u, select, StringComparison.OrdinalIgnoreCase)) : Everyone;
        LoadRows();
    }

    private void LoadRows()
    {
        var user = SelectedUser ?? Everyone;
        IReadOnlySet<string> hidden = user == Everyone
            ? new HashSet<string>(_visibility.DefaultHidden, StringComparer.OrdinalIgnoreCase)
            : _visibility.HiddenFor(user);
        foreach (var r in Tools) r.Visible = !hidden.Contains(r.Id);
        FlagsStatus = user == Everyone
            ? "Tools unticked here are hidden for everyone without their own entry. Admins always see every tool."
            : $"Tools unticked here are hidden for {user}.";
    }

    [RelayCommand]
    private void AddUser()
    {
        var u = AdminResolver.NormalizeUser(NewUser);
        if (u.Length == 0) return;
        if (!_visibility.Users.Keys.Any(k => string.Equals(k, u, StringComparison.OrdinalIgnoreCase)))
            _visibility.Users[u] = [.. _visibility.DefaultHidden];
        NewUser = "";
        ReloadUsers(u);
    }

    [RelayCommand]
    private void RemoveUser()
    {
        if (SelectedUser is not { } u || u == Everyone) return;
        var key = _visibility.Users.Keys.First(k => string.Equals(k, u, StringComparison.OrdinalIgnoreCase));
        _visibility.Users.Remove(key);
        ReloadUsers(Everyone);
        FlagsStatus = $"{u} now uses the default. Save to keep it.";
    }

    /// <summary>The visibility as edited (current rows applied to the selected user / default).</summary>
    public ToolVisibility Edited()
    {
        var hidden = Tools.Where(r => !r.Visible).Select(r => r.Id).ToList();
        var user = SelectedUser ?? Everyone;
        if (user == Everyone) _visibility.DefaultHidden = hidden;
        else _visibility.Users[_visibility.Users.Keys.FirstOrDefault(k => string.Equals(k, user, StringComparison.OrdinalIgnoreCase)) ?? user] = hidden;
        return _visibility;
    }

    [RelayCommand]
    public async Task SaveFlagsAsync()
    {
        try
        {
            var where = await _s.Company.SaveToolVisibilityAsync(Edited());
            _visibility = _s.Company.ToolVisibility();
            _s.AdminLog.Record("admin.tool-visibility", detail: SelectedUser);
            FlagsStatus = "Saved: " + where + ". Users see the change next time they start Toolbox.";
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or SafeWriteException)
        {
            FlagsStatus = "Not saved: " + e.Message;
        }
    }

    // ---- admins ----
    [ObservableProperty] public partial string AdminsText { get; set; } = "";
    [ObservableProperty] public partial string AdminsStatus { get; private set; } = "";

    [RelayCommand]
    public async Task SaveAdminsAsync()
    {
        var list = AdminsText.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (!AdminResolver.Contains(list, _s.Access.UserName))
        {
            AdminsStatus = $"Not saved: keep yourself ({_s.Access.UserName}) on the list, or you'd lose access to this page.";
            return;
        }
        try
        {
            var where = await _s.Company.SaveAdminsAsync(list);
            _s.AdminLog.Record("admin.admins", detail: string.Join(",", list));
            AdminsStatus = "Saved: " + where;
            OnPropertyChanged(nameof(AdminExplain));
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or SafeWriteException)
        {
            AdminsStatus = "Not saved: " + e.Message;
        }
    }

    // ---- updates ----
    [ObservableProperty] public partial string UpdateKind { get; set; }
    [ObservableProperty] public partial string UpdateLocation { get; set; }
    [ObservableProperty] public partial string UpdatePlanText { get; private set; } = "";
    [ObservableProperty] public partial string TokenStatus { get; private set; } = "";
    [ObservableProperty] public partial string UpdateStatus { get; private set; } = "";

    public bool IsGitHub => UpdateKind == UpdateSourceConfig.GitHub;
    partial void OnUpdateKindChanged(string value)
    {
        OnPropertyChanged(nameof(IsGitHub));
        if (value == UpdateSourceConfig.GitHub && string.IsNullOrWhiteSpace(UpdateLocation)) UpdateLocation = UpdateSourceConfig.DefaultGitHubRepo;
    }

    private void RefreshUpdateInfo()
    {
        var hasToken = _s.UpdateToken.IsSet;
        var plan = UpdateSourceSelector.Plan(_s.Company.UpdateSource(), _s.Settings.Load().Channel, hasToken);
        UpdatePlanText = (plan.Configured ? "In use: " : "") + plan.Message;
        TokenStatus = hasToken ? "A GitHub token is saved on this PC (hidden)." : "No GitHub token on this PC.";
    }

    [RelayCommand]
    public async Task SaveUpdateSourceAsync()
    {
        var loc = string.IsNullOrWhiteSpace(UpdateLocation) ? null : UpdateLocation.Trim();
        try
        {
            var where = await _s.Company.SaveUpdateSourceAsync(new UpdateSourceConfig(UpdateKind, loc));
            _s.AdminLog.Record("admin.update-source", detail: $"{UpdateKind} {loc}");
            UpdateStatus = "Saved: " + where;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SafeWriteException)
        {
            UpdateStatus = "Not saved: " + e.Message;
        }
        RefreshUpdateInfo();
    }

    /// <summary>Called by the view with the PasswordBox text; the token goes to Credential Manager only.</summary>
    public void SetToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        _s.UpdateToken.Set(token);
        _s.AdminLog.Record("admin.update-token.set"); // never the token
        RefreshUpdateInfo();
    }

    [RelayCommand]
    private void ClearToken()
    {
        _s.UpdateToken.Clear();
        _s.AdminLog.Record("admin.update-token.cleared");
        RefreshUpdateInfo();
    }

    [RelayCommand]
    private async Task CheckUpdatesAsync()
    {
        UpdateStatus = "Checking…";
        UpdateStatus = (await _s.Updates.CheckAsync()).Message;
    }
}

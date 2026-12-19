using System.Globalization;
using System.Windows;
using Toolbox.App.Services;
using Toolbox.App.Services.Updates;
using Toolbox.Core;

namespace Toolbox.App.Views;

/// <summary>
/// Settings: library + shared folder paths, API key source + entry (handed to IKeyStore, never shown again),
/// Test connection, monthly spend cap (company setting; admins edit it), channel.
/// </summary>
public partial class SettingsDialog : Window
{
    private readonly ISettingsStore _store;
    private readonly IKeyStore _keys;
    private readonly IAdminLog _adminLog;
    private readonly IDialogService _dialogs;
    private readonly ConnectionTester _tester;
    private readonly CompanySettingsService _company;
    private readonly AppSettings _settings;
    private readonly AdminAccess _access;
    private readonly IUpdateService _updates;
    private readonly bool _isAdmin;
    private readonly decimal _cap;
    private readonly UsageLedger _ledger;
    private bool _clearKey;

    public SettingsDialog(ISettingsStore store, IKeyStore keys, IAdminLog adminLog, IDialogService dialogs,
        ConnectionTester tester, CompanySettingsService company, AdminAccess access, IUpdateService updates, UsageLedger ledger)
    {
        InitializeComponent();
        _store = store; _keys = keys; _adminLog = adminLog; _dialogs = dialogs; _tester = tester; _company = company;
        _access = access; _updates = updates; _ledger = ledger;
        _settings = store.Load();
        _isAdmin = access.IsCurrentUserAdmin();
        LibraryBox.Text = _settings.CutSheetLibrary;
        SharedBox.Text = _settings.CompanySharedFolder ?? "";
        (keys.KeySource == "personal" ? PersonalKey : CompanyKey).IsChecked = true;
        var current = UpdateChannels.ToVelopack(_settings.Channel);
        ChannelBox.ItemsSource = UpdateChannels.Selectable.Contains(current) ? UpdateChannels.Selectable : [.. UpdateChannels.Selectable, current];
        ChannelBox.SelectedItem = UpdateChannels.ToVelopack(_settings.Channel);
        AdminBox.IsChecked = _settings.IsAdmin;
        // The local flag only counts without a company folder (or in a developer build): hide it otherwise.
        if (!access.LocalFlagCounts) AdminBox.Visibility = Visibility.Collapsed;
        AdminHint.Text = access.Explain();
        UpdateResult.Text = updates.Last?.Message ?? "Beta gets new versions first. Switching to stable waits for the next stable version (never a downgrade).";
        MaxHeight = SystemParameters.WorkArea.Height; // 150% scaling on small screens: scroll instead of clipping
        _cap = company.MonthlyCapUsd();
        CapBox.Text = _cap.ToString("0.00", CultureInfo.InvariantCulture);
        CapBox.IsReadOnly = !_isAdmin;
        CapHint.Text = _isAdmin
            ? "Company setting. As an admin you can change it here."
            : "Company setting, set by your admin.";
        SpentText.Text = SpentThisMonth();
        BudgetBox.Text = _settings.MonthlyBudgetUsd is { } budget ? budget.ToString("0.00", CultureInfo.InvariantCulture) : "";
        ConfirmOverBox.Text = _settings.ConfirmRunsOverUsd is { } over ? over.ToString("0.00", CultureInfo.InvariantCulture) : "";
        UpdateKeyState();
    }

    private string SpentThisMonth()
    {
        try
        {
            var mine = _ledger.MonthTotal(DateTime.Now);
            return $"Your Claude use this month: ${mine.ToString("0.00", CultureInfo.InvariantCulture)} of ${_cap.ToString("0.00", CultureInfo.InvariantCulture)}.";
        }
        catch (Exception) { return ""; }
    }

    private void UpdateKeyState()
    {
        var set = !_clearKey && !string.IsNullOrEmpty(_keys.GetApiKey());
        KeyState.Text = set
            ? "A key is saved (hidden). Paste a new one below to replace it."
            : "No key saved. Paste a key below. It is stored in Windows Credential Manager and never shown again.";
        ClearKeyButton.IsEnabled = set;
    }

    private void OnBrowseLibrary(object sender, RoutedEventArgs e)
    {
        if (_dialogs.BrowseFolder("Cut sheet library folder", LibraryBox.Text) is { } p) LibraryBox.Text = p;
    }

    private void OnBrowseShared(object sender, RoutedEventArgs e)
    {
        if (_dialogs.BrowseFolder("Company shared folder", SharedBox.Text) is { } p) SharedBox.Text = p;
    }

    private void OnClearKey(object sender, RoutedEventArgs e)
    {
        _clearKey = true;
        KeyBox.Clear();
        UpdateKeyState();
    }

    private async void OnTestConnection(object sender, RoutedEventArgs e)
    {
        TestButton.IsEnabled = false;
        TestResult.Text = KeyBox.SecurePassword.Length > 0
            ? "Testing the saved key (Save first to test the new one)…"
            : "Testing…";
        try
        {
            var r = await _tester.TestAsync();
            TestResult.Text = (r.Ok ? "OK: " : "Error: ") + r.Message;
            TestResult.Foreground = (System.Windows.Media.Brush)FindResource(r.Ok
                ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush");
        }
        catch (Exception ex) { TestResult.Text = "Error: " + ex.GetType().Name; }
        finally { TestButton.IsEnabled = true; }
    }

    private async void OnCheckUpdates(object sender, RoutedEventArgs e)
    {
        CheckUpdatesButton.IsEnabled = false;
        UpdateResult.Text = "Checking…";
        try
        {
            var r = await _updates.CheckAsync();
            UpdateResult.Text = r.IsAvailable
                ? r.Message + " (button at the bottom of the window)."
                : r.Message;
        }
        catch (Exception ex) { UpdateResult.Text = "Couldn't check: " + ex.Message; }
        finally { CheckUpdatesButton.IsEnabled = true; }
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        decimal? newCap = null;
        if (_isAdmin)
        {
            if (!decimal.TryParse(CapBox.Text.Trim().TrimStart('$'), NumberStyles.Number, CultureInfo.InvariantCulture, out var cap) || cap <= 0)
            {
                CapHint.Text = "Enter the cap in dollars, e.g. 20.00.";
                return;
            }
            if (cap != _cap) newCap = cap;
        }
        if (!ClaudeBudget.TryParse(BudgetBox.Text, out var budget))
        {
            BudgetHint.Text = "Enter the budget in dollars, e.g. 25.00, or leave it empty for no limit.";
            return;
        }
        if (budget != _settings.MonthlyBudgetUsd) _adminLog.Record("settings.monthly-budget", detail: budget is { } bv ? $"${bv:0.00}" : "none");
        _settings.MonthlyBudgetUsd = budget;
        if (!ClaudeBudget.TryParse(ConfirmOverBox.Text, out var confirmOver))
        {
            ConfirmOverHint.Text = "Enter the amount in dollars, e.g. 2.00, or leave it empty to never ask.";
            return;
        }
        if (confirmOver != _settings.ConfirmRunsOverUsd) _adminLog.Record("settings.confirm-over", detail: confirmOver is { } cv ? $"${cv:0.00}" : "none");
        _settings.ConfirmRunsOverUsd = confirmOver;

        _settings.CutSheetLibrary = LibraryBox.Text.Trim();
        _settings.CompanySharedFolder = string.IsNullOrWhiteSpace(SharedBox.Text) ? null : SharedBox.Text.Trim();
        var channel = ChannelBox.SelectedItem as string ?? _settings.Channel;
        if (channel != _settings.Channel) _adminLog.Record("settings.channel", detail: channel);
        _settings.Channel = channel;
        _settings.IsAdmin = AdminBox.IsChecked == true;
        _store.Save(_settings);

        // An admin pointing this PC at a company folder with no admin list yet becomes its first admin (no lockout).
        if (_isAdmin && _settings.CompanySharedFolder is not null)
        {
            try
            {
                if (await _company.SeedAdminIfMissingAsync(_access.UserName))
                    _adminLog.Record("admin.admins", detail: "seeded " + _access.UserName);
            }
            catch (Exception ex) when (ex is SafeWriteException or IOException or UnauthorizedAccessException)
            {
                _dialogs.ShowMessage("Admin list not saved", ex.Message);
            }
        }

        if (newCap is { } c)
        {
            try
            {
                var where = await _company.SaveMonthlyCapAsync(c);
                _adminLog.Record("settings.monthly-cap", detail: $"${c:0.00} -> {where}");
            }
            catch (Exception ex) when (ex is SafeWriteException or IOException or UnauthorizedAccessException)
            {
                _dialogs.ShowMessage("Monthly cap not saved", ex.Message);
            }
        }

        var source = PersonalKey.IsChecked == true ? "personal" : "company";
        if (source != _keys.KeySource) { _keys.KeySource = source; _adminLog.Record("key.source", detail: source); }
        if (KeyBox.SecurePassword.Length > 0)
        {
            _keys.SetApiKey(KeyBox.Password);
            _adminLog.Record("key.set", detail: source); // never the key itself
        }
        else if (_clearKey)
        {
            _keys.ClearApiKey();
            _adminLog.Record("key.cleared", detail: source);
        }
        KeyBox.Clear();
        DialogResult = true;
    }
}

using System.Windows;
using Toolbox.App.Services;
using Toolbox.Core;

namespace Toolbox.App.Views;

/// <summary>
/// Settings: library + shared folder paths, API key source + entry (handed to IKeyStore, never shown again), channel.
/// </summary>
public partial class SettingsDialog : Window
{
    private readonly ISettingsStore _store;
    private readonly IKeyStore _keys;
    private readonly IAdminLog _adminLog;
    private readonly IDialogService _dialogs;
    private readonly AppSettings _settings;
    private bool _clearKey;

    public SettingsDialog(ISettingsStore store, IKeyStore keys, IAdminLog adminLog, IDialogService dialogs)
    {
        InitializeComponent();
        _store = store; _keys = keys; _adminLog = adminLog; _dialogs = dialogs;
        _settings = store.Load();
        LibraryBox.Text = _settings.CutSheetLibrary;
        SharedBox.Text = _settings.CompanySharedFolder ?? "";
        (keys.KeySource == "personal" ? PersonalKey : CompanyKey).IsChecked = true;
        ChannelBox.ItemsSource = new[] { "dev", "beta", "stable" };
        ChannelBox.SelectedItem = _settings.Channel;
        AdminBox.IsChecked = _settings.IsAdmin;
#if !DEBUG
        AdminBox.Visibility = Visibility.Collapsed;
#endif
        UpdateKeyState();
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

    private void OnSave(object sender, RoutedEventArgs e)
    {
        _settings.CutSheetLibrary = LibraryBox.Text.Trim();
        _settings.CompanySharedFolder = string.IsNullOrWhiteSpace(SharedBox.Text) ? null : SharedBox.Text.Trim();
        var channel = ChannelBox.SelectedItem as string ?? _settings.Channel;
        if (channel != _settings.Channel) _adminLog.Record("settings.channel", detail: channel);
        _settings.Channel = channel;
        _settings.IsAdmin = AdminBox.IsChecked == true;
        _store.Save(_settings);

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

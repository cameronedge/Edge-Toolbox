using System.IO;
using System.Windows;
using Microsoft.Win32;
using Toolbox.App.Views;
using Toolbox.Core;
using Toolbox.Tools;

namespace Toolbox.App.Services;

public sealed class WpfDialogService(ISettingsStore store, IKeyStore keys, IAdminLog adminLog,
    ConnectionTester tester, CompanySettingsService company, AdminAccess access, Updates.IUpdateService updates) : IDialogService
{
    private static Window? Owner => Application.Current?.MainWindow is { IsLoaded: true } w ? w : null;

    public Task<string> AskAsync(Question question, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var dlg = new AskDialog(question) { Owner = Owner };
        using var reg = ct.Register(() => dlg.Dispatcher.BeginInvoke(() => { if (dlg.IsVisible) dlg.DialogResult = false; }));
        var ok = dlg.ShowDialog() == true && dlg.Answer is not null;
        ct.ThrowIfCancellationRequested();
        return ok ? Task.FromResult(dlg.Answer!) : Task.FromCanceled<string>(new CancellationToken(true));
    }

    public Task<bool> ConfirmAsync(string message, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var r = Owner is { } o
            ? MessageBox.Show(o, message, "Please confirm", MessageBoxButton.YesNo, MessageBoxImage.Question)
            : MessageBox.Show(message, "Please confirm", MessageBoxButton.YesNo, MessageBoxImage.Question);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(r == MessageBoxResult.Yes);
    }

    public string? BrowseFile(InputSpec spec, string? initialFolder)
    {
        var exts = string.Join(";", spec.Extensions.Select(e => "*" + (e.StartsWith('.') ? e : "." + e)));
        var dlg = new OpenFileDialog
        {
            Title = spec.Label,
            Filter = $"{spec.Label} ({exts})|{exts}|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        if (initialFolder is not null && Directory.Exists(initialFolder)) dlg.InitialDirectory = initialFolder;
        return dlg.ShowDialog(Owner) == true ? dlg.FileName : null;
    }

    public string? BrowseFolder(string title, string? initialFolder)
    {
        var dlg = new OpenFolderDialog { Title = title };
        if (initialFolder is not null && Directory.Exists(initialFolder)) dlg.InitialDirectory = initialFolder;
        return dlg.ShowDialog(Owner) == true ? dlg.FolderName : null;
    }

    public bool ShowSettings() =>
        new SettingsDialog(store, keys, adminLog, this, tester, company, access, updates) { Owner = Owner }.ShowDialog() == true;

    public void ShowMessage(string title, string message)
    {
        if (Owner is { } o) MessageBox.Show(o, message, title, MessageBoxButton.OK, MessageBoxImage.Information);
        else MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information);
    }

    public string? SaveFile(string title, string filter, string defaultName)
    {
        // No overwrite prompt: the write goes through ISafeFileWriter, which archives an existing file.
        var dlg = new SaveFileDialog { Title = title, Filter = filter, FileName = defaultName, OverwritePrompt = false };
        return dlg.ShowDialog(Owner) == true ? dlg.FileName : null;
    }
}

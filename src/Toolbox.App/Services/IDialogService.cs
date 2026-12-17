using Toolbox.Tools;

namespace Toolbox.App.Services;

/// <summary>Everything the view models need from WPF windows, so they stay testable.</summary>
public interface IDialogService
{
    /// <summary>Shows the question; returns the chosen option or the "Other" text. Throws OperationCanceledException if dismissed.</summary>
    Task<string> AskAsync(Question question, CancellationToken ct);
    Task<bool> ConfirmAsync(string message, CancellationToken ct);
    string? BrowseFile(InputSpec spec, string? initialFolder);
    string? BrowseFolder(string title, string? initialFolder);
    /// <summary>Opens the settings dialog. Returns true if settings were saved.</summary>
    bool ShowSettings();
    void ShowMessage(string title, string message);
    /// <summary>Save-as picker (the caller writes through ISafeFileWriter, so an existing file is archived).</summary>
    string? SaveFile(string title, string filter, string defaultName);
}

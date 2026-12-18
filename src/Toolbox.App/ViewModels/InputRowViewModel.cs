using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Toolbox.App.Services;
using Toolbox.Core;
using Toolbox.Tools;

namespace Toolbox.App.ViewModels;

/// <summary>One InputSpec row on a tool page: auto-located file, Browse, drag-and-drop.</summary>
public sealed partial class InputRowViewModel(InputSpec spec, IDialogService dialogs, IDiagnostics diagnostics) : ObservableObject
{
    public InputSpec Spec { get; } = spec;
    /// <summary>The tool's own label, unchanged; optional inputs get a separate "Optional" tag in the view.</summary>
    public string Label => Spec.Label;
    public bool IsOptional => !Spec.Required;
    public string ExtensionsText => string.Join(", ", Spec.Extensions);
    public string AcceptsText => !Spec.Extensions.Any() ? "" : "Accepts " + ExtensionsText;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPath), nameof(FileName))]
    public partial string? Path { get; set; }

    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial bool IsWarning { get; set; }
    [ObservableProperty] public partial bool IsLocating { get; set; }

    public bool HasPath => !string.IsNullOrEmpty(Path);
    public string FileName => HasPath ? System.IO.Path.GetFileName(Path!) : "";
    public bool IsSatisfied => !Spec.Required || HasPath;

    private string? _searchFolder;

    public async Task LocateAsync(IProjectContext? project)
    {
        if (project is null)
        {
            Path = null; Status = "Pick a project first, or browse to a file."; IsWarning = true;
            return;
        }
        IsLocating = true;
        Status = "Looking…";
        try
        {
            var r = await Task.Run(() => InputLocator.Locate(project.Root, Spec));
            _searchFolder = Directory.Exists(r.SearchedFolder) ? r.SearchedFolder : project.Root;
            SetPath(r.Path, r.Message, warn: r.Status != LocateStatus.Found);
        }
        catch (Exception ex)
        {
            SetPath(null, "Could not search: " + ex.Message, warn: true);
        }
        finally { IsLocating = false; }
    }

    [RelayCommand]
    private void Browse()
    {
        var picked = dialogs.BrowseFile(Spec, HasPath ? System.IO.Path.GetDirectoryName(Path) : _searchFolder);
        if (picked is not null) SetPath(picked, "Chosen by you", warn: false);
    }

    [RelayCommand]
    private void Clear() => SetPath(null, "No file chosen", warn: Spec.Required);

    /// <summary>Accepts a dropped file if its extension matches. Returns false otherwise.</summary>
    public bool TryDrop(string file)
    {
        if (!File.Exists(file) || !InputLocator.HasAllowedExtension(file, Spec.Extensions))
        {
            Status = $"That file isn't a {ExtensionsText} file."; IsWarning = true;
            return false;
        }
        SetPath(file, "Dropped by you", warn: false);
        return true;
    }

    private void SetPath(string? path, string status, bool warn)
    {
        Path = path;
        Status = status;
        IsWarning = warn;
        if (path is not null && diagnostics.IsOnlineOnly(path))
        {
            Status = "Online-only in Egnyte: make it available offline before running.";
            IsWarning = true;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? Changed;
}

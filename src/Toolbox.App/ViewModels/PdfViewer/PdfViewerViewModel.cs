using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Toolbox.App.Services;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Documents.Pdf;

namespace Toolbox.App.ViewModels.PdfViewer;

public sealed record ColorChoice(string Name, string Hex);

/// <summary>What the viewer needs (resolved from DI by the shell; tests pass fakes or the real writers).</summary>
public sealed record PdfViewerServices(
    ISafeFileWriter Writer, IPdfMarkupWriter Markups, IWorkspace Workspace, IRunLog? RunLog,
    Func<string, IPdfDocument> OpenPdf, string? Author = null);

/// <summary>
/// The in-app PDF viewer with simple markups. It shows a private temp copy of the file (the project file is never
/// held open or changed). Existing annotations (Bluebeam markups) render with the page and are read-only. Saving
/// writes real PDF annotations into "&lt;name&gt; - Markup.pdf" next to the source through SafeFileWriter, so an
/// earlier markup copy is archived, never overwritten. The original PDF is never modified.
/// </summary>
public sealed partial class PdfViewerViewModel : ObservableObject, IDisposable
{
    public const string MarkupSuffix = " - Markup";
    public const double MinZoom = 0.05, MaxZoom = 8;

    private readonly PdfViewerServices _s;
    private readonly Stack<(string Label, Action Undo)> _undo = new();
    private IPdfDocument? _doc;
    private string? _workFolder;
    private int _renderVersion;

    public PdfViewerViewModel(PdfViewerServices services) => _s = services;

    public static IReadOnlyList<ColorChoice> Colors { get; } =
    [
        new("Red", "#FF0000"), new("Blue", "#0000FF"), new("Green", "#008000"),
        new("Yellow", "#FFE600"), new("Orange", "#FF8000"), new("Black", "#000000"),
    ];
    public static IReadOnlyList<double> LineWidths { get; } = [0.5, 1, 1.5, 2, 3, 5];
    public static IReadOnlyList<double> FontSizes { get; } = [8, 10, 12, 14, 18, 24, 36];

    /// <summary>All markups made in this session (every page); the view shows the current page's.</summary>
    public ObservableCollection<MarkupItem> Items { get; } = [];

    /// <summary>The file the user asked to open.</summary>
    [ObservableProperty] public partial string? SourcePath { get; private set; }
    /// <summary>The file shown: the source, or its markup copy when one exists.</summary>
    [ObservableProperty] public partial string? OpenedPath { get; private set; }
    /// <summary>Where Save writes: "&lt;name&gt; - Markup.pdf" next to the source.</summary>
    [ObservableProperty] public partial string? SaveTarget { get; private set; }
    [ObservableProperty] public partial string Title { get; private set; } = "Viewer";
    [ObservableProperty] public partial string? Notice { get; private set; }
    [ObservableProperty] public partial string? Status { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(NextPageCommand), nameof(PreviousPageCommand))]
    public partial int PageIndex { get; private set; }
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(NextPageCommand), nameof(PreviousPageCommand))]
    public partial int PageCount { get; private set; }
    [ObservableProperty] public partial double PageWidth { get; private set; } = 612;
    [ObservableProperty] public partial double PageHeight { get; private set; } = 792;
    [ObservableProperty] public partial BitmapSource? PageImage { get; private set; }
    /// <summary>Annotations already in the PDF on this page (shown read-only with the page image).</summary>
    [ObservableProperty] public partial int ExistingCount { get; private set; }

    /// <summary>DIPs per PDF point (96/72 = 100%).</summary>
    [ObservableProperty] public partial double Zoom { get; set; } = 1;
    public string ZoomText => $"{Math.Round(Zoom * 72 / 96 * 100)}%";
    public string PageText => PageCount == 0 ? "" : $"{PageIndex + 1} of {PageCount}";

    [ObservableProperty] public partial MarkupTool Tool { get; set; } = MarkupTool.Select;
    [ObservableProperty] public partial string ColorHex { get; set; } = "#FF0000";
    [ObservableProperty] public partial double LineWidth { get; set; } = 1.5;
    [ObservableProperty] public partial double FontSize { get; set; } = 12;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(DeleteCommand))]
    public partial MarkupItem? Selected { get; set; }
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(UndoCommand), nameof(SaveCommand))]
    public partial bool IsDirty { get; private set; }

    public bool CanUndo => _undo.Count > 0;

    /// <summary>Raised when the page image or page changed (the view re-renders its overlay).</summary>
    public event EventHandler? PageChanged;

    partial void OnZoomChanged(double value) => OnPropertyChanged(nameof(ZoomText));
    partial void OnPageIndexChanged(int value) => OnPropertyChanged(nameof(PageText));
    partial void OnPageCountChanged(int value) => OnPropertyChanged(nameof(PageText));
    partial void OnToolChanged(MarkupTool value) { if (value != MarkupTool.Select) Selected = null; }

    partial void OnColorHexChanged(string value)
    {
        if (Selected is { } s && s.ColorHex != value) Replace(s, s with { ColorHex = value }, "Change colour");
    }

    partial void OnLineWidthChanged(double value)
    {
        if (Selected is { } s && s.LineWidth != value && s.Kind is not (MarkupKind.Text or MarkupKind.Highlight))
            Replace(s, s with { LineWidth = value }, "Change line width");
    }

    partial void OnFontSizeChanged(double value)
    {
        if (Selected is { IsTextKind: true } s && s.FontSize != value) Replace(s, s with { FontSize = value }, "Change text size");
    }

    // ------------------------------------------------------------------ open

    /// <summary>"&lt;folder&gt;\&lt;name&gt; - Markup.pdf" (a markup copy is its own target).</summary>
    public static string MarkupPathFor(string source)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(source))!;
        var stem = Path.GetFileNameWithoutExtension(source);
        if (stem.EndsWith(MarkupSuffix, StringComparison.OrdinalIgnoreCase)) return Path.GetFullPath(source);
        return Path.Combine(dir, stem + MarkupSuffix + ".pdf");
    }

    public static bool IsMarkupCopy(string path) =>
        Path.GetFileNameWithoutExtension(path).EndsWith(MarkupSuffix, StringComparison.OrdinalIgnoreCase);

    public async Task OpenAsync(string path, CancellationToken ct = default)
    {
        IsBusy = true;
        Error = null;
        try
        {
            var source = Path.GetFullPath(path);
            var target = MarkupPathFor(source);
            var show = !IsMarkupCopy(source) && File.Exists(target) ? target : source;
            await LoadAsync(show, ct);
            SourcePath = source;
            SaveTarget = target;
            Title = Path.GetFileName(show);
            Notice = show != source
                ? $"Showing your markup copy \"{Path.GetFileName(show)}\". The original is unchanged."
                : IsMarkupCopy(source) ? null : $"Markups save to \"{Path.GetFileName(target)}\". The original is never changed.";
            ClearSession();
            await GoToPageAsync(0, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Error = "The PDF couldn't be opened: " + e.Message;
        }
        finally { IsBusy = false; }
    }

    /// <summary>Copies the file into the workspace and opens the copy (nothing holds the project file open).</summary>
    private async Task LoadAsync(string file, CancellationToken ct)
    {
        _workFolder ??= _s.Workspace.NewRunFolder("pdf-viewer");
        var copy = _s.Workspace.TempFile(_workFolder, ".pdf");
        await Task.Run(() =>
        {
            using var src = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var dst = new FileStream(copy, FileMode.CreateNew, FileAccess.Write);
            src.CopyTo(dst);
        }, ct);
        var doc = await Task.Run(() => _s.OpenPdf(copy), ct);
        _doc?.Dispose();
        _doc = doc;
        OpenedPath = file;
        LocalCopy = copy;
        PageCount = doc.PageCount;
    }

    /// <summary>The private temp copy the viewer reads (tests).</summary>
    public string? LocalCopy { get; private set; }

    private void ClearSession()
    {
        Items.Clear();
        _undo.Clear();
        Selected = null;
        IsDirty = false;
        OnPropertyChanged(nameof(CanUndo));
    }

    // ------------------------------------------------------------------ pages and rendering

    public async Task GoToPageAsync(int index, CancellationToken ct = default)
    {
        if (_doc is null || index < 0 || index >= _doc.PageCount) return;
        Selected = null;
        PageIndex = index;
        var (w, h) = _doc.PageSize(index);
        PageWidth = w; PageHeight = h;
        PageImage = null;
        try
        {
            var local = LocalCopy;
            ExistingCount = local is null ? 0 : await Task.Run(() => PdfAnnotationReader.Read(local, index).Count, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException) { ExistingCount = 0; }
        PageChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool CanNext() => PageIndex < PageCount - 1;
    private bool CanPrevious() => PageIndex > 0;

    [RelayCommand(CanExecute = nameof(CanNext))]
    private Task NextPage() => GoToPageAsync(PageIndex + 1);

    [RelayCommand(CanExecute = nameof(CanPrevious))]
    private Task PreviousPage() => GoToPageAsync(PageIndex - 1);

    /// <summary>Renders the current page at <paramref name="widthPx"/> pixels into <see cref="PageImage"/> (latest call wins).</summary>
    public async Task RenderAsync(int widthPx, CancellationToken ct = default)
    {
        if (_doc is null || widthPx <= 0) return;
        var version = ++_renderVersion;
        var page = PageIndex;
        var doc = _doc;
        byte[] png;
        try { png = await doc.RenderPngAsync(page, Math.Clamp(widthPx, 64, 12000), null, ct); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (version == _renderVersion) Error = "The page couldn't be drawn: " + e.Message;
            return;
        }
        if (version != _renderVersion || page != PageIndex || !ReferenceEquals(doc, _doc)) return;
        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.StreamSource = new MemoryStream(png);
        img.EndInit();
        img.Freeze();
        PageImage = img;
    }

    public void SetZoom(double zoom) => Zoom = Math.Clamp(zoom, MinZoom, MaxZoom);

    [RelayCommand] private void ZoomIn() => SetZoom(Zoom * 1.25);
    [RelayCommand] private void ZoomOut() => SetZoom(Zoom / 1.25);

    // ------------------------------------------------------------------ editing (each edit is undoable)

    public IEnumerable<MarkupItem> PageItems => Items.Where(i => i.Page == PageIndex);

    /// <summary>The topmost own markup on the current page under <paramref name="p"/> (page points), or null.</summary>
    public MarkupItem? HitTest(Point p, double tolerance) =>
        Items.Where(i => i.Page == PageIndex).Reverse().FirstOrDefault(i => i.HitTest(p, tolerance));

    public MarkupItem NewItem(MarkupKind kind, Rect box = default, IReadOnlyList<Point>? points = null, Point? leader = null, string text = "") =>
        MarkupItem.Create(kind, PageIndex, ColorHex, LineWidth, FontSize, box, points, leader, text);

    public void Add(MarkupItem item)
    {
        Items.Add(item);
        Push("Add " + item.Kind, () => { Items.Remove(item); if (Selected == item) Selected = null; });
    }

    /// <summary>Adds a markup without an undo step (a text markup still being typed; see <see cref="CommitText"/>).</summary>
    public void AddPending(MarkupItem item) => Items.Add(item);

    /// <summary>Finishes typing: empty text removes the markup; otherwise it is kept (one undo step).</summary>
    public MarkupItem? CommitText(MarkupItem item, string text, bool isNew)
    {
        var index = Items.IndexOf(item);
        if (index < 0) return null;
        text = text.TrimEnd();
        if (text.Length == 0)
        {
            if (isNew) { Items.RemoveAt(index); return null; }
            Remove(item);
            return null;
        }
        var updated = item with { Text = text };
        if (isNew)
        {
            Items[index] = updated;
            Push("Add " + item.Kind, () => { Items.Remove(updated); if (Selected == updated) Selected = null; });
        }
        else if (item.Text != text) Replace(item, updated, "Edit text");
        return updated;
    }

    public void Replace(MarkupItem old, MarkupItem updated, string label)
    {
        var index = Items.IndexOf(old);
        if (index < 0) return;
        Items[index] = updated;
        if (Selected == old) Selected = updated;
        Push(label, () =>
        {
            var i = Items.IndexOf(updated);
            if (i >= 0) Items[i] = old;
            if (Selected == updated) Selected = old;
        });
    }

    public void Move(MarkupItem item, double dx, double dy)
    {
        if (Math.Abs(dx) < 0.01 && Math.Abs(dy) < 0.01) return;
        Replace(item, item.Offset(dx, dy), "Move");
    }

    public void Remove(MarkupItem item)
    {
        var index = Items.IndexOf(item);
        if (index < 0) return;
        Items.RemoveAt(index);
        if (Selected == item) Selected = null;
        Push("Delete", () => Items.Insert(Math.Min(index, Items.Count), item));
    }

    private void Push(string label, Action undo)
    {
        _undo.Push((label, undo));
        IsDirty = true;
        OnPropertyChanged(nameof(CanUndo));
        UndoCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo()
    {
        if (_undo.Count == 0) return;
        _undo.Pop().Undo();
        IsDirty = _undo.Count > 0;
        OnPropertyChanged(nameof(CanUndo));
        UndoCommand.NotifyCanExecuteChanged();
    }

    private bool CanDelete() => Selected is not null;

    [RelayCommand(CanExecute = nameof(CanDelete))]
    private void Delete() { if (Selected is { } s) Remove(s); }

    [RelayCommand]
    private void SetTool(MarkupTool tool) => Tool = tool;

    [RelayCommand]
    private void SetColor(string hex) => ColorHex = hex;

    // ------------------------------------------------------------------ save

    private bool CanSave() => IsDirty && Items.Count > 0 && !IsBusy;

    /// <summary>
    /// Writes the markups as PDF annotations into the markup copy next to the source (an existing markup copy is
    /// archived first by SafeFileWriter, or a dated copy is saved if it is open in another program). The viewer then
    /// shows the saved file, whose markups are now part of the PDF.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSave))]
    public async Task<WriteResult?> SaveAsync(CancellationToken ct = default)
    {
        if (LocalCopy is null || SaveTarget is null || SourcePath is null || Items.Count == 0) return null;
        IsBusy = true;
        Error = null;
        SaveCommand.NotifyCanExecuteChanged();
        try
        {
            var author = string.IsNullOrWhiteSpace(_s.Author) ? Environment.UserName : _s.Author;
            var markups = Items.Where(i => !(i.IsTextKind && string.IsNullOrWhiteSpace(i.Text)))
                .Select(i => i.ToMarkup(author)).ToList();
            var temp = _s.Workspace.TempFile(_workFolder!, ".pdf");
            await _s.Markups.WriteAsync(LocalCopy, temp, markups, ct);
            var result = await _s.Writer.CommitAsync(temp, SaveTarget, ct);
            LogSave(result);
            var page = PageIndex;
            await LoadAsync(result.TargetPath, ct);
            Title = Path.GetFileName(result.TargetPath);
            ClearSession();
            await GoToPageAsync(Math.Min(page, PageCount - 1), ct);
            Notice = result.CopyOf is not null
                ? $"\"{Path.GetFileName(result.CopyOf)}\" is open in another program, so the markups were saved as \"{Path.GetFileName(result.TargetPath)}\"."
                : $"Showing your markup copy \"{Path.GetFileName(result.TargetPath)}\". The original is unchanged.";
            Status = $"Saved {markups.Count} markup{(markups.Count == 1 ? "" : "s")}" +
                     (result.ArchivedTo is not null ? ". The previous markup copy was archived." : ".");
            return result;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Error = "The markups couldn't be saved: " + e.Message + " Your markups are still here.";
            return null;
        }
        finally
        {
            IsBusy = false;
            SaveCommand.NotifyCanExecuteChanged();
        }
    }

    private void LogSave(WriteResult result)
    {
        if (_s.RunLog is null || SourcePath is null) return;
        if (InputLocator.FindProjectRoot(Path.GetDirectoryName(SourcePath)!) is not { } root) return;
        var project = new ProjectContext(root);
        try
        {
            using var scope = _s.RunLog.Start(ProjectFilesService.MarkupToolId, project);
            scope.Input(SourcePath, "Markup source");
            scope.Output(result);
            scope.Complete();
        }
        catch (Exception) { /* logging never breaks a save */ }
    }

    public void Dispose()
    {
        _doc?.Dispose();
        _doc = null;
    }
}

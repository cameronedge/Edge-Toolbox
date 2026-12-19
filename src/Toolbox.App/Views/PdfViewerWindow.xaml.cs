using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Path = System.Windows.Shapes.Path;
using Toolbox.App.ViewModels.PdfViewer;
using Toolbox.Documents;

namespace Toolbox.App.Views;

/// <summary>value == parameter → true (ConvertBack: true → parameter). Multi: all values equal (case-insensitive strings).</summary>
public sealed class EqualsConverter : IValueConverter
{
    public static readonly IMultiValueConverter Multi = new MultiEquals();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => Equals(value, parameter);
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? parameter! : Binding.DoNothing;

    private sealed class MultiEquals : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture) =>
            values.Length >= 2 && values.All(v => string.Equals(v?.ToString(), values[0]?.ToString(), StringComparison.OrdinalIgnoreCase));
        public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}

/// <summary>
/// The in-app PDF viewer: page image (existing annotations render with it, read-only) plus an overlay canvas, in page
/// points, where the user's own markups are drawn, selected, moved and deleted.
/// </summary>
public partial class PdfViewerWindow : Window
{
    private readonly PdfViewerViewModel _vm;
    private readonly DispatcherTimer _renderTimer;
    private bool _fitted;
    /// <summary>Widest page bitmap (an arch sheet at 6000 px is about 100 MB of pixels); deeper zoom scales it up.</summary>
    private const int MaxRenderPx = 6000;

    // Drawing / moving state (page points).
    private Point _start;
    private Point _last;
    private bool _dragging;
    private List<Point>? _stroke;
    private Shape? _preview;
    private MarkupItem? _moving;
    private bool _panning;
    private Point _panStart;
    private Point _panOffset;
    private TextBox? _editor;
    private MarkupItem? _editing;
    private bool _editingIsNew;

    public PdfViewerWindow(PdfViewerViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        _renderTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(220), DispatcherPriority.Background, (_, _) => RenderNow(), Dispatcher);
        _renderTimer.Stop();
        vm.Items.CollectionChanged += OnItemsChanged;
        vm.PropertyChanged += OnVmChanged;
        vm.PageChanged += (_, _) => { CancelEditor(commit: true); Redraw(); if (!_fitted) FitWidth(); ScheduleRender(); };
        PreviewKeyDown += OnKey;
        Scroller.PreviewMouseWheel += OnWheel;
        Scroller.PreviewMouseDown += OnScrollerDown;
        Scroller.PreviewMouseMove += OnScrollerMove;
        Scroller.PreviewMouseUp += OnScrollerUp;
        Scroller.SizeChanged += (_, _) => { if (!_fitted && _vm.PageCount > 0) FitWidth(); };
        Closing += OnClosing;
        Closed += (_, _) => vm.Dispose();
    }

    public PdfViewerViewModel ViewModel => _vm;

    private double Dpi => VisualTreeHelper.GetDpi(this).DpiScaleX;
    /// <summary>One screen pixel in page points (for hit tolerances and preview strokes).</summary>
    private double PxToPt => 1 / Math.Max(0.01, _vm.Zoom);

    // ------------------------------------------------------------------ view model events

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PdfViewerViewModel.Zoom): ScheduleRender(); Redraw(); break;
            case nameof(PdfViewerViewModel.Selected): Redraw(); break;
            case nameof(PdfViewerViewModel.Tool):
                CancelEditor(commit: true);
                Overlay.Cursor = _vm.Tool == MarkupTool.Select ? Cursors.Arrow : Cursors.Cross;
                break;
        }
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => Redraw();

    private void ScheduleRender() { _renderTimer.Stop(); _renderTimer.Start(); }

    private void RenderNow()
    {
        _renderTimer.Stop();
        var px = (int)Math.Round(_vm.PageWidth * _vm.Zoom * Dpi);
        _ = _vm.RenderAsync(Math.Min(px, MaxRenderPx));
    }

    private void FitWidth()
    {
        if (Scroller.ActualWidth <= 0 || _vm.PageWidth <= 0) return;
        _vm.SetZoom((Scroller.ActualWidth - 48 - SystemParameters.VerticalScrollBarWidth) / _vm.PageWidth);
        _fitted = true;
    }

    private void FitPage()
    {
        if (Scroller.ActualWidth <= 0 || Scroller.ActualHeight <= 0) return;
        _vm.SetZoom(Math.Min((Scroller.ActualWidth - 48) / _vm.PageWidth, (Scroller.ActualHeight - 48) / _vm.PageHeight));
        _fitted = true;
    }

    private void OnFitWidth(object sender, RoutedEventArgs e) => FitWidth();
    private void OnFitPage(object sender, RoutedEventArgs e) => FitPage();

    // ------------------------------------------------------------------ overlay drawing

    private void Redraw()
    {
        Overlay.Children.Clear();
        foreach (var item in _vm.PageItems)
        {
            if (item == _editing) continue; // the text box is drawn by the editor
            foreach (var el in MarkupVisuals.Build(item)) Overlay.Children.Add(el);
        }
        if (_vm.Selected is { } s && s.Page == _vm.PageIndex)
        {
            var b = s.Bounds;
            double pad = 4 * PxToPt;
            var sel = new Rectangle
            {
                Width = b.Width + 2 * pad, Height = b.Height + 2 * pad,
                Stroke = (Brush)FindResource("Tb.AccentBrush"), StrokeThickness = 1.2 * PxToPt,
                StrokeDashArray = [4, 3], IsHitTestVisible = false,
            };
            Canvas.SetLeft(sel, b.X - pad); Canvas.SetTop(sel, b.Y - pad);
            Overlay.Children.Add(sel);
        }
        if (_preview is not null) Overlay.Children.Add(_preview);
        if (_editor is not null) Overlay.Children.Add(_editor);
    }

    // ------------------------------------------------------------------ mouse: draw, select, move

    private void OnOverlayDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm.PageCount == 0) return;
        var p = e.GetPosition(Overlay);
        if (_editor is not null) { CancelEditor(commit: true); e.Handled = true; return; }
        Scroller.Focus();

        if (_vm.Tool == MarkupTool.Select)
        {
            var hit = _vm.HitTest(p, 4 * PxToPt);
            _vm.Selected = hit;
            if (hit is null) { StartPan(e.GetPosition(Scroller)); e.Handled = true; return; }
            if (e.ClickCount == 2 && hit.IsTextKind) { BeginEdit(hit, isNew: false); e.Handled = true; return; }
            _moving = hit;
        }
        _start = _last = p;
        _dragging = true;
        Overlay.CaptureMouse();
        if (_vm.Tool == MarkupTool.Pen) _stroke = [p];
        e.Handled = true;
    }

    private void OnOverlayMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var p = e.GetPosition(Overlay);
        if (_moving is not null)
        {
            // Live move: draw the moved copy as the preview, commit on release (one undo step).
            _last = p;
            _preview = null;
            Overlay.Children.Clear();
            var moved = _moving.Offset(p.X - _start.X, p.Y - _start.Y);
            foreach (var item in _vm.PageItems.Where(i => i != _moving))
                foreach (var el in MarkupVisuals.Build(item)) Overlay.Children.Add(el);
            foreach (var el in MarkupVisuals.Build(moved)) Overlay.Children.Add(el);
            return;
        }
        if (_stroke is not null)
        {
            if ((p - _stroke[^1]).Length >= 1.5 * PxToPt) _stroke.Add(p);
        }
        _last = p;
        _preview = BuildPreview();
        Redraw();
    }

    private void OnOverlayUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        Overlay.ReleaseMouseCapture();
        var p = e.GetPosition(Overlay);
        _preview = null;
        if (_moving is not null)
        {
            var m = _moving;
            _moving = null;
            _vm.Move(m, p.X - _start.X, p.Y - _start.Y);
            Redraw();
            return;
        }
        Finish(_start, p);
        _stroke = null;
        Redraw();
    }

    private bool IsClick(Point a, Point b) => (a - b).Length < 4 * PxToPt;

    private static Rect Box(Point a, Point b) => new(a, b);

    private void Finish(Point a, Point b)
    {
        double fs = _vm.FontSize;
        switch (_vm.Tool)
        {
            case MarkupTool.Pen when _stroke is { Count: >= 2 }:
                _vm.Add(_vm.NewItem(MarkupKind.Ink, points: _stroke.ToList()));
                break;
            case MarkupTool.Rectangle when !IsClick(a, b):
                _vm.Add(_vm.NewItem(MarkupKind.Rectangle, Box(a, b)));
                break;
            case MarkupTool.Cloud when !IsClick(a, b):
                _vm.Add(_vm.NewItem(MarkupKind.Cloud, Box(a, b)));
                break;
            case MarkupTool.Highlight when !IsClick(a, b):
                _vm.Add(_vm.NewItem(MarkupKind.Highlight, Box(a, b)));
                break;
            case MarkupTool.Line when !IsClick(a, b):
                _vm.Add(_vm.NewItem(MarkupKind.Line, points: [a, b]));
                break;
            case MarkupTool.Arrow when !IsClick(a, b):
                _vm.Add(_vm.NewItem(MarkupKind.Arrow, points: [a, b]));
                break;
            case MarkupTool.Text:
            {
                var box = IsClick(a, b) ? new Rect(a.X, a.Y, fs * 16, fs * 1.15 + 6) : Box(a, b);
                var item = _vm.NewItem(MarkupKind.Text, box);
                _vm.AddPending(item);
                BeginEdit(item, isNew: true);
                break;
            }
            case MarkupTool.Callout:
            {
                // Press at the arrow tip, release where the text goes (a click puts the text up and to the right).
                var at = IsClick(a, b) ? new Point(a.X + fs * 4, a.Y - fs * 5) : b;
                var box = new Rect(at.X, at.Y - (fs * 1.15 + 6) / 2, fs * 14, fs * 1.15 + 6);
                if (at.X < a.X) box.X = at.X - box.Width;
                var item = _vm.NewItem(MarkupKind.Callout, box, leader: a);
                _vm.AddPending(item);
                BeginEdit(item, isNew: true);
                break;
            }
        }
    }

    private Shape? BuildPreview()
    {
        var brush = MarkupVisuals.BrushOf(_vm.ColorHex);
        double lw = Math.Max(_vm.LineWidth, PxToPt);
        switch (_vm.Tool)
        {
            case MarkupTool.Pen when _stroke is not null:
                return new Polyline { Points = new PointCollection(_stroke), Stroke = brush, StrokeThickness = lw, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, IsHitTestVisible = false };
            case MarkupTool.Line or MarkupTool.Arrow or MarkupTool.Callout:
                return new Line { X1 = _start.X, Y1 = _start.Y, X2 = _last.X, Y2 = _last.Y, Stroke = brush, StrokeThickness = lw, StrokeDashArray = _vm.Tool == MarkupTool.Callout ? [3, 2] : null, IsHitTestVisible = false };
            case MarkupTool.Rectangle or MarkupTool.Cloud or MarkupTool.Highlight or MarkupTool.Text:
            {
                var r = Box(_start, _last);
                var rect = new Rectangle { Width = r.Width, Height = r.Height, Stroke = brush, StrokeThickness = lw, IsHitTestVisible = false };
                if (_vm.Tool == MarkupTool.Highlight) { rect.Fill = MarkupVisuals.BrushOf(_vm.ColorHex, 0.35); rect.Stroke = null; }
                if (_vm.Tool is MarkupTool.Text or MarkupTool.Cloud) rect.StrokeDashArray = [3, 2];
                Canvas.SetLeft(rect, r.X); Canvas.SetTop(rect, r.Y);
                return rect;
            }
        }
        return null;
    }

    // ------------------------------------------------------------------ text editing

    private void BeginEdit(MarkupItem item, bool isNew)
    {
        CancelEditor(commit: true);
        _editing = item;
        _editingIsNew = isNew;
        _editor = new TextBox
        {
            Text = item.Text,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Arial"),
            FontSize = item.FontSize,
            Foreground = MarkupVisuals.BrushOf(item.ColorHex),
            Background = Brushes.White,
            BorderBrush = (Brush)FindResource("Tb.AccentBrush"),
            BorderThickness = new Thickness(Math.Max(0.5, PxToPt)),
            Padding = new Thickness(2),
            MinHeight = item.Box.Height,
            Width = Math.Max(item.Box.Width, item.FontSize * 4),
            MinWidth = 0,
            // The Fluent TextBox template has its own padding and minimum size: keep it plain at page scale.
            Style = null,
        };
        _editor.MinHeight = item.Box.Height;
        Canvas.SetLeft(_editor, item.Box.X); Canvas.SetTop(_editor, item.Box.Y);
        _editor.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { CancelEditor(commit: !_editingIsNew || _editor!.Text.Length > 0); e.Handled = true; }
            else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control) { CancelEditor(commit: true); e.Handled = true; }
        };
        _editor.LostKeyboardFocus += (_, _) => Dispatcher.BeginInvoke(() => CancelEditor(commit: true), DispatcherPriority.Input);
        Redraw();
        Dispatcher.BeginInvoke(() => { _editor?.Focus(); _editor?.SelectAll(); }, DispatcherPriority.Input);
    }

    private void CancelEditor(bool commit)
    {
        if (_editor is null || _editing is null) return;
        var editor = _editor; var item = _editing; var isNew = _editingIsNew;
        _editor = null; _editing = null;
        var height = Math.Max(item.Box.Height, editor.ActualHeight);
        var sized = item with { Box = new Rect(item.Box.X, item.Box.Y, editor.ActualWidth > 0 ? editor.ActualWidth : item.Box.Width, height) };
        if (isNew)
        {
            var i = _vm.Items.IndexOf(item);
            if (i >= 0) _vm.Items[i] = sized;
            var kept = _vm.CommitText(sized, commit ? editor.Text : "", isNew: true);
            if (kept is not null) _vm.Selected = null;
        }
        else if (commit) _vm.CommitText(item, editor.Text, isNew: false);
        Redraw();
        Scroller.Focus();
    }

    // ------------------------------------------------------------------ pan, zoom, keys

    private void StartPan(Point inScroller)
    {
        _panning = true;
        _panStart = inScroller;
        _panOffset = new Point(Scroller.HorizontalOffset, Scroller.VerticalOffset);
        Scroller.CaptureMouse();
        Scroller.Cursor = Cursors.SizeAll;
    }

    private void OnScrollerDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle) { StartPan(e.GetPosition(Scroller)); e.Handled = true; }
    }

    private void OnScrollerMove(object sender, MouseEventArgs e)
    {
        if (!_panning) return;
        var p = e.GetPosition(Scroller);
        Scroller.ScrollToHorizontalOffset(_panOffset.X - (p.X - _panStart.X));
        Scroller.ScrollToVerticalOffset(_panOffset.Y - (p.Y - _panStart.Y));
    }

    private void OnScrollerUp(object sender, MouseButtonEventArgs e)
    {
        if (!_panning) return;
        _panning = false;
        Scroller.ReleaseMouseCapture();
        Scroller.Cursor = null;
        e.Handled = true;
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        // Keep the page point under the mouse where it is.
        var inPage = e.GetPosition(Overlay);
        var inView = e.GetPosition(Scroller);
        _vm.SetZoom(_vm.Zoom * (e.Delta > 0 ? 1.15 : 1 / 1.15));
        Scroller.UpdateLayout();
        var now = Overlay.TranslatePoint(inPage, Scroller);
        Scroller.ScrollToHorizontalOffset(Scroller.HorizontalOffset + now.X - inView.X);
        Scroller.ScrollToVerticalOffset(Scroller.VerticalOffset + now.Y - inView.Y);
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (_editor is not null && _editor.IsKeyboardFocusWithin) return;
        var ctrl = Keyboard.Modifiers == ModifierKeys.Control;
        if (ctrl && e.Key == Key.Z) { _vm.UndoCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && e.Key == Key.S) { if (_vm.SaveCommand.CanExecute(null)) _vm.SaveCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && e.Key is Key.OemPlus or Key.Add) { _vm.ZoomInCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && e.Key is Key.OemMinus or Key.Subtract) { _vm.ZoomOutCommand.Execute(null); e.Handled = true; return; }
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        switch (e.Key)
        {
            case Key.Delete or Key.Back when _vm.Selected is not null: _vm.DeleteCommand.Execute(null); break;
            case Key.Escape: _vm.Selected = null; _vm.Tool = MarkupTool.Select; break;
            case Key.PageDown: if (_vm.NextPageCommand.CanExecute(null)) _vm.NextPageCommand.Execute(null); break;
            case Key.PageUp: if (_vm.PreviousPageCommand.CanExecute(null)) _vm.PreviousPageCommand.Execute(null); break;
            case Key.V: _vm.Tool = MarkupTool.Select; break;
            case Key.P: _vm.Tool = MarkupTool.Pen; break;
            case Key.T: _vm.Tool = MarkupTool.Text; break;
            case Key.Q: _vm.Tool = MarkupTool.Callout; break;
            case Key.C: _vm.Tool = MarkupTool.Cloud; break;
            case Key.H: _vm.Tool = MarkupTool.Highlight; break;
            case Key.R: _vm.Tool = MarkupTool.Rectangle; break;
            case Key.A: _vm.Tool = MarkupTool.Arrow; break;
            case Key.L: _vm.Tool = MarkupTool.Line; break;
            default: return;
        }
        e.Handled = true;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        CancelEditor(commit: true);
        if (!_vm.IsDirty || _vm.Items.Count == 0) return;
        var answer = MessageBox.Show(this, "Save your markups to the markup copy before closing?", Title,
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel) { e.Cancel = true; return; }
        if (answer == MessageBoxResult.Yes)
        {
            e.Cancel = true;
            _ = SaveThenCloseAsync();
        }
    }

    private async Task SaveThenCloseAsync()
    {
        var result = await _vm.SaveAsync();
        if (result is not null) Close();
    }
}

/// <summary>WPF shapes for a markup, in page points (the overlay canvas is scaled with the page).</summary>
internal static class MarkupVisuals
{
    public const double CloudChord = 14; // as PdfMarkupWriter.CloudChord

    public static SolidColorBrush BrushOf(string hex, double opacity = 1)
    {
        Color c;
        try { c = (Color)ColorConverter.ConvertFromString(hex); }
        catch (FormatException) { c = Colors.Red; }
        var b = new SolidColorBrush(c) { Opacity = opacity };
        b.Freeze();
        return b;
    }

    public static IEnumerable<UIElement> Build(MarkupItem m)
    {
        var brush = BrushOf(m.ColorHex);
        double lw = m.LineWidth > 0 ? m.LineWidth : 1.5;
        switch (m.Kind)
        {
            case MarkupKind.Ink:
                yield return new Polyline
                {
                    Points = new PointCollection(m.Points), Stroke = brush, StrokeThickness = lw, IsHitTestVisible = false,
                    StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                };
                break;
            case MarkupKind.Line when m.Points.Count >= 2:
                yield return new Line { X1 = m.Points[0].X, Y1 = m.Points[0].Y, X2 = m.Points[^1].X, Y2 = m.Points[^1].Y, Stroke = brush, StrokeThickness = lw, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, IsHitTestVisible = false };
                break;
            case MarkupKind.Arrow when m.Points.Count >= 2:
                yield return new Path { Data = ArrowGeometry(m.Points[0], m.Points[^1], Math.Max(10, lw * 4)), Stroke = brush, StrokeThickness = lw, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, IsHitTestVisible = false };
                break;
            case MarkupKind.Rectangle:
                yield return At(new Rectangle { Width = m.Box.Width, Height = m.Box.Height, Stroke = brush, StrokeThickness = lw, IsHitTestVisible = false }, m.Box);
                break;
            case MarkupKind.Highlight:
                yield return At(new Rectangle { Width = m.Box.Width, Height = m.Box.Height, Fill = BrushOf(m.ColorHex, 0.55), IsHitTestVisible = false }, m.Box);
                break;
            case MarkupKind.Cloud:
                yield return new Path { Data = CloudGeometry(m.Box, CloudChord), Stroke = brush, StrokeThickness = lw, StrokeLineJoin = PenLineJoin.Round, IsHitTestVisible = false };
                break;
            case MarkupKind.Text:
                yield return At(TextBlockFor(m, brush, border: null, 0), m.Box);
                break;
            case MarkupKind.Callout:
                var leader = m.CalloutLeader();
                if (leader.Count == 3)
                {
                    var g = new PathGeometry();
                    var fig = new PathFigure { StartPoint = leader[0] };
                    fig.Segments.Add(new LineSegment(leader[1], true));
                    fig.Segments.Add(new LineSegment(leader[2], true));
                    g.Figures.Add(fig);
                    g.Figures.Add(Head(leader[1], leader[2], 9));
                    yield return new Path { Data = g, Stroke = brush, StrokeThickness = lw, StrokeLineJoin = PenLineJoin.Round, IsHitTestVisible = false };
                }
                yield return At(TextBlockFor(m, brush, brush, lw), m.Box);
                break;
        }
    }

    private static FrameworkElement TextBlockFor(MarkupItem m, Brush fg, Brush? border, double lw) => new Border
    {
        Width = m.Box.Width,
        MinHeight = m.Box.Height,
        Background = border is null ? Brushes.Transparent : Brushes.White,
        BorderBrush = border,
        BorderThickness = new Thickness(lw),
        Padding = new Thickness(3),
        IsHitTestVisible = false,
        Child = new TextBlock { Text = m.Text, Foreground = fg, FontFamily = new FontFamily("Arial"), FontSize = m.FontSize, TextWrapping = TextWrapping.Wrap },
    };

    private static UIElement At(FrameworkElement el, Rect r)
    {
        Canvas.SetLeft(el, r.X);
        Canvas.SetTop(el, r.Y);
        return el;
    }

    private static PathFigure Head(Point from, Point tip, double len)
    {
        var d = tip - from;
        if (d.Length < 1e-6) return new PathFigure();
        d.Normalize();
        const double a = Math.PI / 6;
        double c = Math.Cos(a), s = Math.Sin(a);
        var w1 = new Point(tip.X - len * (d.X * c - d.Y * s), tip.Y - len * (d.Y * c + d.X * s));
        var w2 = new Point(tip.X - len * (d.X * c + d.Y * s), tip.Y - len * (d.Y * c - d.X * s));
        var fig = new PathFigure { StartPoint = w1 };
        fig.Segments.Add(new LineSegment(tip, true));
        fig.Segments.Add(new LineSegment(w2, true));
        return fig;
    }

    private static Geometry ArrowGeometry(Point a, Point b, double head)
    {
        var g = new PathGeometry();
        var line = new PathFigure { StartPoint = a };
        line.Segments.Add(new LineSegment(b, true));
        g.Figures.Add(line);
        g.Figures.Add(Head(a, b, head));
        return g;
    }

    /// <summary>Scallops around the box, bulging outward (clockwise on screen), about one per <paramref name="chord"/> points.</summary>
    public static Geometry CloudGeometry(Rect box, double chord)
    {
        Point[] pts = [box.TopLeft, box.TopRight, box.BottomRight, box.BottomLeft];
        var fig = new PathFigure { StartPoint = pts[0], IsClosed = true };
        for (int i = 0; i < 4; i++)
        {
            var a = pts[i]; var b = pts[(i + 1) % 4];
            var d = b - a;
            double len = d.Length;
            if (len < 1e-6) continue;
            int n = Math.Max(1, (int)Math.Round(len / chord));
            double seg = len / n;
            d.Normalize();
            for (int j = 1; j <= n; j++)
                fig.Segments.Add(new ArcSegment(a + d * seg * j, new Size(seg / 2, seg / 2), 0, false, SweepDirection.Clockwise, true));
        }
        var g = new PathGeometry();
        g.Figures.Add(fig);
        return g;
    }
}

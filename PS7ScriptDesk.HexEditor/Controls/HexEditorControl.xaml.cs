using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Input = System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Data;
using PS7ScriptDesk.HexEditor;

namespace PS7ScriptDesk.HexEditor.Controls;

internal enum HexCellRow { Character, High, Low }
public enum HexGoToMode { Offset, Line }

public sealed class HexSelectionLeftConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length < 4 || !TryLong(values[0], out var selected) || !TryLong(values[1], out var rowOffset) || !TryLong(values[2], out var byteCount) || !TryDouble(values[3], out var cellWidth) || selected < rowOffset || selected >= rowOffset + byteCount) return 0d;
        return (selected - rowOffset) * cellWidth;
    }

    internal static bool TryLong(object? value, out long result)
    {
        try { result = value is null ? 0 : System.Convert.ToInt64(value, CultureInfo.InvariantCulture); return value is not null; }
        catch { result = 0; return false; }
    }

    internal static bool TryDouble(object? value, out double result)
    {
        try { result = value is null ? 0 : System.Convert.ToDouble(value, CultureInfo.InvariantCulture); return value is not null; }
        catch { result = 0; return false; }
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class HexSelectionOpacityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length < 3 || !HexSelectionLeftConverter.TryLong(values[0], out var selected) || !HexSelectionLeftConverter.TryLong(values[1], out var rowOffset) || !HexSelectionLeftConverter.TryLong(values[2], out var byteCount) || selected < rowOffset || selected >= rowOffset + byteCount) return 0d;
        return 0.10d;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class HexActiveNibbleOpacityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length < 4 || !HexSelectionLeftConverter.TryLong(values[0], out var selected) || !HexSelectionLeftConverter.TryLong(values[1], out var rowOffset) || !HexSelectionLeftConverter.TryLong(values[2], out var byteCount) || values[3] is not bool active || !active || selected < rowOffset || selected >= rowOffset + byteCount) return 0d;
        return 0.70d;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public partial class HexEditorControl : UserControl, IDisposable
{
    private const double HorizontalPaddingDip = 16;
    private HexViewerViewModel _viewModel;
    private readonly DispatcherTimer _resizeTimer;
    private readonly DispatcherTimer _cursorBlinkTimer;
    private Window? _hostWindow;
    private bool _updatingScrollBar;
    private bool _closing;
    private bool _disposed;

    internal HexViewerViewModel ViewModelForDiagnostics => _viewModel;
    internal System.Windows.Controls.ListBox RowsListForDiagnostics => RowsList;
    internal Border EditorInputSurfaceForDiagnostics => EditorInputSurface;
    internal ScrollViewer? RowsScrollViewerForDiagnostics => FindDescendant<ScrollViewer>(RowsList);

    public event EventHandler? DirtyStateChanged;
    public event EventHandler<Exception>? OperationFailed;
    public bool IsDirty => _viewModel.IsDirty;
    public bool CanSave => _viewModel.CanSave;
    public bool IsEditMode => _viewModel.IsEditMode;
    public string Status => _viewModel.Status;
    public string? CurrentFilePath => string.IsNullOrEmpty(_viewModel.FilePath) ? null : _viewModel.FilePath;

    public HexEditorControl()
    {
        InitializeComponent();
        _viewModel = new HexViewerViewModel("", (HexTextLayoutOptions?)null, null);
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _resizeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(75) };
        _resizeTimer.Tick += ResizeTimer_OnTick;
        _cursorBlinkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(530) };
        _cursorBlinkTimer.Tick += CursorBlinkTimer_OnTick;
        DataContext = _viewModel;
    }

    public async Task OpenFileAsync(string filePath, HexTextLayoutOptions? textLayout = null, long? initialOffset = null)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (_viewModel.IsDirty) throw new InvalidOperationException("Save or discard the current document before opening another file.");
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _viewModel.Dispose();
        _viewModel = new HexViewerViewModel(Path.GetFullPath(filePath), textLayout, initialOffset);
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        DataContext = _viewModel;
        await _viewModel.InitializeAsync();
        if (_viewModel.Source is null)
        {
            var failure = new IOException(_viewModel.Status);
            OperationFailed?.Invoke(this, failure);
            throw failure;
        }
        if (IsLoaded) { await ApplyViewportLayoutAsync(); UpdateScrollBar(); }
        DirtyStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task SaveAsync() { ThrowIfDisposed(); return _viewModel.SaveAsync(); }
    public Task SaveAsAsync(string destinationPath) { ThrowIfDisposed(); return _viewModel.SaveAsAsync(destinationPath); }

    public void CloseDocument(bool discardChanges = false)
    {
        ThrowIfDisposed();
        if (_viewModel.IsDirty && !discardChanges) throw new InvalidOperationException("The document has unsaved byte edits.");
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _viewModel.Dispose();
        _viewModel = new HexViewerViewModel("", (HexTextLayoutOptions?)null, null);
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        DataContext = _viewModel;
        DirtyStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (_viewModel.IsDirty) throw new InvalidOperationException("Save or explicitly discard the current document before disposing the HEX editor.");
        _disposed = true;
        _closing = true;
        DetachHostWindow();
        _resizeTimer.Stop(); _resizeTimer.Tick -= ResizeTimer_OnTick;
        StopCursorBlink(); _cursorBlinkTimer.Tick -= CursorBlinkTimer_OnTick;
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _viewModel.Dispose();
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(HexViewerViewModel.IsDirty) or nameof(HexViewerViewModel.CanSave))
            DirtyStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private async void Control_OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachHostWindow();
        await RunSafelyAsync(ApplyViewportLayoutAsync, "HexEditorControl.LoadedLayout");
        UpdateScrollBar();
    }

    private void Control_OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachHostWindow(); _resizeTimer.Stop(); StopCursorBlink();
    }

    private void AttachHostWindow()
    {
        var window = Window.GetWindow(this);
        if (ReferenceEquals(window, _hostWindow)) return;
        DetachHostWindow(); _hostWindow = window;
        if (_hostWindow is not null) { _hostWindow.Activated += Window_OnActivated; _hostWindow.Deactivated += Window_OnDeactivated; }
    }

    private void DetachHostWindow()
    {
        if (_hostWindow is null) return;
        _hostWindow.Activated -= Window_OnActivated; _hostWindow.Deactivated -= Window_OnDeactivated; _hostWindow = null;
    }

    private void Window_OnActivated(object? sender, EventArgs e) => RestartCursorBlink();
    private void Window_OnDeactivated(object? sender, EventArgs e) => StopCursorBlink();
    private void EditorInputSurface_OnGotKeyboardFocus(object sender, Input.KeyboardFocusChangedEventArgs e) => RestartCursorBlink();
    private void EditorInputSurface_OnLostKeyboardFocus(object sender, Input.KeyboardFocusChangedEventArgs e) => StopCursorBlink();
    private void CursorBlinkTimer_OnTick(object? sender, EventArgs e) => _viewModel.SetCursorVisible(!_viewModel.CursorVisible);

    private void RestartCursorBlink()
    {
        if (!_viewModel.IsEditMode || !_viewModel.HasActiveCell || Window.GetWindow(this)?.IsActive != true || !IsEditorFocused()) { StopCursorBlink(); return; }
        _viewModel.SetCursorVisible(true); _cursorBlinkTimer.Stop(); _cursorBlinkTimer.Start();
    }

    private void StopCursorBlink() { _cursorBlinkTimer.Stop(); _viewModel.SetCursorVisible(false); }
    private void Control_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!IsLoaded) return;
        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    private async void ResizeTimer_OnTick(object? sender, EventArgs e)
    {
        _resizeTimer.Stop();
        await RunSafelyAsync(ApplyViewportLayoutAsync, "HexViewerWindow.Resize");
    }

    private async Task ApplyViewportLayoutAsync()
    {
        if (!IsLoaded) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        var typeface = new System.Windows.Media.Typeface(new System.Windows.Media.FontFamily("Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var measured = new FormattedText("A", CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight, typeface, _viewModel.FontSize, System.Windows.Media.Brushes.Black, dpi.PixelsPerDip);
        var offsetMeasure = new FormattedText("0000000000000000", CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight, typeface, _viewModel.FontSize, System.Windows.Media.Brushes.Black, dpi.PixelsPerDip);
        await _viewModel.UpdateViewportAsync(EditorInputSurface.ActualWidth, offsetMeasure.WidthIncludingTrailingWhitespace + 8, measured.WidthIncludingTrailingWhitespace, HorizontalPaddingDip, dpi.DpiScaleX);
        _viewModel.SetViewportHeight(EditorInputSurface.ActualHeight);
        UpdateScrollBar();
        await SynchronizeViewportToCursorAsync(Input.Key.None, Stopwatch.GetTimestamp(), null, null, null);
    }

    private async void GoButton_OnClick(object sender, RoutedEventArgs e) => await RunSafelyAsync(GoToAsync, "HexViewerWindow.GoTo");

    private async void OffsetTextBox_OnKeyDown(object sender, Input.KeyEventArgs e)
    {
        if (e.Key != Input.Key.Enter) return;
        e.Handled = true;
        await RunSafelyAsync(GoToAsync, "HexViewerWindow.GoTo");
    }

    private async Task GoToAsync()
    {
        await _viewModel.GoToAsync(OffsetTextBox.Text);
        await SynchronizeViewportToCursorAsync(Input.Key.None, Stopwatch.GetTimestamp(), null, null, null);
        UpdateScrollBar();
    }

    private async void OffsetScrollBar_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingScrollBar || !IsLoaded) return;
        await RunSafelyAsync(() => _viewModel.SetRowStartAsync((long)e.NewValue), "HexViewerWindow.Scroll");
    }

    private async void ZoomOutButton_OnClick(object sender, RoutedEventArgs e) => await RunSafelyAsync(() => ChangeZoomAsync(-HexViewerLayout.ZoomStepPercent), "HexViewerWindow.ZoomOut");
    private async void ZoomInButton_OnClick(object sender, RoutedEventArgs e) => await RunSafelyAsync(() => ChangeZoomAsync(HexViewerLayout.ZoomStepPercent), "HexViewerWindow.ZoomIn");

    private async void Control_OnPreviewMouseWheel(object sender, Input.MouseWheelEventArgs e)
    {
        if (!Input.Keyboard.IsKeyDown(Input.Key.LeftCtrl) && !Input.Keyboard.IsKeyDown(Input.Key.RightCtrl)) return;
        e.Handled = true;
        await RunSafelyAsync(() => ChangeZoomAsync(e.Delta > 0 ? HexViewerLayout.ZoomStepPercent : -HexViewerLayout.ZoomStepPercent), "HexViewerWindow.MouseZoom");
    }

    private async void Control_OnPreviewKeyDown(object sender, Input.KeyEventArgs e)
    {
        var navigationStart = Stopwatch.GetTimestamp();
        var editorFocusedBefore = IsEditorFocused();
        var selectedBefore = _viewModel.SelectedOffset;
        var rowBefore = _viewModel.CursorRowNumber;
        var positionBefore = _viewModel.CursorPosition;
        if (_viewModel.IsEditMode && editorFocusedBefore)
        {
            var editHandled = await _viewModel.HandleEditKeyAsync(e.Key, Input.Keyboard.IsKeyDown(Input.Key.LeftShift) || Input.Keyboard.IsKeyDown(Input.Key.RightShift), Input.Keyboard.IsKeyDown(Input.Key.LeftCtrl) || Input.Keyboard.IsKeyDown(Input.Key.RightCtrl), navigationStart);
            if (editHandled)
            {
                e.Handled = true;
                await SynchronizeViewportToCursorAsync(e.Key, navigationStart, selectedBefore, rowBefore, positionBefore);
                if (_viewModel.LastKeyMoved || e.Key is Input.Key.PageUp or Input.Key.PageDown) _viewModel.SetCursorVisible(true);
                RestartCursorBlink();
                if (_viewModel.LastKeyMoved && IsEditorFocused()) _viewModel.SetCursorVisible(true);
                return;
            }
        }
        if (!Input.Keyboard.IsKeyDown(Input.Key.LeftCtrl) && !Input.Keyboard.IsKeyDown(Input.Key.RightCtrl)) return;
        if (e.Key is Input.Key.D0 or Input.Key.NumPad0) { e.Handled = true; await RunSafelyAsync(() => SetZoomAsync(100), "HexViewerWindow.ZoomReset"); return; }
        var change = e.Key is Input.Key.Add or Input.Key.OemPlus ? HexViewerLayout.ZoomStepPercent : e.Key is Input.Key.Subtract or Input.Key.OemMinus ? -HexViewerLayout.ZoomStepPercent : 0;
        if (change == 0) return;
        e.Handled = true;
        await RunSafelyAsync(() => ChangeZoomAsync(change), "HexViewerWindow.KeyboardZoom");
    }

    private async void EditButton_OnClick(object sender, RoutedEventArgs e)
    {
        await RunSafelyAsync(() => _viewModel.ToggleEditModeAsync(), "HexViewerWindow.EditMode");
        if (!_viewModel.IsEditMode) StopCursorBlink();
    }
    private async void SaveButton_OnClick(object sender, RoutedEventArgs e) => await RunSafelyAsync(_viewModel.SaveAsync, "HexViewerWindow.Save");
    private async void SaveAsButton_OnClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { FileName = System.IO.Path.GetFileName(_viewModel.FilePath), Filter = "All files|*.*" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) await RunSafelyAsync(() => _viewModel.SaveAsAsync(dialog.FileName), "HexViewerWindow.SaveAs");
    }

    private async void RowsList_OnPreviewMouseLeftButtonDown(object sender, Input.MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not System.Windows.Controls.TextBlock textBlock || textBlock.DataContext is not HexRow row) return;
        var point = e.GetPosition(textBlock);
        var tag = textBlock.Tag?.ToString();
        var lineIndex = tag switch { "High" => 1, "Low" => 2, _ => 0 };
        var lineHeight = Math.Max(1, _viewModel.FontSize * 1.2);
        if (!HexHitTesting.TryResolve(point.X, lineIndex * lineHeight + 1, 0, Math.Max(1, _viewModel.CellWidthDip), lineHeight, row.Bytes.Count, out var hit)) return;
        var line = hit.Line switch { HexHitLine.HighNibble => HexCellRow.High, HexHitLine.LowNibble => HexCellRow.Low, _ => HexCellRow.Character };
        if (_viewModel.IsEditMode) { EditorInputSurface.Focus(); Input.Keyboard.Focus(EditorInputSurface); Input.FocusManager.SetFocusedElement(this, EditorInputSurface); }
        e.Handled = true;
        await RunSafelyAsync(async () =>
        {
            await _viewModel.SelectByteAsync(row.Offset + hit.ByteIndex, line);
            await SynchronizeViewportToCursorAsync(Input.Key.None, Stopwatch.GetTimestamp(), null, null, null);
        }, "HexViewerWindow.SelectByte");
        RestartCursorBlink();
    }

    private async Task<ViewportTiming> SynchronizeViewportToCursorAsync(Input.Key key, long navigationStart, long? selectedBefore, long? rowBefore, long? positionBefore)
    {
        if (!IsLoaded || _viewModel.SelectedOffset is not long selectedOffset) return default;
        var scrollViewer = FindDescendant<ScrollViewer>(RowsList);
        if (scrollViewer is null) return default;

        var syncStart = Stopwatch.GetTimestamp();
        var captureStart = Stopwatch.GetTimestamp();
        var before = CaptureViewportState(scrollViewer, selectedOffset);
        var captureTicks = Stopwatch.GetTimestamp() - captureStart;
        var dispatcherInvocations = 0;
        var rebuilt = false;
        var targetRow = _viewModel.Rows.FirstOrDefault(row => selectedOffset >= row.Offset && selectedOffset < row.Offset + row.Bytes.Count);
        var method = "none";
        var targetVisibleBefore = IsTargetVisible(scrollViewer, targetRow);

        var forcePageFollow = key is Input.Key.PageUp or Input.Key.PageDown;
        if (targetRow is not null && (forcePageFollow || !targetVisibleBefore))
        {
            var container = RowsList.ItemContainerGenerator.ContainerFromItem(targetRow) as ListBoxItem;
            if (container is null)
            {
                RowsList.ScrollIntoView(targetRow);
                method = "scroll-into-view";
                dispatcherInvocations++;
                await Dispatcher.InvokeAsync(() => RowsList.UpdateLayout(), DispatcherPriority.Loaded);
                container = RowsList.ItemContainerGenerator.ContainerFromItem(targetRow) as ListBoxItem;
            }

            if (container is not null)
            {
                var bounds = GetContainerBounds(scrollViewer, container);
                if (forcePageFollow)
                {
                    var pageOffset = key == Input.Key.PageDown
                        ? scrollViewer.VerticalOffset + bounds.Top
                        : scrollViewer.VerticalOffset + bounds.Bottom - scrollViewer.ViewportHeight;
                    scrollViewer.ScrollToVerticalOffset(Math.Max(0, pageOffset));
                    method = "page-follow";
                    dispatcherInvocations++;
                    await Dispatcher.InvokeAsync(() => RowsList.UpdateLayout(), DispatcherPriority.Render);
                }
                else if (bounds.Top < 0 || bounds.Bottom > scrollViewer.ViewportHeight)
                {
                    if (scrollViewer.CanContentScroll)
                    {
                        RowsList.ScrollIntoView(targetRow);
                        method = method == "none" ? "scroll-into-view" : method + "+scroll-into-view";
                    }
                    else
                    {
                        var delta = bounds.Top < 0 ? bounds.Top : bounds.Bottom - scrollViewer.ViewportHeight;
                        scrollViewer.ScrollToVerticalOffset(Math.Max(0, scrollViewer.VerticalOffset + delta));
                        method = "scroll-to-vertical-offset";
                    }
                    rebuilt = true;
                    dispatcherInvocations++;
                    await Dispatcher.InvokeAsync(() => RowsList.UpdateLayout(), DispatcherPriority.Render);
                }
            }
        }

        captureStart = Stopwatch.GetTimestamp();
        var after = CaptureViewportState(scrollViewer, selectedOffset);
        captureTicks += Stopwatch.GetTimestamp() - captureStart;
        return new(ElapsedMilliseconds(syncStart), captureTicks * 1000d / Stopwatch.Frequency, dispatcherInvocations, rebuilt);
    }

    private static double ElapsedMilliseconds(long started) => (Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency;

    private ViewportState CaptureViewportState(ScrollViewer scrollViewer, long selectedOffset)
    {
        var first = long.MaxValue;
        var last = 0L;
        foreach (var row in _viewModel.Rows)
        {
            var container = RowsList.ItemContainerGenerator.ContainerFromItem(row) as ListBoxItem;
            if (container is null) continue;
            var bounds = GetContainerBounds(scrollViewer, container);
            if (bounds.Bottom <= 0 || bounds.Top >= scrollViewer.ViewportHeight) continue;
            var logicalRow = _viewModel.LogicalRowNumberForOffset(row.Offset);
            if (logicalRow <= 0) continue;
            first = Math.Min(first, logicalRow);
            last = Math.Max(last, logicalRow);
        }
        return new ViewportState(first == long.MaxValue ? 0 : first, last, scrollViewer.VerticalOffset, scrollViewer.ViewportHeight, scrollViewer.ExtentHeight, IsTargetVisible(scrollViewer, _viewModel.Rows.FirstOrDefault(row => selectedOffset >= row.Offset && selectedOffset < row.Offset + row.Bytes.Count)));
    }

    private static bool IsTargetVisible(ScrollViewer scrollViewer, HexRow? row)
    {
        if (row is null) return false;
        var list = FindAncestor<System.Windows.Controls.ListBox>(scrollViewer);
        var container = list?.ItemContainerGenerator.ContainerFromItem(row) as ListBoxItem;
        if (container is null || !container.IsVisible) return false;
        var bounds = GetContainerBounds(scrollViewer, container);
        return bounds.Bottom > 0 && bounds.Top < scrollViewer.ViewportHeight;
    }

    private static Rect GetContainerBounds(ScrollViewer scrollViewer, FrameworkElement container)
    {
        return container.TransformToAncestor(scrollViewer).TransformBounds(new Rect(new System.Windows.Point(0, 0), container.RenderSize));
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) return match;
            var nested = FindDescendant<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static T? FindAncestor<T>(DependencyObject child) where T : DependencyObject
    {
        var current = VisualTreeHelper.GetParent(child);
        while (current is not null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private readonly record struct ViewportState(long FirstLogicalRow, long LastLogicalRow, double VerticalOffset, double ViewportHeight, double ExtentHeight, bool TargetVisible);
    private readonly record struct ViewportTiming(double TotalMs, double CaptureMs, int DispatcherInvocations, bool Rebuilt);

    private bool IsEditorFocused() => ReferenceEquals(Input.Keyboard.FocusedElement, EditorInputSurface) || ReferenceEquals(Input.Keyboard.FocusedElement, this);


    private async Task ChangeZoomAsync(int delta) => await SetZoomAsync(_viewModel.ZoomPercent + delta);
    private async Task SetZoomAsync(int zoomPercent)
    {
        await _viewModel.SetZoomAsync(zoomPercent);
        await ApplyViewportLayoutAsync();
    }

    private async Task RunSafelyAsync(Func<Task> operation, string context)
    {
        if (_closing) return;
        try { await operation(); }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            OperationFailed?.Invoke(this, exception);
            _viewModel.SetFailureStatus("The HEX editor operation failed.");
        }
    }

    internal void UpdateScrollBar()
    {
        _updatingScrollBar = true;
        OffsetScrollBar.Maximum = _viewModel.MaximumRowStart;
        OffsetScrollBar.ViewportSize = _viewModel.ViewportRows;
        OffsetScrollBar.LargeChange = Math.Max(1, _viewModel.ViewportRows / 2);
        OffsetScrollBar.Value = _viewModel.RowStart;
        _updatingScrollBar = false;
    }
}

internal sealed class HexViewerViewModel : INotifyPropertyChanged
{
    public const int VisibleRows = 256;
    private readonly long? _initialOffset;
    private CancellationTokenSource? _loadCancellation;
    private long _rowStart;
    private string _status = "Loading…";
    private string _offsetText = "";
    private long? _targetOffset;
    private readonly HexTextLayoutOptions? _detection;
    private int _bytesPerRow = HexRowBuilder.DefaultBytesPerRow;
    private int _zoomPercent = 100;
    private HexFileSnapshot? _snapshot;
    private readonly ByteEditSession _edits = new();
    private long? _selectedOffset;
    private HexCellRow? _activeCellRow;
    private byte _editBefore;
    private byte _editPreview;
    private byte _selectedUnderlying;
    private bool _editMode;
    private double _cellWidthDip = 10;
    private long _loadedOffset;
    private byte[] _loadedBytes = [];
    private int _cursorRevision;
    private long[]? _logicalRowOffsets;
    private long[]? _logicalLineOffsets;
    private int _logicalRowIndexBytesPerRow;
    private bool _logicalRowIndexDirty;
    private long _cursorRowNumber;
    private long _cursorPosition;
    private int _cursorColumn;
    private long _cachedColumnLineIndex = -1;
    private int[]? _cachedColumnByByte;
    private bool _lastNavigationIndexRebuilt;
    private long _lastNavigationAwaitTicks;
    private int _visibleLogicalRows = 1;

    public string FilePath { get; }
    public string FileName => Path.GetFileName(FilePath);
    public ObservableCollection<HexRow> Rows { get; } = [];
    public RawBytePageSource? Source { get; private set; }
    public int BytesPerRow { get => _bytesPerRow; private set { if (_bytesPerRow == value) return; _bytesPerRow = value; _logicalRowOffsets = null; _logicalRowIndexDirty = LineAware; OnPropertyChanged(); OnPropertyChanged(nameof(RowCount)); OnPropertyChanged(nameof(TotalRows)); OnPropertyChanged(nameof(MaximumRowStart)); OnPropertyChanged(nameof(CursorRowNumber)); OnPropertyChanged(nameof(CursorCoordinateText)); } }
    public int ZoomPercent { get => _zoomPercent; private set { if (_zoomPercent == value) return; _zoomPercent = value; OnPropertyChanged(); OnPropertyChanged(nameof(ZoomText)); OnPropertyChanged(nameof(FontSize)); } }
    public string ZoomText => $"{ZoomPercent}%";
    public double FontSize => 14 * ZoomPercent / 100d;
    public long RowCount => TotalRows;
    public long TotalRows => Source is null ? 0 : LineAware ? _logicalRowOffsets?.LongLength ?? 0 : (Source.Length + BytesPerRow - 1) / BytesPerRow;
    public bool HasDistinguishedLines => LineAware && _logicalLineOffsets is { Length: > 0 };
    public HexGoToMode GoToMode => HasDistinguishedLines ? HexGoToMode.Line : HexGoToMode.Offset;
    public long LogicalLineCount => _logicalLineOffsets?.LongLength ?? 0;
    public string GoToLabel => GoToMode == HexGoToMode.Line ? "Go to line:" : "Go to offset (hex):";
    public string GoToContextText => GoToMode == HexGoToMode.Line ? "Go to line" : "Go to offset";
    public string GoToTooltipTitle => GoToMode == HexGoToMode.Line ? "Go to line" : "Go to offset";
    public string GoToTooltipBody => GoToMode == HexGoToMode.Line ? "Navigate directly to a logical line in the current file." : "Navigate to a hexadecimal byte offset in the current file.";
    public long CursorRowNumber => _cursorRowNumber;
    public long CursorPosition => _cursorPosition;
    public int CursorColumn => _cursorColumn;
    public string CursorCoordinateText => HasDistinguishedLines
        ? _selectedOffset is long offset && TryGetLogicalLineIndex(offset, out var lineIndex) ? $"Line {lineIndex + 1:N0} of {LogicalLineCount:N0}   •   Column {CursorColumn:N0}" : $"{LogicalLineCount:N0} lines"
        : _selectedOffset is long ? $"Row {CursorRowNumber:N0}   Position {CursorPosition:N0}   Total Rows: {TotalRows:N0}" : $"{TotalRows:N0} rows";
    public string LogicalRowIndexState => !LineAware ? "binary-math" : _logicalRowIndexDirty ? "text-dirty" : _logicalRowOffsets is null ? "text-missing" : "text-cached";
    public bool LastNavigationIndexRebuilt => _lastNavigationIndexRebuilt;
    public double LastNavigationAwaitMs => _lastNavigationAwaitTicks * 1000d / Stopwatch.Frequency;
    public int VisibleLogicalRows => _visibleLogicalRows;
    public long MaximumRowStart => Source is null ? 0 : LineAware ? Source.Length : Math.Max(0, RowCount - VisibleRows);
    public double ViewportRows => LineAware ? VisibleRows : Math.Min(VisibleRows, RowCount);
    public long RowStart { get => _rowStart; private set { if (_rowStart == value) return; _rowStart = value; OnPropertyChanged(); } }
    public string Status { get => _status; private set { _status = value; OnPropertyChanged(); } }
    public string OffsetText { get => _offsetText; private set { _offsetText = value; OnPropertyChanged(); } }
    public bool IsEditMode { get => _editMode; private set { if (_editMode == value) return; _editMode = value; OnPropertyChanged(); OnPropertyChanged(nameof(ModeText)); OnPropertyChanged(nameof(CanSave)); } }
    public string ModeText => IsEditMode ? "Edit mode" : "View mode";
    public string EditButtonText => IsEditMode ? "Done" : "Edit";
    public bool IsDirty => _edits.IsDirty;
    public bool CanSave => IsEditMode && IsDirty;
    public bool CursorVisible { get; private set; }
    public bool HasActiveCell => _activeCellRow is not null;
    public bool LastKeyMoved { get; private set; }
    public bool LastSelectionUsedLoadedViewport { get; private set; }
    public int LastLoadRowsReplaced { get; private set; }
    internal double LastNavigationLogicalLookupMs { get; private set; }
    internal double LastNavigationSelectionMs { get; private set; }
    internal double LastNavigationPageReadMs { get; private set; }
    internal double LastNavigationIndexRebuildMs { get; private set; }
    internal int LastNavigationPropertyChanges { get; private set; }
    internal bool LastNavigationPageRead { get; private set; }
    public long? SelectedOffset => _selectedOffset;
    public HexCellRow? ActiveCellRow => _activeCellRow;
    public int CursorRevision => _cursorRevision;
    public long LoadedOffset => _loadedOffset;
    public int LoadedByteCount => _loadedBytes.Length;
    public double ActiveCellTop => _activeCellRow switch { HexCellRow.High => 18, HexCellRow.Low => 36, _ => 0 };
    public double CellWidthDip => _cellWidthDip;
    public string SelectedByteText => _selectedOffset is long offset ? $"Selected 0x{offset:X}: original {_selectedUnderlying:X2}, current {_editPreview:X2} ({_activeCellRow?.ToString() ?? "None"})" : "No byte selected";

    public HexViewerViewModel(string filePath, long? initialOffset)
    {
        FilePath = filePath;
        _detection = null;
        _initialOffset = initialOffset;
    }

    public HexViewerViewModel(string filePath, HexTextLayoutOptions? detection, long? initialOffset)
    {
        FilePath = filePath;
        _detection = detection;
        _initialOffset = initialOffset;
    }

    public bool LineAware => _detection?.IsLineAware == true;
    public string? EncodingName => _detection?.EncodingName;
    public string? Endianness => _detection?.Endianness;

    public void SetFailureStatus(string status) => Status = status;
    public void Dispose()
    {
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _loadCancellation = null;
    }

    public async Task InitializeAsync()
    {
        try
        {
            Source = new RawBytePageSource(FilePath);
            _snapshot = HexFileSnapshot.Capture(FilePath);
            OnPropertyChanged(nameof(Source)); OnPropertyChanged(nameof(RowCount)); OnPropertyChanged(nameof(MaximumRowStart)); OnPropertyChanged(nameof(ViewportRows));
            await RefreshLogicalRowIndexAsync();
            await LoadRowsAsync(0);
            if (_initialOffset is long offset) await GoToOffsetAsync(offset.ToString("X"));
            else Status = $"{Source.Length:N0} bytes · View mode";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Status = $"Unable to open file: {ex.Message}";
        }
    }

    public async Task UpdateViewportAsync(double viewportWidthDip, double offsetColumnWidthDip, double byteColumnWidthDip, double horizontalPaddingDip, double dpiScale)
    {
        var nextBytesPerRow = HexViewerLayout.CalculateBytesPerRow(viewportWidthDip, offsetColumnWidthDip, byteColumnWidthDip, horizontalPaddingDip, dpiScale);
        _cellWidthDip = byteColumnWidthDip;
        OnPropertyChanged(nameof(CellWidthDip));
        if (nextBytesPerRow == BytesPerRow || Source is null) return;
        var anchorOffset = LineAware ? RowStart : checked(RowStart * (long)BytesPerRow);
        BytesPerRow = nextBytesPerRow;
        if (LineAware && (_logicalRowIndexDirty || _logicalRowOffsets is null || _logicalRowIndexBytesPerRow != BytesPerRow)) await RefreshLogicalRowIndexAsync();
        await LoadRowsAsync(LineAware ? anchorOffset : HexViewerLayout.RowIndexForOffset(anchorOffset, BytesPerRow));
    }

    public Task SetZoomAsync(int zoomPercent)
    {
        zoomPercent = HexViewerLayout.ClampZoom(zoomPercent);
        if (zoomPercent == ZoomPercent) return Task.CompletedTask;
        ZoomPercent = zoomPercent;
        return Task.CompletedTask;
    }

    public Task GoToAsync(string? input) => GoToMode == HexGoToMode.Line ? GoToLineAsync(input) : GoToOffsetAsync(input);

    public async Task GoToLineAsync(string? input)
    {
        if (Source is null) { Status = "The file is not available."; return; }
        if (!HasDistinguishedLines || _logicalLineOffsets is null) { await GoToOffsetAsync(input); return; }
        var value = input?.Trim() ?? "";
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var lineNumber) || lineNumber < 1)
        {
            Status = $"Enter a line number from 1 to {LogicalLineCount:N0}.";
            return;
        }
        if (lineNumber > LogicalLineCount)
        {
            Status = $"Line {lineNumber:N0} is outside the file; enter a line number from 1 to {LogicalLineCount:N0}.";
            return;
        }

        var lineStart = _logicalLineOffsets[checked((int)lineNumber - 1)];
        OffsetText = value;
        _targetOffset = lineStart;
        await LoadRowsAsync(lineStart);
        await SelectByteAsync(lineStart, _activeCellRow ?? HexCellRow.Character);
        Status = $"Line {lineNumber:N0} of {LogicalLineCount:N0} • Column 1 • {Source.Length:N0} bytes • {ModeText}";
    }

    public async Task GoToOffsetAsync(string? input)
    {
        if (Source is null) { Status = "The file is not available."; return; }
        if (!HexOffsetParser.TryParse(input, out var offset, out var error)) { Status = error; return; }
        if (offset >= Source.Length) { Status = $"Offset {HexRowBuilder.FormatOffset(offset)} is beyond the end of the file."; return; }
        OffsetText = input?.Trim() ?? "";
        _targetOffset = offset;
        var start = LineAware ? await FindLineStartAsync(offset) : HexViewerLayout.RowIndexForOffset(offset, BytesPerRow);
        await LoadRowsAsync(start);
        await SelectByteAsync(offset, _activeCellRow ?? HexCellRow.Character);
        Status = $"Offset 0x{offset:X} • {BytesPerRow} bytes/row • {Source.Length:N0} bytes • {ModeText}";
    }

    public Task SetRowStartAsync(long rowStart) => LoadRowsAsync(rowStart);

    public async Task ToggleEditModeAsync()
    {
        if (IsEditMode) { if (IsDirty) { Status = "Save edits before leaving Edit mode, or close and choose Don’t Save."; return; } IsEditMode = false; }
        else IsEditMode = true;
        OnPropertyChanged(nameof(EditButtonText));
        await LoadRowsAsync(RowStart);
    }

    public async Task SelectByteAsync(long offset, HexCellRow row, Action? selectionUpdated = null)
    {
        if (Source is null || offset < 0 || offset >= Source.Length) return;
        if (LineAware && (_logicalRowIndexDirty || _logicalRowOffsets is null || _logicalRowIndexBytesPerRow != BytesPerRow)) await RefreshLogicalRowIndexAsync();
        if (_selectedOffset != offset && _activeCellRow is not null) CommitPreview();
        LastSelectionUsedLoadedViewport = false;
        if (await TrySelectLoadedByteAsync(offset, row, selectionUpdated))
        {
            LastSelectionUsedLoadedViewport = true;
            return;
        }

        var start = LineAware ? await FindLineStartAsync(offset) : HexViewerLayout.RowIndexForOffset(offset, BytesPerRow);
        await LoadRowsAsync(start);
        await TrySelectLoadedByteAsync(offset, row, selectionUpdated);
    }

    private async Task<bool> TrySelectLoadedByteAsync(long offset, HexCellRow row, Action? selectionUpdated)
    {
        if (!TryGetLoadedByte(offset, out var effective)) return false;
        _selectedOffset = offset;
        _selectedUnderlying = _edits.Changes.TryGetValue(offset, out var existing) ? existing.Original : effective;
        _activeCellRow = row;
        _editBefore = _edits.GetByte(offset, effective);
        _editPreview = _editBefore;
        RefreshSelectionVisuals();
        await UpdateCursorColumnAsync(offset);
        NotifySelectionState();
        selectionUpdated?.Invoke();
        return true;
    }

    private async Task UpdateCursorColumnAsync(long offset)
    {
        _cursorColumn = 0;
        if (!HasDistinguishedLines || Source is null || !TryGetLogicalLineIndex(offset, out var lineIndex) || _logicalLineOffsets is null) return;
        var lineStart = _logicalLineOffsets[checked((int)lineIndex)];
        var lineEnd = lineIndex + 1 < _logicalLineOffsets.LongLength ? _logicalLineOffsets[checked((int)lineIndex + 1)] : Source.Length;
        if (_cachedColumnLineIndex != lineIndex || _cachedColumnByByte is null)
        {
            var length = checked((int)Math.Max(0, lineEnd - lineStart));
            var bytes = await Source.ReadRangeAsync(lineStart, length);
            _cachedColumnByByte = BuildColumnMap(bytes, lineStart == 0);
            _cachedColumnLineIndex = lineIndex;
        }
        var relative = offset - lineStart;
        _cursorColumn = relative >= 0 && relative < _cachedColumnByByte.Length ? _cachedColumnByByte[checked((int)relative)] : 1;
    }

    private int[] BuildColumnMap(byte[] bytes, bool isFirstLine)
    {
        var map = new int[bytes.Length];
        if (bytes.Length == 0) return map;
        var encoding = GetViewerEncoding();
        var text = encoding.GetString(bytes);
        var byteCursor = 0;
        var column = 1;
        foreach (var rune in text.EnumerateRunes())
        {
            var runeBytes = encoding.GetByteCount(rune.ToString());
            if (isFirstLine && byteCursor == 0 && rune.Value == 0xFEFF)
            {
                for (var index = 0; index < Math.Min(runeBytes, map.Length); index++) map[index] = 1;
                byteCursor += runeBytes;
                continue;
            }
            var end = Math.Min(map.Length, byteCursor + Math.Max(1, runeBytes));
            for (var index = byteCursor; index < end; index++) map[index] = column;
            byteCursor = end;
            column++;
        }
        for (var index = 0; index < map.Length; index++) if (map[index] == 0) map[index] = Math.Max(1, column);
        return map;
    }

    private Encoding GetViewerEncoding()
    {
        try
        {
            if (string.Equals(EncodingName, "UTF-16", StringComparison.OrdinalIgnoreCase)) return new UnicodeEncoding(string.Equals(Endianness, "Little-endian", StringComparison.OrdinalIgnoreCase), false, false);
            if (string.Equals(EncodingName, "UTF-32", StringComparison.OrdinalIgnoreCase)) return new UTF32Encoding(string.Equals(Endianness, "Little-endian", StringComparison.OrdinalIgnoreCase), false, false);
            if (EncodingName is not null) return Encoding.GetEncoding(EncodingName, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback);
        }
        catch (ArgumentException) { }
        return new UTF8Encoding(false, false);
    }

    private void RefreshSelectionVisuals()
    {
        if (_selectedOffset is not long selected) return;
        for (var index = 0; index < Rows.Count; index++)
        {
            var current = Rows[index];
            var selectedIndex = selected >= current.Offset && selected < current.Offset + current.Bytes.Count ? checked((int)(selected - current.Offset)) : -1;
            var activeNibble = selectedIndex >= 0 ? _activeCellRow?.ToString() ?? "None" : "None";
            current.Selection.CellWidthDip = current.CellWidthDip;
            current.Selection.SelectedByteIndex = selectedIndex;
            current.Selection.IsSelected = selectedIndex >= 0;
            current.Selection.ActiveNibble = activeNibble;
        }
    }

    private bool TryGetLoadedByte(long offset, out byte value)
    {
        var index = offset - _loadedOffset;
        if (index < 0 || index >= _loadedBytes.Length) { value = 0; return false; }
        value = _loadedBytes[index];
        return true;
    }

    private bool UpdateLoadedByte(long offset, byte value)
    {
        var index = offset - _loadedOffset;
        if (index < 0 || index >= _loadedBytes.Length) return false;
        if (_loadedBytes[index] == value) return true;
        _logicalRowIndexDirty = LineAware;
        _loadedBytes[index] = value;
        for (var rowIndex = 0; rowIndex < Rows.Count; rowIndex++)
        {
            var row = Rows[rowIndex];
            if (offset < row.Offset || offset >= row.Offset + row.Bytes.Count) continue;
            var bytes = row.Bytes.ToArray();
            bytes[(int)(offset - row.Offset)] = value;
            var replacement = HexRowBuilder.Build(bytes, row.Offset, row.BytesPerRow) with
            {
                IsTargetRow = row.IsTargetRow,
                IsSelected = row.IsSelected,
                SelectedByteIndex = row.SelectedByteIndex,
                ActiveNibble = row.ActiveNibble,
                Selection = row.Selection,
                IsModified = IsRowModified(row.Offset, bytes.Length),
                CellWidthDip = row.CellWidthDip,
                GutterText = row.GutterText,
                PhysicalLineStartOffset = row.PhysicalLineStartOffset,
                IsPhysicalLineStart = row.IsPhysicalLineStart
            };
            Rows[rowIndex] = replacement;
            return true;
        }
        return false;
    }

    private bool IsRowModified(long offset, int count)
    {
        for (var index = 0; index < count; index++)
            if (_edits.Changes.ContainsKey(offset + index)) return true;
        return false;
    }

    public async Task<bool> HandleEditKeyAsync(Input.Key key, bool shift, bool control, long navigationStart = 0)
    {
        LastKeyMoved = false;
        LastNavigationLogicalLookupMs = 0;
        LastNavigationSelectionMs = 0;
        LastNavigationPageReadMs = 0;
        LastNavigationIndexRebuildMs = 0;
        LastNavigationPropertyChanges = 0;
        LastNavigationPageRead = false;
        _lastNavigationIndexRebuilt = false;
        _lastNavigationAwaitTicks = 0;
        if (LineAware && (_logicalRowIndexDirty || _logicalRowOffsets is null || _logicalRowIndexBytesPerRow != BytesPerRow))
        {
            var indexWaitStart = Stopwatch.GetTimestamp();
            await RefreshLogicalRowIndexAsync();
            _lastNavigationAwaitTicks = Stopwatch.GetTimestamp() - indexWaitStart;
            LastNavigationIndexRebuildMs = _lastNavigationAwaitTicks * 1000d / Stopwatch.Frequency;
            _lastNavigationIndexRebuilt = true;
        }
        if (control && key == Input.Key.S) { await SaveAsync(); return true; }
        if (control && key == Input.Key.Z) { CommitPreview(); if (_edits.Undo()) { await RefreshLogicalRowIndexAsync(); OnPropertyChanged(nameof(IsDirty)); OnPropertyChanged(nameof(CanSave)); await LoadRowsAsync(RowStart); } return true; }
        if (control && key == Input.Key.Y) { CommitPreview(); if (_edits.Redo()) { await RefreshLogicalRowIndexAsync(); OnPropertyChanged(nameof(IsDirty)); OnPropertyChanged(nameof(CanSave)); await LoadRowsAsync(RowStart); } return true; }
        if (_selectedOffset is null) return false;
        if (key == Input.Key.Enter) { CommitPreview(); await RefreshLogicalRowIndexAsync(); await LoadRowsAsync(RowStart); return true; }
        if (key == Input.Key.Escape)
        {
            if (Source is not null) _edits.RestoreByte(_selectedOffset.Value, _selectedUnderlying, _editBefore);
            _editPreview = _editBefore;
            if (_selectedOffset is long escapedOffset) UpdateLoadedByte(escapedOffset, _editBefore);
            _activeCellRow = null;
            await RefreshLogicalRowIndexAsync();
            NotifySelectionState();
            return true;
        }
        if (key is Input.Key.PageUp or Input.Key.PageDown)
        {
            if (_activeCellRow is not HexCellRow currentCell || Source is null) return true;
            var navigationKey = key == Input.Key.PageUp ? HexNavigationKey.Up : HexNavigationKey.Down;
            var byteIndex = _selectedOffset.Value;
            var currentRowNumber = CursorRowNumber;
            var currentPosition = CursorPosition;
            var targetTimestamp = Stopwatch.GetTimestamp();
            if (TryMovePage(byteIndex, currentCell, key == Input.Key.PageDown, out var pageOffset, out var pageRow, out var pagePosition, out var targetRowNumber))
            {
                LastKeyMoved = pageOffset != byteIndex || pageRow != currentCell;
                LastLoadRowsReplaced = 0;
                SetCursorVisible(true);
                CommitPreview(notifySelection: false);
                await SelectByteAsync(pageOffset, pageRow);
            }
            return true;
        }
        if (key is Input.Key.Left or Input.Key.Right or Input.Key.Up or Input.Key.Down or Input.Key.Tab)
        {
            if (_activeCellRow is not HexCellRow currentCell || Source is null) return true;
            var navigationKey = key switch
            {
                Input.Key.Left => HexNavigationKey.Left,
                Input.Key.Right => HexNavigationKey.Right,
                Input.Key.Up => HexNavigationKey.Up,
                Input.Key.Down => HexNavigationKey.Down,
                Input.Key.Tab when shift => HexNavigationKey.ShiftTab,
                _ => HexNavigationKey.Tab
            };
            var byteIndex = _selectedOffset.Value;
            var targetTimestamp = Stopwatch.GetTimestamp();
            var navigationCell = currentCell switch
            {
                HexCellRow.Character => HexNavigationCell.Character,
                HexCellRow.High => HexNavigationCell.HighNibble,
                _ => HexNavigationCell.LowNibble
            };
            var lookupStart = Stopwatch.GetTimestamp();
            var verticalOffset = byteIndex;
            var verticalCell = navigationCell;
            var verticalMove = key is Input.Key.Up or Input.Key.Down && TryMoveVertical(byteIndex, navigationCell, key == Input.Key.Down, out verticalOffset, out verticalCell);
            LastNavigationLogicalLookupMs = (Stopwatch.GetTimestamp() - lookupStart) * 1000d / Stopwatch.Frequency;
            if (verticalMove)
            {
                LastKeyMoved = true;
                LastLoadRowsReplaced = 0;
                SetCursorVisible(true);
                CommitPreview(notifySelection: false);
                var nextVerticalCell = verticalCell switch
                {
                    HexNavigationCell.Character => HexCellRow.Character,
                    HexNavigationCell.HighNibble => HexCellRow.High,
                    _ => HexCellRow.Low
                };
                var selectionStart = Stopwatch.GetTimestamp();
                await SelectByteAsync(verticalOffset, nextVerticalCell);
                LastNavigationSelectionMs = (Stopwatch.GetTimestamp() - selectionStart) * 1000d / Stopwatch.Frequency;
                return true;
            }
            if (HexEditorNavigation.TryMove(navigationKey, byteIndex, navigationCell, Source.Length, out var next))
            {
                LastKeyMoved = true;
                LastLoadRowsReplaced = 0;
                SetCursorVisible(true);
                CommitPreview(notifySelection: false);
                var nextCell = next.Cell switch
                {
                    HexNavigationCell.Character => HexCellRow.Character,
                    HexNavigationCell.HighNibble => HexCellRow.High,
                    _ => HexCellRow.Low
                };
                var selectionStart = Stopwatch.GetTimestamp();
                await SelectByteAsync(next.ByteIndex, nextCell);
                LastNavigationSelectionMs = (Stopwatch.GetTimestamp() - selectionStart) * 1000d / Stopwatch.Frequency;
            }
            return true;
        }
        if (_activeCellRow == HexCellRow.Character && CharacterForKey(key, shift) is char character)
        {
            _editPreview = (byte)character;
            if (_selectedOffset is long offset && Source is not null)
            {
                var wasDirty = _edits.IsDirty;
                _edits.PreviewByte(offset, _selectedUnderlying, _editPreview);
                UpdateLoadedByte(offset, _editPreview);
                NotifyDirtyStateChanged(wasDirty);
            }
            if (LineAware && _logicalRowIndexDirty) await RefreshLogicalRowIndexAsync();
            OnPropertyChanged(nameof(SelectedByteText));
            return true;
        }
        if (_activeCellRow == HexCellRow.Character && !control)
        {
            Status = "Character edit accepts printable single-byte ASCII only.";
            return true;
        }
        var digit = HexDigit(key);
        if (digit >= 0 && _activeCellRow is (HexCellRow.High or HexCellRow.Low))
        {
            _editPreview = _activeCellRow == HexCellRow.High ? (byte)((digit << 4) | (_editPreview & 0x0F)) : (byte)((_editPreview & 0xF0) | digit);
            if (_selectedOffset is long offset && Source is not null)
            {
                var wasDirty = _edits.IsDirty;
                _edits.PreviewByte(offset, _selectedUnderlying, _editPreview);
                UpdateLoadedByte(offset, _editPreview);
                NotifyDirtyStateChanged(wasDirty);
            }
            if (LineAware && _logicalRowIndexDirty) await RefreshLogicalRowIndexAsync();
            OnPropertyChanged(nameof(SelectedByteText));
            return true;
        }
        return false;
    }

    public async Task SaveAsync()
    {
        CommitPreview();
        if (_snapshot is null) return;
        _snapshot = await HexFileSaveService.SaveAsync(FilePath, _snapshot, _edits);
        OnPropertyChanged(nameof(IsDirty)); OnPropertyChanged(nameof(CanSave));
        Status = "Saved changed byte ranges; file length unchanged.";
        await RefreshLogicalRowIndexAsync();
        await LoadRowsAsync(RowStart);
    }

    public async Task SaveAsAsync(string destinationPath)
    {
        CommitPreview();
        if (_snapshot is null) return;
        await HexFileSaveService.SaveAsAsync(FilePath, _snapshot, _edits, destinationPath);
        Status = $"Saved a bounded copy to {Path.GetFileName(destinationPath)}; current source remains dirty.";
    }

    private void CommitPreview(bool notifySelection = true)
    {
        if (_selectedOffset is not long offset || _activeCellRow is null || Source is null) return;
        var raw = _edits.Changes.TryGetValue(offset, out var existing) ? existing.Original : _selectedUnderlying;
        var changed = raw != _editPreview;
        _edits.CommitByte(offset, raw, _editBefore, _editPreview);
        UpdateLoadedByte(offset, _editPreview);
        _activeCellRow = null;
        if (notifySelection) NotifySelectionState();
        if (changed) { OnPropertyChanged(nameof(IsDirty)); OnPropertyChanged(nameof(CanSave)); }
    }

    private void NotifyDirtyStateChanged(bool wasDirty)
    {
        if (wasDirty == _edits.IsDirty) return;
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(CanSave));
    }

    private static char? CharacterForKey(Input.Key key, bool shift)
    {
        if (key is >= Input.Key.A and <= Input.Key.Z)
        {
            var character = (char)('A' + (key - Input.Key.A));
            return shift ? character : char.ToLowerInvariant(character);
        }
        if (key is >= Input.Key.D0 and <= Input.Key.D9) return (char)('0' + (key - Input.Key.D0));
        if (key == Input.Key.Space) return ' ';
        return null;
    }

    private static int HexDigit(Input.Key key)
    {
        var text = key.ToString();
        if (text.Length == 2 && text[0] == 'D' && char.IsDigit(text[1])) return text[1] - '0';
        if (text is "A" or "B" or "C" or "D" or "E" or "F") return text[0] - 'A' + 10;
        if (text is "NumPad0" or "NumPad1" or "NumPad2" or "NumPad3" or "NumPad4" or "NumPad5" or "NumPad6" or "NumPad7" or "NumPad8" or "NumPad9") return text[^1] - '0';
        return -1;
    }

    private async Task<long> FindLineStartAsync(long offset)
    {
        if (!LineAware || Source is null || offset <= 0) return 0;
        const int chunkSize = 64 * 1024;
        var cursor = offset;
        while (cursor > 0)
        {
            var start = Math.Max(0, cursor - chunkSize - 4);
            var bytes = await Source.ReadRangeAsync(start, (int)(cursor - start));
            var end = HexLineLayout.FindLastTerminatorEnd(bytes, EncodingName, Endianness);
            if (end >= 0 && start + end <= offset) return start + end;
            cursor = start;
        }
        return 0;
    }

    private async Task RefreshLogicalRowIndexAsync()
    {
        if (Source is null) return;
        if (!LineAware)
        {
            var changed = _logicalRowOffsets is not null || _logicalLineOffsets is not null || _logicalRowIndexDirty;
            _logicalRowOffsets = null;
            _logicalLineOffsets = null;
            _logicalRowIndexDirty = false;
            if (!changed) return;
            OnPropertyChanged(nameof(TotalRows));
            OnPropertyChanged(nameof(HasDistinguishedLines));
            OnPropertyChanged(nameof(GoToMode));
            OnPropertyChanged(nameof(GoToLabel));
            OnPropertyChanged(nameof(GoToContextText));
            OnPropertyChanged(nameof(GoToTooltipTitle));
            OnPropertyChanged(nameof(GoToTooltipBody));
            OnPropertyChanged(nameof(LogicalLineCount));
            OnPropertyChanged(nameof(CursorRowNumber));
            OnPropertyChanged(nameof(CursorPosition));
            OnPropertyChanged(nameof(CursorColumn));
            OnPropertyChanged(nameof(CursorCoordinateText));
            return;
        }
        if (!_logicalRowIndexDirty && _logicalRowOffsets is not null && _logicalRowIndexBytesPerRow == BytesPerRow) return;

        using var buffer = new MemoryStream();
        const int chunkSize = 64 * 1024;
        for (long offset = 0; offset < Source.Length; offset += chunkSize)
        {
            var count = (int)Math.Min(chunkSize, Source.Length - offset);
            var chunk = await Source.ReadRangeAsync(offset, count);
            await buffer.WriteAsync(chunk);
            if (chunk.Length == 0) break;
        }
        var content = buffer.ToArray();
        foreach (var change in _edits.Changes)
            if (change.Key >= 0 && change.Key < content.LongLength) content[checked((int)change.Key)] = change.Value.Current;
        _logicalRowOffsets = HexLineLayout.BuildRowOffsets(content, 0, BytesPerRow, true, EncodingName, Endianness).ToArray();
        _logicalLineOffsets = HexLineLayout.BuildLineOffsets(content, 0, EncodingName, Endianness).ToArray();
        _cachedColumnLineIndex = -1;
        _cachedColumnByByte = null;
        _logicalRowIndexBytesPerRow = BytesPerRow;
        _logicalRowIndexDirty = false;
        _lastNavigationIndexRebuilt = true;
        OnPropertyChanged(nameof(RowCount));
        OnPropertyChanged(nameof(TotalRows));
        OnPropertyChanged(nameof(HasDistinguishedLines));
        OnPropertyChanged(nameof(GoToMode));
        OnPropertyChanged(nameof(GoToLabel));
        OnPropertyChanged(nameof(GoToContextText));
        OnPropertyChanged(nameof(GoToTooltipTitle));
        OnPropertyChanged(nameof(GoToTooltipBody));
        OnPropertyChanged(nameof(LogicalLineCount));
        OnPropertyChanged(nameof(MaximumRowStart));
        OnPropertyChanged(nameof(CursorRowNumber));
        OnPropertyChanged(nameof(CursorPosition));
        OnPropertyChanged(nameof(CursorColumn));
        OnPropertyChanged(nameof(CursorCoordinateText));
    }

    private bool TryGetLogicalRowIndex(long offset, out long rowIndex)
    {
        rowIndex = -1;
        if (Source is null || offset < 0 || offset >= Source.Length) return false;
        if (!LineAware)
        {
            rowIndex = offset / BytesPerRow;
            return true;
        }
        if (_logicalRowOffsets is null || _logicalRowOffsets.Length == 0) return false;
        var index = Array.BinarySearch(_logicalRowOffsets, offset);
        if (index < 0) index = ~index - 1;
        if (index < 0 || index >= _logicalRowOffsets.Length) return false;
        rowIndex = index;
        return offset < GetLogicalRowStart(index) + GetLogicalRowLength(index);
    }

    internal long LogicalRowNumberForOffset(long offset)
    {
        return TryGetLogicalRowIndex(offset, out var rowIndex) ? rowIndex + 1 : 0;
    }

    public long LogicalLineNumberForOffset(long offset)
        => TryGetLogicalLineIndex(offset, out var lineIndex) ? lineIndex + 1 : 0;

    private bool TryGetLogicalLineIndex(long offset, out long lineIndex)
    {
        lineIndex = -1;
        if (!HasDistinguishedLines || _logicalLineOffsets is null || offset < 0 || offset >= Source!.Length) return false;
        var index = Array.BinarySearch(_logicalLineOffsets, offset);
        if (index < 0) index = ~index - 1;
        if (index < 0 || index >= _logicalLineOffsets.Length) return false;
        lineIndex = index;
        return true;
    }

    private long GetLogicalRowStart(long rowIndex) => LineAware ? _logicalRowOffsets![checked((int)rowIndex)] : rowIndex * (long)BytesPerRow;

    private long GetLogicalRowLength(long rowIndex)
    {
        var start = GetLogicalRowStart(rowIndex);
        var next = LineAware && rowIndex + 1 < _logicalRowOffsets!.LongLength ? GetLogicalRowStart(rowIndex + 1) : Source!.Length;
        return Math.Max(0, next - start);
    }

    private bool TryMoveVertical(long byteIndex, HexNavigationCell cell, bool down, out long destinationOffset, out HexNavigationCell destinationCell)
    {
        destinationOffset = byteIndex;
        destinationCell = cell;
        if (!TryGetLogicalRowIndex(byteIndex, out var rowIndex)) return false;
        var position = byteIndex - GetLogicalRowStart(rowIndex);
        if (!down)
        {
            if (cell == HexNavigationCell.LowNibble) { destinationCell = HexNavigationCell.HighNibble; return true; }
            if (cell == HexNavigationCell.HighNibble) { destinationCell = HexNavigationCell.Character; return true; }
            if (rowIndex == 0) return true;
            var previousRow = rowIndex - 1;
            destinationOffset = GetLogicalRowStart(previousRow) + Math.Min(position, GetLogicalRowLength(previousRow) - 1);
            destinationCell = HexNavigationCell.LowNibble;
            return true;
        }
        if (cell == HexNavigationCell.Character) { destinationCell = HexNavigationCell.HighNibble; return true; }
        if (cell == HexNavigationCell.HighNibble) { destinationCell = HexNavigationCell.LowNibble; return true; }
        if (rowIndex + 1 >= TotalRows) return true;
        var nextRow = rowIndex + 1;
        destinationOffset = GetLogicalRowStart(nextRow) + Math.Min(position, GetLogicalRowLength(nextRow) - 1);
        destinationCell = HexNavigationCell.Character;
        return true;
    }

    private bool TryMovePage(long byteIndex, HexCellRow cell, bool down, out long destinationOffset, out HexCellRow destinationRow, out long destinationPosition, out long destinationRowNumber)
    {
        destinationOffset = byteIndex;
        destinationRow = cell;
        destinationPosition = CursorPosition;
        destinationRowNumber = CursorRowNumber;
        if (!TryGetLogicalRowIndex(byteIndex, out var currentRow)) return false;
        var delta = (long)Math.Max(1, VisibleLogicalRows) * (down ? 1 : -1);
        var targetRow = Math.Clamp(currentRow + delta, 0, Math.Max(0, TotalRows - 1));
        var targetStart = GetLogicalRowStart(targetRow);
        var targetLength = GetLogicalRowLength(targetRow);
        if (targetLength <= 0) return false;
        destinationPosition = Math.Min(byteIndex - GetLogicalRowStart(currentRow) + 1, targetLength);
        destinationOffset = targetStart + destinationPosition - 1;
        destinationRowNumber = targetRow + 1;
        return true;
    }

    public void SetViewportHeight(double viewportHeightDip)
    {
        if (double.IsNaN(viewportHeightDip) || double.IsInfinity(viewportHeightDip) || viewportHeightDip <= 0) return;
        var logicalRowHeight = Math.Max(1, FontSize * 1.2 * 3 + 6);
        var next = Math.Max(1, (int)Math.Floor(viewportHeightDip / logicalRowHeight));
        if (_visibleLogicalRows == next) return;
        _visibleLogicalRows = next;
        OnPropertyChanged(nameof(VisibleLogicalRows));
    }

    private async Task LoadRowsAsync(long rowStart)
    {
        if (Source is null) return;
        rowStart = Math.Clamp(rowStart, 0, MaximumRowStart);
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _loadCancellation = new CancellationTokenSource();
        var token = _loadCancellation.Token;
        try
        {
            var offset = LineAware ? Math.Clamp(rowStart, 0, Source.Length) : checked(rowStart * (long)BytesPerRow);
            var count = (int)Math.Min((long)VisibleRows * BytesPerRow, Source.Length - offset);
            var readStart = Stopwatch.GetTimestamp();
            var bytes = await Source.ReadRangeAsync(offset, Math.Max(0, count), token);
            LastNavigationPageReadMs = (Stopwatch.GetTimestamp() - readStart) * 1000d / Stopwatch.Frequency;
            LastNavigationPageRead = true;
            token.ThrowIfCancellationRequested();
            var effective = bytes.ToArray();
            foreach (var change in _edits.Changes)
                if (change.Key >= offset && change.Key < offset + effective.Length) effective[(int)(change.Key - offset)] = change.Value.Current;
            _loadedOffset = offset;
            _loadedBytes = effective;
            LastLoadRowsReplaced = 0;
            Rows.Clear();
            foreach (var candidate in HexLineLayout.BuildRows(effective, offset, BytesPerRow, LineAware, EncodingName, Endianness))
            {
                var modified = candidate.Bytes.Select((_, index) => _edits.Changes.ContainsKey(candidate.Offset + index)).Any(value => value);
                var selectedIndex = _selectedOffset is long selected && selected >= candidate.Offset && selected < candidate.Offset + candidate.Bytes.Count ? checked((int)(selected - candidate.Offset)) : -1;
                var gutterText = LineAware && candidate.IsPhysicalLineStart ? LogicalLineNumberForOffset(candidate.PhysicalLineStartOffset).ToString("N0", CultureInfo.InvariantCulture) : LineAware ? "" : candidate.OffsetText;
                Rows.Add(candidate with { GutterText = gutterText, IsTargetRow = _targetOffset is long target && target >= candidate.Offset && target < candidate.Offset + candidate.Bytes.Count, IsSelected = selectedIndex >= 0, SelectedByteIndex = selectedIndex, ActiveNibble = selectedIndex >= 0 ? _activeCellRow?.ToString() ?? "None" : "None", IsModified = modified, CellWidthDip = _cellWidthDip });
                LastLoadRowsReplaced++;
            }
            RefreshSelectionVisuals();
            RowStart = rowStart;
            Status = LineAware
                ? $"{LogicalLineCount:N0} lines • {Source.Length:N0} bytes • {ModeText.Replace(" mode", "", StringComparison.Ordinal)} • {(_edits.IsDirty ? $"{_edits.ModifiedCount} modified" : "Clean")}"
                : $"Offsets 0x{offset:X}–0x{Math.Max(offset, offset + effective.Length - 1):X} • {BytesPerRow} bytes/row • {Source.Length:N0} bytes • {ModeText.Replace(" mode", "", StringComparison.Ordinal)} • {(_edits.IsDirty ? $"{_edits.ModifiedCount} modified" : "Clean")}";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Unable to read file: {ex.Message}";
        }
        catch (Exception)
        {
            Status = "Unable to render the current byte window.";
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void NotifySelectionState()
    {
        _cursorRevision++;
        UpdateCursorCoordinates();
        OnPropertyChanged(nameof(SelectedOffset));
        OnPropertyChanged(nameof(HasActiveCell));
        OnPropertyChanged(nameof(ActiveCellTop));
        OnPropertyChanged(nameof(CursorRevision));
        OnPropertyChanged(nameof(CursorRowNumber));
        OnPropertyChanged(nameof(CursorPosition));
        OnPropertyChanged(nameof(CursorColumn));
        OnPropertyChanged(nameof(CursorCoordinateText));
        OnPropertyChanged(nameof(SelectedByteText));
    }

    private void UpdateCursorCoordinates()
    {
        if (_selectedOffset is long offset && TryGetLogicalRowIndex(offset, out var rowIndex))
        {
            _cursorRowNumber = rowIndex + 1;
            _cursorPosition = offset - GetLogicalRowStart(rowIndex) + 1;
        }
        else
        {
            _cursorRowNumber = 0;
            _cursorPosition = 0;
        }
    }

    public void SetCursorVisible(bool value)
    {
        if (CursorVisible == value) return;
        CursorVisible = value;
        OnPropertyChanged(nameof(CursorVisible));
    }
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        
        PropertyChanged?.Invoke(this, new(propertyName));
    }
}

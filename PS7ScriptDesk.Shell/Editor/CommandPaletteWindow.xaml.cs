using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Interop;

namespace PS7ScriptDesk.Shell.Editor;

internal partial class CommandPaletteWindow : Window
{
    internal const int MaxVisibleResults = 10;
    internal const double ResultRowHeight = 30;

    private readonly EditorCommandRegistry _registry;
    private readonly Window _owner;

    internal CommandPaletteWindow(Window owner, EditorCommandRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(registry);
        InitializeComponent();
        _owner = owner;
        Owner = owner;
        _registry = registry;

        SearchBox.TextChanged += (_, _) => RefreshResults();
        ResultsList.SelectionChanged += (_, _) =>
        {
            if (ResultsList.SelectedItem is not null) ResultsList.ScrollIntoView(ResultsList.SelectedItem);
        };
        ResultsList.MouseDoubleClick += (_, _) => ExecuteSelected();
        PreviewKeyDown += Palette_PreviewKeyDown;
        Loaded += (_, _) =>
        {
            PositionRelativeToOwner();
            RefreshResults();
            SearchBox.Focus();
            SearchBox.SelectAll();
        };
        _owner.LocationChanged += OwnerLayoutChanged;
        _owner.SizeChanged += OwnerLayoutChanged;
        Closed += (_, _) =>
        {
            _owner.LocationChanged -= OwnerLayoutChanged;
            _owner.SizeChanged -= OwnerLayoutChanged;
        };
    }

    internal static double GetResultsViewportHeight(int resultCount) =>
        Math.Min(Math.Max(resultCount, 0), MaxVisibleResults) * ResultRowHeight;

    private void Palette_PreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ExecuteSelected();
            return;
        }
        if (e.Key is Key.Up or Key.Down)
        {
            e.Handled = true;
            var delta = e.Key == Key.Up ? -1 : 1;
            var index = Math.Clamp(ResultsList.SelectedIndex + delta, 0, Math.Max(0, ResultsList.Items.Count - 1));
            ResultsList.SelectedIndex = index;
        }
    }

    private void RefreshResults()
    {
        var items = _registry.Search(SearchBox.Text).Select(command => new CommandPaletteItem(command)).ToArray();
        ResultsList.ItemsSource = items;
        ResultsList.SelectedIndex = items.Length == 0 ? -1 : 0;
        ResultsList.Visibility = items.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyState.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ExecuteSelected()
    {
        if (ResultsList.SelectedItem is not CommandPaletteItem item) return;
        if (item.Command.CanExecute()) item.Command.Execute();
        Close();
    }

    private void OwnerLayoutChanged(object? sender, EventArgs e)
    {
        if (IsVisible) PositionRelativeToOwner();
    }

    private void PositionRelativeToOwner()
    {
        var ownerSource = PresentationSource.FromVisual(_owner) as HwndSource;
        if (ownerSource is null || _owner.WindowState == WindowState.Minimized) return;

        var screen = System.Windows.Forms.Screen.FromHandle(ownerSource.Handle);
        var workArea = screen.WorkingArea;
        var transformToDevice = ownerSource.CompositionTarget?.TransformToDevice ?? Matrix.Identity;
        var transformFromDevice = ownerSource.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var workAreaWidth = workArea.Width / transformToDevice.M11;
        var workAreaHeight = workArea.Height / transformToDevice.M22;
        var margin = 16d;
        MaxWidth = Math.Max(320, Math.Min(750, workAreaWidth - (margin * 2)));
        MinWidth = Math.Min(600, MaxWidth);
        Width = Math.Clamp(680, MinWidth, MaxWidth);
        MaxHeight = Math.Max(150, Math.Min(430, workAreaHeight - (margin * 2)));

        var popupWidth = ActualWidth > 0 ? ActualWidth : Width;
        var popupHeight = ActualHeight > 0 ? ActualHeight : MinHeight;
        var ownerWidth = _owner.ActualWidth > 0 ? _owner.ActualWidth : _owner.Width;
        var ownerLocal = new Point(
            Math.Max(margin, (ownerWidth - popupWidth) / 2),
            88);
        var screenPoint = _owner.PointToScreen(ownerLocal);
        var leftPixels = Math.Clamp(screenPoint.X, workArea.Left, Math.Max(workArea.Left, workArea.Right - popupWidth * transformToDevice.M11));
        var topPixels = Math.Clamp(screenPoint.Y, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - popupHeight * transformToDevice.M22));
        var targetPoint = transformFromDevice.Transform(new Point(leftPixels, topPixels));
        Left = targetPoint.X;
        Top = targetPoint.Y;
    }
}

public sealed class CommandPaletteItem
{
    public CommandPaletteItem(EditorCommandDefinition command) => Command = command;

    public EditorCommandDefinition Command { get; }
    public string DisplayName => Command.DisplayName;
    public string Category => Command.Category;
    public string ShortcutText => Command.ShortcutText;
    public string DisplayText => string.IsNullOrWhiteSpace(Category)
        ? DisplayName
        : string.IsNullOrWhiteSpace(ShortcutText)
            ? $"{Category}: {DisplayName}"
            : $"{Category}: {DisplayName}    {ShortcutText}";
}

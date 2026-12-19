using System.Windows;
using System.Windows.Controls;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.Shell;

public partial class MainWindow
{
    private ExplorerPaneWindow? _explorerWindow;
    private Rect? _lastExplorerWindowBounds;

    private void PopOutExplorerButton_Click(object sender, RoutedEventArgs e) => PopOutExplorer();

    private void PopOutExplorer()
    {
        if (_explorerWindow is not null) { _explorerWindow.Activate(); return; }
        if (ViewModel is null) return;
        WorkspaceGrid.Children.Remove(ExplorerPaneBorder);
        PopOutExplorerButton.Visibility = Visibility.Collapsed;
        DockBackExplorerButton.Visibility = Visibility.Visible;
        var window = new ExplorerPaneWindow(ExplorerPaneBorder) { DataContext = ViewModel };
        _explorerWindow = window;
        window.DockBackRequested += ExplorerWindow_DockBackRequested;
        var bounds = _lastExplorerWindowBounds ?? new Rect(Left + 40, Top + 40, 430, 650);
        window.Left = bounds.Left; window.Top = bounds.Top;
        window.Width = bounds.Width; window.Height = bounds.Height;
        ViewModel.IsExplorerVisible = true;
        window.Show();
        if (IsLoaded && IsVisible) window.Owner = this;
        ApplyExplorerVisibilityLayout();
    }

    private void ExplorerWindow_DockBackRequested(object? sender, EventArgs e)
    {
        if (_explorerWindow is not { } window) return;
        CaptureExplorerWindowBounds();
        window.DockBackRequested -= ExplorerWindow_DockBackRequested;
        _explorerWindow = null;
        var pane = window.ReleasePane();
        WorkspaceGrid.Children.Add(pane);
        PopOutExplorerButton.Visibility = Visibility.Visible;
        DockBackExplorerButton.Visibility = Visibility.Collapsed;
        window.CloseForDockBack();
        if (ViewModel is not null) ViewModel.IsExplorerVisible = true;
        ApplyExplorerVisibilityLayout();
    }

    private void DockBackExplorerButton_Click(object sender, RoutedEventArgs e) => _explorerWindow?.RequestDockBack();

    private void CaptureExplorerWindowBounds()
    {
        if (_explorerWindow is not { WindowState: WindowState.Normal } window) return;
        if (IsFiniteCoordinate(window.Left) && IsFiniteCoordinate(window.Top) &&
            IsUsableLength(window.Width, 300) && IsUsableLength(window.Height, 260))
            _lastExplorerWindowBounds = new Rect(window.Left, window.Top, window.Width, window.Height);
    }

    private void SaveExplorerWindowSettings(ApplicationSettings settings)
    {
        CaptureExplorerWindowBounds();
        settings.IsExplorerFloating = _explorerWindow is not null;
        if (_lastExplorerWindowBounds is not Rect bounds) return;
        settings.ExplorerWindowLeft = bounds.Left; settings.ExplorerWindowTop = bounds.Top;
        settings.ExplorerWindowWidth = bounds.Width; settings.ExplorerWindowHeight = bounds.Height;
    }

    private void RestoreFloatingExplorer()
    {
        if (IsFiniteCoordinate(_loadedSettings.ExplorerWindowLeft) && IsFiniteCoordinate(_loadedSettings.ExplorerWindowTop) &&
            IsUsableLength(_loadedSettings.ExplorerWindowWidth, 300) && IsUsableLength(_loadedSettings.ExplorerWindowHeight, 260))
            _lastExplorerWindowBounds = new Rect(_loadedSettings.ExplorerWindowLeft!.Value, _loadedSettings.ExplorerWindowTop!.Value,
                _loadedSettings.ExplorerWindowWidth!.Value, _loadedSettings.ExplorerWindowHeight!.Value);
        if (_loadedSettings.IsExplorerFloating && ViewModel?.IsExplorerVisible == true) PopOutExplorer();
    }
}

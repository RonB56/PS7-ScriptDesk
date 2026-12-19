using System.Windows;
using System.IO;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.ComponentModel;
using System.Windows.Data;
using PS7ScriptDesk.UI.ViewModels;
using PS7ScriptDesk.Shell.Features.Explorer;

namespace PS7ScriptDesk.Shell;

public partial class MainWindow
{
    private bool _remoteClosePreparationInProgress;
    private ExplorerCommandController? _explorerCommandController;
    private string? _workspaceDetailsSortProperty;
    private ListSortDirection _workspaceDetailsSortDirection = ListSortDirection.Ascending;
    private bool _workspaceDetailsSortInitialized;
    private double _lastExplorerFolderWidth = 180;
    private bool _explorerFolderWidthUserSized;
    private double _lastExplorerCalculatedNameWidth;
    private bool _explorerNameColumnUserSized;
    private double _explorerModifiedColumnWidth = 130;
    private double _explorerTypeColumnWidth = 120;
    private double _lastExplorerModifiedColumnWidth;
    private double _lastExplorerTypeColumnWidth;
    private const string ExplorerDragDataFormat = "PS7ScriptDesk.InternalExplorerSelection";
    private readonly object _explorerDragToken = new();
    private Point _explorerDragStart;
    private sealed record ExplorerDragPayload(object Token, MainWindowViewModel.WorkspaceOperation[] Sources);

    private async Task<bool> SaveRemoteAsForTabAsync(EditorTabViewModel tab)
    {
        if (ViewModel is not { } vm || tab.RemoteDocument is not { } remote) return false;
        try
        {
            var context = await vm.GetRemoteFilesystemAsync(CancellationToken.None);
            if (!remote.Endpoint.Matches(context.Endpoint)) throw new IOException("The original endpoint is unavailable.");
            var browser = new Dialogs.RemoteFilesystemBrowser(this, vm, context.Target, context.Endpoint, context.Capabilities,
                false, true, tab.Title, remote.Path);
            return browser.ShowDialog() == true && browser.Result is { } path &&
                await vm.SaveRemoteDocumentAsync(tab, path, true, CancellationToken.None, context.Target);
        }
        catch (Exception ex) { new Dialogs.IdeMessageDialog(this, "Remote Save As", ex.Message, intent: Dialogs.IdeMessageIntent.Warning).ShowDialog(); return false; }
    }

    private async void SaveAllDocuments_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm) await vm.SaveAllDocumentsAsync();
    }
    private void NewLocalScript_Click(object sender, RoutedEventArgs e) => ViewModel?.CreateLocalScript();
    private void OpenLocalFolder_Click(object sender, RoutedEventArgs e) => ViewModel?.OpenWorkspaceFolderCommand.Execute(null);
    private void OpenLocalFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Open local file", Filter = "PowerShell Files (*.ps1)|*.ps1|Text Files (*.txt)|*.txt|All Files (*.*)|*.*" };
        if (dialog.ShowDialog(this) == true) ViewModel?.OpenFileFromPath(dialog.FileName);
    }
    private async void SaveLocalCopy_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedTab is not { IsRemoteOwned: true } tab) return;
        var dialog = new Microsoft.Win32.SaveFileDialog { Title = "Save local copy", FileName = tab.Title, OverwritePrompt = true };
        if (dialog.ShowDialog(this) != true) return;
        try { await ViewModel.SaveLocalCopyAsync(tab, dialog.FileName, CancellationToken.None); }
        catch (Exception ex) { new Dialogs.IdeMessageDialog(this, "Save local copy", ex.Message, intent: Dialogs.IdeMessageIntent.Error).ShowDialog(); }
    }
    private async void BrowseWorkspace_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm) return;
        if (!vm.IsRemoteSessionActive) { vm.OpenWorkspaceFolderCommand.Execute(null); return; }
        try
        {
            var context = await vm.GetRemoteFilesystemAsync(CancellationToken.None);
            var browser = new Dialogs.RemoteFilesystemBrowser(this, vm, context.Target, context.Endpoint, context.Capabilities, true, false);
            if (browser.ShowDialog() == true && browser.Result is { } path)
                await vm.SetRemoteWorkspaceAsync(context.Endpoint, context.Capabilities.User, path, CancellationToken.None, context.Target);
        }
        catch (Exception ex) { new Dialogs.IdeMessageDialog(this, "Open remote workspace", ex.Message, intent: Dialogs.IdeMessageIntent.Warning).ShowDialog(); }
    }
    private void WorkspaceTree_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel is null) return;
        var row = FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject);
        if (row?.DataContext is PS7ScriptDesk.Application.Interfaces.FilesystemItem)
        {
            if (!row.IsSelected) WorkspaceTree.SelectedItems.Clear();
            row.IsSelected = true;
        }
        else WorkspaceTree.SelectedItems.Clear();
        ViewModel.SelectedExplorerItems = WorkspaceTree.SelectedItems
            .OfType<PS7ScriptDesk.Application.Interfaces.FilesystemItem>().ToArray();
        var menu = new ContextMenu();
        var actions = new List<string> { "Open", "New File", "New Folder", "Cut", "Copy", "Paste", "Rename", "Delete", "Refresh", "Copy Path", "Properties" };
        if (!ViewModel.HasRemoteWorkspace) actions.Add("Show in Windows Explorer");
        foreach (var action in actions)
        {
            var selected = ViewModel.SelectedExplorerItems;
            var entry = new MenuItem { Header = action, IsEnabled = ViewModel.IsRemoteWorkspaceReady &&
                (action == "Refresh" || ViewModel.IsExplorerListingCurrent) && (action switch
            {
                "Open" => selected.Count == 1,
                "Cut" or "Copy" or "Delete" => selected.Count > 0,
                "Rename" or "Properties" => selected.Count == 1,
                "Paste" => ViewModel.CanPasteWorkspaceItem,
                _ => true
            }) };
            entry.Click += async (_, _) => await WorkspaceActionAsync(action);
            menu.Items.Add(entry);
        }
        menu.PlacementTarget = WorkspaceTree;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void ExplorerFolderTree_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel is not { } model ||
            FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject) is not { DataContext: ExplorerNavigationNode node } row ||
            node.Path is not { Length: > 0 } || !node.IsDirectory || !model.SelectExplorerNavigationNode(node))
            return;

        var menu = new ContextMenu();
        foreach (var action in new[] { "Open", "New File", "New Folder", "Cut", "Copy", "Paste", "Rename", "Delete", "Refresh", "Copy Path", "Properties" })
        {
            var entry = new MenuItem
            {
                Header = action,
                IsEnabled = ExplorerCommandController.CanUseTargetAction(action, model, node)
            };
            entry.Click += async (_, _) =>
            {
                _explorerCommandController ??= new(this, () => ViewModel,
                    () => WorkspaceTree.SelectedItems.OfType<PS7ScriptDesk.Application.Interfaces.FilesystemItem>().ToArray());
                await _explorerCommandController.ExecuteForTargetAsync(action, node);
            };
            menu.Items.Add(entry);
        }
        menu.PlacementTarget = row;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private async void WorkspaceTree_KeyDown(object sender, KeyEventArgs e)
    {
        string? action = e.Key switch
        {
            Key.X when Keyboard.Modifiers == ModifierKeys.Control => "Cut",
            Key.C when Keyboard.Modifiers == ModifierKeys.Control => "Copy",
            Key.V when Keyboard.Modifiers == ModifierKeys.Control => "Paste",
            Key.F2 when Keyboard.Modifiers == ModifierKeys.None => "Rename",
            Key.Delete when Keyboard.Modifiers == ModifierKeys.None => "Delete",
            Key.Back when Keyboard.Modifiers == ModifierKeys.None => "Up",
            Key.A when Keyboard.Modifiers == ModifierKeys.Control => "SelectAll",
            Key.Left when Keyboard.Modifiers == ModifierKeys.Alt => "Back",
            Key.Right when Keyboard.Modifiers == ModifierKeys.Alt => "Forward",
            Key.Up when Keyboard.Modifiers == ModifierKeys.Alt => "Up",
            _ => null
        };
        if (action is null) return;
        e.Handled = true;
        if (action == "SelectAll") { WorkspaceTree.SelectAll(); return; }
        if (action == "Back") { await NavigateExplorerSafelyAsync(vm => vm.NavigateExplorerBackAsync(CancellationToken.None)); return; }
        if (action == "Forward") { await NavigateExplorerSafelyAsync(vm => vm.NavigateExplorerForwardAsync(CancellationToken.None)); return; }
        if (action == "Up") { await NavigateExplorerSafelyAsync(vm => vm.NavigateExplorerUpAsync(CancellationToken.None)); return; }
        await WorkspaceActionAsync(action);
    }

    private Task WorkspaceActionAsync(string action)
    {
        _explorerCommandController ??= new(this, () => ViewModel,
            () => WorkspaceTree.SelectedItems.OfType<PS7ScriptDesk.Application.Interfaces.FilesystemItem>().ToArray());
        return _explorerCommandController.ExecuteAsync(action);
    }

    private void WorkspaceDirectoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel is not { } vm || sender is not ListView list) return;
        vm.SelectedExplorerItems = list.SelectedItems.OfType<PS7ScriptDesk.Application.Interfaces.FilesystemItem>().ToArray();
    }

    private void ExplorerPaneBorder_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ExplorerComputerIdentityLabel.MaxWidth = Math.Max(48,
            ExplorerPaneBorder.ActualWidth - 124);
        var showFolderTree = ExplorerPaneBorder.ActualWidth >= 420;
        var showWideDetails = ExplorerPaneBorder.ActualWidth >= 680;
        ExplorerFolderFilterContainer.Visibility = ExplorerPaneBorder.ActualWidth >= 460
            ? Visibility.Visible : Visibility.Collapsed;
        if (!_explorerFolderWidthUserSized && ExplorerFolderTree.Visibility == Visibility.Visible && ExplorerFolderColumn.ActualWidth > 80)
            _lastExplorerFolderWidth = ExplorerFolderColumn.ActualWidth;
        ExplorerFolderTree.Visibility = showFolderTree ? Visibility.Visible : Visibility.Collapsed;
        ExplorerFolderSplitter.Visibility = showFolderTree ? Visibility.Visible : Visibility.Collapsed;
        ExplorerFolderColumn.Width = showFolderTree ? new GridLength(Math.Max(100, _lastExplorerFolderWidth)) : new GridLength(0);
        ExplorerFolderSplitterColumn.Width = showFolderTree ? new GridLength(5) : new GridLength(0);
        if (_lastExplorerModifiedColumnWidth > 0 && ExplorerModifiedColumn.Width > 0 &&
            Math.Abs(ExplorerModifiedColumn.Width - _lastExplorerModifiedColumnWidth) > 2)
        {
            _explorerModifiedColumnWidth = ExplorerModifiedColumn.Width;
        }
        if (_lastExplorerTypeColumnWidth > 0 && ExplorerTypeColumn.Width > 0 &&
            Math.Abs(ExplorerTypeColumn.Width - _lastExplorerTypeColumnWidth) > 2)
        {
            _explorerTypeColumnWidth = ExplorerTypeColumn.Width;
        }
        ExplorerModifiedColumn.Width = showWideDetails ? _explorerModifiedColumnWidth : 0;
        ExplorerTypeColumn.Width = showWideDetails ? _explorerTypeColumnWidth : 0;
        _lastExplorerModifiedColumnWidth = showWideDetails ? ExplorerModifiedColumn.Width : _lastExplorerModifiedColumnWidth;
        _lastExplorerTypeColumnWidth = showWideDetails ? ExplorerTypeColumn.Width : _lastExplorerTypeColumnWidth;
        var calculatedNameWidth = Math.Max(135, WorkspaceTree.ActualWidth - ExplorerSizeColumn.Width -
            ExplorerModifiedColumn.Width - ExplorerTypeColumn.Width - SystemParameters.VerticalScrollBarWidth - 28);
        calculatedNameWidth = Math.Min(calculatedNameWidth, 360);
        if (_lastExplorerCalculatedNameWidth > 0 && Math.Abs(ExplorerNameColumn.Width - _lastExplorerCalculatedNameWidth) > 2)
            _explorerNameColumnUserSized = true;
        if (!_explorerNameColumnUserSized)
        {
            ExplorerNameColumn.Width = calculatedNameWidth;
            _lastExplorerCalculatedNameWidth = calculatedNameWidth;
        }
    }

    private void ExplorerFolderSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (ExplorerFolderColumn.ActualWidth > 80)
        {
            _lastExplorerFolderWidth = ExplorerFolderColumn.ActualWidth;
            _explorerFolderWidthUserSized = true;
        }
    }

    private void WorkspaceDirectoryList_Loaded(object sender, RoutedEventArgs e)
    {
        if (_workspaceDetailsSortInitialized || ViewModel is not { } vm) return;
        _workspaceDetailsSortInitialized = true;
        var view = CollectionViewSource.GetDefaultView(vm.WorkspaceDirectoryItems);
        view.SortDescriptions.Add(new SortDescription(nameof(PS7ScriptDesk.Application.Interfaces.FilesystemItem.Directory), ListSortDirection.Descending));
        view.SortDescriptions.Add(new SortDescription(nameof(PS7ScriptDesk.Application.Interfaces.FilesystemItem.Name), ListSortDirection.Ascending));
    }

    private void WorkspaceTree_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        _explorerDragStart = e.GetPosition(WorkspaceTree);

    private void WorkspaceTree_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || ViewModel is not { IsExplorerListingCurrent: true } vm ||
            vm.SelectedExplorerItems.Count == 0 ||
            FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject) is not { IsSelected: true }) return;
        var current = e.GetPosition(WorkspaceTree);
        if (Math.Abs(current.X - _explorerDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _explorerDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var contexts = vm.SelectedExplorerItems.Select(item => vm.CaptureWorkspaceOperation(item.Path)).ToArray();
        var payload = new ExplorerDragPayload(_explorerDragToken, contexts);
        var data = new DataObject();
        data.SetData(ExplorerDragDataFormat, payload);
        DragDrop.DoDragDrop(WorkspaceTree, data, DragDropEffects.Copy | DragDropEffects.Move);
    }

    private async void WorkspaceTree_Drop(object sender, DragEventArgs e)
    {
        if (ViewModel is not { IsExplorerListingCurrent: true } vm ||
            !e.Data.GetDataPresent(ExplorerDragDataFormat) ||
            e.Data.GetData(ExplorerDragDataFormat) is not ExplorerDragPayload { Token: var token } payload ||
            !ReferenceEquals(token, _explorerDragToken) || payload.Sources.Length == 0)
        {
            e.Effects = DragDropEffects.None;
            return;
        }
        e.Handled = true;
        var row = FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject);
        var destination = row?.DataContext is PS7ScriptDesk.Application.Interfaces.FilesystemItem { Directory: true } folder
            ? folder.Path : vm.ExplorerCurrentPath;
        var copy = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        try
        {
            var operation = copy ? "Copy" : "Move";
            await Dialogs.FilesystemProgressDialog.RunAsync(this, operation, async cancellationToken =>
            {
                await vm.SetWorkspaceClipboardAsync(payload.Sources, !copy, cancellationToken);
                await vm.PasteWorkspaceItemAsync(vm.CaptureWorkspaceOperation(destination), cancellationToken);
            });
            await vm.NavigateExplorerDirectoryAsync(vm.ExplorerCurrentPath, CancellationToken.None);
            e.Effects = copy ? DragDropEffects.Copy : DragDropEffects.Move;
        }
        catch (Exception exception)
        {
            e.Effects = DragDropEffects.None;
            new Dialogs.IdeMessageDialog(this, "Explorer drag and drop", exception.Message,
                intent: Dialogs.IdeMessageIntent.Warning).ShowDialog();
        }
    }

    private async void ExplorerFolderTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (ViewModel is not { IsSynchronizingExplorerNavigationSelection: false } vm ||
            e.NewValue is not ExplorerNavigationNode { IsDirectory: true, Path: { } path })
            return;
        vm.SelectedExplorerItems = [];
        try { await vm.NavigateExplorerBrowserDirectoryAsync(path, CancellationToken.None); }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        { new Dialogs.IdeMessageDialog(this, "Explorer navigation", exception.Message, intent: Dialogs.IdeMessageIntent.Warning).ShowDialog(); }
    }

    private async void ExplorerNavigationTree_Loaded(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm) return;
        await vm.InitializeExplorerNavigationRootsAsync();
    }

    private async void ExplorerNavigationTree_Expanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TreeViewItem { DataContext: ExplorerNavigationNode node } && ViewModel is { } vm)
            await vm.LoadExplorerNavigationChildrenAsync(node);
    }

    private void ExplorerNavigationTree_Collapsed(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TreeViewItem { DataContext: ExplorerNavigationNode node })
            ViewModel?.CancelExplorerNavigationTreeLoad(node);
    }

    private void WorkspaceFilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ViewModel is not { } vm) return;
        var view = CollectionViewSource.GetDefaultView(vm.WorkspaceDirectoryItems);
        view.Filter = item => item is PS7ScriptDesk.Application.Interfaces.FilesystemItem file &&
            (string.IsNullOrWhiteSpace(vm.WorkspaceFilterText) || file.Name.Contains(vm.WorkspaceFilterText.Trim(), StringComparison.OrdinalIgnoreCase));
        view.Refresh();
        vm.RefreshExplorerSelectionStatus();
    }

    private void WorkspaceDetailsHeader_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Role: not GridViewColumnHeaderRole.Padding, Column: { } column } ||
            ViewModel is not { } vm) return;
        var header = column.Header?.ToString()?.TrimEnd(' ', '▲', '▼');
        var property = header switch
        {
            "Name" => nameof(PS7ScriptDesk.Application.Interfaces.FilesystemItem.Name),
            "Size" => nameof(PS7ScriptDesk.Application.Interfaces.FilesystemItem.Length),
            "Date modified" => nameof(PS7ScriptDesk.Application.Interfaces.FilesystemItem.Modified),
            _ => null
        };
        if (property is null) return;
        _workspaceDetailsSortDirection = property == _workspaceDetailsSortProperty && _workspaceDetailsSortDirection == ListSortDirection.Ascending
            ? ListSortDirection.Descending : ListSortDirection.Ascending;
        _workspaceDetailsSortProperty = property;
        foreach (var headerColumn in new[] { ExplorerNameColumn, ExplorerModifiedColumn, ExplorerTypeColumn, ExplorerSizeColumn })
            if (headerColumn != column && headerColumn.Header is string label)
                headerColumn.Header = label.TrimEnd(' ', '▲', '▼');
        if (column.Header is string currentHeader)
            column.Header = currentHeader.TrimEnd(' ', '▲', '▼') + (_workspaceDetailsSortDirection == ListSortDirection.Ascending ? " ▲" : " ▼");
        var view = CollectionViewSource.GetDefaultView(vm.WorkspaceDirectoryItems);
        using (view.DeferRefresh())
        {
            view.SortDescriptions.Clear();
            view.SortDescriptions.Add(new SortDescription(nameof(PS7ScriptDesk.Application.Interfaces.FilesystemItem.Directory), ListSortDirection.Descending));
            view.SortDescriptions.Add(new SortDescription(property, _workspaceDetailsSortDirection));
        }
        e.Handled = true;
    }

    private async void ExplorerBack_Click(object sender, RoutedEventArgs e) =>
        await NavigateExplorerSafelyAsync(vm => vm.NavigateExplorerBackAsync(CancellationToken.None));
    private async void ExplorerForward_Click(object sender, RoutedEventArgs e) =>
        await NavigateExplorerSafelyAsync(vm => vm.NavigateExplorerForwardAsync(CancellationToken.None));
    private async void ExplorerUp_Click(object sender, RoutedEventArgs e) =>
        await NavigateExplorerSafelyAsync(vm => vm.NavigateExplorerUpAsync(CancellationToken.None));
    private async void ExplorerRefresh_Click(object sender, RoutedEventArgs e) =>
        await NavigateExplorerSafelyAsync(vm => vm.NavigateExplorerDirectoryAsync(vm.ExplorerCurrentPath, CancellationToken.None));
    private async void ExplorerBreadcrumb_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string path }) return;
        await NavigateExplorerSafelyAsync(vm => vm.NavigateExplorerDirectoryAsync(path, CancellationToken.None));
    }

    private async Task NavigateExplorerSafelyAsync(Func<MainWindowViewModel, Task> navigate)
    {
        if (ViewModel is not { } vm) return;
        try { await navigate(vm); }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        { new Dialogs.IdeMessageDialog(this, "Explorer navigation", exception.Message, intent: Dialogs.IdeMessageIntent.Warning).ShowDialog(); }
    }
    private async void ExplorerNew_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        foreach (var action in new[] { "New File", "New Folder" })
        {
            var item = new MenuItem { Header = action };
            item.Click += async (_, _) => await WorkspaceActionAsync(action);
            menu.Items.Add(item);
        }
        menu.PlacementTarget = sender as FrameworkElement;
        menu.IsOpen = true;
    }
    private async void ExplorerCut_Click(object sender, RoutedEventArgs e) => await WorkspaceActionAsync("Cut");
    private async void ExplorerCopy_Click(object sender, RoutedEventArgs e) => await WorkspaceActionAsync("Copy");
    private async void ExplorerPaste_Click(object sender, RoutedEventArgs e) => await WorkspaceActionAsync("Paste");
    private async void ExplorerRename_Click(object sender, RoutedEventArgs e) => await WorkspaceActionAsync("Rename");
    private async void ExplorerDelete_Click(object sender, RoutedEventArgs e) => await WorkspaceActionAsync("Delete");
    private async void ExplorerProperties_Click(object sender, RoutedEventArgs e) => await WorkspaceActionAsync("Properties");
    private async void ExplorerPathBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || ViewModel is not { } vm || sender is not TextBox box) return;
        e.Handled = true;
        try { await vm.NavigateExplorerDirectoryAsync(box.Text, CancellationToken.None); }
        catch (Exception exception)
        { new Dialogs.IdeMessageDialog(this, "Explorer navigation", exception.Message, intent: Dialogs.IdeMessageIntent.Warning).ShowDialog(); }
    }
}

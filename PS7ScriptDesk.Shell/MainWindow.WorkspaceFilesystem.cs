using System.Windows;
using System.IO;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PS7ScriptDesk.UI.ViewModels;

namespace PS7ScriptDesk.Shell;

public partial class MainWindow
{
    private bool _remoteClosePreparationInProgress;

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
        var item = FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject);
        if (item?.DataContext is WorkspaceTreeItemViewModel node && !node.IsPlaceholder)
        {
            item.IsSelected = true;
            ViewModel.SelectedWorkspaceItem = node;
        }
        else ViewModel.SelectedWorkspaceItem = null;
        var menu = new ContextMenu();
        var actions = new List<string> { "Open in Editor", "New File", "New Folder", "Cut", "Copy", "Paste", "Rename", "Delete", "Refresh", "Copy Path", "Properties" };
        if (!ViewModel.HasRemoteWorkspace) actions.Add("Show in Windows Explorer");
        foreach (var action in actions)
        {
            var selected = ViewModel.SelectedWorkspaceItem;
            var entry = new MenuItem { Header = action, IsEnabled = ViewModel.IsRemoteWorkspaceReady && (action switch
            {
                "Open in Editor" => selected is { IsDirectory: false },
                "Cut" or "Rename" or "Delete" => selected is not null,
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

    private async void WorkspaceTree_KeyDown(object sender, KeyEventArgs e)
    {
        string? action = e.Key switch
        {
            Key.X when Keyboard.Modifiers == ModifierKeys.Control => "Cut",
            Key.C when Keyboard.Modifiers == ModifierKeys.Control => "Copy",
            Key.V when Keyboard.Modifiers == ModifierKeys.Control => "Paste",
            Key.F2 when Keyboard.Modifiers == ModifierKeys.None => "Rename",
            Key.Delete when Keyboard.Modifiers == ModifierKeys.None => "Delete",
            _ => null
        };
        if (action is null) return;
        e.Handled = true;
        await WorkspaceActionAsync(action);
    }

    private async Task WorkspaceActionAsync(string action)
    {
        if (ViewModel is not { } vm || vm.WorkspaceFilesystemRoot is not { } root) return;
        var selected = vm.SelectedWorkspaceItem;
        var path = selected?.FullPath ?? root;
        try
        {
            var context = vm.CaptureWorkspaceOperation(path);
            var parent = selected is null ? root : vm.WorkspaceParentPath(path);
            var directory = selected is null || selected.IsDirectory ? path : parent;
            Task Perform(Func<CancellationToken, Task> operation) => Dialogs.FilesystemProgressDialog.RunAsync(this, action, operation);
            string? Ask(string title, string prompt, string? initial = null)
            {
                var dialog = new Dialogs.TextInputDialog(this, title, prompt, initial);
                return dialog.ShowDialog() == true ? dialog.Result : null;
            }
            switch (action)
            {
                case "Open in Editor":
                    if (selected is { IsDirectory: false }) await Perform(token => vm.OpenWorkspaceFileAsync(context, token));
                    break;
                case "New File":
                case "New Folder":
                    var name = Ask(action, "Enter a name");
                    if (name is null) break;
                    var created = vm.WorkspaceChildPath(context, directory, name);
                    await Perform(async token =>
                    {
                        await vm.MutateWorkspaceItemAsync(action == "New File" ? "newFile" : "newFolder", context with { Path = created }, token);
                        if (action == "New File") await vm.OpenWorkspaceFileAsync(context with { Path = created }, token);
                    });
                    break;
                case "Cut":
                case "Copy":
                    await Perform(token => vm.SetWorkspaceClipboardAsync(context, action == "Cut", token));
                    break;
                case "Paste": await Perform(token => vm.PasteWorkspaceItemAsync(context with { Path = directory }, token)); break;
                case "Rename":
                    if (selected is null) throw new IOException("The workspace root is protected.");
                    var renamed = Ask("Rename", "Enter a new name", selected.DisplayName);
                    if (renamed is not null && renamed != selected.DisplayName)
                        await Perform(token => vm.MutateWorkspaceItemAsync("move", context with { Destination = vm.WorkspaceChildPath(context, parent, renamed) }, token));
                    break;
                case "Delete":
                    if (selected is null) throw new IOException("The workspace root is protected.");
                    var location = vm.HasRemoteWorkspace ? $"Remote {vm.RemoteWorkspaceHost}" : "Local";
                    var warning = $"{location} {(selected.IsDirectory ? "directory and all contents" : "file")}\n{path}\n" +
                        (vm.HasRemoteWorkspace ? "This deletion is permanent." : "Move to the Recycle Bin?");
                    if (System.Windows.MessageBox.Show(this, warning, "Confirm deletion",
                        MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK)
                        await Perform(token => vm.MutateWorkspaceItemAsync("delete", context, token));
                    break;
                case "Refresh": await vm.RefreshWorkspaceAsyncForFilesystem(); break;
                case "Show in Windows Explorer":
                    if (!vm.HasRemoteWorkspace) vm.ShowWorkspaceFolderInExplorerCommand.Execute(null);
                    break;
                case "Copy Path": System.Windows.Clipboard.SetText(path); break;
                case "Properties":
                    var properties = await Dialogs.FilesystemProgressDialog.RunAsync(this, action, token => vm.WorkspacePropertiesAsync(context, token));
                    new Dialogs.WorkspacePropertiesDialog(this, properties, path, vm.RemoteWorkspaceHost,
                        token => vm.WorkspacePropertiesAsync(context, token),
                        (_, expectedIdentity, attributesToSet, attributesToClear, unixModeValue, aclChanges, token) =>
                            vm.ApplyWorkspacePropertiesAsync(context, expectedIdentity, attributesToSet, attributesToClear, unixModeValue, aclChanges, token))
                        .ShowDialog();
                    break;
            }
        }
        catch (Exception ex) { new Dialogs.IdeMessageDialog(this, action, (vm.HasRemoteWorkspace ? vm.RemoteWorkspaceHost + " — " + path + "\n\n" : "") + ex.Message, intent: Dialogs.IdeMessageIntent.Warning).ShowDialog(); }
    }
}

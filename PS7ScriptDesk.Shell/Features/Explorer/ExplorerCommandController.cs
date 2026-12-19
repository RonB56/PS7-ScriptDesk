using System.IO;
using System.Windows;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Shell.Dialogs;
using PS7ScriptDesk.UI.ViewModels;

namespace PS7ScriptDesk.Shell.Features.Explorer;

/// <summary>Routes Explorer commands through ScriptDesk's captured filesystem and document-safety boundary.</summary>
internal sealed class ExplorerCommandController
{
    private readonly Window _owner;
    private readonly Func<MainWindowViewModel?> _getViewModel;
    private readonly Func<IReadOnlyList<FilesystemItem>> _getSelection;
    private readonly Func<string, string, string?, string?>? _getInput;

    public ExplorerCommandController(Window owner, Func<MainWindowViewModel?> getViewModel,
        Func<IReadOnlyList<FilesystemItem>> getSelection, Func<string, string, string?, string?>? getInput = null)
    {
        _owner = owner;
        _getViewModel = getViewModel;
        _getSelection = getSelection;
        _getInput = getInput;
    }

    public async Task ExecuteAsync(string action)
        => await ExecuteCoreAsync(action, null, null);

    public Task ExecuteForTargetAsync(string action, ExplorerNavigationNode node)
    {
        if (_getViewModel() is not { } model || node.Path is not { Length: > 0 } path ||
            !CanUseTargetAction(action, model, node)) return Task.CompletedTask;
        var target = new FilesystemItem(node.DisplayName, path, true, null, null, null, "Directory");
        return ExecuteCoreAsync(action, path, [target]);
    }

    internal static bool CanUseTargetAction(string action, MainWindowViewModel model, ExplorerNavigationNode node)
    {
        if (node.Path is not { Length: > 0 } path || !node.IsDirectory ||
            !model.IsCurrentExplorerNavigationNode(node) || !model.IsRemoteWorkspaceReady) return false;
        var mutable = model.CanMutateExplorerContext(path);
        var protectedRoot = node.IsRoot;
        var protectedItem = model.IsProtectedExplorerOperationRoot(path);
        return action switch
        {
            "Open" or "Refresh" or "Copy Path" => true,
            "New File" or "New Folder" => mutable && !protectedRoot,
            "Cut" => mutable && !protectedRoot && !protectedItem,
            "Copy" => mutable && !protectedRoot,
            "Paste" => mutable && !protectedRoot && model.CanPasteWorkspaceItem,
            "Rename" or "Delete" => mutable && !protectedRoot && !protectedItem,
            "Properties" => mutable,
            _ => false
        };
    }

    private async Task ExecuteCoreAsync(string action, string? targetDirectory, IReadOnlyList<FilesystemItem>? targetSelection)
    {
        if (_getViewModel() is not { } model || string.IsNullOrWhiteSpace(model.ExplorerCurrentPath)) return;
        var directory = targetDirectory ?? model.ExplorerCurrentPath;
        var selection = targetSelection ?? _getSelection();
        var selected = selection.Count == 1 ? selection[0] : null;
        var path = selected?.Path ?? directory;
        try
        {
            if (action != "Refresh" && !model.IsExplorerListingCurrent)
                throw new IOException("The displayed listing is stale. Refresh it before using file actions.");
            await DispatchAsync(action, model, directory, path, selection, selected);
        }
        catch (Exception exception)
        {
            var context = model.HasRemoteWorkspace ? model.RemoteWorkspaceHost + " — " + path + "\n\n" : string.Empty;
            new IdeMessageDialog(_owner, action, context + exception.Message, intent: IdeMessageIntent.Warning).ShowDialog();
        }
    }

    private Task DispatchAsync(string action, MainWindowViewModel model, string directory, string path,
        IReadOnlyList<FilesystemItem> selection, FilesystemItem? selected) => action switch
    {
        "Open" => OpenAsync(model, directory, selection, selected),
        "New File" or "New Folder" => CreateAsync(action, model, directory, path, selected),
        "Cut" or "Copy" => SetClipboardAsync(action, model, selection),
        "Paste" => PasteAsync(model, directory, selected),
        "Rename" => RenameAsync(model, directory, path, selected),
        "Delete" => DeleteAsync(model, directory, selection),
        "Refresh" => RefreshAsync(model, directory),
        "Show in Windows Explorer" => ShowInWindowsExplorer(model),
        "Copy Path" => CopyPath(directory, selected),
        "Properties" => ShowPropertiesAsync(model, path, selected),
        _ => Task.CompletedTask
    };

    private async Task OpenAsync(MainWindowViewModel model, string directory,
        IReadOnlyList<FilesystemItem> selection, FilesystemItem? selected)
    {
        if (selection.Count == 1 && selected is { Directory: true })
        {
            await model.NavigateExplorerDirectoryAsync(selected.Path, CancellationToken.None);
            return;
        }
        foreach (var item in selection.Where(item => !item.Directory))
            await RunAsync("Open", token => model.OpenWorkspaceFileAsync(model.CaptureWorkspaceOperation(item.Path), token));
    }

    private async Task CreateAsync(string action, MainWindowViewModel model, string directory, string path,
        FilesystemItem? selected)
    {
        var targetDirectory = selected is { Directory: true } ? selected.Path : directory;
        var context = model.CaptureWorkspaceOperation(path);
        var name = Ask(action, "Enter a name");
        if (name is null) return;
        var created = model.WorkspaceChildPath(context, targetDirectory, name);
        await RunAsync(action, async token =>
        {
            await model.MutateWorkspaceItemAsync(action == "New File" ? "newFile" : "newFolder",
                context with { Path = created }, token);
            if (action == "New File") await model.OpenWorkspaceFileAsync(context with { Path = created }, token);
        });
        await RefreshAfterMutationAsync(model, directory);
    }

    private async Task SetClipboardAsync(string action, MainWindowViewModel model, IReadOnlyList<FilesystemItem> selection)
    {
        var contexts = selection.Select(item => model.CaptureWorkspaceOperation(item.Path)).ToArray();
        await RunAsync(action, token => model.SetWorkspaceClipboardAsync(contexts, action == "Cut", token));
    }

    private async Task PasteAsync(MainWindowViewModel model, string directory, FilesystemItem? selected)
    {
        var destination = selected is { Directory: true } ? selected.Path : directory;
        var context = model.CaptureWorkspaceOperation(destination);
        await RunAsync("Paste", token => model.PasteWorkspaceItemAsync(context, token));
        await RefreshAfterMutationAsync(model, directory);
    }

    private async Task RenameAsync(MainWindowViewModel model, string directory, string path, FilesystemItem? selected)
    {
        if (selected is null) throw new IOException("Rename requires exactly one selected item.");
        var context = model.CaptureWorkspaceOperation(path);
        var renamed = Ask("Rename", "Enter a new name", selected.Name);
        if (renamed is null || renamed == selected.Name) return;
        var parent = model.WorkspaceParentPath(path);
        await RunAsync("Rename", token => model.MutateWorkspaceItemAsync("move", context with
        {
            Destination = model.WorkspaceChildPath(context, parent, renamed)
        }, token));
        var refreshDirectory = string.Equals(path, directory, StringComparison.OrdinalIgnoreCase)
            ? model.WorkspaceParentPath(path) : directory;
        await RefreshAfterMutationAsync(model, refreshDirectory);
    }

    private async Task DeleteAsync(MainWindowViewModel model, string directory, IReadOnlyList<FilesystemItem> selection)
    {
        if (selection.Count == 0) throw new IOException("Select one or more items to delete.");
        var contexts = selection.Select(item => model.CaptureWorkspaceOperation(item.Path)).ToArray();
        var location = model.HasRemoteWorkspace ? $"Remote {model.RemoteWorkspaceHost}" : "Local";
        var warning = $"{location}: delete {selection.Count} selected item(s)?\n" +
            string.Join("\n", selection.Select(item => item.Path)) + "\n" +
            (model.HasRemoteWorkspace ? "This deletion is permanent." : "Move to the Recycle Bin?");
        if (MessageBox.Show(_owner, warning, "Confirm deletion", MessageBoxButton.OKCancel,
                MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        await RunAsync("Delete", async token =>
        {
            var completed = 0;
            try
            {
                foreach (var context in contexts)
                {
                    await model.MutateWorkspaceItemAsync("delete", context, token);
                    completed++;
                }
            }
            catch (Exception exception) when (completed > 0)
            {
                throw new IOException($"{completed} of {selection.Count} items were deleted before the batch stopped. Refresh and review the remaining items before retrying. {exception.Message}", exception);
            }
        });
        var refreshDirectory = selection.Count == 1 && selection[0].Directory &&
            string.Equals(selection[0].Path, directory, StringComparison.OrdinalIgnoreCase)
                ? model.WorkspaceParentPath(directory) : directory;
        await RefreshAfterMutationAsync(model, refreshDirectory);
    }

    private async Task ShowPropertiesAsync(MainWindowViewModel model, string path, FilesystemItem? selected)
    {
        if (selected is null) throw new IOException("Properties requires exactly one selected item.");
        var context = model.CaptureWorkspaceOperation(path);
        var properties = await FilesystemProgressDialog.RunAsync(_owner, "Properties",
            token => model.WorkspacePropertiesAsync(context, token));
        new WorkspacePropertiesDialog(_owner, properties, path, model.RemoteWorkspaceHost,
            token => model.WorkspacePropertiesAsync(context, token),
            (_, expectedIdentity, attributesToSet, attributesToClear, unixModeValue, aclChanges, token) =>
                model.ApplyWorkspacePropertiesAsync(context, expectedIdentity, attributesToSet, attributesToClear, unixModeValue, aclChanges, token))
            .ShowDialog();
    }

    private async Task RefreshAsync(MainWindowViewModel model, string directory) =>
        await model.NavigateExplorerDirectoryAsync(directory, CancellationToken.None);

    private async Task RefreshAfterMutationAsync(MainWindowViewModel model, string directory)
    {
        await RefreshAsync(model, directory);
        await model.RefreshExplorerNavigationNodeAsync(directory);
    }

    private static Task ShowInWindowsExplorer(MainWindowViewModel model)
    {
        if (!model.HasRemoteWorkspace) model.ShowWorkspaceFolderInExplorerCommand.Execute(null);
        return Task.CompletedTask;
    }

    private static Task CopyPath(string directory, FilesystemItem? selected)
    {
        Clipboard.SetText(selected?.Path ?? directory);
        return Task.CompletedTask;
    }

    private string? Ask(string title, string prompt, string? initial = null)
    {
        if (_getInput is not null) return _getInput(title, prompt, initial);
        var dialog = new TextInputDialog(_owner, title, prompt, initial);
        return dialog.ShowDialog() == true ? dialog.Result : null;
    }

    private Task RunAsync(string label, Func<CancellationToken, Task> operation) =>
        FilesystemProgressDialog.RunAsync(_owner, label, operation);
}

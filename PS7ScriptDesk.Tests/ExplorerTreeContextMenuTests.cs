using System.Windows;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Shell.Features.Explorer;
using PS7ScriptDesk.UI.ViewModels;

namespace PS7ScriptDesk.Tests;

[Collection("WpfUi")]
public sealed class ExplorerTreeContextMenuTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TreeContextCommandsUseTheTargetFolderAndPreserveDetailsSelection(bool remote) => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new WorkspaceOwnershipSafetyTests.Fixture();
        var destination = Path.Combine(remote ? f.RemoteRoot : f.Root, "destination");
        if (remote)
        {
            await f.Initialize();
            f.Entries[destination] = null;
            f.ListingOverride = path => path == f.RemoteRoot
                ? [new FilesystemItem("folder", f.Folder, true, null, null, null, "Directory"),
                   new FilesystemItem("destination", destination, true, null, null, null, "Directory")]
                : f.Entries.Where(entry => Path.GetDirectoryName(entry.Key) == path)
                    .Select(entry => new FilesystemItem(Path.GetFileName(entry.Key), entry.Key, entry.Value is null,
                        entry.Value?.Length, null, null, entry.Value is null ? "Directory" : "Normal")).ToArray();
        }
        else
        {
            Directory.CreateDirectory(Path.Combine(f.Root, "folder"));
            Directory.CreateDirectory(destination);
            await f.Model.LoadWorkspaceFolderAsync(f.Root);
            await f.Model.InitializeExplorerNavigationRootsAsync();
        }

        ExplorerNavigationNode target;
        if (remote)
        {
            await f.Model.InitializeExplorerNavigationRootsAsync();
            var rootNode = Assert.Single(f.Model.ExplorerNavigationLocations, node => node.Path == f.RemoteRoot);
            await f.Model.LoadExplorerNavigationChildrenAsync(rootNode);
            target = Assert.Single(rootNode.Children, node => node.Path == f.Folder);
        }
        else
        {
            var rootNode = Assert.Single(f.Model.ExplorerNavigationRoots);
            target = new("folder", Path.Combine(f.Root, "folder"), true);
            var outside = new ExplorerNavigationNode("outside", Path.Combine(Path.GetTempPath(), "outside-workspace"), true);
            var driveRoot = new ExplorerNavigationNode("Drive root", Path.GetPathRoot(f.Root), true, isRoot: true);
            rootNode.SetChildren([target, new ExplorerNavigationNode("destination", destination, true), outside, driveRoot]);
            Assert.False(ExplorerCommandController.CanUseTargetAction("New Folder", f.Model, driveRoot));
            Assert.False(ExplorerCommandController.CanUseTargetAction("New File", f.Model, outside));
            Assert.True(ExplorerCommandController.CanUseTargetAction("Copy Path", f.Model, outside));
        }

        var previousDetailsSelection = new FilesystemItem("unrelated.txt", Path.Combine(f.Root, "unrelated.txt"), false, 1, null, null, "Normal");
        f.Model.SelectedExplorerItems = [previousDetailsSelection];
        var owner = new Window { ShowInTaskbar = false, Width = 1, Height = 1, WindowStyle = WindowStyle.ToolWindow };
        owner.Show();
        owner.Hide();
        var controller = new ExplorerCommandController(owner, () => f.Model, () => [previousDetailsSelection],
            (_, _, _) => "created-by-tree");

        await controller.ExecuteForTargetAsync("Copy", target);
        Assert.Same(previousDetailsSelection, Assert.Single(f.Model.SelectedExplorerItems));
        Assert.True(f.Model.CanPasteWorkspaceItem);

        var destinationNode = new ExplorerNavigationNode("destination", destination, true);
        if (remote)
            destinationNode = Assert.Single(f.Model.ExplorerNavigationLocations.Single(node => node.Path == f.RemoteRoot).Children,
                node => node.Path == destination);
        else
        {
            var root = f.Model.ExplorerNavigationRoots.Single();
            root.SetChildren(root.Children.Append(destinationNode));
        }
        Assert.True(ExplorerCommandController.CanUseTargetAction("Paste", f.Model, destinationNode));
        await controller.ExecuteForTargetAsync("Paste", destinationNode);
        if (remote)
            Assert.Contains(Path.Combine(destination, "folder"), f.Entries.Keys);
        else
            Assert.True(Directory.Exists(Path.Combine(destination, "folder")));

        Assert.True(ExplorerCommandController.CanUseTargetAction("New Folder", f.Model, target));
        await controller.ExecuteForTargetAsync("New Folder", target);
        var createdByTree = Path.Combine(target.Path!, "created-by-tree");
        if (remote) Assert.Contains(createdByTree, f.Entries.Keys);
        else Assert.True(Directory.Exists(createdByTree));
        Assert.Equal(target.Path, f.Model.ExplorerCurrentPath);
        Assert.Contains(f.Model.WorkspaceDirectoryItems, item => item.Path == createdByTree);
        Assert.Contains(target.Children, node => node.Path == createdByTree);
        owner.Close();
    });

    [Fact]
    public Task TreeContextMenuProtectsRootsOutsideWorkspaceAndStaleRemoteOwners() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new WorkspaceOwnershipSafetyTests.Fixture();
        f.ListingOverride = path => path == f.RemoteRoot
            ? [new FilesystemItem("folder", f.Folder, true, null, null, null, "Directory")]
            : [];
        await f.Initialize();
        await f.Model.InitializeExplorerNavigationRootsAsync();
        var remoteRoot = Assert.Single(f.Model.ExplorerNavigationLocations, node => node.Path == f.RemoteRoot);
        Assert.True(f.Model.IsCurrentExplorerNavigationNode(remoteRoot), "remote root became stale before lazy load");
        await f.Model.LoadExplorerNavigationChildrenAsync(remoteRoot);
        var workspaceFolder = Assert.Single(remoteRoot.Children, node => node.Path == f.Folder);
        Assert.True(f.Model.IsCurrentExplorerNavigationNode(workspaceFolder), "loaded child did not inherit current root generation");
        var outside = new ExplorerNavigationNode("outside", Path.Combine(f.Root, "outside"), true);
        remoteRoot.SetChildren(remoteRoot.Children.Append(outside));
        Assert.True(f.Model.IsCurrentExplorerNavigationNode(workspaceFolder), "retaining a child changed its root generation");

        Assert.True(ExplorerCommandController.CanUseTargetAction("Open", f.Model, remoteRoot));
        Assert.False(ExplorerCommandController.CanUseTargetAction("New Folder", f.Model, remoteRoot));
        Assert.False(ExplorerCommandController.CanUseTargetAction("Paste", f.Model, remoteRoot));
        Assert.False(ExplorerCommandController.CanUseTargetAction("Delete", f.Model, remoteRoot));
        Assert.False(ExplorerCommandController.CanUseTargetAction("New File", f.Model, outside));
        Assert.True(ExplorerCommandController.CanUseTargetAction("Copy Path", f.Model, outside));
        Assert.True(ExplorerCommandController.CanUseTargetAction("New Folder", f.Model, workspaceFolder),
            $"current={f.Model.IsCurrentExplorerNavigationNode(workspaceFolder)} remoteReady={f.Model.IsRemoteWorkspaceReady} mutable={f.Model.CanMutateExplorerContext(workspaceFolder.Path!)}");

        f.Console.SetExecutionTarget(PsesExecutionTargetInfo.Local);
        Assert.False(f.Model.IsCurrentExplorerNavigationNode(workspaceFolder));
        Assert.False(ExplorerCommandController.CanUseTargetAction("Open", f.Model, workspaceFolder));
        for (var attempt = 0; attempt < 100 && f.Model.IsCurrentExplorerNavigationNode(workspaceFolder); attempt++)
            await Task.Delay(10);
        Assert.False(ExplorerCommandController.CanUseTargetAction("Open", f.Model, workspaceFolder));
        Assert.False(ExplorerCommandController.CanUseTargetAction("Copy", f.Model, workspaceFolder));
    });

    [Fact]
    public void NavigationTreeRightClickUsesTheSelectedNodeCommandRoute()
    {
        DirectoryInfo? root = new(Directory.GetCurrentDirectory());
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PS7ScriptDesk.slnx")))
            root = root.Parent;
        Assert.NotNull(root);
        var xaml = File.ReadAllText(Path.Combine(root!.FullName, "PS7ScriptDesk.Shell", "MainWindow.xaml"));
        var shell = File.ReadAllText(Path.Combine(root.FullName, "PS7ScriptDesk.Shell", "MainWindow.WorkspaceFilesystem.cs"));
        var controller = File.ReadAllText(Path.Combine(root.FullName, "PS7ScriptDesk.Shell", "Features", "Explorer", "ExplorerCommandController.cs"));
        Assert.Contains("PreviewMouseRightButtonDown=\"ExplorerFolderTree_RightClick\"", xaml, StringComparison.Ordinal);
        Assert.Contains("SelectExplorerNavigationNode(node)", shell, StringComparison.Ordinal);
        Assert.Contains("ExecuteForTargetAsync(action, node)", shell, StringComparison.Ordinal);
        Assert.Contains("CanUseTargetAction(action, model, node)", controller, StringComparison.Ordinal);
    }
}

using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.UI.ViewModels;

namespace PS7ScriptDesk.Tests;

[Collection("WpfUi")]
public sealed class ExplorerNavigationR4Tests
{
    [Fact]
    public Task ExplorerTreeTracksLocalRemoteAndRestoredOwnership() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new WorkspaceOwnershipSafetyTests.Fixture();
        await f.Model.LoadWorkspaceFolderAsync(f.Root);
        await f.Model.InitializeExplorerNavigationRootsAsync();

        var localRoot = Path.GetPathRoot(f.Root)!.TrimEnd(Path.DirectorySeparatorChar);
        Assert.NotNull(f.Model.SelectedExplorerNavigationLocation?.Path);
        Assert.Contains(f.Model.ExplorerNavigationLocations, node =>
            node.Path == Path.GetPathRoot(f.Root) && node.DisplayName.Contains(localRoot, StringComparison.OrdinalIgnoreCase));

        var remote = await f.Model.GetRemoteFilesystemAsync(CancellationToken.None);
        await f.Model.SetRemoteWorkspaceAsync(remote.Endpoint, "uid", f.RemoteRoot, CancellationToken.None, remote.Target);
        Assert.True(f.Model.HasRemoteWorkspace);
        Assert.Equal(f.RemoteRoot, f.Model.SelectedExplorerNavigationLocation?.Path);
        Assert.Equal(f.RemoteRoot, f.Model.SelectedExplorerNavigationLocation?.Path);

        await f.Model.LoadWorkspaceFolderAsync(f.Root);
        await f.Model.InitializeExplorerNavigationRootsAsync();
        Assert.False(f.Model.HasRemoteWorkspace);
        Assert.NotNull(f.Model.SelectedExplorerNavigationLocation?.Path);

        remote = await f.Model.GetRemoteFilesystemAsync(CancellationToken.None);
        await f.Model.SetRemoteWorkspaceAsync(remote.Endpoint, "uid", f.RemoteRoot, CancellationToken.None, remote.Target);
        Assert.True(f.Model.HasRemoteWorkspace);
        Assert.Equal(f.RemoteRoot, f.Model.SelectedExplorerNavigationLocation?.Path);
    });

    [Fact]
    public Task CollapsingRemoteNavigationNodeCancelsLoadAndAllowsRetry() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new WorkspaceOwnershipSafetyTests.Fixture(filesystemWindows: false)
        {
            FilesystemLocation = "/home/test-user",
            FilesystemRoots = ["/", "/home/test-user", "/mnt/storage"]
        };
        await f.Initialize();
        var root = Assert.Single(f.Model.ExplorerNavigationLocations, node => node.Path == "/home/test-user");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.ListingAsyncOverride = async (path, token) =>
        {
            if (path == "/home/test-user")
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            return [new FilesystemItem("Documents", "/home/test-user/Documents", true, null, null, null, "Directory")];
        };

        var loading = f.Model.LoadExplorerNavigationChildrenAsync(root);
        await started.Task;
        f.Model.CancelExplorerNavigationTreeLoad(root);
        await loading;
        Assert.DoesNotContain(root.Children, node => node.Path == "/home/test-user/Documents");

        f.ListingAsyncOverride = (_, _) => Task.FromResult(new[]
            { new FilesystemItem("Documents", "/home/test-user/Documents", true, null, null, null, "Directory") });
        await f.Model.LoadExplorerNavigationChildrenAsync(root);
        Assert.Contains(root.Children, node => node.Path == "/home/test-user/Documents");
    });

    [Fact]
    public Task ConcurrentExpansionAndSelectionLoadsShareOneRemoteListing() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new WorkspaceOwnershipSafetyTests.Fixture(filesystemWindows: false)
        {
            FilesystemLocation = "/home/test-user",
            FilesystemRoots = ["/", "/home/test-user"]
        };
        await f.Initialize();
        var home = Assert.Single(f.Model.ExplorerNavigationLocations, node => node.Path == "/home/test-user");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestCount = 0;
        f.ListingAsyncOverride = async (_, token) =>
        {
            Interlocked.Increment(ref requestCount);
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            return [new FilesystemItem("Documents", "/home/test-user/Documents", true, null, null, null, "Directory")];
        };

        var expansion = f.Model.LoadExplorerNavigationChildrenAsync(home);
        await started.Task;
        var selectionSynchronization = f.Model.LoadExplorerNavigationChildrenAsync(home);
        Assert.False(selectionSynchronization.IsCompleted);
        release.TrySetResult();
        await Task.WhenAll(expansion, selectionSynchronization);

        Assert.Equal(1, requestCount);
        Assert.Contains(home.Children, node => node.Path == "/home/test-user/Documents");
    });

    [Fact]
    public Task FailedNavigationLoadCanBeRetriedAfterCollapse() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new WorkspaceOwnershipSafetyTests.Fixture(filesystemWindows: false)
        {
            FilesystemLocation = "/home/test-user",
            FilesystemRoots = ["/", "/home/test-user"]
        };
        await f.Initialize();
        var home = Assert.Single(f.Model.ExplorerNavigationLocations, node => node.Path == "/home/test-user");
        var requestCount = 0;
        f.ListingAsyncOverride = (_, _) =>
        {
            if (Interlocked.Increment(ref requestCount) == 1)
                throw new IOException("Synthetic unavailable listing.");
            return Task.FromResult(new[]
                { new FilesystemItem("Documents", "/home/test-user/Documents", true, null, null, null, "Directory") });
        };

        await f.Model.LoadExplorerNavigationChildrenAsync(home);
        Assert.Contains(home.Children, node => node.DisplayName.Contains("retry", StringComparison.OrdinalIgnoreCase));
        await f.Model.LoadExplorerNavigationChildrenAsync(home);

        Assert.Equal(2, requestCount);
        Assert.Contains(home.Children, node => node.Path == "/home/test-user/Documents");
    });

    [Fact]
    public Task ExplorerOwnerResetCancelsPendingTreeLoad() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new WorkspaceOwnershipSafetyTests.Fixture(filesystemWindows: false)
        {
            FilesystemLocation = "/home/test-user",
            FilesystemRoots = ["/", "/home/test-user"]
        };
        await f.Initialize();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.ListingAsyncOverride = async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return [];
        };
        var root = Assert.Single(f.Model.ExplorerNavigationLocations, node => node.Path == "/home/test-user");
        var loading = f.Model.LoadExplorerNavigationChildrenAsync(root);
        await started.Task;
        f.Console.SetExecutionTarget(PsesExecutionTargetInfo.Local);
        await loading.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(f.Model.HasRemoteWorkspace);
        Assert.DoesNotContain(root.Children, node => node.Path == "/home");
    });
}

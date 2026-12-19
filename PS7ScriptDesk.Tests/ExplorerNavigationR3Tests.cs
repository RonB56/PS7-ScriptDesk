using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.Tests;

[Collection("WpfUi")]
public sealed class ExplorerNavigationR3Tests
{
    [Fact]
    public Task OpenFolderEnablesUpAndRefreshKeepsForwardHistory() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new WorkspaceOwnershipSafetyTests.Fixture();
        await f.Initialize();
        Assert.True(f.Model.CanNavigateExplorerUp);
        Assert.False(f.Model.CanNavigateExplorerBack);
        Assert.False(f.Model.CanNavigateExplorerForward);

        await f.Model.NavigateExplorerUpAsync(CancellationToken.None);
        var parent = f.Model.ExplorerCurrentPath;
        Assert.True(f.Model.CanNavigateExplorerBack);
        await f.Model.NavigateExplorerBackAsync(CancellationToken.None);
        Assert.Equal(f.RemoteRoot, f.Model.ExplorerCurrentPath);
        Assert.True(f.Model.CanNavigateExplorerForward);

        await f.Model.NavigateExplorerDirectoryAsync(f.RemoteRoot, CancellationToken.None);
        Assert.True(f.Model.CanNavigateExplorerForward);
        await f.Model.NavigateExplorerForwardAsync(CancellationToken.None);
        Assert.Equal(parent, f.Model.ExplorerCurrentPath);
    });

    [Fact]
    public Task CrossRootBackForwardDoesNotDuplicateOrDiscardHistory() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new WorkspaceOwnershipSafetyTests.Fixture();
        await f.Initialize();
        var outside = Path.Combine(f.Root, "outside");
        f.ListingOverride = path => path == outside
            ? [new FilesystemItem("folder", f.Folder, true, null, null, null, "Directory")]
            : [];
        await f.Model.NavigateExplorerBrowserDirectoryAsync(outside, CancellationToken.None);
        await f.Model.NavigateExplorerDirectoryAsync(f.Folder, CancellationToken.None);
        await f.Model.NavigateExplorerBackAsync(CancellationToken.None);
        Assert.Equal(outside, f.Model.ExplorerCurrentPath);
        Assert.True(f.Model.CanNavigateExplorerForward);
        await f.Model.NavigateExplorerForwardAsync(CancellationToken.None);
        Assert.Equal(f.Folder, f.Model.ExplorerCurrentPath);
    });

    [Fact]
    public Task DelayedBrowserListingCannotReplaceNewerWorkspaceListing() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new WorkspaceOwnershipSafetyTests.Fixture();
        await f.Initialize();
        var stalePath = Path.Combine(f.Root, "stale");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.ListingAsyncOverride = async (path, token) =>
        {
            if (path == stalePath)
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
                return [new FilesystemItem("stale.txt", Path.Combine(stalePath, "stale.txt"), false, 5, null, null, "Normal")];
            }
            return [new FilesystemItem("current.txt", Path.Combine(path!, "current.txt"), false, 7, null, null, "Normal")];
        };

        var staleRequest = f.Model.NavigateExplorerBrowserDirectoryAsync(stalePath, CancellationToken.None);
        await started.Task;
        await f.Model.NavigateExplorerDirectoryAsync(f.Folder, CancellationToken.None);
        release.TrySetResult();
        await staleRequest;
        Assert.Equal(f.Folder, f.Model.ExplorerCurrentPath);
        Assert.Equal("current.txt", Assert.Single(f.Model.WorkspaceDirectoryItems).Name);
    });

    [Fact]
    public Task DelayedListingCannotPublishAfterWorkspaceOwnerChanges() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new WorkspaceOwnershipSafetyTests.Fixture();
        await f.Initialize();
        var stalePath = Path.Combine(f.Root, "stale-owner");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.ListingAsyncOverride = async (path, _) =>
        {
            if (path == stalePath)
            {
                started.TrySetResult();
                await release.Task;
                return [new FilesystemItem("old-owner.txt", Path.Combine(stalePath, "old-owner.txt"), false, 9, null, null, "Normal")];
            }
            return [];
        };

        var staleRequest = f.Model.NavigateExplorerBrowserDirectoryAsync(stalePath, CancellationToken.None);
        await started.Task;
        await f.Model.LoadWorkspaceFolderAsync(f.Root);
        await f.Model.InitializeExplorerNavigationRootsAsync();
        await f.Model.NavigateExplorerBrowserDirectoryAsync(f.Root, CancellationToken.None);
        release.TrySetResult();
        await staleRequest;
        Assert.Equal(Path.GetFullPath(f.Root), f.Model.ExplorerCurrentPath);
        Assert.DoesNotContain(f.Model.WorkspaceDirectoryItems, item => item.Name == "old-owner.txt");
    });

    [Fact]
    public Task UnixLocationsKeepVerifiedHomeAndStorageWithoutPseudoMounts() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new WorkspaceOwnershipSafetyTests.Fixture(filesystemWindows: false)
        {
            FilesystemLocation = "/home/test-user",
            FilesystemRoots = ["/", "/home/test-user", "/proc", "/sys", "/dev", "/run", "/snap", "/var/lib/snapd/snap", "/mnt/storage"]
        };
        await f.Initialize();

        var locations = f.Model.ExplorerNavigationLocations;
        Assert.Contains(locations, node => node.Path == "/");
        Assert.Contains(locations, node => node.Path == "/home/test-user" && node.DisplayName.Contains("Home", StringComparison.Ordinal));
        Assert.Contains(locations, node => node.Path == "/mnt/storage");
        Assert.DoesNotContain(locations, node => node.Path is "/proc" or "/sys" or "/dev" or "/run" or "/snap" or "/var/lib/snapd/snap");
        Assert.Equal("/", f.Model.SelectedExplorerNavigationLocation?.Path);
        await f.Model.NavigateExplorerBrowserDirectoryAsync("/home/test-user", CancellationToken.None);
        Assert.Equal("/home/test-user", f.Model.SelectedExplorerNavigationLocation?.Path);

        await f.Model.NavigateExplorerBrowserDirectoryAsync("/proc/uptime", CancellationToken.None);
        Assert.Equal("/proc/uptime", f.Model.ExplorerCurrentPath);
        Assert.True(f.Model.IsExplorerListingCurrent);

        await f.Model.LoadWorkspaceFolderAsync(f.Root);
        await f.Model.InitializeExplorerNavigationRootsAsync();
        Assert.NotNull(f.Model.SelectedExplorerNavigationLocation?.Path);
        Assert.StartsWith(f.Model.SelectedExplorerNavigationLocation!.Path!, f.Root, StringComparison.OrdinalIgnoreCase);
    });
}

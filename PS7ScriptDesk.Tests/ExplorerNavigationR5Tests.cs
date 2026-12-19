using System.Reflection;
using System.Text.Json;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.UI.ViewModels;

namespace PS7ScriptDesk.Tests;

[Collection("WpfUi")]
public sealed class ExplorerNavigationR5Tests
{
    [Fact]
    public Task LocalExplorerLocationRestoresIndependentlyOfWorkspaceRoot() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var first = new WorkspaceOwnershipSafetyTests.Fixture();
        var saved = Path.Combine(first.Root, "ExplorerLocation");
        Directory.CreateDirectory(saved);
        await first.Model.LoadWorkspaceFolderAsync(first.Root);
        await first.Model.NavigateExplorerBrowserDirectoryAsync(saved);
        var snapshot = first.Model.CreateApplicationSettingsSnapshot();
        Assert.Equal(saved, snapshot.LastLocalExplorerPath);

        using var restored = new WorkspaceOwnershipSafetyTests.Fixture(initialSettings: snapshot);
        await restored.Model.InitializeExplorerNavigationRootsAsync();
        Assert.Equal(saved, restored.Model.ExplorerCurrentPath);
        Assert.Equal(first.Root, restored.Model.CreateApplicationSettingsSnapshot().LastWorkspaceFolderPath);
    });

    [Fact]
    public Task WorkspaceNavigationRoutesPersistActualSuccessfulLocation() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new WorkspaceOwnershipSafetyTests.Fixture();
        var first = Path.Combine(f.Root, "first");
        var second = Path.Combine(f.Root, "second");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        await f.Model.LoadWorkspaceFolderAsync(f.Root);

        await f.Model.NavigateExplorerDirectoryAsync(first, CancellationToken.None);
        Assert.Equal(first, f.Model.CreateApplicationSettingsSnapshot().LastLocalExplorerPath);
        await f.Model.NavigateExplorerBackAsync(CancellationToken.None);
        Assert.Equal(f.Root, f.Model.CreateApplicationSettingsSnapshot().LastLocalExplorerPath);
        await f.Model.NavigateExplorerForwardAsync(CancellationToken.None);
        Assert.Equal(first, f.Model.CreateApplicationSettingsSnapshot().LastLocalExplorerPath);
        await f.Model.NavigateExplorerUpAsync(CancellationToken.None);
        Assert.Equal(f.Root, f.Model.CreateApplicationSettingsSnapshot().LastLocalExplorerPath);

        // The address box submits through NavigateExplorerDirectoryAsync.
        await f.Model.NavigateExplorerDirectoryAsync(second, CancellationToken.None);
        Assert.Equal(second, f.Model.CreateApplicationSettingsSnapshot().LastLocalExplorerPath);
        Assert.Equal(f.Root, f.Model.CreateApplicationSettingsSnapshot().LastWorkspaceFolderPath);
    });

    [Fact]
    public Task RemoteDisconnectRestoresLocalExplorerAndWorkspaceIndependently() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new WorkspaceOwnershipSafetyTests.Fixture();
        var savedLocalExplorer = Path.Combine(f.Root, "remembered-local-explorer");
        Directory.CreateDirectory(savedLocalExplorer);
        await f.Model.LoadWorkspaceFolderAsync(f.Root);
        await f.Model.NavigateExplorerBrowserDirectoryAsync(savedLocalExplorer);

        var remote = await f.Model.GetRemoteFilesystemAsync(CancellationToken.None);
        await f.Model.SetRemoteWorkspaceAsync(remote.Endpoint, "uid", f.RemoteRoot, CancellationToken.None, remote.Target);
        await f.Model.NavigateExplorerDirectoryAsync(f.Folder, CancellationToken.None);
        Assert.Equal(f.Folder, Assert.Single(f.Model.CreateApplicationSettingsSnapshot().RemoteExplorerLocations).Path);

        typeof(MainWindowViewModel).GetMethod("RestoreLocalWorkspaceAfterRemote", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(f.Model, null);
        for (var attempt = 0; attempt < 100 && f.Model.ExplorerCurrentPath != savedLocalExplorer; attempt++)
            await Task.Delay(10);

        Assert.Equal(savedLocalExplorer, f.Model.ExplorerCurrentPath);
        Assert.Equal(Path.GetFullPath(f.Root), f.Model.WorkspaceFilesystemRoot);
        var settings = f.Model.CreateApplicationSettingsSnapshot();
        Assert.Equal(savedLocalExplorer, settings.LastLocalExplorerPath);
        Assert.Equal(f.Folder, Assert.Single(settings.RemoteExplorerLocations).Path);
        Assert.Equal(f.Root, settings.LastWorkspaceFolderPath);
    });

    [Fact]
    public Task RemoteExplorerLocationPersistsWithAuthenticatedEndpointIdentity() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new WorkspaceOwnershipSafetyTests.Fixture();
        await f.Model.LoadWorkspaceFolderAsync(f.Root);
        await f.Model.NavigateExplorerBrowserDirectoryAsync(f.Root);
        var remote = await f.Model.GetRemoteFilesystemAsync(CancellationToken.None);
        await f.Model.SetRemoteWorkspaceAsync(remote.Endpoint, "uid", f.RemoteRoot, CancellationToken.None, remote.Target);
        await f.Model.NavigateExplorerBrowserDirectoryAsync(f.Folder);

        var settings = f.Model.CreateApplicationSettingsSnapshot();
        var location = Assert.Single(JsonSerializer.Deserialize<ApplicationSettings>(JsonSerializer.Serialize(settings))!.RemoteExplorerLocations);
        Assert.Equal(f.Folder, location.Path);
        Assert.Equal("user|uid", location.Endpoint.SecurityContext);
        Assert.Equal(f.Root, settings.LastLocalExplorerPath);
    });

    [Fact]
    public Task UnavailableSavedRemoteExplorerLocationFallsBackToVerifiedWorkspace() => WpfTestDispatcher.RunAsync(async () =>
    {
        var endpoint = new RemoteDocumentEndpoint(RemoteConnectionMethod.Ssh, "host", 22, null, false,
            "user|uid", RemoteFileSystemKind.Windows);
        using var f = new WorkspaceOwnershipSafetyTests.Fixture(settingsFactory: root =>
        {
            var workspace = Path.Combine(root, "remote");
            var savedExplorer = Path.Combine(root, "missing-location");
            return new ApplicationSettings
            {
                RemoteWorkspace = new RemoteDocumentIdentity(endpoint, workspace),
                RemoteExplorerLocations = [new RemoteDocumentIdentity(endpoint, savedExplorer)]
            };
        });
        var missing = Path.Combine(f.Root, "missing-location");
        f.ListingAsyncOverride = (path, _) => path == missing
            ? Task.FromException<FilesystemItem[]>(new IOException("Synthetic stale saved location."))
            : Task.FromResult(Array.Empty<FilesystemItem>());
        var restore = typeof(MainWindowViewModel).GetMethod("RestoreRemoteContextAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)restore.Invoke(f.Model, null)!;

        Assert.Equal(f.RemoteRoot, f.Model.ExplorerCurrentPath);
        Assert.Equal(f.RemoteRoot, f.Model.WorkspaceFilesystemRoot);
        Assert.Equal(missing, Assert.Single(f.Model.CreateApplicationSettingsSnapshot().RemoteExplorerLocations).Path);
        Assert.True(f.Model.IsExplorerListingCurrent);
        Assert.Contains("saved remote Explorer location is unavailable", f.Model.StatusText, StringComparison.OrdinalIgnoreCase);
    });

    [Fact]
    public Task SavedRemoteExplorerLocationRestoresForMatchingEndpoint() => WpfTestDispatcher.RunAsync(async () =>
    {
        var endpoint = new RemoteDocumentEndpoint(RemoteConnectionMethod.Ssh, "host", 22, null, false,
            "user|uid", RemoteFileSystemKind.Windows);
        using var f = new WorkspaceOwnershipSafetyTests.Fixture(settingsFactory: root =>
        {
            var workspace = Path.Combine(root, "remote");
            var explorer = Path.Combine(workspace, "folder");
            return new ApplicationSettings
            {
                RemoteWorkspace = new RemoteDocumentIdentity(endpoint, workspace),
                RemoteExplorerLocations = [new RemoteDocumentIdentity(endpoint, explorer)]
            };
        });
        var restore = typeof(MainWindowViewModel).GetMethod("RestoreRemoteContextAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)restore.Invoke(f.Model, null)!;

        Assert.Equal(f.Folder, f.Model.ExplorerCurrentPath);
        Assert.Equal(f.RemoteRoot, f.Model.WorkspaceFilesystemRoot);
        Assert.True(f.Model.IsExplorerListingCurrent);
    });

    [Fact]
    public Task RemoteReconnectSkipsAutomaticReadForFileAboveTransferLimit() => WpfTestDispatcher.RunAsync(async () =>
    {
        var endpoint = new RemoteDocumentEndpoint(RemoteConnectionMethod.Ssh, "host", 22, null, false,
            "user|uid", RemoteFileSystemKind.Windows);
        using var f = new WorkspaceOwnershipSafetyTests.Fixture(settingsFactory: root => new ApplicationSettings
        {
            RemoteOpenDocuments = [new RemoteDocumentIdentity(endpoint, Path.Combine(root, "remote", "folder", "script.ps1"))]
        });
        f.Entries[f.FilePath] = new byte[1_048_577];
        var operations = new List<string>();
        f.OnRequest = operations.Add;

        var restore = typeof(MainWindowViewModel).GetMethod("RestoreRemoteContextAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)restore.Invoke(f.Model, null)!;

        Assert.Contains("stat", operations);
        Assert.DoesNotContain("read", operations);
        Assert.DoesNotContain(f.Model.OpenTabs, tab => tab.IsRemoteOwned);
        Assert.Contains("restore limit", f.Model.StatusText, StringComparison.OrdinalIgnoreCase);
    });

    [Fact]
    public Task RemoteReconnectSkipsAutomaticReadForMissingDocument() => WpfTestDispatcher.RunAsync(async () =>
    {
        var endpoint = new RemoteDocumentEndpoint(RemoteConnectionMethod.Ssh, "host", 22, null, false,
            "user|uid", RemoteFileSystemKind.Windows);
        using var f = new WorkspaceOwnershipSafetyTests.Fixture(settingsFactory: root => new ApplicationSettings
        {
            RemoteOpenDocuments = [new RemoteDocumentIdentity(endpoint, Path.Combine(root, "remote", "folder", "deleted.ps1"))]
        });
        var operations = new List<string>();
        f.OnRequest = operations.Add;

        var restore = typeof(MainWindowViewModel).GetMethod("RestoreRemoteContextAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)restore.Invoke(f.Model, null)!;

        Assert.Contains("stat", operations);
        Assert.DoesNotContain("read", operations);
        Assert.DoesNotContain(f.Model.OpenTabs, tab => tab.IsRemoteOwned);
        Assert.Contains("no longer available", f.Model.StatusText, StringComparison.OrdinalIgnoreCase);
    });
}

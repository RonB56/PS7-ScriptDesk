using System.Security.Cryptography;
using System.Text;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.Infrastructure.Services;
using PS7ScriptDesk.UI.ViewModels;

namespace PS7ScriptDesk.Tests;

[Collection("WpfUi")]
public sealed class WorkspaceOwnershipSafetyTests
{
    internal sealed class Fixture : IDisposable
    {
        public readonly string Root = Path.Combine(
            Environment.GetEnvironmentVariable("PS7SD_FILESYSTEM_TEST_ROOT") ?? Path.GetTempPath(),
            "ownership-" + Guid.NewGuid().ToString("N"));
        public bool FilesystemWindows { get; }
        public string[]? FilesystemRoots { get; set; }
        public string? FilesystemLocation { get; set; }
        public readonly RecordingLiveConsoleService Console = new();
        public readonly PsesExecutionTargetInfo Target = new(Guid.NewGuid(), 1, true, "host", "host", "user", 22,
            ConnectionMethod: RemoteConnectionMethod.Ssh, ConnectionHost: "host", ConnectionPort: 22);
        public readonly List<string> Mutations = [];
        public readonly Dictionary<string, byte[]?> Entries = new(StringComparer.OrdinalIgnoreCase);
        public Action<string>? OnRequest;
        public Func<string?, FilesystemItem[]>? ListingOverride;
        public Func<string?, CancellationToken, Task<FilesystemItem[]>>? ListingAsyncOverride;
        public readonly MainWindowViewModel Model;
        public string RemoteRoot => FilesystemWindows ? Path.Combine(Root, "remote") : "/workspace";
        public string FilePath => RemotePath(RemoteRoot, "folder", "script.ps1");
        public string SecondFilePath => RemotePath(RemoteRoot, "folder", "module.psm1");
        public string ThirdFilePath => RemotePath(RemoteRoot, "folder", "notes.txt");
        public string Folder => RemotePath(RemoteRoot, "folder");
        private string RemotePath(params string[] parts) => FilesystemWindows
            ? Path.Combine(parts)
            : string.Join('/', parts.Select(part => part.Trim('/'))).Insert(0, "/");
        public Fixture(IEditorExecutionCoordinator? coordinator = null, bool filesystemWindows = true, ApplicationSettings? initialSettings = null,
            Func<string, ApplicationSettings>? settingsFactory = null)
        {
            FilesystemWindows = filesystemWindows;
            Directory.CreateDirectory(Root);
            Entries[RemoteRoot] = null;
            Entries[Folder] = null;
            Entries[FilePath] = Encoding.UTF8.GetBytes("original\r\n");
            Entries[SecondFilePath] = Encoding.UTF8.GetBytes("module\r\n");
            Entries[ThirdFilePath] = Encoding.UTF8.GetBytes("notes\r\n");
            Console.PrimeSession(1);
            Console.SetExecutionTarget(Target);
            Console.FilesystemHandler = async (target, request, token) =>
            {
                token.ThrowIfCancellationRequested();
                Assert.Equal(Target, target);
                OnRequest?.Invoke(request.Operation);
                var path = request.Path;
                if (request.Operation is "move" or "copy" or "delete" or "save" or "newFile" or "newFolder")
                    Mutations.Add(request.Operation);
                if (request.Operation == "move")
                    foreach (var key in Entries.Keys.Where(k => k == path || k.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)).ToArray())
                    {
                        var value = Entries[key];
                        Entries.Remove(key);
                        Entries[request.Destination + key[path!.Length..]] = value;
                    }
                if (request.Operation == "copy" && path is not null && request.Destination is not null && Entries.TryGetValue(path, out var copyBytes))
                    Entries[request.Destination] = copyBytes?.ToArray();
                if (request.Operation == "save") Entries[path!] = Convert.FromBase64String(request.Data!);
                if (request.Operation == "newFolder") Entries[path!] = null;
                if (request.Operation == "newFile") Entries[path!] = [];
                var exists = path is not null && Entries.TryGetValue(path, out _);
                var bytes = exists ? Entries[path!] : null;
                var item = exists ? new FilesystemItem(Path.GetFileName(path!), path!, bytes is null,
                    bytes?.Length, null, "modified", "Normal") : null;
                var hash = bytes is null ? null : Convert.ToHexString(SHA256.HashData(bytes));
                var items = request.Operation == "list"
                    ? ListingAsyncOverride is { } asyncListing
                        ? await asyncListing(path, token)
                        : ListingOverride?.Invoke(path) ?? []
                    : [];
                string[] roots = request.Operation == "capabilities" ? FilesystemRoots ?? [RemoteRoot] : [];
                return new FilesystemResult("uid", FilesystemWindows, FilesystemLocation ?? RemoteRoot, roots, path, null, items,
                    item, request.Operation == "read" && bytes is not null ? Convert.ToBase64String(bytes) : null, hash);
            };
            Model = new(new FakeWorkspaceService(), new FakeRuntimeService(), new FileDocumentService(),
                new WorkspaceFolderService(), new FakeUserPromptService(), Console, new FakeExeExportService(),
                startupRuntimeInfo: new PowerShellRuntimeInfo("PowerShell", "Core", "7.7.1", new Version(7, 7, 1), "x64",
                    @"C:\Program Files\PowerShell\7\pwsh.exe", "Test", true, false, true, true),
                initialSettings: initialSettings ?? settingsFactory?.Invoke(Root), executionCoordinator: coordinator);
        }
        public async Task Initialize()
        {
            await Model.LoadWorkspaceFolderAsync(Root);
            var context = await Model.GetRemoteFilesystemAsync(CancellationToken.None);
            await Model.SetRemoteWorkspaceAsync(context.Endpoint, "uid", RemoteRoot, CancellationToken.None);
        }
        public void Dispose()
        {
            Model.Dispose();
            if (Path.GetFileName(Root).StartsWith("ownership-", StringComparison.Ordinal) && Directory.Exists(Root))
                Directory.Delete(Root, true);
        }
    }

    private sealed class RecordingCoordinator : IEditorExecutionCoordinator
    {
        public Action? OnRoute;
        public int Routes;
        public int Executions;
        public ActiveEditorExecutionSnapshot? ActiveExecution => null;
        public event Action<EditorExecutionEvent>? EventPublished { add { } remove { } }
        public event Action? ActiveExecutionChanged { add { } remove { } }
        public ExecutionRoutingDecision Route(EditorExecutionRequest request)
        {
            Routes++;
            OnRoute?.Invoke();
            return new(request.RequestId, "test", new(false, false, false, false, false, false, false, false, false, false), true, null);
        }
        public Task<EditorExecutionResult> ExecuteAsync(EditorExecutionRequest request, CancellationToken cancellationToken = default)
        {
            Executions++;
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(new EditorExecutionResult(request.RequestId, request.SessionGeneration,
                EditorExecutionStatus.Completed, [], null, null, null, now, now));
        }
        public void Dispose() { }
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("move")]
    public Task DisconnectAfterStatCannotMutateLocalOrRemote(string operation) => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        await f.Initialize();
        Directory.CreateDirectory(Path.GetDirectoryName(f.FilePath)!);
        File.WriteAllText(f.FilePath, "local sentinel");
        f.OnRequest = op => { if (op == "stat") f.Console.SetExecutionTarget(PsesExecutionTargetInfo.Local); };
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Model.MutateWorkspaceItemAsync(
            operation, f.FilePath, operation == "move" ? f.FilePath + ".moved" : null, CancellationToken.None));
        Assert.Empty(f.Mutations);
        Assert.Equal("local sentinel", File.ReadAllText(f.FilePath));
        Assert.False(File.Exists(f.FilePath + ".moved"));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WorkspaceSwitchDuringClipboardStatDoesNotPublish(bool cut) => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        await f.Initialize();
        f.OnRequest = op => { if (op == "stat") f.Console.SetExecutionTarget(PsesExecutionTargetInfo.Local); };
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Model.SetWorkspaceClipboardAsync(f.FilePath, cut, CancellationToken.None));
        Assert.False(f.Model.CanPasteWorkspaceItem);
        Assert.Empty(f.Mutations);
    });

    [Fact]
    public Task ChangedTargetBeforePasteCannotMutate() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        await f.Initialize();
        await f.Model.SetWorkspaceClipboardAsync(f.FilePath, true, CancellationToken.None);
        f.Console.SetExecutionTarget(f.Target with { RunspaceInstanceId = Guid.NewGuid(), Generation = 2, ConnectionHost = "other" });
        Assert.False(f.Model.CanPasteWorkspaceItem);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Model.PasteWorkspaceItemAsync(f.RemoteRoot, CancellationToken.None));
        Assert.Empty(f.Mutations);
    });

    [Fact]
    public Task MultiItemClipboardSurvivesSameOwnerNavigationAndRevalidatesEverySource() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        await f.Initialize();
        var first = f.Model.CaptureWorkspaceOperation(f.FilePath);
        var second = f.Model.CaptureWorkspaceOperation(f.SecondFilePath);
        await f.Model.SetWorkspaceClipboardAsync([first, second], false, CancellationToken.None);
        var remote = await f.Model.GetRemoteFilesystemAsync(CancellationToken.None);
        await f.Model.SetRemoteWorkspaceAsync(remote.Endpoint, "uid", f.Folder, CancellationToken.None, remote.Target);
        Assert.True(f.Model.CanPasteWorkspaceItem);
        await f.Model.PasteWorkspaceItemAsync(f.RemoteRoot, CancellationToken.None);
        Assert.Contains("copy", f.Mutations);
        Assert.Contains(Path.Combine(f.RemoteRoot, "script.ps1"), f.Entries.Keys);
        Assert.Contains(Path.Combine(f.RemoteRoot, "module.psm1"), f.Entries.Keys);
        Assert.True(f.Model.CanPasteWorkspaceItem);
    });

    [Fact]
    public Task MultiItemClipboardRejectsChangedMemberBeforeAnyMutation() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        await f.Initialize();
        var first = f.Model.CaptureWorkspaceOperation(f.FilePath);
        var second = f.Model.CaptureWorkspaceOperation(f.SecondFilePath);
        await f.Model.SetWorkspaceClipboardAsync([first, second], false, CancellationToken.None);
        f.Entries[f.SecondFilePath] = Encoding.UTF8.GetBytes("replacement");
        await Assert.ThrowsAsync<IOException>(() => f.Model.PasteWorkspaceItemAsync(f.RemoteRoot, CancellationToken.None));
        Assert.Empty(f.Mutations);
    });

    [Fact]
    public Task PastePreservesOriginalSourceSnapshotAtMutationAdmission() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        await f.Initialize();
        await f.Model.SetWorkspaceClipboardAsync(f.FilePath, true, CancellationToken.None);
        var statCount = 0;
        f.OnRequest = operation =>
        {
            if (operation == "stat" && ++statCount == 3)
                f.Entries[f.FilePath] = Encoding.UTF8.GetBytes("changed after clipboard capture");
        };

        await Assert.ThrowsAsync<IOException>(() => f.Model.PasteWorkspaceItemAsync(f.RemoteRoot, CancellationToken.None));
        Assert.Empty(f.Mutations);
        Assert.True(f.Model.CanPasteWorkspaceItem);
    });

    [Fact]
    public Task PasteRejectsDestinationCollisionBeforeStartingBatch() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        await f.Initialize();
        await f.Model.SetWorkspaceClipboardAsync(f.FilePath, false, CancellationToken.None);
        var collision = Path.Combine(f.RemoteRoot, "script.ps1");
        f.Entries[collision] = Encoding.UTF8.GetBytes("existing");
        await Assert.ThrowsAsync<IOException>(() => f.Model.PasteWorkspaceItemAsync(f.RemoteRoot, CancellationToken.None));
        Assert.Empty(f.Mutations);
        Assert.Equal("existing", Encoding.UTF8.GetString(f.Entries[collision]!));
    });

    [Fact]
    public Task PartialCutRetainsOnlyUnmovedItemsForSafeResume() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        await f.Initialize();
        var contexts = new[]
        {
            f.Model.CaptureWorkspaceOperation(f.FilePath),
            f.Model.CaptureWorkspaceOperation(f.SecondFilePath),
            f.Model.CaptureWorkspaceOperation(f.ThirdFilePath)
        };
        await f.Model.SetWorkspaceClipboardAsync(contexts, true, CancellationToken.None);
        var moves = 0;
        f.OnRequest = operation =>
        {
            if (operation == "move" && ++moves == 3) throw new IOException("controlled stop");
        };
        var failure = await Assert.ThrowsAsync<IOException>(() => f.Model.PasteWorkspaceItemAsync(f.RemoteRoot, CancellationToken.None));
        Assert.Contains("2 of 3", failure.Message);
        Assert.True(f.Model.CanPasteWorkspaceItem);
        Assert.Contains(Path.Combine(f.RemoteRoot, "script.ps1"), f.Entries.Keys);
        Assert.Contains(Path.Combine(f.RemoteRoot, "module.psm1"), f.Entries.Keys);
        f.OnRequest = null;
        await f.Model.PasteWorkspaceItemAsync(f.RemoteRoot, CancellationToken.None);
        Assert.Contains(Path.Combine(f.RemoteRoot, "module.psm1"), f.Entries.Keys);
        Assert.Contains(Path.Combine(f.RemoteRoot, "notes.txt"), f.Entries.Keys);
        Assert.False(f.Model.CanPasteWorkspaceItem);
    });

    [Fact]
    public Task LocalMultiItemCutClipboardAcceptsNullableEndpoints() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        var source = Path.Combine(f.Root, "source");
        Directory.CreateDirectory(source);
        var firstPath = Path.Combine(source, "one.ps1");
        var secondPath = Path.Combine(source, "two.ps1");
        await File.WriteAllTextAsync(firstPath, "one");
        await File.WriteAllTextAsync(secondPath, "two");
        await f.Model.LoadWorkspaceFolderAsync(f.Root);

        var contexts = new[]
        {
            f.Model.CaptureWorkspaceOperation(firstPath),
            f.Model.CaptureWorkspaceOperation(secondPath)
        };
        await f.Model.SetWorkspaceClipboardAsync(contexts, true, CancellationToken.None);
        Assert.True(f.Model.CanPasteWorkspaceItem);
        await f.Model.PasteWorkspaceItemAsync(f.Model.CaptureWorkspaceOperation(f.Root), CancellationToken.None);

        Assert.False(File.Exists(firstPath));
        Assert.False(File.Exists(secondPath));
        Assert.True(File.Exists(Path.Combine(f.Root, "one.ps1")));
        Assert.True(File.Exists(Path.Combine(f.Root, "two.ps1")));
        Assert.False(f.Model.CanPasteWorkspaceItem);
    });

    [Fact]
    public Task ConfirmedMissingRemoteWorkspaceClearsRowsAndDisablesFileActions() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        await f.Initialize();
        f.OnRequest = operation =>
        {
            if (operation != "list") return;
            var missing = new IOException("The directory is missing.");
            missing.Data["FilesystemErrorKind"] = "DirectoryNotFoundException";
            throw missing;
        };
        await Assert.ThrowsAsync<IOException>(() => f.Model.RefreshRemoteWorkspaceAsync(CancellationToken.None));
        Assert.False(f.Model.IsWorkspaceListingCurrent);
        Assert.Empty(f.Model.WorkspaceItems);
        Assert.False(f.Model.IsWorkspaceMutationEnabled);
    });

    [Fact]
    public Task RemoteListingAccessFailureRetainsRowsAsNonActionableStaleData() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        await f.Initialize();
        f.OnRequest = operation =>
        {
            if (operation != "list") return;
            var denied = new IOException("Access denied.");
            denied.Data["FilesystemErrorKind"] = "UnauthorizedAccessException";
            throw denied;
        };
        await Assert.ThrowsAsync<IOException>(() => f.Model.RefreshRemoteWorkspaceAsync(CancellationToken.None));
        Assert.False(f.Model.IsWorkspaceListingCurrent);
        Assert.False(f.Model.IsWorkspaceMutationEnabled);
        Assert.Contains("stale", f.Model.WorkspaceListingStatusText, StringComparison.OrdinalIgnoreCase);
    });

    [Fact]
    public Task ExplorerNavigationMaintainsBackForwardAndUpWithinWorkspace() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        await f.Initialize();
        await f.Model.NavigateExplorerDirectoryAsync(f.Folder, CancellationToken.None);
        Assert.Equal(f.Folder, f.Model.ExplorerCurrentPath);
        Assert.True(f.Model.CanNavigateExplorerBack);
        Assert.True(f.Model.CanNavigateExplorerUp);
        await f.Model.NavigateExplorerBackAsync(CancellationToken.None);
        Assert.Equal(f.RemoteRoot, f.Model.ExplorerCurrentPath);
        Assert.True(f.Model.CanNavigateExplorerForward);
        await f.Model.NavigateExplorerForwardAsync(CancellationToken.None);
        Assert.Equal(f.Folder, f.Model.ExplorerCurrentPath);
        Assert.True(f.Model.IsExplorerListingCurrent);
    });

    [Fact]
    public Task ExplorerCanBrowseVerifiedRemotePathsWithoutChangingWorkspaceOrClipboardOwner() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        f.ListingOverride = path => path == f.RemoteRoot
            ? [new FilesystemItem("folder", f.Folder, true, null, null, null, "Directory")]
            : [];
        await f.Initialize();
        Assert.Contains(f.Model.RemoteWorkspaceHost!, f.Model.ExplorerComputerIdentityText, StringComparison.Ordinal);
        Assert.Contains(":22", f.Model.ExplorerComputerIdentityText, StringComparison.Ordinal);
        Assert.Equal("This PC", f.Model.ExplorerNavigationRoots.Single().DisplayName);
        var remoteDrive = Assert.Single(f.Model.ExplorerNavigationLocations);
        Assert.Equal(f.RemoteRoot, remoteDrive.Path);
        await f.Model.LoadExplorerNavigationChildrenAsync(remoteDrive);
        Assert.Equal(f.Folder, Assert.Single(remoteDrive.Children).Path);
        await f.Model.SetWorkspaceClipboardAsync(f.FilePath, cut: false, CancellationToken.None);
        var selectedTabBeforeOutsideOpen = f.Model.SelectedTab;
        Assert.True(f.Model.CanPasteWorkspaceItem);

        var outside = Path.Combine(f.Root, "outside");
        var childNames = new[] { "zeta", "Alpha", "beta" };
        f.ListingOverride = path => path == f.RemoteRoot
            ? [new FilesystemItem("folder", f.Folder, true, null, null, null, "Directory")]
            : path == outside
                ? childNames.Select(name => new FilesystemItem(name, Path.Combine(outside, name), true, null, null, null, "Directory")).ToArray()
                : [];
        var node = new ExplorerNavigationNode("outside", outside, true);
        await f.Model.LoadExplorerNavigationChildrenAsync(node);
        Assert.Equal(new[] { "Alpha", "beta", "zeta" }, node.Children.Select(child => child.DisplayName));

        await f.Model.NavigateExplorerBrowserDirectoryAsync(outside, CancellationToken.None);
        Assert.Equal(outside, f.Model.ExplorerCurrentPath);
        Assert.Equal(f.RemoteRoot, f.Model.WorkspaceFilesystemRoot);
        Assert.False(f.Model.IsExplorerBrowsePathWithinWorkspace);
        Assert.True(f.Model.CanPasteWorkspaceItem);
        Assert.False(f.Model.CanExplorerCopyCut);
        Assert.False(f.Model.CanExplorerRenameProperties);
        Assert.False(f.Model.CanExplorerDelete);
        Assert.False(f.Model.CanExplorerPaste);
        Assert.Empty(f.Mutations);

        var outsideScript = Path.Combine(outside, "external.ps1");
        f.Entries[outsideScript] = Encoding.UTF8.GetBytes("Write-Output 'external'\r\n");
        await f.Model.OpenExplorerBrowserFileAsync(outsideScript, CancellationToken.None);
        Assert.NotSame(selectedTabBeforeOutsideOpen, f.Model.SelectedTab);
        Assert.Equal(outsideScript, f.Model.SelectedTab?.RemoteDocument?.Path);
        Assert.True(f.Model.SelectedTab?.IsRemoteOwned);
        Assert.Equal(f.RemoteRoot, f.Model.WorkspaceFilesystemRoot);
        Assert.True(f.Model.CanPasteWorkspaceItem);

        await f.Model.NavigateExplorerBrowserDirectoryAsync(f.Folder, CancellationToken.None);
        Assert.True(f.Model.IsExplorerBrowsePathWithinWorkspace);
        Assert.True(f.Model.CanExplorerPaste);
        Assert.True(f.Model.CanPasteWorkspaceItem);
        Assert.Equal(f.RemoteRoot, f.Model.WorkspaceFilesystemRoot);
    });

    [Fact]
    public Task ExplorerDiscoversAvailableLocalDrivesAndSwitchesWithoutRebasingWorkspace() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        await f.Model.LoadWorkspaceFolderAsync(f.Root);
        await f.Model.InitializeExplorerNavigationRootsAsync();

        var locations = f.Model.ExplorerNavigationLocations;
        Assert.NotEmpty(locations);
        Assert.All(locations, location => Assert.True(location.IsDirectory));
        var drive = locations.FirstOrDefault(location => location.Path is { } path && Directory.Exists(path));
        Assert.NotNull(drive);

        await f.Model.NavigateExplorerBrowserDirectoryAsync(drive!.Path!, CancellationToken.None);
        Assert.Equal(Path.GetFullPath(drive.Path!), f.Model.ExplorerCurrentPath);
        Assert.Equal(f.Root, f.Model.WorkspaceFilesystemRoot);
        Assert.True(f.Model.IsExplorerListingCurrent);
        Assert.Equal(drive.DisplayName, f.Model.ExplorerNavigationLocations.First(location => location.Path == drive.Path).DisplayName);
        Assert.Equal(drive.Path, f.Model.SelectedExplorerNavigationLocation?.Path);

        var sizedFile = Path.Combine(f.Root, "sized.bin");
        await File.WriteAllBytesAsync(sizedFile, [1, 2, 3, 4, 5]);
        await f.Model.NavigateExplorerBrowserDirectoryAsync(f.Root, CancellationToken.None);
        Assert.Equal(5, Assert.Single(f.Model.WorkspaceDirectoryItems, item => item.Name == "sized.bin").Length);
    });

    [Fact]
    public Task ExplorerConfirmedMissingNavigationClearsStaleRowsAndSelection() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        await f.Initialize();
        f.Model.SelectedExplorerItems = [new FilesystemItem("script.ps1", f.FilePath, false, 12, null, "modified", "Normal")];
        f.OnRequest = operation =>
        {
            if (operation != "list") return;
            var missing = new IOException("The directory is missing.");
            missing.Data["FilesystemErrorKind"] = "DirectoryNotFoundException";
            throw missing;
        };
        await Assert.ThrowsAsync<IOException>(() => f.Model.NavigateExplorerDirectoryAsync(f.Folder, CancellationToken.None));
        Assert.False(f.Model.IsExplorerListingCurrent);
        Assert.Empty(f.Model.WorkspaceDirectoryItems);
        Assert.Empty(f.Model.SelectedExplorerItems);
    });

    [Fact]
    public Task TargetChangeWhileConfirmationIsOpenRejectsCapturedOperation() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        await f.Initialize();
        var operation = f.Model.CaptureWorkspaceOperation(f.Folder);
        f.Console.SetExecutionTarget(PsesExecutionTargetInfo.Local);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Model.MutateWorkspaceItemAsync("delete", operation, CancellationToken.None));
        Assert.Empty(f.Mutations);
    });

    [Fact]
    public Task DirtyProtectionIsRecheckedAfterStat() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        await f.Initialize();
        var context = await f.Model.GetRemoteFilesystemAsync(CancellationToken.None);
        await f.Model.OpenRemoteFileAsync(context.Endpoint, "uid", f.FilePath, CancellationToken.None);
        var tab = Assert.IsType<EditorTabViewModel>(f.Model.SelectedTab);
        f.OnRequest = op => { if (op == "stat") tab.Content = "edited"; };
        await Assert.ThrowsAsync<IOException>(() => f.Model.MutateWorkspaceItemAsync("delete", f.Folder, null, CancellationToken.None));
        Assert.True(tab.IsDirty);
        Assert.Empty(f.Mutations);
    });

    [Fact]
    public Task OpenLocalFolderSwitchesOwnership() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        await f.Initialize();
        var operation = f.Model.CaptureWorkspaceOperation(f.Folder);
        await f.Model.LoadWorkspaceFolderAsync(f.Root);
        Assert.False(f.Model.HasRemoteWorkspace);
        Assert.Null(f.Model.CaptureWorkspaceOperation(f.Root).Endpoint);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Model.MutateWorkspaceItemAsync("delete", operation, CancellationToken.None));
        Assert.Empty(f.Mutations);
    });

    [Fact]
    public Task RemoteNestedDirectoryMovePreservesDirtyIdentity() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        await f.Initialize();
        var context = await f.Model.GetRemoteFilesystemAsync(CancellationToken.None);
        await f.Model.OpenRemoteFileAsync(context.Endpoint, "uid", f.FilePath, CancellationToken.None);
        var tab = Assert.IsType<EditorTabViewModel>(f.Model.SelectedTab);
        tab.Content = "dirty";
        var parent = f.Model.WorkspaceParentPath(f.Folder);
        var operation = f.Model.CaptureWorkspaceOperation(f.Folder);
        var destination = f.Model.WorkspaceChildPath(operation, parent, "renamed");
        await f.Model.MutateWorkspaceItemAsync("move", operation with { Destination = destination }, CancellationToken.None);
        Assert.Equal(Path.Combine(destination, "script.ps1"), tab.RemoteDocument?.Path);
        Assert.True(tab.IsDirty);
        Assert.Equal("dirty", tab.Content);
        var fileOperation = f.Model.CaptureWorkspaceOperation(tab.RemoteDocument!.Path!);
        var renamedFile = f.Model.WorkspaceChildPath(fileOperation, destination, "renamed.ps1");
        await f.Model.MutateWorkspaceItemAsync("move", fileOperation with { Destination = renamedFile }, CancellationToken.None);
        Assert.Equal(renamedFile, tab.RemoteDocument.Path);
        Assert.True(tab.IsDirty);
        Assert.Equal(["move", "move"], f.Mutations);
    });

    [Fact]
    public Task LocalNestedDirectoryAndFileRenamePreserveDirtyIdentity() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        await f.Model.LoadWorkspaceFolderAsync(f.Root);
        var folder = Path.Combine(f.Root, "outer", "inner");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "script.ps1");
        File.WriteAllText(file, "original");
        f.Model.OpenFileFromPath(file);
        var tab = Assert.IsType<EditorTabViewModel>(f.Model.SelectedTab);
        tab.Content = "dirty";
        var context = f.Model.CaptureWorkspaceOperation(folder);
        var dest = f.Model.WorkspaceChildPath(context, f.Model.WorkspaceParentPath(folder), "renamed");
        await f.Model.MutateWorkspaceItemAsync("move", context with { Destination = dest }, CancellationToken.None);
        Assert.Equal(Path.Combine(dest, "script.ps1"), tab.FilePath);
        var fileContext = f.Model.CaptureWorkspaceOperation(tab.FilePath!);
        var renamed = f.Model.WorkspaceChildPath(fileContext, dest, "renamed.ps1");
        await f.Model.MutateWorkspaceItemAsync("move", fileContext with { Destination = renamed }, CancellationToken.None);
        Assert.Equal(renamed, tab.FilePath);
        Assert.True(tab.IsDirty);
        Assert.Equal("dirty", tab.Content);
        Assert.True(File.Exists(renamed));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RemoteSelectionRejectsDisconnectedOrDifferentEndpoint(bool otherEndpoint) => WpfTestDispatcher.RunAsync(async () =>
    {
        var coordinator = new RecordingCoordinator();
        using var f = new Fixture(coordinator);
        await f.Initialize();
        var context = await f.Model.GetRemoteFilesystemAsync(CancellationToken.None);
        await f.Model.OpenRemoteFileAsync(context.Endpoint, "uid", f.FilePath, CancellationToken.None);
        f.Console.SetExecutionTarget(otherEndpoint
            ? f.Target with { RunspaceInstanceId = Guid.NewGuid(), Generation = 2, ConnectionHost = "other" }
            : PsesExecutionTargetInfo.Local);
        f.Console.RaisePromptReady(1, @"C:\");
        await f.Model.RunSelectionAsync("Get-Location");
        Assert.Equal(0, coordinator.Routes);
        Assert.Equal(0, coordinator.Executions);
    });

    [Fact]
    public Task RemoteRunFileRejectsTargetChangedAtCoordinatorAdmission() => WpfTestDispatcher.RunAsync(async () =>
    {
        var coordinator = new RecordingCoordinator();
        using var f = new Fixture(coordinator);
        await f.Initialize();
        var context = await f.Model.GetRemoteFilesystemAsync(CancellationToken.None);
        await f.Model.OpenRemoteFileAsync(context.Endpoint, "uid", f.FilePath, CancellationToken.None);
        f.Console.RaisePromptReady(1, @"C:\");
        coordinator.OnRoute = () => f.Console.SetExecutionTarget(PsesExecutionTargetInfo.Local);
        Assert.True(f.Model.IsRunAvailable);
        var method = typeof(MainWindowViewModel).GetMethod("OnRunAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await (Task)method.Invoke(f.Model, null)!;
        Assert.Equal(1, coordinator.Routes);
        Assert.Equal(0, coordinator.Executions);
    });

    [Fact]
    public Task SelectionFromAnotherDocumentRevisionIsRejected() => WpfTestDispatcher.RunAsync(async () =>
    {
        var coordinator = new RecordingCoordinator();
        using var f = new Fixture(coordinator);
        await f.Initialize();
        var context = await f.Model.GetRemoteFilesystemAsync(CancellationToken.None);
        await f.Model.OpenRemoteFileAsync(context.Endpoint, "uid", f.FilePath, CancellationToken.None);
        var tab = Assert.IsType<EditorTabViewModel>(f.Model.SelectedTab);
        f.Console.RaisePromptReady(1, @"C:\");
        Assert.True(f.Model.IsRunAvailable);
        await f.Model.RunSelectionAsync("Get-Location", new EditorExecutionSourceInfo(Guid.NewGuid(), tab.DocumentRevision, 0, 12));
        Assert.Equal(0, coordinator.Routes);
    });

    [Fact]
    public Task RemoteSaveAsPreservesUnicodeEncodingAndNewlines() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        await f.Initialize();
        var encoding = new UnicodeEncoding(false, true, true);
        const string content = "first\r\nsecond\n";
        f.Entries[f.FilePath] = encoding.GetPreamble().Concat(encoding.GetBytes(content)).ToArray();
        var context = await f.Model.GetRemoteFilesystemAsync(CancellationToken.None);
        await f.Model.OpenRemoteFileAsync(context.Endpoint, "uid", f.FilePath, CancellationToken.None);
        var tab = Assert.IsType<EditorTabViewModel>(f.Model.SelectedTab);
        tab.Content = content + "third\r\n";
        var destination = Path.Combine(f.RemoteRoot, "saved.ps1");
        Assert.True(await f.Model.SaveRemoteDocumentAsync(tab, destination, true, CancellationToken.None));
        Assert.Equal(encoding.GetPreamble().Concat(encoding.GetBytes(tab.Content)), f.Entries[destination]);
        Assert.Equal(destination, tab.RemoteDocument?.Path);
        Assert.False(tab.IsDirty);
    });

    [Fact]
    public Task LocalSelectionCanIntentionallyRunInActiveRemoteSession() => WpfTestDispatcher.RunAsync(async () =>
    {
        var coordinator = new RecordingCoordinator();
        using var f = new Fixture(coordinator);
        await f.Initialize();
        var local = Path.Combine(f.Root, "local.ps1");
        File.WriteAllText(local, "Get-Location");
        f.Model.OpenFileFromPath(local);
        f.Console.RaisePromptReady(1, @"C:\");
        Assert.True(f.Model.IsRunAvailable);
        await f.Model.RunSelectionAsync("Get-Location");
        Assert.Equal(1, coordinator.Executions);
    });

    [Fact]
    public Task RemoteSaveDoesNotAcknowledgeLaterRevision() => WpfTestDispatcher.RunAsync(async () =>
    {
        using var f = new Fixture();
        await f.Initialize();
        var context = await f.Model.GetRemoteFilesystemAsync(CancellationToken.None);
        await f.Model.OpenRemoteFileAsync(context.Endpoint, "uid", f.FilePath, CancellationToken.None);
        var tab = Assert.IsType<EditorTabViewModel>(f.Model.SelectedTab);
        tab.Content = "saved snapshot\r\n";
        f.OnRequest = op => { if (op == "save") tab.Content = "newer edit"; };
        Assert.False(await f.Model.SaveRemoteDocumentAsync(tab, f.FilePath, true, CancellationToken.None));
        Assert.True(tab.IsDirty);
        Assert.Equal("newer edit", tab.Content);
        Assert.Equal("saved snapshot\r\n", Encoding.UTF8.GetString(f.Entries[f.FilePath]!));
        Assert.Equal(["save"], f.Mutations);
    });
}

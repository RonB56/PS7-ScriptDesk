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
    private sealed class Fixture : IDisposable
    {
        public readonly string Root = Path.Combine(
            Environment.GetEnvironmentVariable("PS7SD_FILESYSTEM_TEST_ROOT") ?? Path.GetTempPath(),
            "ownership-" + Guid.NewGuid().ToString("N"));
        public readonly RecordingLiveConsoleService Console = new();
        public readonly PsesExecutionTargetInfo Target = new(Guid.NewGuid(), 1, true, "host", "host", "user", 22,
            ConnectionMethod: RemoteConnectionMethod.Ssh, ConnectionHost: "host", ConnectionPort: 22);
        public readonly List<string> Mutations = [];
        public readonly Dictionary<string, byte[]?> Entries = new(StringComparer.OrdinalIgnoreCase);
        public Action<string>? OnRequest;
        public readonly MainWindowViewModel Model;
        public string RemoteRoot => Path.Combine(Root, "remote");
        public string FilePath => Path.Combine(RemoteRoot, "folder", "script.ps1");
        public string Folder => Path.Combine(RemoteRoot, "folder");
        public Fixture(IEditorExecutionCoordinator? coordinator = null)
        {
            Directory.CreateDirectory(Root);
            Entries[RemoteRoot] = null;
            Entries[Folder] = null;
            Entries[FilePath] = Encoding.UTF8.GetBytes("original\r\n");
            Console.PrimeSession(1);
            Console.SetExecutionTarget(Target);
            Console.FilesystemHandler = (target, request, token) =>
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
                if (request.Operation == "save") Entries[path!] = Convert.FromBase64String(request.Data!);
                var exists = path is not null && Entries.TryGetValue(path, out _);
                var bytes = exists ? Entries[path!] : null;
                var item = exists ? new FilesystemItem(Path.GetFileName(path!), path!, bytes is null,
                    bytes?.Length, null, "modified", "Normal") : null;
                var hash = bytes is null ? null : Convert.ToHexString(SHA256.HashData(bytes));
                return Task.FromResult(new FilesystemResult("uid", true, RemoteRoot, [], path, null, [],
                    item, request.Operation == "read" && bytes is not null ? Convert.ToBase64String(bytes) : null, hash));
            };
            Model = new(new FakeWorkspaceService(), new FakeRuntimeService(), new FileDocumentService(),
                new WorkspaceFolderService(), new FakeUserPromptService(), Console, new FakeExeExportService(),
                startupRuntimeInfo: new PowerShellRuntimeInfo("PowerShell", "Core", "7.7.1", new Version(7, 7, 1), "x64",
                    @"C:\Program Files\PowerShell\7\pwsh.exe", "Test", true, false, true, true), executionCoordinator: coordinator);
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

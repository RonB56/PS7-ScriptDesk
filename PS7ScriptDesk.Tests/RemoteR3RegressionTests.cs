using System.Text;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.Infrastructure.Services;
using PS7ScriptDesk.Shell.Dialogs;
using PS7ScriptDesk.UI.ViewModels;

namespace PS7ScriptDesk.Tests;

[Collection("WpfUi")]
public sealed class RemoteR3RegressionTests
{
    [Fact]
    public Task RemoteBrowserMutationKeepsCapturedTargetAndProtectedRootWithoutUsingExplorerWorkspace() => WpfTestDispatcher.RunAsync(async () =>
    {
        var target = new PsesExecutionTargetInfo(Guid.NewGuid(), 1, true, "host", "host", "user", 22,
            ConnectionMethod: RemoteConnectionMethod.Ssh, ConnectionHost: "host", ConnectionPort: 22);
        var console = new RecordingLiveConsoleService();
        console.PrimeSession(1);
        console.SetExecutionTarget(target);
        var requests = new List<FilesystemRequest>();
        console.FilesystemHandler = (_, request, _) =>
        {
            requests.Add(request);
            if (request.Operation == "capabilities")
                return Task.FromResult(new FilesystemResult("uid", false, "/home/test", ["/"], null, null, null, null, null, null));
            if (request.Operation == "stat")
                return Task.FromResult(new FilesystemResult("uid", false, "/home/test", null, request.Path, "/home/test",
                    null, new FilesystemItem("file.ps1", request.Path!, false, 8, null, "2026-12-16T00:00:00Z", null), null, "baseline"));
            if (request.Operation == "move")
                return Task.FromResult(new FilesystemResult("uid", false, "/home/test", null, request.Destination, "/home/test", null, null, null, null));
            throw new NotSupportedException(request.Operation);
        };
        using var model = new MainWindowViewModel(new FakeWorkspaceService(), new FakeRuntimeService(),
            new FileDocumentService(), new WorkspaceFolderService(), new FakeUserPromptService(), console, new FakeExeExportService());
        var remote = await model.GetRemoteFilesystemAsync(CancellationToken.None);
        var context = model.CaptureRemoteBrowserOperation(remote.Target, remote.Endpoint, remote.Capabilities.User,
            remote.Capabilities.Roots!, "/home/test/file.ps1");
        await model.MutateWorkspaceItemAsync("move", context with { Destination = "/home/test/renamed.ps1" }, CancellationToken.None);

        Assert.False(model.HasRemoteWorkspace);
        Assert.Equal(new[] { "capabilities", "stat", "move" }, requests.Select(request => request.Operation));
        var move = requests.Single(request => request.Operation == "move");
        Assert.Equal(remote.Target, console.CurrentExecutionTarget);
        Assert.Equal("/home/test/file.ps1", move.Path);
        Assert.Equal("/home/test/renamed.ps1", move.Destination);
        Assert.Equal("baseline", move.ExpectedHash);

        var protectedRoot = model.CaptureRemoteBrowserOperation(remote.Target, remote.Endpoint, remote.Capabilities.User,
            remote.Capabilities.Roots!, "/");
        await Assert.ThrowsAsync<IOException>(() => model.MutateWorkspaceItemAsync("delete", protectedRoot, CancellationToken.None));
        Assert.Equal(3, requests.Count);
    });

    [Theory]
    [InlineData("/home/ron/work/test.ps1", RemoteFileSystemKind.Unix, "/home/ron/work")]
    [InlineData("/test.ps1", RemoteFileSystemKind.Unix, "/")]
    [InlineData(@"C:\test.ps1", RemoteFileSystemKind.Windows, @"C:\")]
    [InlineData(@"C:\work\test.ps1", RemoteFileSystemKind.Windows, @"C:\work")]
    public void SaveAsStartsAtDocumentParent(string path, RemoteFileSystemKind kind, string parent)
        => Assert.Equal(parent, RemoteFilesystemBrowser.ParentOf(path, kind));

    [Fact]
    public Task BrowsingReusesVerifiedCapabilitiesAndCopyPreservesIdentityAndBytes() => WpfTestDispatcher.RunAsync(async () =>
    {
        var root = Environment.GetEnvironmentVariable("PS7SD_FILESYSTEM_TEST_ROOT")
            ?? throw new InvalidOperationException("A task-local fixture root is required.");
        var directory = Path.Combine(root, "r3-copy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var target = new PsesExecutionTargetInfo(Guid.NewGuid(), 1, true, "host", "host", "user", 22,
                ConnectionMethod: RemoteConnectionMethod.Ssh, ConnectionHost: "host", ConnectionPort: 22);
            var console = new RecordingLiveConsoleService();
            console.PrimeSession(1); console.SetExecutionTarget(target);
            int capabilities = 0;
            var original = Encoding.UTF8.GetBytes("original\r\n");
            console.FilesystemHandler = (_, request, _) =>
            {
                if (request.Operation == "capabilities") capabilities++;
                var item = new FilesystemItem("test.ps1", "/work/test.ps1", false, original.Length, null, null, null);
                return Task.FromResult(new FilesystemResult("uid", false, "/work", ["/"], request.Path, "/work",
                    [], request.Operation == "read" ? item : null,
                    request.Operation == "read" ? Convert.ToBase64String(original) : null, "hash"));
            };
            using var model = new MainWindowViewModel(new FakeWorkspaceService(), new FakeRuntimeService(),
                new FileDocumentService(), new WorkspaceFolderService(), new FakeUserPromptService(), console, new FakeExeExportService());
            var context = await model.GetRemoteFilesystemAsync(CancellationToken.None);
            await model.RemoteFilesystemAsync(context.Endpoint, "uid", new("list", "/work"), CancellationToken.None, target);
            await model.RemoteFilesystemAsync(context.Endpoint, "uid", new("list", "/work/sub"), CancellationToken.None, target);
            Assert.Equal(1, capabilities);
            await model.OpenRemoteFileAsync(context.Endpoint, "uid", "/work/test.ps1", CancellationToken.None);
            var tab = Assert.IsType<EditorTabViewModel>(model.SelectedTab);
            var identity = tab.RemoteDocument;
            tab.Content = "edited Ω\r\n";
            var path = Path.Combine(directory, "copy.ps1");
            await model.SaveLocalCopyAsync(tab, path, CancellationToken.None);
            Assert.Equal(Encoding.UTF8.GetBytes("edited Ω\r\n"), File.ReadAllBytes(path));
            Assert.Same(identity, tab.RemoteDocument);
            Assert.True(tab.IsDirty);
        }
        finally { Directory.Delete(directory, true); }
    });

    [Fact]
    public Task LostTargetRejectsStaleOperationsAndPreservesDirtyDocumentAcrossReconnect() => WpfTestDispatcher.RunAsync(async () =>
    {
        var target = new PsesExecutionTargetInfo(Guid.NewGuid(), 1, true, "host", "host", "user", 22,
            ConnectionMethod: RemoteConnectionMethod.Ssh, ConnectionHost: "host", ConnectionPort: 22);
        var console = new RecordingLiveConsoleService();
        console.PrimeSession(1); console.SetExecutionTarget(target);
        var bytes = Encoding.UTF8.GetBytes("original");
        console.FilesystemHandler = (_, request, _) => Task.FromResult(new FilesystemResult(
            "uid", false, "/work", ["/"], request.Path, "/", [],
            request.Operation == "read" ? new FilesystemItem("test.ps1", "/work/test.ps1", false, bytes.Length, null, null, null) : null,
            request.Operation == "read" ? Convert.ToBase64String(bytes) : null, "hash"));
        using var model = new MainWindowViewModel(new FakeWorkspaceService(), new FakeRuntimeService(),
            new FileDocumentService(), new WorkspaceFolderService(), new FakeUserPromptService(), console, new FakeExeExportService());
        var context = await model.GetRemoteFilesystemAsync(CancellationToken.None);
        await model.SetRemoteWorkspaceAsync(context.Endpoint, "uid", "/work", CancellationToken.None);
        await model.OpenRemoteFileAsync(context.Endpoint, "uid", "/work/test.ps1", CancellationToken.None);
        var tab = Assert.IsType<EditorTabViewModel>(model.SelectedTab);
        tab.Content = "unsaved";
        var operation = model.CaptureWorkspaceOperation("/work/test.ps1");
        console.SetExecutionTarget(target with { IsVerified = false });
        await Task.Yield();
        Assert.False(model.IsRemoteWorkspaceReady);
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.RemoteFilesystemAsync(context.Endpoint, "uid",
            new("list", "/work"), CancellationToken.None, target));
        Assert.True(tab.IsDirty);
        Assert.Equal("unsaved", tab.Content);
        console.SetExecutionTarget(PsesExecutionTargetInfo.Local);
        await Task.Yield();
        Assert.False(model.HasRemoteWorkspace);
        var next = target with { RunspaceInstanceId = Guid.NewGuid(), Generation = 2 };
        console.SetExecutionTarget(next);
        await Task.Yield();
        var reconnected = await model.GetRemoteFilesystemAsync(CancellationToken.None);
        await model.SetRemoteWorkspaceAsync(reconnected.Endpoint, "uid", "/work", CancellationToken.None);
        Assert.True(model.HasRemoteWorkspace);
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.MutateWorkspaceItemAsync("delete", operation, CancellationToken.None));
        Assert.True(tab.IsDirty);
        Assert.Equal(context.Endpoint, tab.RemoteDocument?.Endpoint);
    });
    [Fact]
    public void ExplorerWindowReleasesSamePaneAndUsesDockBackLifecycle() => WpfTestDispatcher.Run(() =>
    {
        if (System.Windows.Application.Current is null) new PS7ScriptDesk.Shell.App().InitializeComponent();
        var pane = new System.Windows.Controls.Border();
        var window = new PS7ScriptDesk.Shell.ExplorerPaneWindow(pane);
        int requests = 0;
        window.DockBackRequested += (_, _) => { requests++; Assert.Same(pane, window.ReleasePane()); window.CloseForDockBack(); };
        try
        {
            window.Show(); window.Close();
            window.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() => { }));
            Assert.Equal(1, requests);
            Assert.False(window.IsVisible);
        }
        finally { if (window.IsVisible) window.CloseForOwnerShutdown(); }
    });
}

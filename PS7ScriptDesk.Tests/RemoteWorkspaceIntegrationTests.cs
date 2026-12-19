using System.Security.Cryptography;
using System.Text;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.Infrastructure.Services;
using PS7ScriptDesk.UI.ViewModels;

namespace PS7ScriptDesk.Tests;

[Collection("WpfUi")]
public sealed class RemoteWorkspaceIntegrationTests
{
    [Fact]
    public Task SaveAllHandlesLocalAndRemoteDocumentsSeparately() => WpfTestDispatcher.RunAsync(async () =>
    {
        var parent = Environment.GetEnvironmentVariable("PS7SD_FILESYSTEM_TEST_ROOT") ?? Path.GetTempPath();
        var root = Path.Combine(Path.GetFullPath(parent), "mixed-save-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var marker = Path.Combine(root, ".fixture");
        File.WriteAllText(marker, "disposable");
        try
        {
            var localPath = Path.Combine(root, "local.ps1");
            File.WriteAllText(localPath, "local original");
            var remoteBytes = Encoding.UTF8.GetBytes("remote original");
            const string remotePath = "/home/test/remote.ps1";
            string Hash() => Convert.ToHexString(SHA256.HashData(remoteBytes));
            var target = new PsesExecutionTargetInfo(Guid.NewGuid(), 1, true, "host", "host", "user", 22,
                ConnectionMethod: RemoteConnectionMethod.Ssh, ConnectionHost: "host", ConnectionPort: 22);
            var console = new RecordingLiveConsoleService();
            console.PrimeSession(1);
            console.SetExecutionTarget(target);
            console.FilesystemHandler = (_, request, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (request.Operation == "save")
                {
                    Assert.Equal(Hash(), request.ExpectedHash);
                    remoteBytes = Convert.FromBase64String(request.Data!);
                }
                var item = request.Path == remotePath ? new FilesystemItem("remote.ps1", remotePath, false,
                    remoteBytes.Length, null, null, null) : null;
                return Task.FromResult(new FilesystemResult("uid", false, "/home/test", ["/"], request.Path,
                    null, null, item, request.Operation == "read" ? Convert.ToBase64String(remoteBytes) : null,
                    item is null ? null : Hash()));
            };
            using var model = new MainWindowViewModel(new FakeWorkspaceService(), new FakeRuntimeService(),
                new FileDocumentService(), new WorkspaceFolderService(), new FakeUserPromptService(), console, new FakeExeExportService());
            model.OpenFileFromPath(localPath);
            var local = Assert.IsType<EditorTabViewModel>(model.SelectedTab);
            var context = await model.GetRemoteFilesystemAsync(CancellationToken.None);
            await model.OpenRemoteFileAsync(context.Endpoint, "uid", remotePath, CancellationToken.None);
            var remote = Assert.IsType<EditorTabViewModel>(model.SelectedTab);
            local.Content = "local edited";
            remote.Content = "remote edited\r\n";
            await model.SaveAllDocumentsAsync();
            Assert.False(local.IsDirty);
            Assert.False(remote.IsDirty);
            Assert.Equal("local edited", File.ReadAllText(localPath));
            Assert.Equal("remote edited\r\n", Encoding.UTF8.GetString(remoteBytes));
            Assert.Equal(remotePath, remote.RemoteDocument?.Path);
        }
        finally
        {
            if (Path.GetFileName(root).StartsWith("mixed-save-", StringComparison.Ordinal) &&
                File.Exists(marker) && File.ReadAllText(marker) == "disposable") Directory.Delete(root, true);
        }
    });

    [Fact]
    public Task LostConnectionDuringSaveLeavesDocumentDirtyAndDoesNotRetry() => WpfTestDispatcher.RunAsync(async () =>
    {
        var target = new PsesExecutionTargetInfo(Guid.NewGuid(), 1, true, "host", "host", "user", 22,
            ConnectionMethod: RemoteConnectionMethod.Ssh, ConnectionHost: "host", ConnectionPort: 22);
        var console = new RecordingLiveConsoleService();
        console.PrimeSession(1);
        console.SetExecutionTarget(target);
        var saves = 0;
        console.FilesystemHandler = (_, request, _) =>
        {
            if (request.Operation == "save")
            {
                saves++;
                console.SetExecutionTarget(PsesExecutionTargetInfo.Local);
            }
            return Task.FromResult(new FilesystemResult("uid", false, "/home/test", ["/"], request.Path,
                null, null, null, null, request.Operation == "save" ? "confirmed-on-old-target" : null));
        };
        using var model = new MainWindowViewModel(new FakeWorkspaceService(), new FakeRuntimeService(),
            new FileDocumentService(), new WorkspaceFolderService(), new FakeUserPromptService(), console, new FakeExeExportService());
        var context = await model.GetRemoteFilesystemAsync(CancellationToken.None);
        model.NewRemoteDocument(context.Endpoint);
        var tab = Assert.IsType<EditorTabViewModel>(model.SelectedTab);
        tab.Content = "unsaved";
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.SaveRemoteDocumentAsync(tab, "/home/test/new.ps1", true, CancellationToken.None));
        Assert.Equal(1, saves);
        Assert.True(tab.IsDirty);
        Assert.Null(tab.RemoteDocument?.Path);
    });

    [Fact]
    public Task RemoteDocumentsRetainOwnershipAcrossMoveConflictAndDisconnect() => WpfTestDispatcher.RunAsync(async () =>
    {
        const string root = "/home/test";
        const string folder = root + "/before";
        const string file = folder + "/O'Brien Ω.ps1";
        var encoding = new UTF8Encoding(true);
        var original = encoding.GetPreamble().Concat(encoding.GetBytes("first\r\nsecond\n")).ToArray();
        var entries = new Dictionary<string, byte[]?>(StringComparer.Ordinal) { [root] = null, [folder] = null, [file] = original };
        string? Hash(byte[]? bytes) => bytes is null ? null : Convert.ToHexString(SHA256.HashData(bytes));
        FilesystemItem Item(string path) => new(path.Split('/').Last(), path, entries[path] is null,
            entries[path]?.Length, null, "modified", "Normal");
        var target = new PsesExecutionTargetInfo(Guid.NewGuid(), 1, true, "host", "host", "user", 22,
            ConnectionMethod: RemoteConnectionMethod.Ssh, ConnectionHost: "host", ConnectionPort: 22);
        var console = new RecordingLiveConsoleService();
        console.PrimeSession(1);
        console.SetExecutionTarget(target);
        console.FilesystemHandler = (observed, request, token) =>
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(target, observed);
            var path = request.Path;
            if (request.Operation != "capabilities") Assert.Equal("uid", request.User);
            if (request.Operation == "move")
            {
                foreach (var key in entries.Keys.Where(k => k == path || k.StartsWith(path + "/", StringComparison.Ordinal)).ToArray())
                { var value = entries[key]; entries.Remove(key); entries[request.Destination + key[path!.Length..]] = value; }
            }
            if (request.Operation == "save")
            {
                if (Hash(entries[path!]) != request.ExpectedHash) throw new IOException("Changed.");
                entries[path!] = Convert.FromBase64String(request.Data!);
            }
            var exists = path is not null && entries.ContainsKey(path);
            var bytes = exists ? entries[path!] : null;
            var items = request.Operation == "list" ? entries.Keys.Where(k => k.StartsWith(path + "/", StringComparison.Ordinal) &&
                !k[(path!.Length + 1)..].Contains('/')).Select(Item).ToArray() : null;
            return Task.FromResult(new FilesystemResult("uid", false, root, ["/"], path, null, items,
                exists ? Item(path!) : null, request.Operation == "read" && bytes is not null ? Convert.ToBase64String(bytes) : null, Hash(bytes)));
        };
        using var model = new MainWindowViewModel(new FakeWorkspaceService(), new FakeRuntimeService(),
            new FileDocumentService(), new WorkspaceFolderService(), new FakeUserPromptService(), console, new FakeExeExportService());
        var context = await model.GetRemoteFilesystemAsync(CancellationToken.None);
        await model.SetRemoteWorkspaceAsync(context.Endpoint, "uid", root, CancellationToken.None);
        await model.OpenRemoteFileAsync(context.Endpoint, "uid", file, CancellationToken.None);
        var tab = Assert.IsType<EditorTabViewModel>(model.SelectedTab);
        Assert.Equal("first\r\nsecond\n", tab.Content);
        Assert.Equal(encoding.GetPreamble(), tab.RemoteEncoding.GetPreamble());
        tab.Content = "unsaved Ω\r\n";
        await model.MutateWorkspaceItemAsync("move", folder, root + "/after", CancellationToken.None);
        var moved = root + "/after/O'Brien Ω.ps1";
        Assert.Equal(moved, tab.RemoteDocument?.Path);
        Assert.True(tab.IsDirty);
        await Assert.ThrowsAsync<IOException>(() => model.MutateWorkspaceItemAsync("delete", root + "/after", null, CancellationToken.None));
        entries[moved] = Encoding.UTF8.GetBytes("external");
        await Assert.ThrowsAsync<IOException>(() => model.SaveRemoteDocumentAsync(tab, moved, true, CancellationToken.None));
        Assert.True(tab.IsDirty);
        entries[moved] = original;
        Assert.True(await model.SaveRemoteDocumentAsync(tab, moved, true, CancellationToken.None));
        Assert.Equal(encoding.GetPreamble().Concat(encoding.GetBytes(tab.Content)), entries[moved]);
        var wrong = context.Endpoint with { Host = "other" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.OpenRemoteFileAsync(wrong, "uid", root + "/other.ps1", CancellationToken.None));
        tab.Content = "still dirty";
        console.SetExecutionTarget(PsesExecutionTargetInfo.Local);
        await Task.Yield();
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.SaveRemoteDocumentAsync(tab, moved, true, CancellationToken.None));
        Assert.True(tab.IsDirty);
        Assert.Equal(context.Endpoint, tab.RemoteDocument?.Endpoint);
    });

    [Fact]
    public Task OrdinarySaveRejectsSamePathNativeReplacementButSaveAsRemainsAvailable() => WpfTestDispatcher.RunAsync(async () =>
    {
        const string path = "/home/test/identity.ps1";
        const string saveAsPath = "/home/test/identity-copy.ps1";
        var bytes = Encoding.UTF8.GetBytes("same original content");
        var files = new Dictionary<string, (byte[] Bytes, string Identity)>(StringComparer.Ordinal)
        {
            [path] = (bytes, "object-1")
        };
        string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value));
        FilesystemItem Item(string key, (byte[] Bytes, string Identity) value) =>
            new(Path.GetFileName(key), key, false, value.Bytes.Length, null, null, "Normal",
                NativeIdentity: value.Identity, PathCaseSensitive: true);
        var target = new PsesExecutionTargetInfo(Guid.NewGuid(), 1, true, "host", "host", "user", 22,
            ConnectionMethod: RemoteConnectionMethod.Ssh, ConnectionHost: "host", ConnectionPort: 22);
        var console = new RecordingLiveConsoleService();
        console.PrimeSession(1);
        console.SetExecutionTarget(target);
        var saves = 0;
        console.FilesystemHandler = (_, request, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (request.Operation == "capabilities")
                return Task.FromResult(new FilesystemResult("uid", false, "/home/test", ["/"], null, null, null, null, null, null));
            files.TryGetValue(request.Path!, out var value);
            if (request.Operation == "read")
                return Task.FromResult(new FilesystemResult("uid", false, "/home/test", ["/"], request.Path, null, null,
                    Item(request.Path!, value), Convert.ToBase64String(value.Bytes), Hash(value.Bytes)));
            if (request.Operation == "stat")
                return Task.FromResult(new FilesystemResult("uid", false, "/home/test", ["/"], request.Path, null, null,
                    files.ContainsKey(request.Path!) ? Item(request.Path!, value) : null, null,
                    files.ContainsKey(request.Path!) ? Hash(value.Bytes) : null));
            if (request.Operation == "save")
            {
                saves++;
                if (files.ContainsKey(request.Path!))
                {
                    Assert.Equal(Hash(value.Bytes), request.ExpectedHash);
                    Assert.Equal(value.Identity, request.ExpectedNativeIdentity);
                }
                else
                {
                    Assert.Null(request.ExpectedNativeIdentity);
                }
                var replacement = Convert.FromBase64String(request.Data!);
                value = (replacement, $"object-{saves + 1}");
                files[request.Path!] = value;
                return Task.FromResult(new FilesystemResult("uid", false, "/home/test", ["/"], request.Path, null, null,
                    Item(request.Path!, value), null, Hash(value.Bytes)));
            }
            throw new InvalidOperationException($"Unexpected filesystem operation: {request.Operation}");
        };

        using var model = new MainWindowViewModel(new FakeWorkspaceService(), new FakeRuntimeService(),
            new FileDocumentService(), new WorkspaceFolderService(), new FakeUserPromptService(), console, new FakeExeExportService());
        var endpoint = (await model.GetRemoteFilesystemAsync(CancellationToken.None)).Endpoint;
        await model.OpenRemoteFileAsync(endpoint, "uid", path, CancellationToken.None);
        var tab = Assert.IsType<EditorTabViewModel>(model.SelectedTab);
        tab.Content = "unsaved editor changes";

        // The bytes are deliberately unchanged: only the native file object was replaced.
        files[path] = (bytes.ToArray(), "object-external-replacement");
        var error = await Assert.ThrowsAsync<IOException>(() =>
            model.SaveRemoteDocumentAsync(tab, path, true, CancellationToken.None));
        Assert.Contains("identity changed externally", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(tab.IsDirty);
        Assert.Equal("unsaved editor changes", tab.Content);
        Assert.Equal("object-external-replacement", files[path].Identity);
        Assert.Equal(0, saves);

        Assert.True(await model.SaveRemoteDocumentAsync(tab, saveAsPath, true, CancellationToken.None));
        Assert.Equal(saveAsPath, tab.RemoteDocument?.Path);
        Assert.Equal(Encoding.UTF8.GetBytes(tab.Content), files[saveAsPath].Bytes);
        Assert.Equal(1, saves);
    });

    [Fact]
    public Task ConsecutiveOrdinarySavesRefreshNativeIdentityAndContentHash() => WpfTestDispatcher.RunAsync(async () =>
    {
        const string path = "/home/test/repeated-save.ps1";
        var files = new Dictionary<string, (byte[] Bytes, string Identity)>(StringComparer.Ordinal)
        {
            [path] = (Encoding.UTF8.GetBytes("original"), "object-1")
        };
        string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value));
        FilesystemItem Item(string key, (byte[] Bytes, string Identity) value) =>
            new(Path.GetFileName(key), key, false, value.Bytes.Length, null, null, "Normal",
                NativeIdentity: value.Identity, PathCaseSensitive: true);
        var target = new PsesExecutionTargetInfo(Guid.NewGuid(), 1, true, "host", "host", "user", 22,
            ConnectionMethod: RemoteConnectionMethod.Ssh, ConnectionHost: "host", ConnectionPort: 22);
        var console = new RecordingLiveConsoleService();
        console.PrimeSession(1);
        console.SetExecutionTarget(target);
        var saves = 0;
        console.FilesystemHandler = (_, request, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (request.Operation == "capabilities")
                return Task.FromResult(new FilesystemResult("uid", false, "/home/test", ["/"], null, null, null, null, null, null));
            var value = files[request.Path!];
            if (request.Operation == "read")
                return Task.FromResult(new FilesystemResult("uid", false, "/home/test", ["/"], request.Path, null, null,
                    Item(request.Path!, value), Convert.ToBase64String(value.Bytes), Hash(value.Bytes)));
            if (request.Operation == "stat")
                return Task.FromResult(new FilesystemResult("uid", false, "/home/test", ["/"], request.Path, null, null,
                    Item(request.Path!, value), null, Hash(value.Bytes)));
            if (request.Operation == "save")
            {
                Assert.Equal(Hash(value.Bytes), request.ExpectedHash);
                Assert.Equal(value.Identity, request.ExpectedNativeIdentity);
                var replacement = Convert.FromBase64String(request.Data!);
                value = (replacement, $"object-{++saves + 1}");
                files[request.Path!] = value;
                return Task.FromResult(new FilesystemResult("uid", false, "/home/test", ["/"], request.Path, null, null,
                    Item(request.Path!, value), null, Hash(value.Bytes)));
            }
            throw new InvalidOperationException($"Unexpected filesystem operation: {request.Operation}");
        };

        using var model = new MainWindowViewModel(new FakeWorkspaceService(), new FakeRuntimeService(),
            new FileDocumentService(), new WorkspaceFolderService(), new FakeUserPromptService(), console, new FakeExeExportService());
        var endpoint = (await model.GetRemoteFilesystemAsync(CancellationToken.None)).Endpoint;
        await model.OpenRemoteFileAsync(endpoint, "uid", path, CancellationToken.None);
        var tab = Assert.IsType<EditorTabViewModel>(model.SelectedTab);
        tab.Content = "first edit";
        Assert.True(await model.SaveRemoteDocumentAsync(tab, path, true, CancellationToken.None));
        Assert.Equal("object-2", tab.RemoteDocument?.NativeIdentity);
        Assert.Equal(Hash(files[path].Bytes), tab.RemoteContentHash);
        Assert.False(tab.IsDirty);

        tab.Content = "second edit";
        Assert.True(await model.SaveRemoteDocumentAsync(tab, path, true, CancellationToken.None));
        Assert.Equal("object-3", tab.RemoteDocument?.NativeIdentity);
        Assert.Equal(Hash(files[path].Bytes), tab.RemoteContentHash);
        Assert.Equal(path, tab.RemoteDocument?.Path);
        Assert.Equal(2, saves);
        Assert.False(tab.IsDirty);
    });
}

using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.Tests;

public sealed class WorkspaceFilesystemTests : IDisposable
{
    private readonly string _root;
    private readonly string _marker;

    public WorkspaceFilesystemTests()
    {
        var parent = Environment.GetEnvironmentVariable("PS7SD_FILESYSTEM_TEST_ROOT") ?? Path.GetTempPath();
        _root = Path.Combine(Path.GetFullPath(parent), "filesystem-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _marker = Path.Combine(_root, ".fixture");
        File.WriteAllText(_marker, "disposable");
    }

    private string At(string name) => Path.Combine(_root, name);
    private static FilesystemResult Execute(string operation, string path, string? destination = null, string? hash = null) =>
        LocalWorkspaceFilesystem.Execute(new(operation, path, destination, ExpectedHash: hash), CancellationToken.None);

    [Fact]
    public void CreatesCopiesAndMovesLiteralUnicodeNamesWithoutOverwriting()
    {
        var folder = At("folder Ω");
        Execute("newFolder", folder);
        var file = Path.Combine(folder, "O'Brien [1].ps1");
        Execute("newFile", file);
        Assert.Equal(0, new FileInfo(file).Length);
        File.WriteAllText(file, "hello\r\n世界\n");
        var hash = Execute("stat", file).Hash;
        var copy = At("copy [1].ps1");
        Execute("copy", file, copy, hash);
        Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(copy));
        Assert.Throws<IOException>(() => Execute("copy", file, copy));
        var moved = At("renamed Ω.ps1");
        Execute("move", copy, moved, hash);
        Assert.False(File.Exists(copy));
        Assert.True(File.Exists(moved));
        Assert.Contains(Execute("list", _root).Items!, i => i.Path == moved);
    }

    [Fact]
    public void StagedSavePreservesBytesAndRejectsStaleDestination()
    {
        var path = At("copy.ps1");
        var bytes = new byte[] { 0xFF, 0xFE, 0x41, 0, 0x0D, 0, 0x0A, 0 };
        var request = new FilesystemRequest("save", path, Data: Convert.ToBase64String(bytes));
        LocalWorkspaceFilesystem.Execute(request, CancellationToken.None);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Throws<IOException>(() => LocalWorkspaceFilesystem.Execute(request, CancellationToken.None));
        var hash = Execute("stat", path).Hash;
        LocalWorkspaceFilesystem.Execute(request with { ExpectedHash = hash }, CancellationToken.None);
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void ProtectsSubtreesAndRejectsStaleOrCancelledMutations()
    {
        var folder = At("tree");
        Execute("newFolder", folder);
        var file = Path.Combine(folder, "child.ps1");
        Execute("newFile", file);
        var hash = Execute("stat", file).Hash;
        File.WriteAllText(file, "changed");
        Assert.Throws<IOException>(() => Execute("move", file, At("other.ps1"), hash));
        Assert.Throws<IOException>(() => Execute("copy", folder, Path.Combine(folder, "nested")));
        Assert.Throws<IOException>(() => Execute("move", folder, Path.Combine(folder, "nested")));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => LocalWorkspaceFilesystem.Execute(new("newFile", At("cancelled")), cancellation.Token));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void RemoteIdentityRejectsUnsavedAndChangedSecurityOrConfiguration()
    {
        var endpoint = new RemoteDocumentEndpoint(RemoteConnectionMethod.WinRm, "host", 5986, "config", true,
            "domain/user", RemoteFileSystemKind.Windows, "Kerberos");
        var unsaved = new RemoteDocumentIdentity(endpoint, null);
        Assert.False(unsaved.Matches(unsaved));
        var saved = unsaved with { Path = @"C:\Scripts\one.ps1" };
        Assert.True(saved.Matches(saved with { Path = @"c:\scripts\ONE.ps1" }));
        Assert.False(saved.Matches(saved with { Endpoint = endpoint with { Authentication = "Basic" } }));
        Assert.False(saved.Matches(saved with { Endpoint = endpoint with { Configuration = "other" } }));
        Assert.False(saved.Matches(saved with { Endpoint = endpoint with { SecurityContext = "other" } }));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root) && File.Exists(_marker) && File.ReadAllText(_marker) == "disposable" &&
            Path.GetFileName(_root).StartsWith("filesystem-test-", StringComparison.Ordinal))
            Directory.Delete(_root, true);
    }
}

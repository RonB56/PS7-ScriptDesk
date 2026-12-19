using System.Text.Json;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.UI.ViewModels;

namespace PS7ScriptDesk.Tests;

public sealed class RemoteDocumentIdentityTests
{
    private static RemoteDocumentEndpoint Endpoint(RemoteFileSystemKind fileSystem = RemoteFileSystemKind.Unix) =>
        new(RemoteConnectionMethod.Ssh, "host.example", 22, null, false, "user", fileSystem);

    [Fact]
    public void IdentityDistinguishesEndpointsSecurityAndUnixCase()
    {
        var document = new RemoteDocumentIdentity(Endpoint(), "/home/user/Test.ps1");
        Assert.True(document.Matches(document with { Endpoint = Endpoint() with { Host = "HOST.EXAMPLE" } }));
        Assert.False(document.Matches(document with { Endpoint = Endpoint() with { Host = "other.example" } }));
        Assert.False(document.Matches(document with { Endpoint = Endpoint() with { SecurityContext = "other" } }));
        Assert.False(document.Matches(document with { Endpoint = Endpoint() with { Port = 2222 } }));
        Assert.False(document.Matches(document with { Path = "/home/user/test.ps1" }));
        Assert.False(document.Matches(null));
    }

    [Fact]
    public void PathComparisonUsesNativeIdentityOrKnownFilesystemBehavior()
    {
        var endpoint = Endpoint(RemoteFileSystemKind.Windows);
        var unknownA = new RemoteDocumentIdentity(endpoint, @"C:\Scripts\Test.ps1");
        var unknownB = new RemoteDocumentIdentity(endpoint, @"c:\scripts\test.ps1");
        Assert.False(unknownA.Matches(unknownB));

        var insensitiveA = unknownA with { PathCaseSensitive = false };
        var insensitiveB = unknownB with { PathCaseSensitive = false };
        Assert.True(insensitiveA.Matches(insensitiveB));

        var sensitiveA = unknownA with { PathCaseSensitive = true };
        var sensitiveB = unknownB with { PathCaseSensitive = true };
        Assert.False(sensitiveA.Matches(sensitiveB));

        var sameObjectA = unknownA with { NativeIdentity = "volume:file-id" };
        var sameObjectB = unknownB with { NativeIdentity = "volume:file-id" };
        Assert.True(sameObjectA.Matches(sameObjectB));
        Assert.False(sameObjectA.Matches(sameObjectB with { NativeIdentity = "volume:other-id" }));
        Assert.True(sameObjectA.HasSameLogicalPath(sameObjectB with { Path = unknownA.Path }));
        Assert.False(sameObjectA.HasSameLogicalPath(sameObjectB with { Path = @"C:\\Scripts\\Other.ps1" }));
    }

    [Fact]
    public void SshSubsystemSeparatesPersistentRemoteDocumentIdentity()
    {
        var endpoint = Endpoint() with { SshSubsystem = "powershell-preview" };
        var document = new RemoteDocumentIdentity(endpoint, "/home/user/Test.ps1");
        Assert.True(document.Matches(document with { Endpoint = endpoint with { SshSubsystem = "powershell-preview" } }));
        Assert.False(document.Matches(document with { Endpoint = endpoint with { SshSubsystem = null } }));
        var roundTrip = System.Text.Json.JsonSerializer.Deserialize<RemoteDocumentIdentity>(
            System.Text.Json.JsonSerializer.Serialize(document));
        Assert.True(document.Matches(roundTrip));
    }

    [Fact]
    public void WindowsIdentityAndRecoveryPreserveRemoteOwnership()
    {
        var document = new RemoteDocumentIdentity(Endpoint(RemoteFileSystemKind.Windows), @"C:\Scripts\Test.ps1");
        Assert.False(document.Matches(document with { Path = @"c:\scripts\test.ps1" }));
        var nativeInsensitive = document with { PathCaseSensitive = false };
        Assert.True(nativeInsensitive.Matches(nativeInsensitive with { Path = @"c:\scripts\test.ps1" }));
        var snapshot = new DocumentRecoverySnapshot("id", document.Path, "Test.ps1", "text",
            DateTime.UtcNow, null, null, null, false, document);
        var restored = JsonSerializer.Deserialize<DocumentRecoverySnapshot>(JsonSerializer.Serialize(snapshot));
        Assert.True(document.Matches(restored?.RemoteDocument));
        var tab = new EditorTabViewModel("Test.ps1", "text", recoveryId: "id", remoteDocument: restored!.RemoteDocument);
        Assert.True(tab.IsRemoteOwned);
        Assert.Equal(document.Path, tab.FilePath);
    }
}

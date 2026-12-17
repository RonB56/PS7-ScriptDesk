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
    public void WindowsIdentityAndRecoveryPreserveRemoteOwnership()
    {
        var document = new RemoteDocumentIdentity(Endpoint(RemoteFileSystemKind.Windows), @"C:\Scripts\Test.ps1");
        Assert.True(document.Matches(document with { Path = @"c:\scripts\test.ps1" }));
        var snapshot = new DocumentRecoverySnapshot("id", document.Path, "Test.ps1", "text",
            DateTime.UtcNow, null, null, null, false, document);
        var restored = JsonSerializer.Deserialize<DocumentRecoverySnapshot>(JsonSerializer.Serialize(snapshot));
        Assert.True(document.Matches(restored?.RemoteDocument));
        var tab = new EditorTabViewModel("Test.ps1", "text", recoveryId: "id", remoteDocument: restored!.RemoteDocument);
        Assert.True(tab.IsRemoteOwned);
        Assert.Equal(document.Path, tab.FilePath);
    }
}

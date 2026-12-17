using System.Reflection;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.PowerShell.Services;

namespace PS7ScriptDesk.Tests;

public sealed class PsesExecutionTargetPublicationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OlderRefreshFailureCannotInvalidateLaterVerifiedPublication(bool identical)
    {
        using var service = new PsesOwnedInteractiveSessionService();
        var type = typeof(PsesOwnedInteractiveSessionService);
        var clientType = type.Assembly.GetType("PS7ScriptDesk.PowerShell.Services.PsesEditorExecutionBridgeClient", true)!;
        var publish = type.GetMethod("PublishExecutionTarget", BindingFlags.Instance | BindingFlags.NonPublic,
            null, new[] { typeof(PsesExecutionTargetInfo), typeof(int),
                clientType, typeof(long?) }, null)!;
        var publication = type.GetField("_executionTargetPublication", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var target = new PsesExecutionTargetInfo(Guid.NewGuid(), 1, true, "server", ConnectionHost: "server");
        bool Publish(PsesExecutionTargetInfo value, long? expected = null) =>
            (bool)publish.Invoke(service, new object?[] { value, 0, null, expected })!;
        Assert.True(Publish(target));
        var captured = (long)publication.GetValue(service)!;
        var newer = identical ? target : target with { RemotePowerShellVersion = "7.7.1" };
        Assert.True(Publish(newer));
        Assert.False(Publish(newer with { IsVerified = false }, captured));
        Assert.Equal(newer, service.CurrentExecutionTarget);
        Assert.True(Publish(newer with { IsVerified = false }, (long)publication.GetValue(service)!));
        Assert.False(service.CurrentExecutionTarget.IsVerified);
    }
}

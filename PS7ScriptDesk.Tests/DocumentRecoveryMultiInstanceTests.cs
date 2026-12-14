using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.Infrastructure.Services;

namespace PS7ScriptDesk.Tests;

public sealed class DocumentRecoveryMultiInstanceTests
{
    [Fact]
    public void ActiveRecoveryArtifactCannotBeClaimedOrDiscardedByAnotherInstance()
    {
        var root = GetTaskDirectory();
        var recoveryDirectory = Path.Combine(root, "recovery-" + Guid.NewGuid().ToString("N"));
        var owner = new DocumentRecoveryService(recoveryDirectory, TimeSpan.Zero);
        Assert.True(owner.SaveSnapshot(CreateSnapshot("owner-document", "active content")));

        using (var otherInstance = new DocumentRecoveryService(recoveryDirectory, TimeSpan.Zero))
        {
            Assert.Empty(otherInstance.GetRecoverableDocuments());
            Assert.False(otherInstance.DiscardRecovery("owner-document"));
        }

        Assert.Single(owner.GetRecoverableDocuments());
        owner.Dispose();

        using var recoveryInstance = new DocumentRecoveryService(recoveryDirectory, TimeSpan.Zero);
        var candidate = Assert.Single(recoveryInstance.GetRecoverableDocuments());
        Assert.Equal("active content", candidate.Content);
        Assert.True(recoveryInstance.DiscardRecovery(candidate.RecoveryId));
        Assert.Empty(recoveryInstance.GetRecoverableDocuments());
    }

    private static DocumentRecoverySnapshot CreateSnapshot(string id, string content)
        => new(id, null, "Untitled.ps1", content, DateTime.UtcNow, null, null, null, true);

    private static string GetTaskDirectory()
    {
        var taskDirectory = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_LAUNCH_TASK_DIRECTORY");
        if (string.IsNullOrWhiteSpace(taskDirectory) || !Path.IsPathFullyQualified(taskDirectory) || !Directory.Exists(taskDirectory))
            throw new InvalidOperationException("PS7SCRIPTDESK_LAUNCH_TASK_DIRECTORY must point to the existing IFAA-LAUNCH-01 task evidence directory.");
        return taskDirectory;
    }
}

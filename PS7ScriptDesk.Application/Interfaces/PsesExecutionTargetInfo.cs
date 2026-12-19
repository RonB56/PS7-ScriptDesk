using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.Application.Interfaces;

public sealed record PsesExecutionTargetInfo(Guid RunspaceInstanceId, long Generation, bool IsRemote, string ComputerName, string? SshHost = null, string? SshUserName = null, int? SshPort = null, string? SshKeyFilePath = null, bool IsVerified = true,
    RemoteConnectionMethod? ConnectionMethod = null, string? ConnectionHost = null, int? ConnectionPort = null,
    bool? UseSsl = null, string? ConfigurationName = null, string? RemotePowerShellVersion = null,
    string? WinRmAuthentication = null, bool? HasExplicitCredential = null, string? SshSubsystem = null)
{
    public static PsesExecutionTargetInfo Local { get; } = new(Guid.Empty, 0, false, "localhost");
}

public interface IAuthoritativePsesExecutionTargetSource
{
    PsesExecutionTargetInfo CurrentExecutionTarget { get; }
    event Action<PsesExecutionTargetInfo>? ExecutionTargetChanged;
}

public interface IAuthoritativePsesExecutionTargetRefresh
{
    Task<PsesExecutionTargetInfo> RefreshExecutionTargetAsync(CancellationToken cancellationToken);
}

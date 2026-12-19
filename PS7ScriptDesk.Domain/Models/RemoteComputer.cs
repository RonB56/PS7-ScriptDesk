namespace PS7ScriptDesk.Domain.Models;

public enum RemoteConnectionMethod { Ssh, WinRm }

public sealed record RemoteComputer
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Nickname { get; init; } = "";
    public string NormalizedAddress { get; init; } = "";
    public string Address { get; init; } = "";
    public string Username { get; init; } = "";
    public int Port { get; init; } = 22;
    public string? KeyFilePath { get; init; }
    /// <summary>SSH subsystem name. Null preserves PowerShell's native "powershell" default.</summary>
    public string? SshSubsystem { get; init; }
    // Missing fields in existing settings deserialize to the SSH defaults.
    public RemoteConnectionMethod Method { get; init; } = RemoteConnectionMethod.Ssh;
    public bool UseSsl { get; init; }
    public string ConfigurationName { get; init; } = "Microsoft.PowerShell";
    public bool UseExplicitCredential { get; init; }
    public string? WinRmAuthentication { get; init; } = "Default";
    public DateTimeOffset? LastConnectedUtc { get; init; }
}

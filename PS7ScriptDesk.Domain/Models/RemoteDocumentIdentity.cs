namespace PS7ScriptDesk.Domain.Models;

public enum RemoteFileSystemKind
{
    Windows,
    Unix
}

/// <summary>Persistent endpoint metadata. Runspace identifiers deliberately do not belong here.</summary>
public sealed record RemoteDocumentEndpoint(
    RemoteConnectionMethod Method,
    string Host,
    int Port,
    string? Configuration,
    bool UseSsl,
    string SecurityContext,
    RemoteFileSystemKind FileSystem,
    string? Authentication = null,
    string? KeyFilePath = null,
    string? SshSubsystem = null)
{
    public bool Matches(RemoteDocumentEndpoint? other) =>
        other is not null && Method == other.Method &&
        string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase) &&
        Port == other.Port && string.Equals(Configuration, other.Configuration, StringComparison.Ordinal) &&
        UseSsl == other.UseSsl && string.Equals(SecurityContext, other.SecurityContext, StringComparison.Ordinal) &&
        FileSystem == other.FileSystem &&
        string.Equals(Authentication, other.Authentication, StringComparison.Ordinal) &&
        string.Equals(KeyFilePath, other.KeyFilePath, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(SshSubsystem ?? "powershell", other.SshSubsystem ?? "powershell", StringComparison.Ordinal);
}

/// <summary>Path is a remote filesystem path, or null for an unsaved remote document.</summary>
public sealed record RemoteDocumentIdentity(RemoteDocumentEndpoint Endpoint, string? Path, string? NativeIdentity = null,
    bool? PathCaseSensitive = null)
{
    public bool HasSameLogicalPath(RemoteDocumentIdentity? other) =>
        other is not null && Path is not null && other.Path is not null && Endpoint.Matches(other.Endpoint) &&
        string.Equals(Path, other.Path, GetPathComparison(other));

    public bool Matches(RemoteDocumentIdentity? other) =>
        other is not null && Path is not null && other.Path is not null && Endpoint.Matches(other.Endpoint) &&
        (NativeIdentity is not null && other.NativeIdentity is not null
            ? string.Equals(NativeIdentity, other.NativeIdentity, StringComparison.Ordinal)
            : string.Equals(Path, other.Path, GetPathComparison(other)));

    private StringComparison GetPathComparison(RemoteDocumentIdentity other)
    {
        // Filesystem comparison behavior can vary within one endpoint. When it is
        // unknown, exact spelling is the only safe lexical fallback; native IDs
        // supplied by the remote filesystem remain authoritative when available.
        if (PathCaseSensitive == true || other.PathCaseSensitive == true) return StringComparison.Ordinal;
        if (PathCaseSensitive == false && other.PathCaseSensitive == false) return StringComparison.OrdinalIgnoreCase;
        return StringComparison.Ordinal;
    }
}

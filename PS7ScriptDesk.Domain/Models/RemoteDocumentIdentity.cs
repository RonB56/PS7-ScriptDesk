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
    string? KeyFilePath = null)
{
    public bool Matches(RemoteDocumentEndpoint? other) =>
        other is not null && Method == other.Method &&
        string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase) &&
        Port == other.Port && string.Equals(Configuration, other.Configuration, StringComparison.Ordinal) &&
        UseSsl == other.UseSsl && string.Equals(SecurityContext, other.SecurityContext, StringComparison.Ordinal) &&
        FileSystem == other.FileSystem &&
        string.Equals(Authentication, other.Authentication, StringComparison.Ordinal) &&
        string.Equals(KeyFilePath, other.KeyFilePath, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Path is a remote filesystem path, or null for an unsaved remote document.</summary>
public sealed record RemoteDocumentIdentity(RemoteDocumentEndpoint Endpoint, string? Path)
{
    public bool Matches(RemoteDocumentIdentity? other) =>
        other is not null && Path is not null && other.Path is not null && Endpoint.Matches(other.Endpoint) &&
        string.Equals(Path, other.Path, Endpoint.FileSystem == RemoteFileSystemKind.Windows
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

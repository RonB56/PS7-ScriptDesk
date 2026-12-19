using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.Application.Interfaces;

public sealed record FilesystemRequest(string Operation, string? Path = null, string? Destination = null,
    string? User = null, string? Data = null, string? ExpectedHash = null,
    string? ExpectedIdentity = null, string[]? AttributesToSet = null, string[]? AttributesToClear = null,
    int? UnixModeValue = null, FilesystemAclChange[]? AclChanges = null,
    string? ExpectedNativeIdentity = null);
public sealed record FilesystemItem(string Name, string Path, bool Directory, long? Length,
    string? Created, string? Modified, string? Attributes, string? Accessed = null,
    string? Owner = null, string? OwnerId = null, string? Group = null, string? GroupId = null,
    string? LinkTarget = null, string? UnixMode = null, string? UnixPermissions = null,
    FilesystemAclEntry[]? Acl = null, int? UnixModeValue = null, string? IdentityToken = null,
    string? PermissionsStatus = null, string? SecurityStatus = null,
    bool? CanEditAttributes = null, bool? CanEditUnixMode = null, bool? CanEditAcl = null,
    bool? IsSymbolicLink = null, bool? IsWindows = null, string? RemoteOperatingSystem = null,
    string? NativeIdentity = null, long? HardLinkCount = null, string? NativeFileKind = null,
    bool? PathCaseSensitive = null, string? NativeAclKind = null);
public sealed record FilesystemAclEntry(string Identity, string Type, string Rights,
    bool IsInherited, string? IdentityId = null, string? InheritanceFlags = null, string? PropagationFlags = null,
    string? EffectiveRights = null)
{
    public string RightsDisplay => EffectiveRights is { Length: > 0 } effective && effective != Rights
        ? $"{Rights} (effective {effective})"
        : Rights;
}
public sealed record FilesystemAclChange(string Action, string Identity, string Type, string Rights,
    string? IdentityId = null, string? InheritanceFlags = null, string? PropagationFlags = null);
public sealed record FilesystemResult(string User, bool Windows, string? Location, string[]? Roots,
    string? Path, string? Parent, FilesystemItem[]? Items, FilesystemItem? Item, string? Data, string? Hash,
    string? RemoteOperatingSystem = null, string? RemotePowerShellVersion = null, string? RemoteDotNetVersion = null,
    string[]? NativeCapabilities = null, bool? IsWithinRoot = null, string? RelativePath = null);

public interface IWorkspaceFilesystem
{
    event Action? AvailabilityChanged;

    Task<FilesystemResult> ExecuteAsync(PsesExecutionTargetInfo target, FilesystemRequest request,
        CancellationToken cancellationToken);
}

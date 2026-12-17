using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using System.ComponentModel;
using Microsoft.Win32.SafeHandles;
using System.Text;
using PS7ScriptDesk.Application.Interfaces;

namespace PS7ScriptDesk.Application.Services;

public static class LocalWorkspaceFilesystem
{
    public static FilesystemResult Execute(FilesystemRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = request.Path is { } p && Path.IsPathFullyQualified(p) ? Path.GetFullPath(p) : null;
        if (request.Operation == "capabilities")
            return new(Environment.UserName, true, Environment.CurrentDirectory,
                DriveInfo.GetDrives().Where(d => d.IsReady).Select(d => d.RootDirectory.FullName).ToArray(),
                null, null, null, null, null, null);
        if (path is null) throw new IOException("An absolute filesystem path is required.");
        FilesystemItem Describe(FileSystemInfo i)
        {
            var link = i.LinkTarget;
            string? nativeIdentity = null;
            string? sddl = null;
            FilesystemAclEntry[]? aclEntries = null;
            var securityStatus = "Unsupported";
            if (OperatingSystem.IsWindows())
            {
                if (link is null)
                {
                    try { nativeIdentity = GetWindowsFileIdentity(i.FullName); }
                    catch { }
                }
                try
                {
                    (sddl, aclEntries) = ReadWindowsAcl(i);
                    securityStatus = "Available";
                }
                catch (UnauthorizedAccessException) { securityStatus = "AccessDenied"; }
                catch { securityStatus = "RetrievalFailed"; }
            }
            var identity = string.Join("|", i.FullName, i is DirectoryInfo, i is FileInfo file ? file.Length : 0,
                i.CreationTimeUtc.Ticks, i.LastWriteTimeUtc.Ticks, (int)i.Attributes, link ?? "", sddl ?? "", nativeIdentity ?? "");
            var identityToken = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
            return new(i.Name, i.FullName, i is DirectoryInfo, i is FileInfo f ? f.Length : null,
                i.CreationTimeUtc.Year > 1601 ? i.CreationTimeUtc.ToString("o") : null,
                i.LastWriteTimeUtc.ToString("o"), i.Attributes.ToString(),
                i.LastAccessTimeUtc.Year > 1601 ? i.LastAccessTimeUtc.ToString("o") : null,
                Acl: aclEntries, LinkTarget: link, IdentityToken: identityToken, PermissionsStatus: "NotApplicable",
                SecurityStatus: securityStatus,
                CanEditAttributes: OperatingSystem.IsWindows() && link is null && nativeIdentity is not null,
                CanEditAcl: securityStatus == "Available" && link is null && nativeIdentity is not null, IsSymbolicLink: link is not null,
                IsWindows: OperatingSystem.IsWindows());
        }
        FilesystemItem? Item() => Directory.Exists(path) ? Describe(new DirectoryInfo(path)) :
            File.Exists(path) ? Describe(new FileInfo(path)) : null;
        string? Hash()
        {
            if (!File.Exists(path)) return null;
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        FilesystemResult Result(string? parent = null, FilesystemItem[]? items = null) =>
            new(Environment.UserName, true, null, null, path, parent, items, Item(), null, Hash());
        void CheckAncestors(string target)
        {
            for (var dir = Path.GetDirectoryName(target); dir is not null; dir = Path.GetDirectoryName(dir))
            {
                if (Directory.Exists(dir) && File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Links and junctions cannot be traversed for mutations.");
                if (Path.GetDirectoryName(dir) == dir) break;
            }
        }
        void CheckTree(string source)
        {
            var pending = new Stack<string>();
            pending.Push(source);
            var count = 0;
            while (pending.TryPop(out var current))
            {
                token.ThrowIfCancellationRequested();
                if (++count > 10000) throw new IOException("Directory exceeds the operation limit.");
                var attributes = File.GetAttributes(current);
                if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Links and junctions cannot be modified.");
                if (attributes.HasFlag(FileAttributes.Directory))
                    foreach (var child in Directory.EnumerateFileSystemEntries(current)) pending.Push(child);
            }
        }
        void Copy(string source, string destination)
        {
            token.ThrowIfCancellationRequested();
            if (Directory.Exists(source))
            {
                Directory.CreateDirectory(destination);
                foreach (var child in Directory.EnumerateFileSystemEntries(source))
                    Copy(child, Path.Combine(destination, Path.GetFileName(child)));
            }
            else File.Copy(source, destination, false);
        }
        switch (request.Operation)
        {
            case "list":
                var dir = new DirectoryInfo(path);
                var entries = dir.EnumerateFileSystemInfos().Take(2001).Select(Describe).ToArray();
                if (entries.Length > 2000) throw new IOException("Directory exceeds the listing limit.");
                return Result(dir.Parent?.FullName, entries);
            case "stat": return Result();
            case "properties": return Result();
            case "applyProperties":
                var current = Item() ?? throw new IOException("Item no longer exists.");
                if (string.IsNullOrWhiteSpace(request.ExpectedIdentity) || current.IdentityToken != request.ExpectedIdentity)
                    throw new IOException("Properties changed since they were loaded. Refresh and review the current values.");
                if (current.IsSymbolicLink == true) throw new IOException("Properties cannot be changed through a symbolic link.");
                if (request.UnixModeValue is not null) throw new PlatformNotSupportedException("Unix permissions are unavailable for the local Windows filesystem.");
                if ((request.AttributesToSet?.Length > 0 || request.AttributesToClear?.Length > 0) && current.CanEditAttributes != true)
                    throw new IOException("Native file identity could not be verified for safe attribute editing.");
                if (request.AclChanges?.Length > 0 && current.CanEditAcl != true)
                    throw new IOException("Native file identity could not be verified for safe ACL editing.");
                var supported = new Dictionary<string, FileAttributes>(StringComparer.Ordinal)
                {
                    [nameof(FileAttributes.ReadOnly)] = FileAttributes.ReadOnly,
                    [nameof(FileAttributes.Hidden)] = FileAttributes.Hidden,
                    [nameof(FileAttributes.Archive)] = FileAttributes.Archive,
                    [nameof(FileAttributes.System)] = FileAttributes.System,
                    [nameof(FileAttributes.NotContentIndexed)] = FileAttributes.NotContentIndexed
                };
                var attributes = File.GetAttributes(path);
                foreach (var name in request.AttributesToSet ?? [])
                {
                    if (!supported.TryGetValue(name, out var flag)) throw new IOException("Unsupported native attribute.");
                    attributes |= flag;
                }
                foreach (var name in request.AttributesToClear ?? [])
                {
                    if (!supported.TryGetValue(name, out var flag)) throw new IOException("Unsupported native attribute.");
                    attributes &= ~flag;
                }
                File.SetAttributes(path, attributes);
                if (request.AclChanges is { Length: > 0 } aclChanges)
                {
                    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Local ACL editing requires Windows.");
                    ApplyWindowsAcl(path, aclChanges);
                }
                var actual = Item() ?? throw new IOException("Item disappeared after the attribute change.");
                var actualAttributes = File.GetAttributes(path);
                foreach (var name in request.AttributesToSet ?? [])
                    if ((actualAttributes & supported[name]) == 0) throw new IOException("Native attributes could not be confirmed by read-back.");
                foreach (var name in request.AttributesToClear ?? [])
                    if ((actualAttributes & supported[name]) != 0) throw new IOException("Native attributes could not be confirmed by read-back.");
                if (request.AclChanges is { Length: > 0 } requestedAclChanges)
                {
                    foreach (var change in requestedAclChanges)
                    {
                        var exists = actual.Acl?.Any(entry => entry.IdentityId == change.IdentityId &&
                            entry.Type == change.Type && entry.Rights == change.Rights &&
                            entry.InheritanceFlags == (change.InheritanceFlags ?? "None") &&
                            entry.PropagationFlags == (change.PropagationFlags ?? "None")) == true;
                        if (change.Action == "Add" && !exists || change.Action == "Remove" && exists)
                            throw new IOException("The access entry change could not be confirmed by read-back.");
                    }
                }
                return Result();
            case "newFile":
                CheckAncestors(path);
                using (File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                break;
            case "newFolder":
                CheckAncestors(path);
                if (File.Exists(path) || Directory.Exists(path)) throw new IOException("Destination exists.");
                Directory.CreateDirectory(path);
                break;
            case "save":
                CheckAncestors(path);
                if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Linked files cannot be replaced.");
                var bytes = Convert.FromBase64String(request.Data ?? throw new IOException("Missing content."));
                if (Hash() != request.ExpectedHash) throw new IOException("Destination changed.");
                var temporary = Path.Combine(Path.GetDirectoryName(path)!, ".ps7sd-" + Guid.NewGuid().ToString("N") + ".tmp");
                var created = false;
                try
                {
                    using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        created = true;
                        stream.Write(bytes);
                        stream.Flush(true);
                    }
                    token.ThrowIfCancellationRequested();
                    if (Hash() != request.ExpectedHash) throw new IOException("Destination changed before replacement.");
                    if (request.ExpectedHash is null) File.Move(temporary, path);
                    else File.Replace(temporary, path, null);
                    created = false;
                    if (Hash() != Convert.ToHexString(SHA256.HashData(bytes))) throw new IOException("Write could not be confirmed.");
                }
                finally { if (created && File.Exists(temporary)) File.Delete(temporary); }
                break;
            case "copy":
            case "move":
            case "delete":
                if (string.Equals(Path.GetPathRoot(path), path, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Filesystem roots are protected.");
                CheckAncestors(path);
                CheckTree(path);
                if (request.ExpectedHash is { } expected && expected != Hash()) throw new IOException("Source changed.");
                if (request.Operation == "delete")
                {
                    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The local Recycle Bin requires Windows.");
                    if (Directory.Exists(path)) Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    else Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    if (File.Exists(path) || Directory.Exists(path))
                        throw new OperationCanceledException("Deletion was not confirmed.");
                    break;
                }
                var destination = request.Destination is { } d && Path.IsPathFullyQualified(d) ? Path.GetFullPath(d) :
                    throw new IOException("An absolute destination is required.");
                CheckAncestors(destination);
                var prefix = Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar;
                if (destination.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                    destination.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    File.Exists(destination) || Directory.Exists(destination))
                    throw new IOException("Destination exists or is inside the source.");
                if (request.Operation == "copy") Copy(path, destination);
                else if (Directory.Exists(path)) Directory.Move(path, destination);
                else File.Move(path, destination);
                break;
            default: throw new IOException("Unsupported filesystem operation.");
        }
        return Result();
    }

    [SupportedOSPlatform("windows")]
    private static (string Sddl, FilesystemAclEntry[] Entries) ReadWindowsAcl(FileSystemInfo info)
    {
        FileSystemSecurity security = info is DirectoryInfo directory
            ? directory.GetAccessControl(AccessControlSections.All)
            : ((FileInfo)info).GetAccessControl(AccessControlSections.All);
        var sddl = security.GetSecurityDescriptorSddlForm(AccessControlSections.All);
        var entries = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(rule =>
            {
                var sid = rule.IdentityReference.Value;
                string name;
                try { name = rule.IdentityReference.Translate(typeof(NTAccount)).Value; }
                catch { name = sid; }
                return new FilesystemAclEntry(name, rule.AccessControlType.ToString(), rule.FileSystemRights.ToString(),
                    rule.IsInherited, sid, rule.InheritanceFlags.ToString(), rule.PropagationFlags.ToString());
            }).ToArray();
        return (sddl, entries);
    }

    [SupportedOSPlatform("windows")]
    private static void ApplyWindowsAcl(string path, FilesystemAclChange[] changes)
    {
        FileSystemSecurity security = Directory.Exists(path)
            ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.All)
            : new FileInfo(path).GetAccessControl(AccessControlSections.All);
        foreach (var change in changes)
        {
            IdentityReference identity = change.IdentityId is { Length: > 0 } sid
                ? new SecurityIdentifier(sid)
                : new NTAccount(change.Identity);
            if (change.Type is not ("Allow" or "Deny")) throw new IOException("Unsupported Windows access type.");
            var rights = Enum.Parse<FileSystemRights>(change.Rights, ignoreCase: false);
            var inheritance = Enum.Parse<InheritanceFlags>(change.InheritanceFlags ?? "None", ignoreCase: false);
            var propagation = Enum.Parse<PropagationFlags>(change.PropagationFlags ?? "None", ignoreCase: false);
            var accessType = Enum.Parse<AccessControlType>(change.Type, ignoreCase: false);
            var rule = new FileSystemAccessRule(identity, rights, inheritance, propagation, accessType);
            if (change.Action == "Add") security.AddAccessRule(rule);
            else if (change.Action == "Remove")
            {
                if (change.IdentityId is null) throw new IOException("An explicit access entry identity is required.");
                var matches = security.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                    .Where(existing => existing.IdentityReference.Value == change.IdentityId &&
                        existing.AccessControlType == accessType && existing.FileSystemRights == rights &&
                        existing.InheritanceFlags == inheritance && existing.PropagationFlags == propagation).ToArray();
                if (matches.Length != 1) throw new IOException("The selected access entry changed or is ambiguous.");
                security.RemoveAccessRuleSpecific(matches[0]);
            }
            else throw new IOException("Unsupported access control operation.");
        }
        if (Directory.Exists(path)) new DirectoryInfo(path).SetAccessControl((DirectorySecurity)security);
        else new FileInfo(path).SetAccessControl((FileSecurity)security);
    }

    [SupportedOSPlatform("windows")]
    private static string GetWindowsFileIdentity(string path)
    {
        using var handle = CreateFile(path, 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var info = new NativeFileIdInfo { FileId = new byte[16] };
        if (!GetFileInformationByHandleEx(handle, 18, ref info, (uint)Marshal.SizeOf<NativeFileIdInfo>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return info.VolumeSerialNumber.ToString("X16") + ":" + Convert.ToHexString(info.FileId);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileIdInfo
    {
        public ulong VolumeSerialNumber;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] FileId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "GetFileInformationByHandleEx")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
        ref NativeFileIdInfo info, uint size);
}

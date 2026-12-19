// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.PowerShell.EditorServices.Server
{
    // Fixed script executed by the existing serialized host pipeline. All user data
    // is passed as one argument. No path is interpolated into executable source.
    internal static class RemoteFilesystemBridge
    {
        internal static string GetFilesystemFailureKind(System.Exception exception)
        {
            const string partialCopyPrefix = "Copy failed after creating the destination;";
            if (exception.Message.StartsWith(partialCopyPrefix, System.StringComparison.Ordinal))
            {
                System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(
                    exception.Message, "Diagnostics=Stage=([A-Za-z]+);Type=([A-Za-z0-9]+);Safety=([A-Za-z]+)");
                if (!match.Success)
                {
                    return "PartialCopy";
                }
                string stage = match.Groups[1].Value switch
                {
                    "Enumerate" => "ENM",
                    "CreateDirectory" => "CDR",
                    "SetPrivateDirectory" => "SPD",
                    "CopyDirectoryChildren" => "CCD",
                    "PreserveDirectoryMetadata" => "PDM",
                    "SetLinuxDirectoryOwner" => "LDO",
                    "SetLinuxDirectoryMode" => "LDM",
                    "SetLinuxDirectoryAcl" => "LDA",
                    "SetLinuxDirectoryXattrs" => "LDX",
                    "SetLinuxDirectoryTime" => "LDT",
                    "CreateFile" => "CDF",
                    "SetPrivateFile" => "SPF",
                    "TransferContent" => "XFR",
                    "PreserveFileMetadata" => "PFM",
                    "VerifyWindowsPrivateDacl" => "VWD",
                    "SetWindowsCopyAttributes" => "SWA",
                    _ => "OP"
                };
                string failureType = match.Groups[2].Value switch
                {
                    "UnauthorizedAccessException" => "UAX",
                    "IOException" => "IOE",
                    "SecurityException" => "SEC",
                    "InvalidOperationException" => "INV",
                    _ => match.Groups[2].Value.Length > 16
                        ? match.Groups[2].Value.Substring(0, 16)
                        : match.Groups[2].Value
                };
                string safety = match.Groups[3].Value switch
                {
                    "VerifiedPrivate" => "VP",
                    "Reprotected" => "RP",
                    "NotPresent" => "NP",
                    "Substituted" => "SUB",
                    "OwnerChanged" => "OC",
                    "OwnerUnknown" => "OU",
                    "VerificationFailed" => "VF",
                    "ProtectionFailed" => "PF",
                    _ => "UN"
                };
                return "PartialCopy" + stage + failureType + safety;
            }
            return exception.Message switch
        {
            "Properties changed since they were loaded. Refresh and review the current values." => "StaleIdentity",
            "Destination changed." => "StaleContent",
            "Destination is inside the source." => "UnsafeDestination",
            "Save replaced the destination but post-replacement verification failed." => "PostReplaceVerification",
            "macOS directory Copy is unavailable until native recursive metadata preservation is qualified." => "UnsupportedMacDirectoryCopy",
            "Native file identity could not be verified for safe attribute editing." => "UnverifiedNativeIdentity",
            "Native attributes could not be confirmed by read-back." => "AttributeReadBack",
            "Unsupported native attribute." => "UnsupportedAttribute",
            "Windows native attributes do not apply to this platform." => "PlatformMismatch",
            "Item no longer exists." => "MissingItem",
            "Properties cannot be changed through a symbolic link." => "SymbolicLink",
            "Native ACL retrieval failed." => "NativeAclRead",
            "Native ACL identity construction failed." => "NativeAclIdentity",
            "Native ACL enum parsing failed." => "NativeAclEnum",
            "Native ACL rule construction failed." => "NativeAclRule",
            "Native ACL rule mutation failed." => "NativeAclMutation",
            "Native ACL persistence failed." => "NativeAclPersist",
            "The requested Linux principal does not exist on the remote system." => "NativePrincipalNotFound",
            "Native principal name lookup is unsupported because getent is not installed." => "NativePrincipalLookupUnsupported",
            "Native ACL read-back retrieval failed after mutation." => "NativeAclReadBackRetrieval",
            "The access entry could not be confirmed by read-back." => "NativeAclReadBack",
            _ => exception.GetType().Name
        };
        }

        internal const string Script = @"
param([string] $requestJson)
$ErrorActionPreference = 'Stop'
$r = ConvertFrom-Json -InputObject $requestJson
$user = [Environment]::UserName
$windows = [IO.Path]::DirectorySeparatorChar -eq '\'
if ($windows) { $user = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value }
$remoteOperatingSystem = if ($windows) { 'Windows' } elseif ($PSVersionTable.OS -match 'Darwin') { 'macOS' } elseif ($PSVersionTable.OS -match 'Linux') { 'Linux' } else { 'Unix' }
if ($r.operation -ne 'capabilities' -and $r.user -cne $user) { throw 'Remote security context changed.' }
function FullPath([string] $p) {
    if ([string]::IsNullOrWhiteSpace($p) -or ![IO.Path]::IsPathRooted($p)) { throw 'An absolute filesystem path is required.' }
    return [IO.Path]::GetFullPath($p)
}
function NativeFileKind([string] $p) {
    if ($windows) {
        if ([IO.Directory]::Exists($p)) { return 'Directory' }
        if ([IO.File]::Exists($p)) { return 'Regular File' }
        return 'Missing'
    }
    if (!(Get-Command stat -ErrorAction SilentlyContinue)) { return 'Unknown' }
    try {
        $kind = if ($remoteOperatingSystem -eq 'macOS') { @(& stat -f '%HT' $p 2>$null) }
            else { @(& stat --format='%F' -- $p 2>$null) }
        $kind = @($kind)
        if ($LASTEXITCODE -eq 0 -and $kind.Count -eq 1) { return [string]$kind[0] }
    } catch { }
    return 'Unknown'
}
function AssertRegularFile([string] $p) {
    $kind = NativeFileKind $p
    if ($kind -notmatch '^(?i:regular file)$') { throw 'The operation requires a regular file.' }
}
function HashFile([string] $p) {
    if (![IO.File]::Exists($p)) { return $null }
    AssertRegularFile $p
    $info = New-Object IO.FileInfo($p)
    # Metadata/stat and clipboard preflight must not read arbitrary large files.
    # Remote document transfer remains explicitly bounded at one MiB.
    if ($info.Length -gt 1048576) { return $null }
    $sha = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.File]::OpenRead($p)
    try { return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
    finally { $stream.Dispose(); $sha.Dispose() }
}
function ItemInfo($i) {
    $length = $null
    if (!$i.PSIsContainer -and $i -is [IO.FileInfo]) { $length = $i.Length }
    return @{ name=$i.Name; path=$i.FullName; directory=($i -is [IO.DirectoryInfo]);
        length=$length; created=$i.CreationTimeUtc.ToString('o'); modified=$i.LastWriteTimeUtc.ToString('o');
        attributes=$i.Attributes.ToString() }
}
    function NativeAccountName([string] $kind, [string] $id) {
        $database = if ($kind -eq 'user') { 'passwd' } else { 'group' }
        if (!(Get-Command getent -ErrorAction SilentlyContinue)) { return $id }
        try {
            $records = @(& getent $database $id 2>$null)
            if ($LASTEXITCODE -eq 0 -and $records.Count -eq 1) {
                $fields = $records[0] -split ':', 4
                if ($fields.Count -ge 3 -and $fields[2] -ceq $id) { return $fields[0] }
            }
        } catch { }
        return $id
    }
    function ConvertFrom-NativeAclLines([string[]] $lines) {
        $entries = [Collections.Generic.List[object]]::new()
        foreach ($line in $lines) {
            if ([string]::IsNullOrWhiteSpace($line) -or $line.StartsWith('#')) { continue }
            $effectiveMatch = [regex]::Match($line, '\s+#effective:(?<effective>[r-][w-][x-])\s*$')
            $entryLine = if ($effectiveMatch.Success) { $line.Substring(0, $effectiveMatch.Index) } else { $line }
            $match = [regex]::Match($entryLine, '^(?<default>default:)?(?<kind>user|group|mask|other):(?<id>[^:]*):(?<rights>[r-][w-][x-])$')
            if (!$match.Success) { throw 'Native ACL output contained an unrecognized entry.' }
            $isDefault = $match.Groups['default'].Success
            $kind = $match.Groups['kind'].Value
            $id = $match.Groups['id'].Value
            $rights = $match.Groups['rights'].Value
            $identityId = if ($id -match '^[0-9]+$') { $id } else { $null }
            $identity = $kind
            if ($id.Length -gt 0) {
                $displayId = if ($identityId) { NativeAccountName $kind $identityId } else { $id }
                $identity += ':' + $displayId
                if ($identityId -and $displayId -cne $identityId) { $identity += ' (ID ' + $identityId + ')' }
            }
            $effectiveRights = if ($effectiveMatch.Success) { $effectiveMatch.Groups['effective'].Value } else { $rights }
            $entries.Add(@{ identity=$identity; identityId=$identityId; type=if ($isDefault) { 'Default' } else { $kind.ToUpperInvariant() }; rights=$rights; effectiveRights=$effectiveRights; isInherited=$isDefault })
        }
        return $entries.ToArray()
    }
    function Resolve-NativeAclIdentity($edit) {
        if ($edit.identityId -match '^[0-9]+$') { return $edit.identityId }
        if ($edit.action -eq 'Remove') { throw 'A numeric native identity is required to remove an ACL entry.' }
        $principal = [string]$edit.identity
        if ([string]::IsNullOrWhiteSpace($principal) -or $principal -match '[\x00-\x1F:]') { throw 'The Linux principal name is invalid.' }
        if (!(Get-Command getent -ErrorAction SilentlyContinue)) { throw 'Native principal name lookup is unsupported because getent is not installed.' }
        $database = if ($edit.type -eq 'User') { 'passwd' } else { 'group' }
        try { $records = @(& getent $database $principal 2>$null) } catch { throw 'Native principal name lookup failed.' }
        if ($LASTEXITCODE -ne 0 -or $records.Count -ne 1) { throw 'The requested Linux principal does not exist on the remote system.' }
        $fields = $records[0] -split ':', 4
        if ($fields.Count -lt 3 -or $fields[0] -cne $principal -or $fields[2] -notmatch '^[0-9]+$') { throw 'The requested Linux principal could not be resolved on the remote system.' }
        return $fields[2]
    }
    function New-ResolvedNativeAclChange($edit, [string] $identityId) {
        return @{ action=[string]$edit.action; type=([string]$edit.type).ToUpperInvariant(); identityId=$identityId; rights=[string]$edit.rights }
    }
    function Assert-NativeAclMutation($beforeEntries, $afterEntries, $changes, [bool] $isWindowsPlatform) {
        if (!$isWindowsPlatform -and $changes.Count -gt 0 -and !$afterEntries) { throw 'Native ACL read-back retrieval failed after mutation.' }
        foreach ($edit in $changes) {
            if ($edit.action -eq 'Add') {
                if ($isWindowsPlatform) {
                    $expectedRights = [int64][Enum]::Parse([Security.AccessControl.FileSystemRights], $edit.rights)
                    $matchingEntry = @($afterEntries | Where-Object {
                        $_.IdentityId -eq $edit.identityId -and $_.Type -eq $edit.type -and
                        (([int64][Enum]::Parse([Security.AccessControl.FileSystemRights], $_.rights) -band $expectedRights) -eq $expectedRights)
                    })
                } else {
                    $matchingEntry = @($afterEntries | Where-Object {
                        $_.IdentityId -ceq $edit.identityId -and $_.Type -ceq $edit.type -and
                        $_.Rights -ceq $edit.rights -and !$_.IsInherited
                    })
                }
                if ($matchingEntry.Count -ne 1) { throw 'The access entry could not be confirmed by read-back.' }
            }
            if ($edit.action -eq 'Remove' -and ($afterEntries | Where-Object {
                $_.IdentityId -ceq $edit.identityId -and $_.Type -ceq $edit.type -and !$_.IsInherited
            })) { throw 'The access entry removal could not be confirmed by read-back.' }
        }
        if (!$isWindowsPlatform -and $changes.Count -gt 0) {
            foreach ($priorEntry in $beforeEntries | Where-Object { $_.type -ne 'MASK' -and !($_.type -eq 'Default' -and $_.identity -like 'mask*') }) {
                $isTarget = @($changes | Where-Object {
                    !$priorEntry.isInherited -and $_.type -eq $priorEntry.type -and $_.identityId -ceq $priorEntry.identityId
                }).Count -gt 0
                if ($isTarget) { continue }
                $preserved = @($afterEntries | Where-Object {
                    $_.type -ceq $priorEntry.type -and $_.IdentityId -ceq $priorEntry.identityId -and
                    $_.Identity -ceq $priorEntry.identity -and $_.Rights -ceq $priorEntry.rights -and
                    $_.IsInherited -eq $priorEntry.isInherited
                })
                if ($preserved.Count -ne 1) { throw 'An unrelated native ACL entry changed during the requested operation.' }
            }
            foreach ($scope in @('Access', 'Default')) {
                $scopeEntries = if ($scope -eq 'Access') { @($afterEntries | Where-Object { !$_.IsInherited }) } else { @($afterEntries | Where-Object { $_.IsInherited }) }
                $hasNamedEntries = @($scopeEntries | Where-Object {
                    $null -ne $_.IdentityId -and ($_.Type -in @('USER','GROUP') -or $_.Identity -match '^(user|group):')
                }).Count -gt 0
                $hasMask = @($scopeEntries | Where-Object { if ($scope -eq 'Access') { $_.Type -eq 'MASK' } else { $_.Type -eq 'Default' -and $_.Identity -like 'mask*' } }).Count -eq 1
                if ($hasNamedEntries -and !$hasMask) { throw 'The native ACL mask could not be confirmed after mutation.' }
            }
        }
    }
    function NativePropertyInfo([string] $p) {
    $i = Get-Item -LiteralPath $p -Force
    $link = $null
    try { $link = $i.LinkTarget } catch { }
    $mode = $null; $modeText = $null; $permissionText = $null
    $owner = $null; $ownerId = $null; $group = $null; $groupId = $null
    $aclEntries = @(); $securityStatus = 'Unsupported'; $permissionsStatus = 'Unsupported'; $canEditAcl = $false
    $nativeAclKind = if ($windows) { 'WindowsSecurityDescriptor' } elseif ($remoteOperatingSystem -eq 'Linux') { 'PosixAcl' }
        elseif ($remoteOperatingSystem -eq 'macOS') { 'DarwinExtendedAclUnqualified' } else { 'Unsupported' }
    $canEditAttributes = $false; $nativeIdentity = $null
    $canEditUnixMode = $false; $pathCaseSensitive = $null
    $securityIdentity = $null; $unixIdentity = $null; $unixAclAvailable = $false; $hardLinkCount = $null
    if ($windows) {
        try {
            if (-not ('ScriptDeskWorkspaceNativeIdentity' -as [type])) {
                $nativeIdentityType = @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public static class ScriptDeskWorkspaceNativeIdentity {
    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo { public ulong VolumeSerialNumber; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] FileId; }
    [DllImport(""kernel32.dll"", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = ""CreateFileW"")]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport(""kernel32.dll"", SetLastError = true, EntryPoint = ""GetFileInformationByHandleEx"")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, ref FileIdInfo info, uint size);
    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInfo {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileCaseSensitiveInfo { public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes {
        public int Length;
        public IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle;
    }
    [DllImport(""kernel32.dll"", SetLastError = true, EntryPoint = ""GetFileInformationByHandle"")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInfo info);
    [DllImport(""kernel32.dll"", SetLastError = true, EntryPoint = ""GetFileInformationByHandleEx"")]
    private static extern bool GetCaseSensitiveInfo(SafeFileHandle handle, int informationClass, ref FileCaseSensitiveInfo info, uint size);
    [DllImport(""advapi32.dll"", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = ""ConvertStringSecurityDescriptorToSecurityDescriptorW"")]
    private static extern bool ConvertSecurityDescriptor(string descriptor, uint revision, out IntPtr securityDescriptor, out uint size);
    [DllImport(""kernel32.dll"", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = ""CreateDirectoryW"")]
    private static extern bool CreateDirectoryWithSecurity(string path, ref SecurityAttributes securityAttributes);
    [DllImport(""kernel32.dll"", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = ""CreateFileW"")]
    private static extern SafeFileHandle CreateFileWithSecurity(string path, uint access, uint share, ref SecurityAttributes securityAttributes, uint creation, uint flags, IntPtr template);
    [DllImport(""kernel32.dll"", SetLastError = true, EntryPoint = ""LocalFree"")]
    private static extern IntPtr LocalFree(IntPtr memory);
    private static IntPtr BuildPrivateSecurityAttributes(string sid, bool directory, out SecurityAttributes attributes) {
        if (String.IsNullOrWhiteSpace(sid)) throw new ArgumentException(""A current user SID is required."", ""sid"");
        IntPtr descriptor;
        uint size;
        string inheritance = directory ? ""OICI;"" : "";"";
        string sddl = ""O:"" + sid + ""D:P(A;"" + inheritance + ""FA;;;"" + sid + "")"";
        if (!ConvertSecurityDescriptor(sddl, 1, out descriptor, out size))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        attributes = new SecurityAttributes {
            Length = Marshal.SizeOf(typeof(SecurityAttributes)),
            SecurityDescriptor = descriptor,
            InheritHandle = false
        };
        return descriptor;
    }
    public static void CreatePrivateDirectoryExclusive(string path, string sid) {
        SecurityAttributes attributes;
        IntPtr descriptor = BuildPrivateSecurityAttributes(sid, true, out attributes);
        try {
            if (!CreateDirectoryWithSecurity(path, ref attributes))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        } finally { LocalFree(descriptor); }
    }
    public static void CreatePrivateFileExclusive(string path, string sid) {
        SecurityAttributes attributes;
        IntPtr descriptor = BuildPrivateSecurityAttributes(sid, false, out attributes);
        try {
            using (SafeFileHandle handle = CreateFileWithSecurity(path, 0x40000000, 0, ref attributes, 1, 0x80, IntPtr.Zero)) {
                if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        } finally { LocalFree(descriptor); }
    }
    public static string Get(string path) {
        SafeFileHandle handle = CreateFile(path, 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        try {
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            FileIdInfo info = new FileIdInfo { FileId = new byte[16] };
            if (!GetFileInformationByHandleEx(handle, 18, ref info, (uint)Marshal.SizeOf(typeof(FileIdInfo))))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return info.VolumeSerialNumber.ToString(""X16"") + "":"" + BitConverter.ToString(info.FileId).Replace(""-"", """");
        } finally { handle.Dispose(); }
    }
    public static uint GetLinkCount(string path) {
        SafeFileHandle handle = CreateFile(path, 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        try {
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            ByHandleFileInfo info;
            if (!GetFileInformationByHandle(handle, out info)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return info.NumberOfLinks;
        } finally { handle.Dispose(); }
    }
    public static bool? IsCaseSensitive(string directory) {
        SafeFileHandle handle = CreateFile(directory, 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        try {
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            FileCaseSensitiveInfo info = new FileCaseSensitiveInfo();
            if (!GetCaseSensitiveInfo(handle, 23, ref info, (uint)Marshal.SizeOf(typeof(FileCaseSensitiveInfo)))) {
                int error = Marshal.GetLastWin32Error();
                if (error == 1 || error == 50 || error == 87) return null;
                throw new Win32Exception(error);
            }
            return (info.Flags & 1) != 0;
        } finally { handle.Dispose(); }
    }
}
'@
                Add-Type -TypeDefinition $nativeIdentityType -ErrorAction Stop
            }
            $nativeIdentity = [ScriptDeskWorkspaceNativeIdentity]::Get($p)
            $hardLinkCount = [ScriptDeskWorkspaceNativeIdentity]::GetLinkCount($p)
            $parentPath = [IO.Path]::GetDirectoryName($p)
            if (!$parentPath) { $parentPath = [IO.Path]::GetPathRoot($p) }
            try { if ($parentPath) { $pathCaseSensitive = [ScriptDeskWorkspaceNativeIdentity]::IsCaseSensitive($parentPath) } }
            catch { $pathCaseSensitive = $null }
            $canEditAttributes = !$link
        } catch { $nativeIdentity = $null }
        try {
            $security = Get-Acl -LiteralPath $p -ErrorAction Stop
            $securityIdentity = $security.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::All)
            $owner = $security.Owner
            try { $ownerId = $security.GetOwner([Security.Principal.SecurityIdentifier]).Value } catch { }
            try { $groupId = $security.GetGroup([Security.Principal.SecurityIdentifier]).Value } catch { }
            $aclEntries = @($security.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]) | ForEach-Object {
                $sid = $_.IdentityReference.Value
                $name = try { $_.IdentityReference.Translate([Security.Principal.NTAccount]).Value } catch { $sid }
                @{ identity=$name; identityId=$sid; type=$_.AccessControlType.ToString();
                    rights=$_.FileSystemRights.ToString(); isInherited=$_.IsInherited;
                    inheritanceFlags=$_.InheritanceFlags.ToString(); propagationFlags=$_.PropagationFlags.ToString() }
            })
            $securityStatus = 'Available'
            $canEditAcl = !$link -and $null -ne $nativeIdentity
        } catch [UnauthorizedAccessException] { $securityStatus = 'AccessDenied' }
          catch { $securityStatus = 'RetrievalFailed' }
    } else {
        try {
            $mode = [int]$i.UnixFileMode
            $modeText = [Convert]::ToString($mode, 8).PadLeft(3, '0')
            $permissionText = ''
            foreach ($bit in @(0x100,0x80,0x40,0x20,0x10,0x8,0x4,0x2,0x1)) {
                $index = $permissionText.Length
                $permissionText += if (($mode -band $bit) -ne 0) { @('r','w','x')[$index % 3] } else { '-' }
            }
            $permissionsStatus = 'Available'
        } catch { $permissionsStatus = 'Unsupported' }
        if (Get-Command stat -ErrorAction SilentlyContinue) {
            try {
                $stat = if ($remoteOperatingSystem -eq 'macOS') {
                    @(& stat -f '%u|%Su|%g|%Sg|%d|%i|%l' $p 2>$null)
                } else {
                    @(& stat --format='%u|%U|%g|%G|%d|%i|%h' -- $p 2>$null)
                }
                $stat = @($stat)
                if ($LASTEXITCODE -eq 0 -and $stat.Count -eq 1) {
                    $parts = $stat[0] -split '\|', 7
                    if ($parts.Count -eq 7) {
                        $ownerId=$parts[0]; $owner=$parts[1]; $groupId=$parts[2]; $group=$parts[3]
                        $unixIdentity = $parts[4] + ':' + $parts[5]
                        $hardLinkCount = [long]$parts[6]
                    }
                }
            } catch { }
        }
        $pathCaseSensitive = GetFilesystemCaseSensitivity $p
        $canEditUnixMode = !$link -and $permissionsStatus -eq 'Available' -and $null -ne $unixIdentity
        # POSIX ACL text and chmod/setfacl semantics are not equivalent to
        # Darwin's ordered allow/deny ACL model. Keep that capability unavailable
        # on macOS until a native Darwin implementation has been qualified.
        if ($remoteOperatingSystem -eq 'Linux' -and (Get-Command getfacl -ErrorAction SilentlyContinue)) {
            try {
                $aclText = @(& getfacl --omit-header --numeric --absolute-names -- $p 2>$null)
                if ($LASTEXITCODE -eq 0) {
                $aclEntries = @(ConvertFrom-NativeAclLines $aclText)
                    $securityStatus = 'Available'
                    $unixAclAvailable = $true
                } else { $securityStatus = 'RetrievalFailed' }
            } catch { $securityStatus = 'RetrievalFailed' }
        }
        $canEditAcl = !$link -and $unixAclAvailable -and $null -ne $unixIdentity -and
            (Get-Command setfacl -ErrorAction SilentlyContinue) -ne $null
    }
    $created = if ($i.CreationTimeUtc.Year -gt 1601) { $i.CreationTimeUtc.ToString('o') } else { $null }
    $identityData = @{ path=$i.FullName; directory=($i -is [IO.DirectoryInfo]);
        length=if ($i -is [IO.FileInfo]) { $i.Length } else { $null };
        created=$created; modified=$i.LastWriteTimeUtc.ToString('o');
        attributes=$i.Attributes.ToString(); link=$link; mode=$mode; ownerId=$ownerId; groupId=$groupId;
        nativeIdentity=if ($windows) { $nativeIdentity } else { $unixIdentity };
        security=$securityIdentity; acl=$aclEntries }
    $identityJson = ConvertTo-Json -InputObject $identityData -Depth 8 -Compress
    $identitySha = [Security.Cryptography.SHA256]::Create()
    try { $identityHash = [BitConverter]::ToString($identitySha.ComputeHash([Text.Encoding]::UTF8.GetBytes($identityJson))).Replace('-', '') }
    finally { $identitySha.Dispose() }
    $length = $null
    if ($i -is [IO.FileInfo]) { $length = $i.Length }
    $accessed = if ($i.LastAccessTimeUtc.Year -gt 1601) { $i.LastAccessTimeUtc.ToString('o') } else { $null }
    return @{ name=$i.Name; path=$i.FullName; directory=($i -is [IO.DirectoryInfo]); length=$length;
        created=$created; modified=$i.LastWriteTimeUtc.ToString('o');
        accessed=$accessed; attributes=$i.Attributes.ToString(); owner=$owner;
        ownerId=$ownerId; group=$group; groupId=$groupId; linkTarget=$link; isSymbolicLink=[bool]$link;
        unixMode=$modeText; unixModeValue=$mode; unixPermissions=$permissionText; acl=$aclEntries;
        identityToken=$identityHash; permissionsStatus=$permissionsStatus; securityStatus=$securityStatus;
        canEditAttributes=$canEditAttributes; canEditUnixMode=$canEditUnixMode; canEditAcl=$canEditAcl;
        isWindows=$windows; remoteOperatingSystem=$remoteOperatingSystem; nativeIdentity=if ($windows) { $nativeIdentity } else { $unixIdentity };
        hardLinkCount=$hardLinkCount; pathCaseSensitive=$pathCaseSensitive; nativeAclKind=$nativeAclKind }
}
function GetFilesystemCaseSensitivity([string] $p) {
    try {
        $item = Get-Item -LiteralPath $p -Force -ErrorAction Stop
        $directory = [IO.Path]::GetDirectoryName($p)
        if (!$directory) { $directory = [IO.Path]::GetPathRoot($p) }
        if (!$directory -or ![IO.Directory]::Exists($directory)) { return $null }
        $name = [string]$item.Name
        $letter = [regex]::Match($name, '[A-Za-z]')
        if (!$letter.Success) {
            $probe = [IO.DirectoryInfo]::new($directory).EnumerateFileSystemInfos() |
                Where-Object { [regex]::IsMatch($_.Name, '[A-Za-z]') } | Select-Object -First 1
            if ($null -eq $probe) { return $null }
            $name = [string]$probe.Name
            $letter = [regex]::Match($name, '[A-Za-z]')
        }
        $index = $letter.Index
        $alternateLetter = if ([char]::IsLower($name[$index])) { [char]::ToUpperInvariant($name[$index]) } else { [char]::ToLowerInvariant($name[$index]) }
        $alternateName = $name.Substring(0, $index) + $alternateLetter + $name.Substring($index + 1)
        if ($alternateName -ceq $name) { return $null }
        $alternatePath = [IO.Path]::Combine($directory, $alternateName)
        if (![IO.File]::Exists($alternatePath) -and ![IO.Directory]::Exists($alternatePath)) { return $true }
        $format = '%d|%i'
        if ($remoteOperatingSystem -eq 'macOS') {
            $original = @(& stat -f $format $p 2>$null); $originalExit = $LASTEXITCODE
            $alternate = @(& stat -f $format $alternatePath 2>$null); $alternateExit = $LASTEXITCODE
        } else {
            $original = @(& stat --format=$format -- $p 2>$null); $originalExit = $LASTEXITCODE
            $alternate = @(& stat --format=$format -- $alternatePath 2>$null); $alternateExit = $LASTEXITCODE
        }
        $original = @($original); $alternate = @($alternate)
        if ($originalExit -ne 0 -or $alternateExit -ne 0 -or $original.Count -ne 1 -or $alternate.Count -ne 1) { return $null }
        return ([string]$original[0] -cne [string]$alternate[0])
    } catch { return $null }
}
function SafeTree([string] $p) {
    $stack = New-Object 'System.Collections.Generic.Stack[string]'
    $stack.Push($p)
    $count = 0
    $rootDevice = $null
    $rootMountId = $null
    if (!$windows) {
        $rootDevice = NativeDevice $p
        if ([string]::IsNullOrEmpty($rootDevice)) { throw 'The filesystem device boundary could not be verified.' }
        if ($remoteOperatingSystem -eq 'Linux') {
            $rootMount = Get-LinuxMountForPath $p
            if ($null -eq $rootMount) { throw 'The Linux mount boundary could not be verified.' }
            $rootMountId = $rootMount.Id
            if ($p.TrimEnd('/') -eq $rootMount.Path.TrimEnd('/') -and $p -ne '/') { throw 'Mounted-volume roots are protected.' }
        } else {
            $parent = [IO.Directory]::GetParent($p)
            if ($null -ne $parent -and (NativeDevice $parent.FullName) -cne $rootDevice) { throw 'Mounted-volume roots are protected.' }
        }
    }
    while ($stack.Count -gt 0) {
        $current = $stack.Pop()
        $attr = [IO.File]::GetAttributes($current)
        if (($attr -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Links and junctions cannot be mutated.' }
        if (++$count -gt 10000) { throw 'Directory exceeds the operation limit.' }
        if (!$windows) {
            if ((NativeDevice $current) -cne $rootDevice) { throw 'Recursive operations cannot cross filesystem devices.' }
            if ($remoteOperatingSystem -eq 'Linux') {
                $currentMount = Get-LinuxMountForPath $current
                if ($null -eq $currentMount -or $currentMount.Id -ne $rootMountId) {
                    throw 'Recursive operations cannot cross mounted filesystems.'
                }
            }
        }
        if (($attr -band [IO.FileAttributes]::Directory) -ne 0) {
            foreach ($child in [IO.Directory]::EnumerateFileSystemEntries($current)) { $stack.Push($child) }
        }
    }
}
function NativeDevice([string] $p) {
    if ($remoteOperatingSystem -eq 'macOS') { $values = @(& stat -f '%d' $p 2>$null) }
    else { $values = @(& stat --format='%d' -- $p 2>$null) }
    if ($LASTEXITCODE -ne 0 -or $values.Count -ne 1 -or [string]::IsNullOrWhiteSpace([string]$values[0])) { return $null }
    return [string]$values[0]
}
function Get-LinuxMountTable([bool] $refresh = $false) {
    if ($refresh) { $script:RemoteLinuxMountTable = $null }
    if ($null -ne $script:RemoteLinuxMountTable) { return $script:RemoteLinuxMountTable }
    $mountFile = '/proc/self/mountinfo'
    if (![IO.File]::Exists($mountFile)) { return $null }
    $script:RemoteLinuxMountTable = @(foreach ($line in [IO.File]::ReadAllLines($mountFile)) {
        $fields = $line -split ' '
        if ($fields.Count -lt 6 -or $fields[0] -notmatch '^[0-9]+$') { continue }
        $mountPath = [regex]::Replace($fields[4], '\\([0-7]{3})', { param($match) [char][Convert]::ToInt32($match.Groups[1].Value, 8) })
        @{ Id=[string]$fields[0]; Path=$mountPath }
    })
    return $script:RemoteLinuxMountTable
}
function Get-LinuxMountForPath([string] $p, [bool] $refresh = $false) {
    $table = Get-LinuxMountTable $refresh
    if ($null -eq $table) { return $null }
    $matches = @($table | Where-Object { $p -eq $_.Path -or $p.StartsWith($_.Path.TrimEnd('/') + '/', [StringComparison]::Ordinal) })
    return $matches | Sort-Object { $_.Path.Length } -Descending | Select-Object -First 1
}
function Get-LinuxAclSnapshot([string] $p) {
    if (!(Get-Command getfacl -ErrorAction SilentlyContinue)) { throw 'Linux ACL preservation cannot be verified because getfacl is unavailable.' }
    $lines = @(& getfacl --omit-header --numeric --absolute-names -- $p 2>$null)
    if ($LASTEXITCODE -ne 0) { throw 'Linux ACL preservation could not be verified.' }
    return [string]::Join([string][char]10, @($lines | ForEach-Object { ([string]$_).Trim() } | Where-Object { $_.Length -gt 0 } | Sort-Object -CaseSensitive))
}
function Get-LinuxXattrSnapshot([string] $p) {
    if (!(Get-Command getfattr -ErrorAction SilentlyContinue)) { throw 'Linux extended security metadata cannot be verified because getfattr is unavailable.' }
    $lines = @(& getfattr --dump --match=- --encoding=hex --absolute-names -- $p 2>$null)
    if ($LASTEXITCODE -ne 0) { throw 'Linux extended security metadata could not be verified.' }
    $values = @($lines | ForEach-Object { ([string]$_).Trim() } | Where-Object { $_.Length -gt 0 -and !$_.StartsWith('#') } | Sort-Object -CaseSensitive)
    return [string]::Join([string][char]10, $values)
}
function Restore-LinuxPermissionSnapshot([string] $p, [string] $expectedIdentity, [int] $expectedMode, [string] $expectedAcl) {
    try {
        $current = NativePropertyInfo $p
        if ([string]::IsNullOrEmpty($expectedIdentity) -or $current.nativeIdentity -cne $expectedIdentity) { return $false }
        if ($null -ne $expectedAcl) {
            $aclLines = @($expectedAcl -split [string][char]10)
            $null = @($aclLines | & setfacl --set-file=- -- $p 2>$null)
            if ($LASTEXITCODE -ne 0) { return $false }
        }
        [IO.File]::SetUnixFileMode($p, [IO.UnixFileMode]$expectedMode)
        $restored = NativePropertyInfo $p
        if ($restored.nativeIdentity -cne $expectedIdentity -or $restored.unixModeValue -ne $expectedMode) { return $false }
        if ($null -ne $expectedAcl -and (Get-LinuxAclSnapshot $p) -cne $expectedAcl) { return $false }
        return $true
    } catch { return $false }
}
function Get-LinuxCopyMetadataSnapshot([string] $p) {
    $item = NativePropertyInfo $p
    if ([string]::IsNullOrEmpty($item.nativeIdentity) -or [string]::IsNullOrEmpty($item.ownerId) -or
        [string]::IsNullOrEmpty($item.groupId) -or $null -eq $item.unixModeValue -or
        $item.permissionsStatus -ne 'Available') {
        throw 'Linux Copy source identity, ownership, or mode could not be verified.'
    }
    return @{
        nativeIdentity=[string]$item.nativeIdentity
        ownerId=[string]$item.ownerId
        groupId=[string]$item.groupId
        mode=[int]$item.unixModeValue
        modified=[string]$item.modified
        length=$item.length
        directory=[bool]$item.directory
        acl=Get-LinuxAclSnapshot $p
        xattrs=Get-LinuxXattrSnapshot $p
    }
}
function Assert-LinuxCopySourceSnapshotStable($expected, [string] $p, [string] $failure) {
    $actual = Get-LinuxCopyMetadataSnapshot $p
    if ($actual.nativeIdentity -cne $expected.nativeIdentity -or $actual.ownerId -cne $expected.ownerId -or
        $actual.groupId -cne $expected.groupId -or $actual.mode -ne $expected.mode -or
        $actual.modified -cne $expected.modified -or $actual.length -ne $expected.length -or
        $actual.directory -ne $expected.directory -or $actual.acl -cne $expected.acl -or
        $actual.xattrs -cne $expected.xattrs) {
        throw $failure
    }
}
function Assert-LinuxCopyDestinationSnapshot($expected, [string] $p, [string] $createdIdentity, [string] $failure) {
    $actual = Get-LinuxCopyMetadataSnapshot $p
    if ([string]::IsNullOrEmpty($createdIdentity) -or $actual.nativeIdentity -cne $createdIdentity -or
        $actual.nativeIdentity -ceq $expected.nativeIdentity -or $actual.ownerId -cne $expected.ownerId -or
        $actual.groupId -cne $expected.groupId -or $actual.mode -ne $expected.mode -or
        $actual.modified -cne $expected.modified -or $actual.length -ne $expected.length -or
        $actual.directory -ne $expected.directory -or $actual.acl -cne $expected.acl -or
        $actual.xattrs -cne $expected.xattrs) {
        throw $failure
    }
}
function Assert-LinuxCopyUtilities {
    foreach ($name in @('cp','stat','getfacl','getfattr','setfacl','setfattr','chown','chmod','touch','mkdir','id')) {
        $command = Get-Command $name -CommandType Application -ErrorAction SilentlyContinue
        if ($null -eq $command) { throw ('Linux Copy requires the native ' + $name + ' utility.') }
    }
    $cpHelp = @(& cp --help 2>$null)
    $cpHelpText = [string]::Join([char]10, $cpHelp)
    if ($LASTEXITCODE -ne 0 -or ($cpHelpText -notmatch '--attributes-only') -or
        ($cpHelpText -notmatch '--preserve')) {
        throw 'Linux Copy requires GNU cp with attributes-only and preserve-all support.'
    }
}
function Assert-MacCopyUtilities {
    foreach ($name in @('cp','stat','xattr','ls','mkdir','id')) {
        if ($null -eq (Get-Command $name -CommandType Application -ErrorAction SilentlyContinue)) {
            throw ('macOS Copy requires the native ' + $name + ' utility.')
        }
    }
}
function PreserveLinuxDirectoryMetadata([string] $src, [string] $dst, $expected) {
    $script:RemoteCopyStage = 'SetLinuxDirectoryOwner'
    $null = @(& chown --reference=$src -- $dst 2>$null)
    if ($LASTEXITCODE -ne 0) { throw 'Linux Copy directory ownership could not be preserved.' }
    $script:RemoteCopyStage = 'SetLinuxDirectoryMode'
    $null = @(& chmod --reference=$src -- $dst 2>$null)
    if ($LASTEXITCODE -ne 0) { throw 'Linux Copy directory mode could not be preserved.' }

    $script:RemoteCopyStage = 'SetLinuxDirectoryAcl'
    $aclLines = @(& getfacl --omit-header --numeric --absolute-names -- $src 2>$null)
    if ($LASTEXITCODE -ne 0) { throw 'Linux Copy directory ACL could not be read for preservation.' }
    $null = @($aclLines | & setfacl --set-file=- -- $dst 2>$null)
    if ($LASTEXITCODE -ne 0) { throw 'Linux Copy directory ACL could not be preserved.' }

    $script:RemoteCopyStage = 'SetLinuxDirectoryXattrs'
    $xattrEntries = @(([string]$expected.xattrs -split [string][char]10) | Where-Object { $_.Length -gt 0 })
    $sourceNames = @($xattrEntries | ForEach-Object { ([string]$_).Split('=',2)[0] })
    $destinationXattrs = @(& getfattr --dump --match=- --encoding=hex --absolute-names -- $dst 2>$null)
    if ($LASTEXITCODE -ne 0) { throw 'Linux Copy destination extended metadata could not be inspected.' }
    $unexpectedNames = @($destinationXattrs | ForEach-Object {
        $line = ([string]$_).Trim()
        if ($line -and !$line.StartsWith('#') -and $line.Contains('=')) { $line.Substring(0,$line.IndexOf('=')) }
    } | Where-Object { $_ -and $_ -notin $sourceNames })
    foreach ($name in $unexpectedNames) {
        $null = @(& setfattr --remove --name $name -- $dst 2>$null)
        if ($LASTEXITCODE -ne 0) { throw 'An inherited Linux destination extended attribute could not be removed.' }
    }
    foreach ($entry in $xattrEntries) {
        $line = [string]$entry
        $separator = $line.IndexOf('=')
        if ($separator -le 0) { throw 'Linux Copy source extended metadata could not be parsed for preservation.' }
        $name = $line.Substring(0, $separator)
        $value = $line.Substring($separator + 1)
        $null = @(& setfattr --name=$name --value=$value -- $dst 2>$null)
        if ($LASTEXITCODE -ne 0) { throw 'Linux Copy directory extended security metadata could not be preserved.' }
    }

    $script:RemoteCopyStage = 'SetLinuxDirectoryTime'
    $null = @(& touch --no-dereference --reference=$src -- $dst 2>$null)
    if ($LASTEXITCODE -ne 0) { throw 'Linux Copy directory timestamps could not be preserved.' }
}
function Assert-CopySourceBoundary([string] $p) {
    $full = FullPath $p
    $root = $script:RemoteCopySourceRoot
    $rootPrefix = $root.TrimEnd([char[]]@([char]92,[char]47)) + [IO.Path]::DirectorySeparatorChar
    if ($full -cne $root -and !$full.StartsWith($rootPrefix, [StringComparison]::Ordinal)) {
        throw 'A source item escaped the Copy root.'
    }
    $attributes = [IO.File]::GetAttributes($full)
    if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Links and junctions cannot be copied.' }
    $info = NativePropertyInfo $full
    if ([string]::IsNullOrEmpty($info.nativeIdentity)) { throw 'A source item native identity could not be verified.' }
    if ($full -ceq $root -and $info.nativeIdentity -cne $script:RemoteCopySourceIdentity) {
        throw 'The Copy source was replaced after preflight.'
    }
    if (!$windows) {
        if ((NativeDevice $full) -cne $script:RemoteCopySourceDevice) {
            throw 'Recursive Copy cannot cross filesystem devices.'
        }
        if ($remoteOperatingSystem -eq 'Linux') {
            $mount = Get-LinuxMountForPath $full $true
            if ($null -eq $mount -or $mount.Id -cne $script:RemoteCopySourceMountId) {
                throw 'Recursive Copy cannot cross Linux mounted filesystems.'
            }
        }
    }
}
function Assert-CopyDestinationBoundary([string] $p) {
    $full = FullPath $p
    $root = $script:RemoteCopyDestinationRoot
    if ($full -ceq $root) {
        if (!$script:RemoteCopyDestinationCreated) {
            $parent = [IO.Path]::GetDirectoryName($root)
            $parentInfo = NativePropertyInfo $parent
            if ([string]::IsNullOrEmpty($parentInfo.nativeIdentity) -or
                $parentInfo.nativeIdentity -cne $script:RemoteCopyParentIdentity) {
                throw 'The Copy destination parent changed after preflight.'
            }
            return
        }
        $rootInfo = NativePropertyInfo $root
        if ([string]::IsNullOrEmpty($rootInfo.nativeIdentity) -or
            $rootInfo.nativeIdentity -cne $script:RemoteCopyDestinationIdentity) {
            throw 'The Copy destination root was substituted.'
        }
        return
    }
    if (!$full.StartsWith($root.TrimEnd([char[]]@([char]92,[char]47)) + [IO.Path]::DirectorySeparatorChar, [StringComparison]::Ordinal)) {
        throw 'A destination item escaped the Copy root.'
    }
    $rootInfo = NativePropertyInfo $root
    if ([string]::IsNullOrEmpty($rootInfo.nativeIdentity) -or
        $rootInfo.nativeIdentity -cne $script:RemoteCopyDestinationIdentity) {
        throw 'The Copy destination root was substituted.'
    }
    $current = [IO.Path]::GetDirectoryName($full)
    while ($current -and $current.StartsWith($root, [StringComparison]::Ordinal)) {
        if ([IO.Directory]::Exists($current)) {
            $attributes = [IO.File]::GetAttributes($current)
            if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw 'Copy destination traversal encountered a link or junction.'
            }
        }
        if ($current -ceq $root) { break }
        $current = [IO.Path]::GetDirectoryName($current)
    }
    if (!$windows) {
        $parent = [IO.Path]::GetDirectoryName($full)
        if ($parent -and (NativeDevice $parent) -cne $script:RemoteCopyDestinationDevice) {
            throw 'Recursive Copy destination cannot cross filesystem devices.'
        }
        if ($remoteOperatingSystem -eq 'Linux' -and $parent) {
            $mount = Get-LinuxMountForPath $parent $true
            if ($null -eq $mount -or $mount.Id -cne $script:RemoteCopyDestinationMountId) {
                throw 'Recursive Copy destination cannot cross mounted filesystems.'
            }
        }
    }
}
function Protect-PartialCopyRoot {
    if (!$script:RemoteCopyDestinationCreated -or
        (![IO.File]::Exists($script:RemoteCopyDestinationRoot) -and ![IO.Directory]::Exists($script:RemoteCopyDestinationRoot))) {
        return 'NotPresent'
    }
    try {
        $current = NativePropertyInfo $script:RemoteCopyDestinationRoot
        if ([string]::IsNullOrEmpty($script:RemoteCopyDestinationIdentity) -or
            $current.nativeIdentity -cne $script:RemoteCopyDestinationIdentity) { return 'Substituted' }
        if ($windows) {
            Assert-PrivateWindowsCopySecurity $script:RemoteCopyDestinationRoot
            return 'VerifiedPrivate'
        }
        $uid = @(& id -u 2>$null)
        if ($LASTEXITCODE -ne 0 -or $uid.Count -ne 1 -or [string]::IsNullOrWhiteSpace([string]$uid[0])) { return 'OwnerUnknown' }
        if ([string]$uid[0] -cne $current.ownerId) {
            $null = @(& chown --no-dereference ([string]$uid[0]) -- $script:RemoteCopyDestinationRoot 2>$null)
            if ($LASTEXITCODE -ne 0) { return 'OwnerChanged' }
            $current = NativePropertyInfo $script:RemoteCopyDestinationRoot
            if ($current.nativeIdentity -cne $script:RemoteCopyDestinationIdentity -or $current.ownerId -cne [string]$uid[0]) {
                return 'OwnerChanged'
            }
        }
        SetPrivateCopyMode $script:RemoteCopyDestinationRoot $script:RemoteCopyRootIsDirectory
        $verified = NativePropertyInfo $script:RemoteCopyDestinationRoot
        $requiredMode = if ($script:RemoteCopyRootIsDirectory) { 0x1c0 } else { 0x180 }
        if ($verified.nativeIdentity -cne $script:RemoteCopyDestinationIdentity -or $verified.ownerId -cne $current.ownerId -or
            ($verified.unixModeValue -band 0x1ff) -ne $requiredMode -or ($verified.unixModeValue -band 0x3f) -ne 0) {
            return 'VerificationFailed'
        }
        return 'Reprotected'
    } catch { return 'ProtectionFailed' }
}
function Get-MacAclSnapshot([string] $p) {
    $lines = @(& ls -lde $p 2>$null)
    if ($LASTEXITCODE -ne 0) { throw 'macOS ACL preservation could not be verified.' }
    $entries = @($lines | Where-Object { ([string]$_) -match '^\s*\d+:\s' } | ForEach-Object { ([string]$_).Trim() })
    return [string]::Join([string][char]10, $entries)
}
function Get-MacXattrSnapshot([string] $p) {
    if (!(Get-Command xattr -ErrorAction SilentlyContinue)) { throw 'macOS extended security metadata cannot be verified because xattr is unavailable.' }
    $names = @(& xattr $p 2>$null)
    if ($LASTEXITCODE -ne 0) { throw 'macOS extended security metadata could not be enumerated.' }
    $values = New-Object 'System.Collections.Generic.List[string]'
    foreach ($name in $names | Sort-Object -CaseSensitive) {
        $value = @(& xattr -px ([string]$name) $p 2>$null)
        if ($LASTEXITCODE -ne 0) { throw 'A macOS extended security attribute could not be read.' }
        $hex = [regex]::Replace([string]::Join('', [string[]]$value), '\s', '')
        $values.Add(([string]$name) + '=' + $hex)
    }
    return [string]::Join([string][char]10, $values)
}
function Get-MacFileFlags([string] $p) {
    $values = @(& stat -f '%f' $p 2>$null)
    $values = @($values)
        if ($LASTEXITCODE -ne 0 -or $values.Count -ne 1 -or [string]$values[0] -notmatch '^[0-9A-Fa-f]+$') {
        throw 'macOS file flags could not be verified.'
    }
    return [string]$values[0]
}
function Assert-PrivateWindowsCopySecurity([string] $p) {
    # Keep copied content private to the authenticated remote user. Do not clone
    # source owner/group/SACL or broaden the DACL; either can require privileges
    # the remote user does not hold or expose a partial destination during copy.
    $acl = Get-Acl -LiteralPath $p -ErrorAction Stop
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $ownerSid = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
    $rules = @($acl.GetAccessRules($true, $false, [Security.Principal.SecurityIdentifier]))
    if (!$acl.AreAccessRulesProtected -or $ownerSid -ne $sid.Value -or $rules.Count -ne 1 -or
        $rules[0].IdentityReference.Value -ne $sid.Value -or
        $rules[0].AccessControlType -ne [Security.AccessControl.AccessControlType]::Allow -or
        (($rules[0].FileSystemRights -band [Security.AccessControl.FileSystemRights]::FullControl) -ne [Security.AccessControl.FileSystemRights]::FullControl)) {
        throw 'Windows Copy destination security is not private to the authenticated user.'
    }
}
function PreserveCopyMetadata([string] $src, [string] $dst, [bool] $directory, $linuxSourceSnapshot = $null, [string] $createdIdentity = $null) {
    if ($windows) {
        $script:RemoteCopyStage = 'VerifyWindowsPrivateDacl'
        Assert-PrivateWindowsCopySecurity $dst
        $script:RemoteCopyStage = 'SetWindowsCopyAttributes'
        $mask = [IO.FileAttributes]::ReadOnly -bor [IO.FileAttributes]::Hidden -bor [IO.FileAttributes]::System -bor
            [IO.FileAttributes]::Archive -bor [IO.FileAttributes]::NotContentIndexed -bor [IO.FileAttributes]::Encrypted -bor
            [IO.FileAttributes]::Compressed -bor [IO.FileAttributes]::SparseFile
        $expectedAttributes = [IO.File]::GetAttributes($src) -band $mask
        [IO.File]::SetAttributes($dst, $expectedAttributes)
        if (([IO.File]::GetAttributes($dst) -band $mask) -ne $expectedAttributes) {
            throw 'The Windows Copy attributes could not be confirmed by read-back.'
        }
        return
    }
    if ($remoteOperatingSystem -eq 'Linux') {
        if ($null -eq $linuxSourceSnapshot) { throw 'Linux Copy source metadata was not captured before transfer.' }
        $destinationIdentity = $createdIdentity
        if ([string]::IsNullOrEmpty($destinationIdentity) -or $destinationIdentity -ceq $linuxSourceSnapshot.nativeIdentity) {
            throw 'Linux Copy destination identity could not be distinguished from the source object.'
        }
        if ($directory) {
            PreserveLinuxDirectoryMetadata $src $dst $linuxSourceSnapshot
        } else {
            $null = @(& cp --attributes-only --preserve=all -- $src $dst 2>$null)
            if ($LASTEXITCODE -ne 0) { throw 'Linux Copy metadata preservation failed.' }
        }
        Assert-LinuxCopySourceSnapshotStable $linuxSourceSnapshot $src 'Linux Copy source metadata changed during transfer.'
        Assert-LinuxCopyDestinationSnapshot $linuxSourceSnapshot $dst $destinationIdentity 'Linux Copy ownership, mode, ACL, or extended security metadata could not be verified.'
        return
    }
    if ($remoteOperatingSystem -eq 'macOS') {
        & cp -pE $src $dst
        if ($LASTEXITCODE -ne 0) { throw 'macOS Copy metadata preservation failed.' }
        $sourceInfo = NativePropertyInfo $src
        $destinationInfo = NativePropertyInfo $dst
        if ($sourceInfo.ownerId -cne $destinationInfo.ownerId -or $sourceInfo.groupId -cne $destinationInfo.groupId -or
            $sourceInfo.unixModeValue -ne $destinationInfo.unixModeValue -or
            (Get-MacAclSnapshot $src) -cne (Get-MacAclSnapshot $dst) -or
            (Get-MacXattrSnapshot $src) -cne (Get-MacXattrSnapshot $dst) -or
            (Get-MacFileFlags $src) -cne (Get-MacFileFlags $dst)) {
            throw 'macOS Copy ownership, mode, ACL, extended attributes, resource fork, or file flags could not be verified.'
        }
        return
    }
    throw 'Copy security semantics are unsupported on this remote operating system.'
}
function SetPrivateCopyMode([string] $p, [bool] $directory) {
    if ($windows) { Assert-PrivateWindowsCopySecurity $p; return }
    $mode = if ($directory) { [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::UserExecute }
        else { [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite }
    [IO.File]::SetUnixFileMode($p, $mode)
}
function SafeAncestors([string] $p) {
    $current = [IO.Path]::GetDirectoryName($p)
    while ($current) {
        if ([IO.Directory]::Exists($current) -and (([IO.File]::GetAttributes($current) -band [IO.FileAttributes]::ReparsePoint) -ne 0)) {
            throw 'Links and junctions cannot be traversed for mutations.'
        }
        $next = [IO.Path]::GetDirectoryName($current)
        if ($next -eq $current) { break }
        $current = $next
    }
}
function ResolveMutationPath([string] $p) {
    $full = FullPath $p
    $root = [IO.Path]::GetPathRoot($full)
    $parts = $full.Substring($root.Length).Split([char[]]@('\','/'), [StringSplitOptions]::RemoveEmptyEntries)
    if ($parts.Count -eq 0) { return $full }
    $current = $root
    for ($index = 0; $index -lt ($parts.Count - 1); $index++) {
        $candidate = [IO.Path]::Combine($current, $parts[$index])
        if ([IO.Directory]::Exists($candidate) -or [IO.File]::Exists($candidate)) {
            $attributes = [IO.File]::GetAttributes($candidate)
            if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                $item = Get-Item -LiteralPath $candidate -Force
                if ([string]::IsNullOrEmpty($item.LinkTarget)) { throw 'An operation path contains an unsupported reparse point.' }
                try { $target = $item.ResolveLinkTarget($true) }
                catch { throw 'The operation path link target could not be resolved safely.' }
                if ($null -eq $target) { throw 'The operation path contains a broken symbolic link.' }
                $current = FullPath $target.FullName
            } else { $current = $candidate }
        } else { $current = $candidate }
    }
    return [IO.Path]::GetFullPath([IO.Path]::Combine($current, $parts[$parts.Count - 1]))
}
function AssertDestinationOutsideSource([string] $source, [string] $destination) {
    if (![IO.Directory]::Exists($source)) { return }
    $sourceIdentity = (NativePropertyInfo $source).nativeIdentity
    if ([string]::IsNullOrEmpty($sourceIdentity)) { throw 'The source directory identity could not be verified.' }
    $current = FullPath $destination
    while ($current) {
        $exists = [IO.Directory]::Exists($current) -or [IO.File]::Exists($current)
        if ($exists) {
            $attributes = [IO.File]::GetAttributes($current)
            if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Copy and move destinations cannot traverse symbolic links.' }
            $identity = (NativePropertyInfo $current).nativeIdentity
            if ([string]::IsNullOrEmpty($identity)) { throw 'A destination ancestor identity could not be verified.' }
            if ($identity -ceq $sourceIdentity) { throw 'Destination is inside the source.' }
        }
        $parent = [IO.Path]::GetDirectoryName($current)
        if (!$parent -or $parent -eq $current) { break }
        $current = $parent
    }
}
function CopySafe([string] $src, [string] $dst) {
        $script:RemoteCopyStage = 'Enumerate'
        if (++$script:RemoteCopyItemCount -gt 10000) { throw 'Copy exceeds the operation limit.' }
        Assert-CopySourceBoundary $src
        Assert-CopyDestinationBoundary $dst
        $attributes = [IO.File]::GetAttributes($src)
        if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Links and junctions cannot be copied.' }
    $linuxSourceSnapshot = if ($remoteOperatingSystem -eq 'Linux') { Get-LinuxCopyMetadataSnapshot $src } else { $null }
    if ([IO.Directory]::Exists($src)) {
        $script:RemoteCopyStage = 'CreateDirectory'
        if ($windows) {
            $currentSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
            [ScriptDeskWorkspaceNativeIdentity]::CreatePrivateDirectoryExclusive($dst, $currentSid)
        } elseif ($remoteOperatingSystem -eq 'Linux') {
            $null = @(& mkdir --mode=700 -- $dst 2>$null)
            if ($LASTEXITCODE -ne 0) { throw 'The private Linux Copy directory could not be created exclusively.' }
        } else {
            $null = @(& mkdir -m 700 $dst 2>$null)
            if ($LASTEXITCODE -ne 0) { throw 'The private Unix Copy directory could not be created exclusively.' }
        }
        $script:RemoteCopyDestinationCreated = $true
        $linuxDestinationIdentity = if ($remoteOperatingSystem -eq 'Linux') { (NativePropertyInfo $dst).nativeIdentity } else { $null }
        if ($remoteOperatingSystem -eq 'Linux' -and [string]::IsNullOrEmpty($linuxDestinationIdentity)) {
            throw 'Linux Copy destination identity could not be verified after creation.'
        }
        if ($dst -ceq $script:RemoteCopyDestinationRoot) {
            $createdInfo = NativePropertyInfo $dst
            $script:RemoteCopyDestinationIdentity = $createdInfo.nativeIdentity
            if ([string]::IsNullOrEmpty($script:RemoteCopyDestinationIdentity)) { throw 'The Copy destination identity could not be verified.' }
            if (!$windows) {
                $script:RemoteCopyDestinationDevice = NativeDevice $dst
                if ($remoteOperatingSystem -eq 'Linux') { $script:RemoteCopyDestinationMountId = (Get-LinuxMountForPath $dst $true).Id }
                if ([string]::IsNullOrEmpty($script:RemoteCopyDestinationDevice) -or
                    ($remoteOperatingSystem -eq 'Linux' -and [string]::IsNullOrEmpty($script:RemoteCopyDestinationMountId))) {
                    throw 'The Copy destination filesystem boundary could not be verified.'
                }
            }
        }
        $script:RemoteCopyStage = 'SetPrivateDirectory'
        SetPrivateCopyMode $dst $true
        $script:RemoteCopyStage = 'CopyDirectoryChildren'
        foreach ($child in [IO.Directory]::EnumerateFileSystemEntries($src)) {
            CopySafe $child ([IO.Path]::Combine($dst, [IO.Path]::GetFileName($child)))
        }
        $script:RemoteCopyStage = 'PreserveDirectoryMetadata'
        PreserveCopyMetadata $src $dst $true $linuxSourceSnapshot $linuxDestinationIdentity
    } else {
        AssertRegularFile $src
        $script:RemoteCopyStage = 'CreateFile'
        if ($windows) {
            $currentSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
            [ScriptDeskWorkspaceNativeIdentity]::CreatePrivateFileExclusive($dst, $currentSid)
        } else {
            $options = [IO.FileStreamOptions]::new()
            $options.Mode = [IO.FileMode]::CreateNew
            $options.Access = [IO.FileAccess]::Write
            $options.Share = [IO.FileShare]::None
            $options.UnixCreateMode = [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite
            $stream = [IO.File]::Open($dst, $options)
        }
        if (!$windows) { $stream.Dispose() }
        $script:RemoteCopyDestinationCreated = $true
        $linuxDestinationIdentity = if ($remoteOperatingSystem -eq 'Linux') { (NativePropertyInfo $dst).nativeIdentity } else { $null }
        if ($remoteOperatingSystem -eq 'Linux' -and [string]::IsNullOrEmpty($linuxDestinationIdentity)) {
            throw 'Linux Copy destination identity could not be verified after creation.'
        }
        if ($dst -ceq $script:RemoteCopyDestinationRoot) {
            $createdInfo = NativePropertyInfo $dst
            $script:RemoteCopyDestinationIdentity = $createdInfo.nativeIdentity
            if ([string]::IsNullOrEmpty($script:RemoteCopyDestinationIdentity)) { throw 'The Copy destination identity could not be verified.' }
            if (!$windows) {
                $script:RemoteCopyDestinationDevice = NativeDevice $dst
                if ($remoteOperatingSystem -eq 'Linux') { $script:RemoteCopyDestinationMountId = (Get-LinuxMountForPath $dst $true).Id }
                if ([string]::IsNullOrEmpty($script:RemoteCopyDestinationDevice) -or
                    ($remoteOperatingSystem -eq 'Linux' -and [string]::IsNullOrEmpty($script:RemoteCopyDestinationMountId))) {
                    throw 'The Copy destination filesystem boundary could not be verified.'
                }
            }
        }
        $script:RemoteCopyStage = 'SetPrivateFile'
        SetPrivateCopyMode $dst $false
        $script:RemoteCopyStage = 'TransferContent'
        $inputStream = [IO.File]::OpenRead($src)
        $outputStream = [IO.File]::Open($dst, [IO.FileMode]::Open, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try { $inputStream.CopyTo($outputStream); $outputStream.Flush() }
        finally { $inputStream.Dispose(); $outputStream.Dispose() }
        $script:RemoteCopyStage = 'PreserveFileMetadata'
        PreserveCopyMetadata $src $dst $false $linuxSourceSnapshot $linuxDestinationIdentity
    }
}
$result = @{ user=$user; windows=$windows }
switch ($r.operation) {
    'capabilities' {
        $result.location = (Get-Location).ProviderPath
        $result.roots = @([IO.DriveInfo]::GetDrives() | Where-Object IsReady | ForEach-Object { $_.RootDirectory.FullName })
        $result.remoteOperatingSystem = $remoteOperatingSystem
        $result.remotePowerShellVersion = $PSVersionTable.PSVersion.ToString()
        $result.remoteDotNetVersion = [Environment]::Version.ToString()
        $result.nativeCapabilities = @(@('stat','getfacl','setfacl','cp','xattr','getfattr','setfattr','uname') | Where-Object {
            $null -ne (Get-Command $_ -ErrorAction SilentlyContinue)
        })
    }
    'list' {
        $p = FullPath $r.path
        $dir = New-Object IO.DirectoryInfo($p)
        if (!$dir.Exists) { throw 'Directory does not exist.' }
        $items = @($dir.EnumerateFileSystemInfos() | Select-Object -First 2001)
        if ($items.Count -gt 2000) { throw 'Directory exceeds the listing limit.' }
        $result.items = @($items | ForEach-Object { ItemInfo $_ })
        $result.path = $dir.FullName
        $result.parent = if ($dir.Parent) { $dir.Parent.FullName } else { $null }
    }
    'read' {
        $p = FullPath $r.path
        AssertRegularFile $p
        $info = New-Object IO.FileInfo($p)
        if (!$info.Exists -or $info.Length -gt 1048576) { throw 'File is missing or exceeds the transfer limit.' }
        $bytes = [IO.File]::ReadAllBytes($p)
        if ($bytes.Length -gt 1048576) { throw 'File exceeds the transfer limit.' }
        $result.data = [Convert]::ToBase64String($bytes)
        $result.hash = HashFile $p
        $result.item = NativePropertyInfo $p
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $actual = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '') } finally { $sha.Dispose() }
        if ($actual -ne $result.hash) { throw 'File changed during read.' }
    }
    'save' {
        $p = ResolveMutationPath $r.path
        SafeAncestors $p
        if ([IO.Directory]::Exists($p)) { throw 'A directory cannot be replaced by a file.' }
        if ([IO.File]::Exists($p) -and (([IO.File]::GetAttributes($p) -band [IO.FileAttributes]::ReparsePoint) -ne 0)) { throw 'Linked files cannot be replaced.' }
        $bytes = [Convert]::FromBase64String($r.data)
        if ($bytes.Length -gt 1048576) { throw 'File exceeds the transfer limit.' }
        if ((HashFile $p) -cne $r.expectedHash) { throw 'Destination changed.' }
        $exists = [IO.File]::Exists($p)
        $before = $null; $sourceAcl = $null; $sourceSddl = $null
        $beforeAclSnapshot = $null; $beforeXattrSnapshot = $null; $beforeMacFlags = $null
        if ($exists) {
            $before = NativePropertyInfo $p
            if ([string]::IsNullOrEmpty($before.nativeIdentity) -or
                [string]::IsNullOrEmpty($r.expectedNativeIdentity) -or
                $before.nativeIdentity -cne $r.expectedNativeIdentity) {
                throw 'The destination native file identity changed or could not be verified.'
            }
            if ($null -eq $before.hardLinkCount -or $before.hardLinkCount -gt 1) {
                throw 'Atomic Save is unsupported for files with unverified or multiple hard links.'
            }
            if ($windows) {
                try {
                    $sourceAcl = Get-Acl -LiteralPath $p -ErrorAction Stop
                    $sourceSddl = $sourceAcl.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::All)
                } catch { throw 'The destination Windows security descriptor could not be preserved.' }
            } elseif ($remoteOperatingSystem -eq 'Linux') {
                if (!(Get-Command cp -ErrorAction SilentlyContinue)) { throw 'Native security-preserving copy is unavailable.' }
                $beforeAclSnapshot = Get-LinuxAclSnapshot $p
                $beforeXattrSnapshot = Get-LinuxXattrSnapshot $p
            } elseif ($remoteOperatingSystem -eq 'macOS') {
                if (!(Get-Command cp -ErrorAction SilentlyContinue)) { throw 'Native security-preserving copy is unavailable.' }
                $beforeAclSnapshot = Get-MacAclSnapshot $p
                $beforeXattrSnapshot = Get-MacXattrSnapshot $p
                $beforeMacFlags = Get-MacFileFlags $p
            } else { throw 'Native Save metadata preservation is unsupported on this remote operating system.' }
        } elseif ($null -ne $r.expectedNativeIdentity) {
            throw 'The destination native file identity changed before Save.'
        }
        $parent = [IO.Path]::GetDirectoryName($p)
        $temp = [IO.Path]::Combine($parent, '.ps7sd-' + [Guid]::NewGuid().ToString('N') + '.tmp')
        $created = $false
        try {
            if (!$windows) {
                $options = [IO.FileStreamOptions]::new()
                $options.Mode = [IO.FileMode]::CreateNew
                $options.Access = [IO.FileAccess]::ReadWrite
                $options.Share = [IO.FileShare]::None
                $options.UnixCreateMode = [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite
                $stream = [IO.File]::Open($temp, $options)
            } else {
                $stream = [IO.File]::Open($temp, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
            }
            $created = $true
            if ($windows -and $exists) {
                try { Set-Acl -LiteralPath $temp -AclObject $sourceAcl -ErrorAction Stop }
                catch { throw 'The temporary file could not receive the destination Windows security descriptor.' }
            }
            try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush() } finally { $stream.Dispose() }
            if ($exists -and !$windows) {
                if ($remoteOperatingSystem -eq 'Linux') {
                    # GNU cp documents that --preserve=all may exit successfully when
                    # xattrs or SELinux context cannot be preserved. Explicit snapshots
                    # below remain the acceptance check.
                    & cp --attributes-only --preserve=all -- $p $temp
                    if ($LASTEXITCODE -ne 0) { throw 'Native Linux security metadata could not be copied to the temporary file.' }
                } else {
                    & cp -pE $p $temp
                    if ($LASTEXITCODE -ne 0) { throw 'Native macOS security metadata could not be copied to the temporary file.' }
                    [IO.File]::WriteAllBytes($temp, $bytes)
                    [IO.File]::SetUnixFileMode($temp, [IO.UnixFileMode]$before.unixModeValue)
                }
            }
            $temporaryIdentity = (NativePropertyInfo $temp).nativeIdentity
            if ([string]::IsNullOrEmpty($temporaryIdentity)) { throw 'The temporary file native identity could not be verified.' }
            if ($exists) {
                $current = NativePropertyInfo $p
                if ($current.nativeIdentity -cne $before.nativeIdentity -or (HashFile $p) -cne $r.expectedHash) {
                    throw 'Destination identity or content changed before replacement.'
                }
                if (!$windows -and ($current.ownerId -cne $before.ownerId -or $current.groupId -cne $before.groupId -or
                    $current.unixModeValue -ne $before.unixModeValue)) { throw 'Destination security metadata changed before replacement.' }
                if ($remoteOperatingSystem -eq 'Linux' -and
                    ((Get-LinuxAclSnapshot $p) -cne $beforeAclSnapshot -or (Get-LinuxXattrSnapshot $p) -cne $beforeXattrSnapshot)) {
                    throw 'Destination ACL or extended security metadata changed before replacement.'
                }
                if ($remoteOperatingSystem -eq 'macOS' -and
                    ((Get-MacAclSnapshot $p) -cne $beforeAclSnapshot -or (Get-MacXattrSnapshot $p) -cne $beforeXattrSnapshot -or
                    (Get-MacFileFlags $p) -cne $beforeMacFlags)) {
                    throw 'Destination macOS ACL or extended security metadata changed before replacement.'
                }
                $temporaryInfo = NativePropertyInfo $temp
                if ($windows) {
                    $tempSddl = (Get-Acl -LiteralPath $temp -ErrorAction Stop).GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::All)
                    if ($tempSddl -cne $sourceSddl) { throw 'The destination Windows security descriptor was not preserved on the temporary file.' }
                } elseif ($temporaryInfo.ownerId -cne $before.ownerId -or $temporaryInfo.groupId -cne $before.groupId -or
                    $temporaryInfo.unixModeValue -ne $before.unixModeValue) {
                    throw 'The destination Unix owner, group, or full mode could not be preserved.'
                } elseif ($remoteOperatingSystem -eq 'Linux' -and
                    ((Get-LinuxAclSnapshot $temp) -cne $beforeAclSnapshot -or (Get-LinuxXattrSnapshot $temp) -cne $beforeXattrSnapshot)) {
                    throw 'The destination Linux ACL or extended security metadata could not be preserved.'
                } elseif ($remoteOperatingSystem -eq 'macOS' -and
                    ((Get-MacAclSnapshot $temp) -cne $beforeAclSnapshot -or (Get-MacXattrSnapshot $temp) -cne $beforeXattrSnapshot -or
                    (Get-MacFileFlags $temp) -cne $beforeMacFlags)) {
                    throw 'The destination macOS ACL, extended attributes, resource fork, or file flags could not be preserved.'
                }
            }
            $sha = [Security.Cryptography.SHA256]::Create()
            try { $expected = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '') } finally { $sha.Dispose() }
            if ((HashFile $temp) -cne $expected) { throw 'Temporary file content could not be verified.' }
            if ($exists) { [IO.File]::Replace($temp, $p, [System.Management.Automation.Language.NullString]::Value) }
            else { [IO.File]::Move($temp, $p) }
            $created = $false
            try {
                $result.hash = HashFile $p
                $sha = [Security.Cryptography.SHA256]::Create()
                try { $expected = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '') } finally { $sha.Dispose() }
                if ($result.hash -cne $expected) { throw 'Write could not be confirmed.' }
                $result.item = NativePropertyInfo $p
                if ($result.item.nativeIdentity -cne $temporaryIdentity) { throw 'The replacement file identity could not be confirmed.' }
                if ($windows -and $exists) {
                    $savedSddl = (Get-Acl -LiteralPath $p -ErrorAction Stop).GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::All)
                    if ($savedSddl -cne $sourceSddl) { throw 'The destination Windows security descriptor could not be confirmed after Save.' }
                } elseif ($exists -and ($result.item.ownerId -cne $before.ownerId -or $result.item.groupId -cne $before.groupId -or
                    $result.item.unixModeValue -ne $before.unixModeValue)) {
                    throw 'Destination Unix security metadata could not be confirmed after Save.'
                }
                if ($exists -and $remoteOperatingSystem -eq 'Linux' -and
                    ((Get-LinuxAclSnapshot $p) -cne $beforeAclSnapshot -or (Get-LinuxXattrSnapshot $p) -cne $beforeXattrSnapshot)) {
                    throw 'Linux ACL or extended security metadata read-back did not match after Save.'
                }
                if ($exists -and $remoteOperatingSystem -eq 'macOS' -and
                    ((Get-MacAclSnapshot $p) -cne $beforeAclSnapshot -or (Get-MacXattrSnapshot $p) -cne $beforeXattrSnapshot -or
                    (Get-MacFileFlags $p) -cne $beforeMacFlags)) {
                    throw 'macOS ACL, extended attributes, resource fork, or file flags read-back did not match after Save.'
                }
            } catch { throw 'Save replaced the destination but post-replacement verification failed.' }
        } finally { if ($created -and [IO.File]::Exists($temp)) { [IO.File]::Delete($temp) } }
    }
    'stat' {
        $p = FullPath $r.path
        $result.hash = HashFile $p
        if ([IO.File]::Exists($p) -or [IO.Directory]::Exists($p)) { $result.item = NativePropertyInfo $p }
    }
    'properties' {
        $p = FullPath $r.path
        if (![IO.File]::Exists($p) -and ![IO.Directory]::Exists($p)) { throw 'Item no longer exists.' }
        $result.item = NativePropertyInfo $p
    }
    'pathRelation' {
        $candidate = FullPath $r.path
        $rootPath = FullPath $r.destination
        if (![IO.File]::Exists($candidate) -and ![IO.Directory]::Exists($candidate)) { throw 'The open document path no longer exists.' }
        if (![IO.File]::Exists($rootPath) -and ![IO.Directory]::Exists($rootPath)) { throw 'The protected path no longer exists.' }
        $rootItem = Get-Item -LiteralPath $rootPath -Force
        if (($rootItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Native path ancestry cannot be verified through a symbolic link.' }
        $rootIdentity = (NativePropertyInfo $rootPath).nativeIdentity
        if ([string]::IsNullOrEmpty($rootIdentity)) { throw 'Native path ancestry could not be verified.' }
        $relativeParts = New-Object 'System.Collections.Generic.List[string]'
        $current = $candidate
        $result.isWithinRoot = $false
        while ($current) {
            if (![IO.File]::Exists($current) -and ![IO.Directory]::Exists($current)) { break }
            $currentItem = Get-Item -LiteralPath $current -Force
            if (($currentItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw 'Native path ancestry cannot be verified through a symbolic link.'
            }
            $currentIdentity = (NativePropertyInfo $current).nativeIdentity
            if ([string]::IsNullOrEmpty($currentIdentity)) { throw 'Native path ancestry could not be verified.' }
            if ($currentIdentity -ceq $rootIdentity) {
                $result.isWithinRoot = $true
                $relativeParts.Reverse()
                $result.relativePath = [string]::Join([IO.Path]::DirectorySeparatorChar.ToString(), $relativeParts.ToArray())
                break
            }
            $relativeParts.Add([string]$currentItem.Name)
            $parentPath = [IO.Path]::GetDirectoryName($current)
            if (!$parentPath -or $parentPath -eq $current) { break }
            $current = $parentPath
        }
        if ($result.isWithinRoot -eq $false) { $result.relativePath = $null }
    }
    'applyProperties' {
        $p = ResolveMutationPath $r.path
        if (![IO.File]::Exists($p) -and ![IO.Directory]::Exists($p)) { throw 'Item no longer exists.' }
        $before = NativePropertyInfo $p
        $attributesToSet = @($r.attributesToSet | Where-Object { $null -ne $_ -and $_ -ne '' })
        $attributesToClear = @($r.attributesToClear | Where-Object { $null -ne $_ -and $_ -ne '' })
        $aclChanges = @($r.aclChanges | Where-Object { $null -ne $_ })
        if ([string]::IsNullOrEmpty($r.expectedIdentity) -or $before.identityToken -cne $r.expectedIdentity) {
            throw 'Properties changed since they were loaded. Refresh and review the current values.'
        }
        if ($before.isSymbolicLink) { throw 'Properties cannot be changed through a symbolic link.' }
        if ($windows) {
            if (($attributesToSet.Count -gt 0 -or $attributesToClear.Count -gt 0) -and !$before.canEditAttributes) {
                throw 'Native file identity could not be verified for safe attribute editing.'
            }
            if ($aclChanges.Count -gt 0 -and !$before.canEditAcl) {
                throw 'Native file identity could not be verified for safe ACL editing.'
            }
            if ($null -ne $r.unixModeValue) { throw 'Unix permissions do not apply to this platform.' }
            $allowed = @('ReadOnly','Hidden','Archive','System','NotContentIndexed')
            $attributes = [IO.File]::GetAttributes($p)
            foreach ($name in $attributesToSet) {
                if ($name -notin $allowed) { throw 'Unsupported native attribute.' }
                $attribute = [Enum]::Parse([IO.FileAttributes], $name)
                $attributes = $attributes -bor $attribute
            }
            foreach ($name in $attributesToClear) {
                if ($name -notin $allowed) { throw 'Unsupported native attribute.' }
                $attribute = [Enum]::Parse([IO.FileAttributes], $name)
                $attributes = $attributes -band (-bnot $attribute)
            }
            [IO.File]::SetAttributes($p, $attributes)
            if ($aclChanges.Count -gt 0) {
                try { $acl = Get-Acl -LiteralPath $p -ErrorAction Stop } catch { throw 'Native ACL retrieval failed.' }
                foreach ($edit in $aclChanges) {
                    try {
                        if ($edit.identityId) { $identity = [Security.Principal.SecurityIdentifier]::new($edit.identityId) }
                        else { $identity = [Security.Principal.NTAccount]::new($edit.identity) }
                    } catch { throw 'Native ACL identity construction failed.' }
                    try {
                        if ($edit.type -notin @('Allow','Deny')) { throw 'Unsupported access control type.' }
                        $rights = [Enum]::Parse([Security.AccessControl.FileSystemRights], $edit.rights)
                        $inheritance = if ($edit.inheritanceFlags) { [Enum]::Parse([Security.AccessControl.InheritanceFlags], $edit.inheritanceFlags) } else { [Security.AccessControl.InheritanceFlags]::None }
                        $propagation = if ($edit.propagationFlags) { [Enum]::Parse([Security.AccessControl.PropagationFlags], $edit.propagationFlags) } else { [Security.AccessControl.PropagationFlags]::None }
                        $accessType = [Enum]::Parse([Security.AccessControl.AccessControlType], $edit.type)
                    } catch { throw 'Native ACL enum parsing failed.' }
                    try { $rule = [Security.AccessControl.FileSystemAccessRule]::new($identity, $rights, $inheritance, $propagation, $accessType) }
                    catch { throw 'Native ACL rule construction failed.' }
                    try {
                        if ($edit.action -eq 'Add') { $acl.AddAccessRule($rule) }
                        elseif ($edit.action -eq 'Remove') {
                            if (!$edit.identityId -or !$edit.inheritanceFlags -or !$edit.propagationFlags) { throw 'An explicit access entry identity is required.' }
                            $existing = @($acl.GetAccessRules($true, $false, [Security.Principal.SecurityIdentifier]) | Where-Object {
                                $_.IdentityReference.Value -eq $edit.identityId -and $_.AccessControlType.ToString() -eq $edit.type -and
                                $_.FileSystemRights.ToString() -eq $edit.rights -and $_.InheritanceFlags.ToString() -eq $edit.inheritanceFlags -and
                                $_.PropagationFlags.ToString() -eq $edit.propagationFlags
                            })
                            if ($existing.Count -ne 1) { throw 'The selected access entry changed or is ambiguous.' }
                            $acl.RemoveAccessRuleSpecific($existing[0])
                        } else { throw 'Unsupported access control operation.' }
                    } catch { throw 'Native ACL rule mutation failed.' }
                }
                try { Set-Acl -LiteralPath $p -AclObject $acl -ErrorAction Stop } catch { throw 'Native ACL persistence failed.' }
            }
        } else {
            if ($attributesToSet.Count -gt 0 -or $attributesToClear.Count -gt 0) {
                throw 'Windows native attributes do not apply to this platform.'
            }
            # Resolve and validate the entire native ACL request before the first
            # mutation. In particular, a bad principal must not leave a requested
            # Unix mode change partially applied.
            $resolvedAclChanges = @()
            $arguments = @()
            if ($aclChanges.Count -gt 0) {
                if (!$before.canEditAcl) { throw 'Native file identity could not be verified for safe ACL editing.' }
                if (!(Get-Command setfacl -ErrorAction SilentlyContinue)) { throw 'Native extended ACL editing is unsupported because setfacl is not installed.' }
                $seenAclTargets = @{}
                foreach ($edit in $aclChanges) {
                    if ($edit.type -notin @('User','Group') -or
                        $edit.rights -notmatch '^[r-][w-][x-]$' -or
                        $edit.action -notin @('Add','Remove')) { throw 'Unsupported native Unix ACL change.' }
                    $identityId = Resolve-NativeAclIdentity $edit
                    if ($identityId -notmatch '^[0-9]+$') { throw 'Unsupported native Unix ACL identity.' }
                    $principal = if ($edit.type -eq 'User') { 'u' } else { 'g' }
                    $targetKey = $principal + ':' + $identityId
                    if ($seenAclTargets.ContainsKey($targetKey)) { throw 'A native ACL principal may be changed only once per operation.' }
                    $seenAclTargets[$targetKey] = $true
                    if ($edit.action -eq 'Add') { $arguments += @('-m', ($targetKey + ':' + $edit.rights)) }
                    else { $arguments += @('-x', $targetKey) }
                    $resolvedAclChanges += New-ResolvedNativeAclChange $edit $identityId
                }
            }
            $permissionMutationAttempted = $false
            $originalUnixMode = if ($null -ne $before.unixModeValue) { [int]$before.unixModeValue } else { 0 }
            $originalUnixAcl = if ($remoteOperatingSystem -eq 'Linux' -and $aclChanges.Count -gt 0) { Get-LinuxAclSnapshot $p } else { $null }
            $mode = $null
            if ($null -ne $r.unixModeValue) {
                if (!$before.canEditUnixMode -or $before.permissionsStatus -ne 'Available' -or $null -eq $before.unixModeValue -or
                    ($r.unixModeValue -band (-bnot 0x1ff)) -ne 0) { throw 'Unix permission editing is unsupported.' }
                $special = $before.unixModeValue -band 0xe00
                $mode = $special -bor $r.unixModeValue
                $expectedUnixModeAfterMutation = $mode
            }
            try {
            if ($aclChanges.Count -gt 0) {
                $permissionMutationAttempted = $true
                & setfacl @arguments -- $p
                if ($LASTEXITCODE -ne 0) { throw 'The native Unix ACL update failed.' }
            }
            if ($null -ne $r.unixModeValue) {
                $permissionMutationAttempted = $true
                [IO.File]::SetUnixFileMode($p, [IO.UnixFileMode]$mode)
            }
            if ($permissionMutationAttempted) {
                $afterPermissionMutation = NativePropertyInfo $p
                if ($afterPermissionMutation.nativeIdentity -cne $before.nativeIdentity) {
                    throw 'The item identity changed during the permission update.'
                }
                if ($null -ne $r.unixModeValue -and $afterPermissionMutation.unixModeValue -ne $expectedUnixModeAfterMutation) {
                    throw 'Unix permissions could not be confirmed by read-back.'
                }
                if ($aclChanges.Count -gt 0) {
                    Assert-NativeAclMutation $before.acl $afterPermissionMutation.acl $resolvedAclChanges $false
                }
            }
            } catch {
                if ($permissionMutationAttempted -and $remoteOperatingSystem -eq 'Linux') {
                    $restored = Restore-LinuxPermissionSnapshot $p $before.nativeIdentity $originalUnixMode $originalUnixAcl
                    if ($restored) { throw 'The permission update failed; the original Linux permissions were restored.' }
                    throw 'The permission update may have partially changed the Linux permissions. Refresh and verify the actual state before retrying.'
                }
                throw
            }
        }
        $result.item = NativePropertyInfo $p
        if ($null -ne $r.unixModeValue -and (($result.item.unixModeValue -band 0xfff) -ne $expectedUnixModeAfterMutation)) {
            throw 'Unix permissions could not be confirmed by read-back.'
        }
        if ($attributesToSet.Count -gt 0 -or $attributesToClear.Count -gt 0) {
            foreach ($name in $attributesToSet) {
                $attribute = [Enum]::Parse([IO.FileAttributes], $name)
                if (([IO.File]::GetAttributes($p) -band $attribute) -eq 0) { throw 'Native attributes could not be confirmed by read-back.' }
            }
            foreach ($name in $attributesToClear) {
                $attribute = [Enum]::Parse([IO.FileAttributes], $name)
                if (([IO.File]::GetAttributes($p) -band $attribute) -ne 0) { throw 'Native attributes could not be confirmed by read-back.' }
            }
        }
        $verificationChanges = if ($windows) { $aclChanges } else { $resolvedAclChanges }
        Assert-NativeAclMutation $before.acl $result.item.acl $verificationChanges $windows
    }
    'newFile' {
        $p = ResolveMutationPath $r.path
        SafeAncestors $p
        $stream = [IO.File]::Open($p, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
        $stream.Dispose()
    }
    'newFolder' {
        $p = ResolveMutationPath $r.path
        SafeAncestors $p
        if ([IO.File]::Exists($p) -or [IO.Directory]::Exists($p)) { throw 'Destination exists.' }
        [void][IO.Directory]::CreateDirectory($p)
    }
    { $_ -in 'copy','move','delete' } {
        $p = ResolveMutationPath $r.path
        if ([IO.Path]::GetPathRoot($p) -eq $p) { throw 'Filesystem roots are protected.' }
        SafeAncestors $p
        SafeTree $p
        if ($null -ne $r.expectedIdentity) {
            $currentIdentity = NativePropertyInfo $p
            if ($currentIdentity.identityToken -cne $r.expectedIdentity) { throw 'Source changed.' }
        }
        if ($null -ne $r.expectedHash -and (HashFile $p) -cne $r.expectedHash) { throw 'Source changed.' }
        if ($r.operation -eq 'delete') {
            if ([IO.Directory]::Exists($p)) { [IO.Directory]::Delete($p, $true) } else { [IO.File]::Delete($p) }
        } else {
            $dst = ResolveMutationPath $r.destination
            SafeAncestors $dst
            AssertDestinationOutsideSource $p $dst
            try {
                $destinationAttributes = [IO.File]::GetAttributes($dst)
                if (($destinationAttributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                    throw 'Copy and move destinations cannot traverse symbolic links.'
                }
            } catch [IO.FileNotFoundException] { } catch [IO.DirectoryNotFoundException] { }
            if ([IO.File]::Exists($dst) -or [IO.Directory]::Exists($dst)) { throw 'Destination exists.' }
            if ($r.operation -eq 'copy') {
                if ($remoteOperatingSystem -eq 'macOS' -and [IO.Directory]::Exists($p)) {
                    throw 'macOS directory Copy is unavailable until native recursive metadata preservation is qualified.'
                }
                if ($remoteOperatingSystem -eq 'Linux') { Assert-LinuxCopyUtilities }
                elseif ($remoteOperatingSystem -eq 'macOS') { Assert-MacCopyUtilities }
                $script:RemoteCopyItemCount = 0
                $script:RemoteCopyDestinationCreated = $false
                $script:RemoteCopyStage = 'Starting'
                $script:RemoteCopySourceRoot = FullPath $p
                $script:RemoteCopyDestinationRoot = FullPath $dst
                $script:RemoteCopyRootIsDirectory = [IO.Directory]::Exists($p)
                $sourceRootInfo = NativePropertyInfo $p
                $destinationParent = [IO.Path]::GetDirectoryName($dst)
                $destinationParentInfo = NativePropertyInfo $destinationParent
                $script:RemoteCopySourceIdentity = $sourceRootInfo.nativeIdentity
                $script:RemoteCopyDestinationIdentity = $null
                $script:RemoteCopyParentIdentity = $destinationParentInfo.nativeIdentity
                if ([string]::IsNullOrEmpty($script:RemoteCopySourceIdentity) -or [string]::IsNullOrEmpty($script:RemoteCopyParentIdentity)) {
                    throw 'Native Copy source or destination parent identity could not be verified.'
                }
                if (!$windows) {
                    $script:RemoteCopySourceDevice = NativeDevice $p
                    if ($remoteOperatingSystem -eq 'Linux') {
                        $sourceMount = Get-LinuxMountForPath $p $true
                        if ($null -ne $sourceMount) { $script:RemoteCopySourceMountId = $sourceMount.Id }
                    }
                    if ([string]::IsNullOrEmpty($script:RemoteCopySourceDevice) -or
                        ($remoteOperatingSystem -eq 'Linux' -and [string]::IsNullOrEmpty($script:RemoteCopySourceMountId))) {
                        throw 'The Copy source filesystem boundary could not be verified.'
                    }
                    $script:RemoteCopyDestinationMountId = $null
                }
                try { CopySafe $p $dst }
                catch {
                    if ($script:RemoteCopyDestinationCreated) {
                        $type = $_.Exception.GetType().Name
                        if ($type -notmatch '^[A-Za-z][A-Za-z0-9]*$') { $type = 'Exception' }
                        $safety = Protect-PartialCopyRoot
                        $outcome = if ($safety -in @('VerifiedPrivate','Reprotected')) {
                            'A partial copy remains owner-only and its destination identity and security were revalidated. Inspect it before retrying.'
                        } else {
                            'A partial copy may remain and its privacy could not be confirmed. Do not share it until inspected.'
                        }
                        throw ('Copy failed after creating the destination; ' + $outcome + ' Diagnostics=Stage=' + $script:RemoteCopyStage + ';Type=' + $type + ';Safety=' + $safety)
                    }
                    throw
                }
            }
            elseif ([IO.Directory]::Exists($p)) { [IO.Directory]::Move($p, $dst) }
            else { [IO.File]::Move($p, $dst) }
        }
    }
    default { throw 'Unsupported filesystem operation.' }
}
ConvertTo-Json -InputObject $result -Depth 8 -Compress
";
    }
}

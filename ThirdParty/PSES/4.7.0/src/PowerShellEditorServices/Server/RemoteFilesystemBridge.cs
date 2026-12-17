// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.PowerShell.EditorServices.Server
{
    // Fixed script executed by the existing serialized host pipeline. All user data
    // is passed as one argument. No path is interpolated into executable source.
    internal static class RemoteFilesystemBridge
    {
        internal static string GetFilesystemFailureKind(System.Exception exception) => exception.Message switch
        {
            "Properties changed since they were loaded. Refresh and review the current values." => "StaleIdentity",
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

        internal const string Script = @"
param([string] $requestJson)
$ErrorActionPreference = 'Stop'
$r = ConvertFrom-Json -InputObject $requestJson
$user = [Environment]::UserName
$windows = [IO.Path]::DirectorySeparatorChar -eq '\'
if ($windows) { $user = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value }
if ($r.operation -ne 'capabilities' -and $r.user -cne $user) { throw 'Remote security context changed.' }
function FullPath([string] $p) {
    if ([string]::IsNullOrWhiteSpace($p) -or ![IO.Path]::IsPathRooted($p)) { throw 'An absolute filesystem path is required.' }
    return [IO.Path]::GetFullPath($p)
}
function HashFile([string] $p) {
    if (![IO.File]::Exists($p)) { return $null }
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
    $canEditAttributes = $false; $nativeIdentity = $null
    $canEditUnixMode = $false
    $securityIdentity = $null; $unixIdentity = $null; $unixAclAvailable = $false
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
    public static string Get(string path) {
        using var handle = CreateFile(path, 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var info = new FileIdInfo { FileId = new byte[16] };
        if (!GetFileInformationByHandleEx(handle, 18, ref info, (uint)Marshal.SizeOf<FileIdInfo>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return info.VolumeSerialNumber.ToString(""X16"") + "":"" + BitConverter.ToString(info.FileId).Replace(""-"", """");
    }
}
'@
                Add-Type -TypeDefinition $nativeIdentityType -ErrorAction Stop
            }
            $nativeIdentity = [ScriptDeskWorkspaceNativeIdentity]::Get($p)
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
                $stat = @(& stat --format='%u|%U|%g|%G|%d|%i' -- $p 2>$null)
                if ($LASTEXITCODE -eq 0 -and $stat.Count -eq 1) {
                    $parts = $stat[0] -split '\|', 6
                    if ($parts.Count -eq 6) {
                        $ownerId=$parts[0]; $owner=$parts[1]; $groupId=$parts[2]; $group=$parts[3]
                        $unixIdentity = $parts[4] + ':' + $parts[5]
                    }
                }
            } catch { }
        }
        $canEditUnixMode = !$link -and $permissionsStatus -eq 'Available' -and $null -ne $unixIdentity
        if (Get-Command getfacl -ErrorAction SilentlyContinue) {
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
    $identityHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($identityJson)))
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
        isWindows=$windows }
}
function SafeTree([string] $p) {
    $stack = New-Object 'System.Collections.Generic.Stack[string]'
    $stack.Push($p)
    $count = 0
    while ($stack.Count -gt 0) {
        $current = $stack.Pop()
        $attr = [IO.File]::GetAttributes($current)
        if (($attr -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Links and junctions cannot be mutated.' }
        if (++$count -gt 10000) { throw 'Directory exceeds the operation limit.' }
        if (($attr -band [IO.FileAttributes]::Directory) -ne 0) {
            foreach ($child in [IO.Directory]::EnumerateFileSystemEntries($current)) { $stack.Push($child) }
        }
    }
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
function CopySafe([string] $src, [string] $dst) {
    if ([IO.Directory]::Exists($src)) {
        [void][IO.Directory]::CreateDirectory($dst)
        foreach ($child in [IO.Directory]::EnumerateFileSystemEntries($src)) {
            CopySafe $child ([IO.Path]::Combine($dst, [IO.Path]::GetFileName($child)))
        }
    } else { [IO.File]::Copy($src, $dst, $false) }
}
$result = @{ user=$user; windows=$windows }
switch ($r.operation) {
    'capabilities' {
        $result.location = (Get-Location).ProviderPath
        $result.roots = @([IO.DriveInfo]::GetDrives() | Where-Object IsReady | ForEach-Object { $_.RootDirectory.FullName })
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
        $info = New-Object IO.FileInfo($p)
        if (!$info.Exists -or $info.Length -gt 1048576) { throw 'File is missing or exceeds the transfer limit.' }
        $bytes = [IO.File]::ReadAllBytes($p)
        if ($bytes.Length -gt 1048576) { throw 'File exceeds the transfer limit.' }
        $result.data = [Convert]::ToBase64String($bytes)
        $result.hash = HashFile $p
        $result.item = ItemInfo $info
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $actual = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '') } finally { $sha.Dispose() }
        if ($actual -ne $result.hash) { throw 'File changed during read.' }
    }
    'save' {
        $p = FullPath $r.path
        SafeAncestors $p
        if ([IO.File]::Exists($p) -and (([IO.File]::GetAttributes($p) -band [IO.FileAttributes]::ReparsePoint) -ne 0)) { throw 'Linked files cannot be replaced.' }
        $bytes = [Convert]::FromBase64String($r.data)
        if ($bytes.Length -gt 1048576) { throw 'File exceeds the transfer limit.' }
        if ((HashFile $p) -cne $r.expectedHash) { throw 'Destination changed.' }
        $parent = [IO.Path]::GetDirectoryName($p)
        $temp = [IO.Path]::Combine($parent, '.ps7sd-' + [Guid]::NewGuid().ToString('N') + '.tmp')
        $created = $false
        try {
            $stream = [IO.File]::Open($temp, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
            $created = $true
            try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush() } finally { $stream.Dispose() }
            if ((HashFile $p) -cne $r.expectedHash) { throw 'Destination changed before replacement.' }
            if ($null -eq $r.expectedHash) { [IO.File]::Move($temp, $p) }
            else { [IO.File]::Replace($temp, $p, [System.Management.Automation.Language.NullString]::Value) }
            $created = $false
            $result.hash = HashFile $p
            $sha = [Security.Cryptography.SHA256]::Create()
            try { $expected = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '') } finally { $sha.Dispose() }
            if ($result.hash -cne $expected) { throw 'Write could not be confirmed.' }
        } finally { if ($created -and [IO.File]::Exists($temp)) { [IO.File]::Delete($temp) } }
    }
    'stat' {
        $p = FullPath $r.path
        $result.hash = HashFile $p
        if ([IO.File]::Exists($p) -or [IO.Directory]::Exists($p)) { $result.item = ItemInfo (Get-Item -LiteralPath $p) }
    }
    'properties' {
        $p = FullPath $r.path
        if (![IO.File]::Exists($p) -and ![IO.Directory]::Exists($p)) { throw 'Item no longer exists.' }
        $result.item = NativePropertyInfo $p
    }
    'applyProperties' {
        $p = FullPath $r.path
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
            if ($null -ne $r.unixModeValue) {
                if (!$before.canEditUnixMode -or $before.permissionsStatus -ne 'Available' -or $null -eq $before.unixModeValue -or
                    ($r.unixModeValue -band (-bnot 0x1ff)) -ne 0) { throw 'Unix permission editing is unsupported.' }
                $special = $before.unixModeValue -band 0xe00
                $mode = $special -bor $r.unixModeValue
                [IO.File]::SetUnixFileMode($p, [IO.UnixFileMode]$mode)
            }
            $resolvedAclChanges = @()
            if ($aclChanges.Count -gt 0) {
                if (!$before.canEditAcl) { throw 'Native file identity could not be verified for safe ACL editing.' }
                if (!(Get-Command setfacl -ErrorAction SilentlyContinue)) { throw 'Native extended ACL editing is unsupported because setfacl is not installed.' }
                $arguments = @()
                foreach ($edit in $aclChanges) {
                    if ($edit.type -notin @('User','Group') -or
                        $edit.rights -notmatch '^[r-][w-][x-]$') { throw 'Unsupported native Unix ACL change.' }
                    $identityId = Resolve-NativeAclIdentity $edit
                    if ($identityId -notmatch '^[0-9]+$') { throw 'Unsupported native Unix ACL identity.' }
                    $principal = if ($edit.type -eq 'User') { 'u' } else { 'g' }
                    if ($edit.action -eq 'Add') { $arguments += @('-m', ($principal + ':' + $identityId + ':' + $edit.rights)) }
                    elseif ($edit.action -eq 'Remove') { $arguments += @('-x', ($principal + ':' + $identityId)) }
                    else { throw 'Unsupported native Unix ACL operation.' }
                    $resolvedAclChanges += New-ResolvedNativeAclChange $edit $identityId
                }
                & setfacl @arguments -- $p
                if ($LASTEXITCODE -ne 0) { throw 'The native Unix ACL update failed.' }
            }
        }
        $result.item = NativePropertyInfo $p
        if ($null -ne $r.unixModeValue -and (($result.item.unixModeValue -band 0x1ff) -ne $r.unixModeValue)) {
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
        $p = FullPath $r.path
        SafeAncestors $p
        $stream = [IO.File]::Open($p, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
        $stream.Dispose()
    }
    'newFolder' {
        $p = FullPath $r.path
        SafeAncestors $p
        if ([IO.File]::Exists($p) -or [IO.Directory]::Exists($p)) { throw 'Destination exists.' }
        [void][IO.Directory]::CreateDirectory($p)
    }
    { $_ -in 'copy','move','delete' } {
        $p = FullPath $r.path
        if ([IO.Path]::GetPathRoot($p) -eq $p) { throw 'Filesystem roots are protected.' }
        SafeAncestors $p
        SafeTree $p
        if ($null -ne $r.expectedHash -and (HashFile $p) -cne $r.expectedHash) { throw 'Source changed.' }
        if ($r.operation -eq 'delete') {
            if ([IO.Directory]::Exists($p)) { [IO.Directory]::Delete($p, $true) } else { [IO.File]::Delete($p) }
        } else {
            $dst = FullPath $r.destination
            SafeAncestors $dst
            $comparison = if ($windows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
            $prefix = $p.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
            if ($dst.Equals($p, $comparison) -or $dst.StartsWith($prefix, $comparison)) { throw 'Destination is inside the source.' }
            if ([IO.File]::Exists($dst) -or [IO.Directory]::Exists($dst)) { throw 'Destination exists.' }
            if ($r.operation -eq 'copy') { CopySafe $p $dst }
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

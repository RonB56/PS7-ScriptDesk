using PS7ScriptDesk.Application.Interfaces;

namespace PS7ScriptDesk.Shell.Features.WorkspaceProperties;

public sealed class WorkspacePropertiesDraft
{
    private static readonly string[] EditableAttributes = ["ReadOnly", "Hidden", "Archive", "System", "NotContentIndexed"];
    private FilesystemItem _baseline;
    private readonly Dictionary<string, bool> _attributes = new(StringComparer.Ordinal);
    private readonly List<FilesystemAclChange> _aclChanges = [];

    public FilesystemItem Baseline => _baseline;
    public UnixPermissionMode Permissions { get; set; }
    public IReadOnlyDictionary<string, bool> Attributes => _attributes;
    public IReadOnlyList<FilesystemAclChange> AclChanges => _aclChanges;

    public WorkspacePropertiesDraft(FilesystemItem baseline)
    {
        _baseline = baseline;
        ResetValues();
    }

    public bool HasChanges
    {
        get
        {
            if (_baseline.CanEditAttributes == true && EditableAttributes.Any(name =>
                ReadAttribute(_baseline.Attributes, name) != _attributes.GetValueOrDefault(name))) return true;
            if (_baseline.CanEditUnixMode == true && _baseline.UnixModeValue is { } mode)
                if (Permissions.ApplyTo(mode) != mode) return true;
            return _aclChanges.Count > 0;
        }
    }

    public void SetAttribute(string name, bool enabled)
    {
        if (!EditableAttributes.Contains(name, StringComparer.Ordinal)) throw new ArgumentOutOfRangeException(nameof(name));
        _attributes[name] = enabled;
    }

    public WorkspacePropertyChanges CreateChanges()
    {
        if (_baseline.IdentityToken is null) throw new InvalidOperationException("The native property baseline is unavailable.");
        var set = new List<string>();
        var clear = new List<string>();
        if (_baseline.CanEditAttributes == true)
        {
            foreach (var name in EditableAttributes)
            {
                var before = ReadAttribute(_baseline.Attributes, name);
                var after = _attributes.GetValueOrDefault(name);
                if (before == after) continue;
                (after ? set : clear).Add(name);
            }
        }
        int? mode = _baseline.CanEditUnixMode == true && _baseline.UnixModeValue is { } current &&
            (Permissions.ApplyTo(current) & UnixPermissionMode.OrdinaryMask) != (current & UnixPermissionMode.OrdinaryMask)
                ? Permissions.ApplyTo(current) & UnixPermissionMode.OrdinaryMask : null;
        return new WorkspacePropertyChanges(_baseline.IdentityToken, set.ToArray(), clear.ToArray(), mode, _aclChanges.ToArray());
    }

    public void AddAclChange(FilesystemAclChange change) => _aclChanges.Add(change);

    public void RemoveAclEntry(FilesystemAclEntry entry)
    {
        if (entry.IsInherited) throw new InvalidOperationException("Inherited access entries cannot be removed here.");
        if (_baseline.IsWindows == false &&
            (entry.Type is not ("USER" or "GROUP") || string.IsNullOrWhiteSpace(entry.IdentityId) ||
             !entry.IdentityId.All(char.IsAsciiDigit)))
            throw new InvalidOperationException("Only explicit numeric Unix user and group access entries can be removed.");
        _aclChanges.Add(new FilesystemAclChange("Remove", entry.Identity, entry.Type, entry.Rights,
            entry.IdentityId, entry.InheritanceFlags, entry.PropagationFlags));
    }

    public void Accept(FilesystemItem item)
    {
        _baseline = item;
        _aclChanges.Clear();
        ResetValues();
    }

    private void ResetValues()
    {
        foreach (var name in EditableAttributes) _attributes[name] = ReadAttribute(_baseline.Attributes, name);
        Permissions = _baseline.UnixModeValue is { } mode ? UnixPermissionMode.FromMode(mode) : default;
    }

    private static bool ReadAttribute(string? attributes, string name) =>
        attributes?.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Contains(name, StringComparer.OrdinalIgnoreCase) == true;
}

public sealed record WorkspacePropertyChanges(string ExpectedIdentity, string[] AttributesToSet,
    string[] AttributesToClear, int? UnixModeValue, FilesystemAclChange[] AclChanges);

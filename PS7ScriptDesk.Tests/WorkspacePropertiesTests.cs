using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Shell.Features.WorkspaceProperties;

namespace PS7ScriptDesk.Tests;

public sealed class WorkspacePropertiesTests
{
    [Fact]
    public void UnixAclRightsDisplaySeparatesAssignedAndEffectivePermissions()
    {
        var restricted = new FilesystemAclEntry("user:65534 (ID 65534)", "USER", "rwx", false,
            "65534", EffectiveRights: "r-x");
        var unrestricted = new FilesystemAclEntry("user:65535 (ID 65535)", "USER", "r--", false,
            "65535", EffectiveRights: "r--");

        Assert.Equal("rwx (effective r-x)", restricted.RightsDisplay);
        Assert.Equal("r--", unrestricted.RightsDisplay);
    }

    [Theory]
    [InlineData(0x1ed, "755")]
    [InlineData(0x1a4, "644")]
    [InlineData(0x9ed, "4755")]
    [InlineData(0xe00, "7000")]
    public void UnixOctalReflectsOrdinaryAndSpecialModeBits(int mode, string expected)
    {
        var permissions = UnixPermissionMode.FromMode(mode);
        Assert.Equal(expected, permissions.ToOctalString(mode));
        Assert.Equal(mode & 0x1ff, permissions.ApplyTo(mode) & 0x1ff);
    }

    [Fact]
    public void OrdinaryPermissionChangesKeepAllSpecialBits()
    {
        var original = 0xe00 | 0x1ff;
        var permissions = UnixPermissionMode.FromMode(original) with
        {
            OwnerWrite = false,
            GroupWrite = false,
            OtherRead = false,
            OtherWrite = false,
            OtherExecute = false
        };

        var updated = permissions.ApplyTo(original);

        Assert.Equal(0xe00, updated & UnixPermissionMode.SpecialMask);
        Assert.Equal(0x168, updated & UnixPermissionMode.OrdinaryMask);
        Assert.Equal("7550", permissions.ToOctalString(original));
    }

    [Fact]
    public void DraftCreatesOnlyChangedNativeAttributesAndRefreshResetsPendingState()
    {
        var baseline = new FilesystemItem("sample.txt", "/tmp/sample.txt", false, 12, null, null,
            "Archive, ReadOnly", IdentityToken: "native-baseline", CanEditAttributes: true);
        var draft = new WorkspacePropertiesDraft(baseline);

        draft.SetAttribute("ReadOnly", false);
        draft.SetAttribute("Hidden", true);

        Assert.True(draft.HasChanges);
        Assert.Equal(new[] { "Hidden" }, draft.CreateChanges().AttributesToSet);
        Assert.Equal(new[] { "ReadOnly" }, draft.CreateChanges().AttributesToClear);
        Assert.Equal("native-baseline", draft.CreateChanges().ExpectedIdentity);

        draft.Accept(baseline with { Attributes = "Archive, Hidden", IdentityToken = "refreshed-baseline" });

        Assert.False(draft.HasChanges);
        Assert.Equal("refreshed-baseline", draft.CreateChanges().ExpectedIdentity);
    }

    [Fact]
    public void DraftBuildsUnixModeWithoutChangingSpecialBits()
    {
        var baseline = new FilesystemItem("script.sh", "/tmp/script.sh", false, 12, null, null, null,
            UnixMode: "4755", UnixModeValue: 0x9ed, IdentityToken: "linux-baseline",
            PermissionsStatus: "Available", CanEditUnixMode: true);
        var draft = new WorkspacePropertiesDraft(baseline)
        {
            Permissions = UnixPermissionMode.FromMode(0x9ed) with { GroupWrite = true, OtherExecute = false }
        };

        var changes = draft.CreateChanges();

        Assert.Equal(0x1fc, changes.UnixModeValue);
        Assert.Equal("linux-baseline", changes.ExpectedIdentity);
        Assert.True(draft.HasChanges);
    }

    [Fact]
    public void DraftDoesNotMutateAnUnchangedUnixModeWithAnAclEdit()
    {
        var entry = new FilesystemAclEntry("user:1002", "USER", "r--", false, "1002");
        var baseline = new FilesystemItem("script.sh", "/tmp/script.sh", false, 12, null, null, null,
            UnixMode: "755", UnixModeValue: 0x1ed, IdentityToken: "linux-baseline",
            PermissionsStatus: "Available", SecurityStatus: "Available", CanEditUnixMode: true,
            CanEditAcl: true, Acl: [entry], IsWindows: false);
        var draft = new WorkspacePropertiesDraft(baseline);

        draft.AddAclChange(new FilesystemAclChange("Remove", entry.Identity, entry.Type, entry.Rights,
            entry.IdentityId));

        var changes = draft.CreateChanges();
        Assert.Null(changes.UnixModeValue);
        Assert.Single(changes.AclChanges);
    }

    [Fact]
    public void UnixBasePermissionEntriesCannotBeRemovedAsExtendedAclEntries()
    {
        var baseline = new FilesystemItem("script.sh", "/tmp/script.sh", false, 12, null, null, null,
            UnixMode: "755", UnixModeValue: 0x1ed, IdentityToken: "linux-baseline",
            PermissionsStatus: "Available", SecurityStatus: "Available", CanEditUnixMode: true,
            CanEditAcl: true, Acl: [new("user", "USER", "rwx", false)], IsWindows: false);
        var draft = new WorkspacePropertiesDraft(baseline);

        Assert.Throws<InvalidOperationException>(() => draft.RemoveAclEntry(Assert.Single(baseline.Acl!)));
    }

    [Fact]
    public void DraftCreatesNativeAclChangesAndNeverRemovesInheritedEntries()
    {
        var entry = new FilesystemAclEntry("DOMAIN\\Reader", "Allow", "Read", false,
            "S-1-5-21-100", "ContainerInherit, ObjectInherit", "None");
        var inherited = entry with { IsInherited = true };
        var item = new FilesystemItem("sample.txt", "C:\\work\\sample.txt", false, 12, null, null,
            "Archive", Acl: [entry, inherited], IdentityToken: "windows-baseline", SecurityStatus: "Available", CanEditAcl: true);
        var draft = new WorkspacePropertiesDraft(item);

        draft.RemoveAclEntry(entry);

        Assert.True(draft.HasChanges);
        Assert.Equal("Remove", Assert.Single(draft.CreateChanges().AclChanges).Action);
        Assert.Throws<InvalidOperationException>(() => draft.RemoveAclEntry(inherited));
    }
}

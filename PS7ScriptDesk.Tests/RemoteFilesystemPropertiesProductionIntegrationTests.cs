using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.PowerShell.Services;

namespace PS7ScriptDesk.Tests;

[Collection(PsesOwnedSessionEnvironmentCollection.Name)]
public sealed class RemoteFilesystemPropertiesProductionIntegrationTests
{
    [Fact(Timeout = 180_000)]
    public async Task NativePropertiesReadApplyReadBackAndRejectStaleIdentity()
    {
        var executable = Environment.GetEnvironmentVariable("PS7SCRIPT_DESK_TEST_PWSH")
            ?? throw new InvalidOperationException("An identity-verified PowerShell runtime is required.");
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT")
            ?? throw new InvalidOperationException("A task-local verified PSES candidate is required.");
        var taskRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_REMOTE_TASK_DIRECTORY")
            ?? throw new InvalidOperationException("A task-local fixture directory is required.");
        var fixtureRoot = Path.Combine(Path.GetFullPath(taskRoot), "native-properties-fixtures");
        Directory.CreateDirectory(fixtureRoot);
        var path = Path.Combine(fixtureRoot, "properties-Ω.txt");
        await File.WriteAllTextAsync(path, "task-local fixture");
        var previousRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        Environment.SetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT", psesRoot);
        var runtime = new PowerShellRuntimeInfo("PowerShell 7", "Core", "7.x", new Version(7, 0),
            "x64", executable, "RemoteFilesystemPropertiesIntegration", true, false, true, true);
        using var service = new PsesOwnedInteractiveSessionService(
            new ExperimentalRunFileBridgeFeatureGate(false),
            new ExperimentalRunSelectionBridgeFeatureGate(false),
            editorBridgeFeatureGate: null, loadProfilesAtStartup: false,
            externalProcessDataRootResolver: TestRepositoryPaths.CreatePsesDataRoot);
        try
        {
            await service.StartSessionAsync(runtime, _ => { }, fixtureRoot).WaitAsync(TimeSpan.FromSeconds(45));
            // Session startup can publish an initial target before the native PSES
            // runspace readiness snapshot has settled. Use the bridge's authoritative
            // readiness refresh before capturing the target for filesystem requests.
            var target = await service.RefreshExecutionTargetAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(target.IsVerified);
            var staleTarget = target with { RunspaceInstanceId = Guid.NewGuid() };
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await service.ExecuteAsync(
                staleTarget, new("capabilities"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20)));
            var capabilities = await service.ExecuteAsync(target, new("capabilities"), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            var first = await service.ExecuteAsync(target,
                new("properties", path, User: capabilities.User), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            var item = Assert.IsType<FilesystemItem>(first.Item);
            Assert.Equal(Path.GetFullPath(path), item.Path);
            Assert.Equal("properties-Ω.txt", item.Name);
            Assert.False(string.IsNullOrWhiteSpace(item.Modified));
            Assert.False(string.IsNullOrWhiteSpace(item.IdentityToken));
            Assert.NotNull(item.PathCaseSensitive);
            Assert.Equal(capabilities.Windows, item.IsWindows);
            Assert.NotNull(item.PermissionsStatus);
            Assert.NotNull(item.SecurityStatus);

            if (capabilities.Windows)
            {
                Assert.NotNull(item.Attributes);
                Assert.NotNull(item.Owner);
                Assert.NotEmpty(item.Acl ?? []);
                Assert.True(item.CanEditAttributes);
                Assert.True(item.CanEditAcl);
                var current = await service.ExecuteAsync(target,
                    new("properties", path, User: capabilities.User), CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(20));
                var currentItem = Assert.IsType<FilesystemItem>(current.Item);
                Assert.Equal(item.IdentityToken, currentItem.IdentityToken);
                File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
                await Assert.ThrowsAsync<IOException>(async () => await service.ExecuteAsync(target,
                    new("applyProperties", path, User: capabilities.User, ExpectedIdentity: currentItem.IdentityToken,
                        AttributesToSet: ["Hidden"]), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20)));
                var concurrentRefresh = await service.ExecuteAsync(target,
                    new("properties", path, User: capabilities.User), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
                var concurrentItem = Assert.IsType<FilesystemItem>(concurrentRefresh.Item);
                Assert.Contains("ReadOnly", concurrentItem.Attributes ?? "", StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Hidden", concurrentItem.Attributes ?? "", StringComparison.OrdinalIgnoreCase);
                var clearedReadOnly = await service.ExecuteAsync(target, new("applyProperties", path, User: capabilities.User,
                    ExpectedIdentity: concurrentItem.IdentityToken, AttributesToClear: ["ReadOnly"]), CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(20));
                Assert.DoesNotContain("ReadOnly", clearedReadOnly.Item?.Attributes ?? "", StringComparison.OrdinalIgnoreCase);
                currentItem = Assert.IsType<FilesystemItem>(clearedReadOnly.Item);
                var changed = await service.ExecuteAsync(target, new("applyProperties", path, User: capabilities.User,
                    ExpectedIdentity: currentItem.IdentityToken, AttributesToSet: ["Hidden"]), CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(20));
                Assert.Contains("Hidden", changed.Item?.Attributes ?? "", StringComparison.OrdinalIgnoreCase);
                await Assert.ThrowsAsync<IOException>(async () => await service.ExecuteAsync(target,
                    new("applyProperties", path, User: capabilities.User, ExpectedIdentity: "stale-identity",
                        AttributesToClear: ["Hidden"]), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20)));
                var refreshed = await service.ExecuteAsync(target, new("properties", path, User: capabilities.User), CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(20));
                var refreshedItem = Assert.IsType<FilesystemItem>(refreshed.Item);
                Assert.Contains("Hidden", refreshedItem.Attributes ?? "", StringComparison.OrdinalIgnoreCase);
                var cleared = await service.ExecuteAsync(target, new("applyProperties", path, User: capabilities.User,
                    ExpectedIdentity: refreshedItem.IdentityToken, AttributesToClear: ["Hidden"]), CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(20));
                Assert.DoesNotContain("Hidden", cleared.Item?.Attributes ?? "", StringComparison.OrdinalIgnoreCase);
                refreshed = await service.ExecuteAsync(target, new("properties", path, User: capabilities.User), CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(20));
                Assert.DoesNotContain("Hidden", refreshed.Item?.Attributes ?? "", StringComparison.OrdinalIgnoreCase);

                var testSid = "S-1-5-21-111111111-222222222-333333333-4567";
                var aclAdded = await service.ExecuteAsync(target, new("applyProperties", path, User: capabilities.User,
                    ExpectedIdentity: refreshed.Item?.IdentityToken,
                    AclChanges: [new("Add", testSid, "Allow", "Read", testSid, "None", "None")]), CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(20));
                var addedEntry = Assert.Single(aclAdded.Item?.Acl ?? [], entry => entry.IdentityId == testSid &&
                    entry.Type == "Allow" && !entry.IsInherited && entry.Rights.Contains("Read", StringComparison.OrdinalIgnoreCase));
                var aclRemoved = await service.ExecuteAsync(target, new("applyProperties", path, User: capabilities.User,
                    ExpectedIdentity: aclAdded.Item?.IdentityToken,
                    AclChanges: [new("Remove", addedEntry.Identity, addedEntry.Type, addedEntry.Rights,
                        addedEntry.IdentityId, addedEntry.InheritanceFlags, addedEntry.PropagationFlags)]), CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(20));
                Assert.DoesNotContain(aclRemoved.Item?.Acl ?? [], entry => entry.IdentityId == testSid && !entry.IsInherited);
            }
            else
            {
                Assert.NotNull(item.UnixModeValue);
                Assert.False(string.IsNullOrWhiteSpace(item.OwnerId));
                Assert.False(string.IsNullOrWhiteSpace(item.GroupId));
                Assert.True(item.CanEditUnixMode);
                var changedMode = (item.UnixModeValue!.Value ^ 0x8) & 0x1ff;
                var changed = await service.ExecuteAsync(target, new("applyProperties", path, User: capabilities.User,
                    ExpectedIdentity: item.IdentityToken, UnixModeValue: changedMode), CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(20));
                Assert.Equal(changedMode, changed.Item?.UnixModeValue!.Value & 0x1ff);
            }
        }
        finally
        {
            await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Environment.SetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT", previousRoot);
            try { File.SetAttributes(path, FileAttributes.Normal); } catch { }
            try { File.Delete(path); } catch { }
        }
    }

    [Fact(Timeout = 180_000)]
    public async Task RemoteSavePreservesWindowsSecurityAndRejectsStaleContent()
    {
        var executable = Environment.GetEnvironmentVariable("PS7SCRIPT_DESK_TEST_PWSH")
            ?? throw new InvalidOperationException("An identity-verified PowerShell runtime is required.");
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT")
            ?? throw new InvalidOperationException("A task-local verified PSES candidate is required.");
        var taskRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_REMOTE_TASK_DIRECTORY")
            ?? throw new InvalidOperationException("A task-local fixture directory is required.");
        var fixtureRoot = Path.Combine(Path.GetFullPath(taskRoot), "native-save-fixtures");
        Directory.CreateDirectory(fixtureRoot);
        var path = Path.Combine(fixtureRoot, "security-preserving-save.ps1");
        await File.WriteAllTextAsync(path, "before");
        string GetSecuritySddl() => FileSystemAclExtensions.GetAccessControl(new FileInfo(path))
            .GetSecurityDescriptorSddlForm(AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access);
        var initialSddl = GetSecuritySddl();
        var previousRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        Environment.SetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT", psesRoot);
        var runtime = new PowerShellRuntimeInfo("PowerShell 7", "Core", "7.x", new Version(7, 0),
            "x64", executable, "RemoteFilesystemSaveIntegration", true, false, true, true);
        using var service = new PsesOwnedInteractiveSessionService(
            new ExperimentalRunFileBridgeFeatureGate(false),
            new ExperimentalRunSelectionBridgeFeatureGate(false),
            editorBridgeFeatureGate: null, loadProfilesAtStartup: false,
            externalProcessDataRootResolver: TestRepositoryPaths.CreatePsesDataRoot);
        try
        {
            await service.StartSessionAsync(runtime, _ => { }, fixtureRoot).WaitAsync(TimeSpan.FromSeconds(45));
            var target = await service.RefreshExecutionTargetAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(target.IsVerified);
            var capabilities = await service.ExecuteAsync(target, new("capabilities"), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(capabilities.Windows);
            var before = await service.ExecuteAsync(target, new("stat", path, User: capabilities.User), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.NotNull(before.Item?.NativeIdentity);
            Assert.Equal(1L, before.Item?.HardLinkCount);
            var replacementBytes = Encoding.UTF8.GetBytes("after");
            var saved = await service.ExecuteAsync(target, new("save", path, User: capabilities.User,
                Data: Convert.ToBase64String(replacementBytes), ExpectedHash: before.Hash,
                ExpectedNativeIdentity: before.Item?.NativeIdentity), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(Convert.ToHexString(SHA256.HashData(replacementBytes)), saved.Hash);
            Assert.Equal("after", await File.ReadAllTextAsync(path));
            Assert.NotNull(saved.Item?.NativeIdentity);
            Assert.Equal(initialSddl, GetSecuritySddl());
            Assert.Empty(Directory.EnumerateFiles(fixtureRoot, ".ps7sd-*.tmp"));

            await File.WriteAllTextAsync(path, "external-change");
            var stale = await Assert.ThrowsAsync<IOException>(async () => await service.ExecuteAsync(target,
                new("save", path, User: capabilities.User, Data: Convert.ToBase64String(replacementBytes),
                    ExpectedHash: saved.Hash, ExpectedNativeIdentity: saved.Item?.NativeIdentity), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Contains("destination changed since it was loaded", stale.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("external-change", await File.ReadAllTextAsync(path));
        }
        finally
        {
            await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Environment.SetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT", previousRoot);
            try { File.SetAttributes(path, FileAttributes.Normal); } catch { }
        }
    }

    [Fact(Timeout = 180_000)]
    public async Task RemoteCopyRejectsDestinationInsideNativeSourceDirectory()
    {
        var executable = Environment.GetEnvironmentVariable("PS7SCRIPT_DESK_TEST_PWSH")
            ?? throw new InvalidOperationException("An identity-verified PowerShell runtime is required.");
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT")
            ?? throw new InvalidOperationException("A task-local verified PSES candidate is required.");
        var taskRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_REMOTE_TASK_DIRECTORY")
            ?? throw new InvalidOperationException("A task-local fixture directory is required.");
        var fixtureRoot = Path.Combine(Path.GetFullPath(taskRoot), "native-copy-fixtures");
        var source = Path.Combine(fixtureRoot, "source");
        var destination = Path.Combine(source, "nested-destination");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "item.txt"), "task-local fixture");
        var previousRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        Environment.SetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT", psesRoot);
        var runtime = new PowerShellRuntimeInfo("PowerShell 7", "Core", "7.x", new Version(7, 0),
            "x64", executable, "RemoteFilesystemCopyIntegration", true, false, true, true);
        using var service = new PsesOwnedInteractiveSessionService(
            new ExperimentalRunFileBridgeFeatureGate(false),
            new ExperimentalRunSelectionBridgeFeatureGate(false),
            editorBridgeFeatureGate: null, loadProfilesAtStartup: false,
            externalProcessDataRootResolver: TestRepositoryPaths.CreatePsesDataRoot);
        try
        {
            await service.StartSessionAsync(runtime, _ => { }, fixtureRoot).WaitAsync(TimeSpan.FromSeconds(45));
            var target = await service.RefreshExecutionTargetAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            var capabilities = await service.ExecuteAsync(target, new("capabilities"), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            var sourceInfo = await service.ExecuteAsync(target, new("stat", source, User: capabilities.User), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.NotNull(sourceInfo.Item?.NativeIdentity);

            var failure = await Assert.ThrowsAsync<IOException>(async () => await service.ExecuteAsync(target,
                new("copy", source, destination, User: capabilities.User,
                    ExpectedIdentity: sourceInfo.Item?.IdentityToken), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Contains("destination is the source directory or one of its descendants", failure.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(destination));
            Assert.Equal("task-local fixture", await File.ReadAllTextAsync(Path.Combine(source, "item.txt")));
        }
        finally
        {
            await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Environment.SetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT", previousRoot);
            try { Directory.Delete(fixtureRoot, recursive: true); } catch { }
        }
    }

    [Fact(Timeout = 180_000)]
    public async Task NativePathRelationUsesFilesystemObjectAncestry()
    {
        var executable = Environment.GetEnvironmentVariable("PS7SCRIPT_DESK_TEST_PWSH")
            ?? throw new InvalidOperationException("An identity-verified PowerShell runtime is required.");
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT")
            ?? throw new InvalidOperationException("A task-local verified PSES candidate is required.");
        var taskRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_REMOTE_TASK_DIRECTORY")
            ?? throw new InvalidOperationException("A task-local fixture directory is required.");
        var fixtureRoot = Path.Combine(Path.GetFullPath(taskRoot), "native-path-relation-fixtures-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(fixtureRoot, "CaseSource");
        var child = Path.Combine(root, "child");
        var file = Path.Combine(child, "document.ps1");
        var outside = Path.Combine(fixtureRoot, "outside.ps1");
        Directory.CreateDirectory(child);
        await File.WriteAllTextAsync(file, "inside");
        await File.WriteAllTextAsync(outside, "outside");
        var previousRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        Environment.SetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT", psesRoot);
        var runtime = new PowerShellRuntimeInfo("PowerShell 7", "Core", "7.x", new Version(7, 0),
            "x64", executable, "RemoteFilesystemPathRelation", true, false, true, true);
        using var service = new PsesOwnedInteractiveSessionService(
            new ExperimentalRunFileBridgeFeatureGate(false),
            new ExperimentalRunSelectionBridgeFeatureGate(false),
            editorBridgeFeatureGate: null, loadProfilesAtStartup: false,
            externalProcessDataRootResolver: TestRepositoryPaths.CreatePsesDataRoot);
        try
        {
            await service.StartSessionAsync(runtime, _ => { }, fixtureRoot).WaitAsync(TimeSpan.FromSeconds(45));
            var target = await service.RefreshExecutionTargetAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
            var capabilities = await service.ExecuteAsync(target, new("capabilities"), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            var childRelation = await service.ExecuteAsync(target,
                new("pathRelation", file, root, User: capabilities.User), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(childRelation.IsWithinRoot);
            Assert.Equal(Path.Combine("child", "document.ps1"), childRelation.RelativePath);

            var selfRelation = await service.ExecuteAsync(target,
                new("pathRelation", root, root, User: capabilities.User), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(selfRelation.IsWithinRoot);
            Assert.Equal(string.Empty, selfRelation.RelativePath);

            // On the default case-insensitive Windows directory, different lexical
            // casing still resolves to the same source directory native identity.
            var caseAlias = Path.Combine(fixtureRoot, "casesource", "child", "document.ps1");
            var aliasRelation = await service.ExecuteAsync(target,
                new("pathRelation", caseAlias, root, User: capabilities.User), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(aliasRelation.IsWithinRoot);
            Assert.Equal(Path.Combine("child", "document.ps1"), aliasRelation.RelativePath);

            var outsideRelation = await service.ExecuteAsync(target,
                new("pathRelation", outside, root, User: capabilities.User), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(outsideRelation.IsWithinRoot);
            Assert.Null(outsideRelation.RelativePath);
        }
        finally
        {
            await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Environment.SetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT", previousRoot);
            try { Directory.Delete(fixtureRoot, recursive: true); } catch { }
        }
    }

    [Fact(Timeout = 180_000)]
    public async Task NativeHiddenItemsRemainVisibleAndUsableAcrossFilesystemOperations()
    {
        var executable = Environment.GetEnvironmentVariable("PS7SCRIPT_DESK_TEST_PWSH")
            ?? throw new InvalidOperationException("An identity-verified PowerShell runtime is required.");
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT")
            ?? throw new InvalidOperationException("A task-local verified PSES candidate is required.");
        var taskRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_REMOTE_TASK_DIRECTORY")
            ?? throw new InvalidOperationException("A task-local fixture directory is required.");
        var fixtureRoot = Path.Combine(Path.GetFullPath(taskRoot), "native-hidden-fixtures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureRoot);
        var hiddenFile = Path.Combine(fixtureRoot, ".hidden Ω.ps1");
        var hiddenFolder = Path.Combine(fixtureRoot, ".hidden-folder");
        await File.WriteAllTextAsync(hiddenFile, "before hidden save");
        Directory.CreateDirectory(hiddenFolder);
        var hiddenChild = Path.Combine(hiddenFolder, ".nested-hidden.txt");
        await File.WriteAllTextAsync(hiddenChild, "nested hidden");
        File.SetAttributes(hiddenFile, File.GetAttributes(hiddenFile) | FileAttributes.Hidden);
        File.SetAttributes(hiddenFolder, File.GetAttributes(hiddenFolder) | FileAttributes.Hidden);
        var previousRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        Environment.SetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT", psesRoot);
        var runtime = new PowerShellRuntimeInfo("PowerShell 7", "Core", "7.x", new Version(7, 0),
            "x64", executable, "RemoteFilesystemHiddenItemsIntegration", true, false, true, true);
        using var service = new PsesOwnedInteractiveSessionService(
            new ExperimentalRunFileBridgeFeatureGate(false),
            new ExperimentalRunSelectionBridgeFeatureGate(false),
            editorBridgeFeatureGate: null, loadProfilesAtStartup: false,
            externalProcessDataRootResolver: TestRepositoryPaths.CreatePsesDataRoot);
        try
        {
            await service.StartSessionAsync(runtime, _ => { }, fixtureRoot).WaitAsync(TimeSpan.FromSeconds(45));
            var target = await service.RefreshExecutionTargetAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
            var capabilities = await service.ExecuteAsync(target, new("capabilities"), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(capabilities.Windows);

            var listing = await service.ExecuteAsync(target, new("list", fixtureRoot, User: capabilities.User), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Contains(listing.Items ?? [], item => item.Name == Path.GetFileName(hiddenFile));
            Assert.Contains(listing.Items ?? [], item => item.Name == Path.GetFileName(hiddenFolder) && item.Directory);

            var read = await service.ExecuteAsync(target, new("read", hiddenFile, User: capabilities.User), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal("before hidden save", Encoding.UTF8.GetString(Convert.FromBase64String(read.Data!)));
            var saved = await service.ExecuteAsync(target, new("save", hiddenFile, User: capabilities.User,
                Data: Convert.ToBase64String(Encoding.UTF8.GetBytes("after hidden save")), ExpectedHash: read.Hash,
                ExpectedNativeIdentity: read.Item?.NativeIdentity), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Contains("Hidden", saved.Item?.Attributes ?? "", StringComparison.OrdinalIgnoreCase);

            var copiedPath = Path.Combine(fixtureRoot, ".copied-hidden.ps1");
            try
            {
                await service.ExecuteAsync(target, new("copy", hiddenFile, copiedPath, User: capabilities.User,
                    ExpectedHash: saved.Hash, ExpectedIdentity: saved.Item?.IdentityToken), CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(20));
            }
            catch (IOException exception) when (exception.Data["FilesystemErrorKind"] is string errorKind)
            {
                throw new InvalidOperationException($"Hidden file Copy failed with bridge classification {errorKind}.", exception);
            }
            var copiedProperties = await service.ExecuteAsync(target, new("properties", copiedPath, User: capabilities.User), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Contains("Hidden", copiedProperties.Item?.Attributes ?? "", StringComparison.OrdinalIgnoreCase);

            var renamedPath = Path.Combine(fixtureRoot, ".renamed-hidden.ps1");
            var copiedStat = await service.ExecuteAsync(target, new("stat", copiedPath, User: capabilities.User), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(string.IsNullOrWhiteSpace(saved.Item?.NativeIdentity));
            Assert.False(string.IsNullOrWhiteSpace(copiedStat.Item?.NativeIdentity));
            Assert.NotEqual(saved.Item?.NativeIdentity, copiedStat.Item?.NativeIdentity);
            await service.ExecuteAsync(target, new("move", copiedPath, renamedPath, User: capabilities.User,
                ExpectedHash: copiedStat.Hash, ExpectedIdentity: copiedStat.Item?.IdentityToken), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            var renamedProperties = await service.ExecuteAsync(target, new("properties", renamedPath, User: capabilities.User), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Contains("Hidden", renamedProperties.Item?.Attributes ?? "", StringComparison.OrdinalIgnoreCase);

            await service.ExecuteAsync(target, new("delete", renamedPath, User: capabilities.User,
                ExpectedHash: renamedProperties.Hash, ExpectedIdentity: renamedProperties.Item?.IdentityToken), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            var deleted = await service.ExecuteAsync(target, new("stat", renamedPath, User: capabilities.User), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Null(deleted.Item);
            Assert.True(File.Exists(hiddenChild));

            var copiedFolder = Path.Combine(fixtureRoot, "recursive-copy Ω");
            var sourceFolder = await service.ExecuteAsync(target,
                new("stat", hiddenFolder, User: capabilities.User), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
            await service.ExecuteAsync(target, new("copy", hiddenFolder, copiedFolder, User: capabilities.User,
                ExpectedIdentity: sourceFolder.Item?.IdentityToken), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            var copiedFolderInfo = await service.ExecuteAsync(target,
                new("stat", copiedFolder, User: capabilities.User), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
            var copiedChildPath = Path.Combine(copiedFolder, Path.GetFileName(hiddenChild));
            var copiedChildInfo = await service.ExecuteAsync(target,
                new("stat", copiedChildPath, User: capabilities.User), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
            var sourceChildInfo = await service.ExecuteAsync(target,
                new("stat", hiddenChild, User: capabilities.User), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(string.IsNullOrWhiteSpace(sourceFolder.Item?.NativeIdentity));
            Assert.False(string.IsNullOrWhiteSpace(copiedFolderInfo.Item?.NativeIdentity));
            Assert.NotEqual(sourceFolder.Item?.NativeIdentity, copiedFolderInfo.Item?.NativeIdentity);
            Assert.False(string.IsNullOrWhiteSpace(sourceChildInfo.Item?.NativeIdentity));
            Assert.False(string.IsNullOrWhiteSpace(copiedChildInfo.Item?.NativeIdentity));
            Assert.NotEqual(sourceChildInfo.Item?.NativeIdentity, copiedChildInfo.Item?.NativeIdentity);
            Assert.Equal("nested hidden", await File.ReadAllTextAsync(copiedChildPath));
        }
        finally
        {
            await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Environment.SetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT", previousRoot);
            try { File.SetAttributes(hiddenFile, FileAttributes.Normal); } catch { }
            try { File.SetAttributes(hiddenFolder, FileAttributes.Directory); } catch { }
            try { Directory.Delete(fixtureRoot, recursive: true); } catch { }
        }
    }

    [Fact(Timeout = 180_000)]
    public async Task FailedCopyPreservesPartialArtifactAndReportsOutcome()
    {
        var executable = Environment.GetEnvironmentVariable("PS7SCRIPT_DESK_TEST_PWSH")
            ?? throw new InvalidOperationException("An identity-verified PowerShell runtime is required.");
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT")
            ?? throw new InvalidOperationException("A task-local verified PSES candidate is required.");
        var taskRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_REMOTE_TASK_DIRECTORY")
            ?? throw new InvalidOperationException("A task-local fixture directory is required.");
        var fixtureRoot = Path.Combine(Path.GetFullPath(taskRoot), "partial-copy-fixtures-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(fixtureRoot, "source");
        var destination = Path.Combine(fixtureRoot, "partial-destination");
        Directory.CreateDirectory(source);
        for (var index = 0; index < 8; index++)
            await File.WriteAllTextAsync(Path.Combine(source, $"copy-item-{index:D2}.txt"), $"task-local copy fixture {index}");
        var sourceEntries = Directory.EnumerateFiles(source).ToArray();
        Assert.True(sourceEntries.Length > 1);
        var deniedPath = sourceEntries[^1];
        var currentSid = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var denyRule = new FileSystemAccessRule(currentSid, FileSystemRights.ReadData, AccessControlType.Deny);
        var deniedAcl = FileSystemAclExtensions.GetAccessControl(new FileInfo(deniedPath));
        deniedAcl.AddAccessRule(denyRule);
        FileSystemAclExtensions.SetAccessControl(new FileInfo(deniedPath), deniedAcl);

        var previousRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        Environment.SetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT", psesRoot);
        var runtime = new PowerShellRuntimeInfo("PowerShell 7", "Core", "7.x", new Version(7, 0),
            "x64", executable, "RemoteFilesystemPartialCopyIntegration", true, false, true, true);
        using var service = new PsesOwnedInteractiveSessionService(
            new ExperimentalRunFileBridgeFeatureGate(false),
            new ExperimentalRunSelectionBridgeFeatureGate(false),
            editorBridgeFeatureGate: null, loadProfilesAtStartup: false,
            externalProcessDataRootResolver: TestRepositoryPaths.CreatePsesDataRoot);
        try
        {
            await service.StartSessionAsync(runtime, _ => { }, fixtureRoot).WaitAsync(TimeSpan.FromSeconds(45));
            var target = await service.RefreshExecutionTargetAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
            var capabilities = await service.ExecuteAsync(target, new("capabilities"), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(capabilities.Windows);
            var sourceStat = await service.ExecuteAsync(target,
                new("stat", source, User: capabilities.User), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
            var failure = await Assert.ThrowsAsync<IOException>(async () => await service.ExecuteAsync(target,
                new("copy", source, destination, User: capabilities.User, ExpectedIdentity: sourceStat.Item?.IdentityToken),
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Contains("partial copy", failure.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(Directory.Exists(destination));
            Assert.True(File.Exists(Path.Combine(destination, Path.GetFileName(sourceEntries[0]))));
            var partialAcl = FileSystemAclExtensions.GetAccessControl(new DirectoryInfo(destination));
            var partialOwner = partialAcl.GetOwner(typeof(System.Security.Principal.SecurityIdentifier));
            var partialRules = partialAcl.GetAccessRules(includeExplicit: true, includeInherited: false,
                targetType: typeof(System.Security.Principal.SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
            Assert.True(partialAcl.AreAccessRulesProtected);
            Assert.Equal(currentSid, partialOwner);
            Assert.Single(partialRules);
            Assert.Equal(currentSid, partialRules[0].IdentityReference);
            Assert.Equal(AccessControlType.Allow, partialRules[0].AccessControlType);
            Assert.Equal(FileSystemRights.FullControl, partialRules[0].FileSystemRights & FileSystemRights.FullControl);
        }
        finally
        {
            await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Environment.SetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT", previousRoot);
            try
            {
                var cleanupAcl = FileSystemAclExtensions.GetAccessControl(new FileInfo(deniedPath));
                cleanupAcl.RemoveAccessRuleSpecific(denyRule);
                FileSystemAclExtensions.SetAccessControl(new FileInfo(deniedPath), cleanupAcl);
            }
            catch { }
            try { File.SetAttributes(deniedPath, FileAttributes.Normal); } catch { }
            try { Directory.Delete(fixtureRoot, recursive: true); } catch { }
        }
    }
}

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
}

using System.Text;
using System.Collections.ObjectModel;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Application.Diagnostics;

namespace PS7ScriptDesk.UI.ViewModels;

public partial class MainWindowViewModel
{
    private readonly SemaphoreSlim _remoteFilesystemGate = new(1, 1);
    private RemoteDocumentEndpoint? _remoteWorkspaceEndpoint;
    private string? _remoteWorkspaceUser;
    private PsesExecutionTargetInfo? _remoteWorkspaceOwnerTarget;
    private string? _localWorkspaceBeforeRemote;
    private PsesExecutionTargetInfo? _verifiedFilesystemTarget;
    private RemoteDocumentEndpoint? _verifiedFilesystemEndpoint;
    private string? _verifiedFilesystemUser;
    private FilesystemResult? _verifiedFilesystemCapabilities;
    private long _remoteWorkspaceRefreshGeneration;
    private long _workspaceOwnershipGeneration;
    private string? _workspaceListingStatus;
    public bool IsWorkspaceListingCurrent { get; private set; } = true;
    public string WorkspaceListingStatusText => _workspaceListingStatus ?? WorkspaceLoadingText;

    private void SetWorkspaceListingState(bool current, string? status = null, bool clearRows = false)
    {
        IsWorkspaceListingCurrent = current;
        _workspaceListingStatus = status;
        if (clearRows)
        {
            _workspaceAllItems = [];
            WorkspaceItems = [];
            SelectedWorkspaceItem = null;
            UpdateWorkspaceCounts();
        }
        OnPropertyChanged(nameof(IsWorkspaceListingCurrent));
        OnPropertyChanged(nameof(WorkspaceListingStatusText));
        OnPropertyChanged(nameof(IsWorkspaceCommandsEnabled));
        OnPropertyChanged(nameof(IsWorkspaceMutationEnabled));
    }

    private static bool IsConfirmedMissingWorkspace(Exception exception) =>
        exception is FileNotFoundException or DirectoryNotFoundException ||
        exception is IOException && exception.Data["FilesystemErrorKind"] is string kind &&
        kind is "FileNotFoundException" or "DirectoryNotFoundException" or "MissingItem";
    public bool HasRemoteWorkspace => _remoteWorkspaceEndpoint is not null;
    public string? RemoteWorkspaceHost => _remoteWorkspaceEndpoint?.Host;
    public string? WorkspaceFilesystemRoot => _currentWorkspaceFolderPath;
    public string WorkspaceParentPath(string path)
    {
        if (!HasRemoteWorkspace) return Path.GetDirectoryName(path) ?? path;
        var separator = _remoteWorkspaceEndpoint?.FileSystem == RemoteFileSystemKind.Unix ? '/' : '\\';
        var index = path.LastIndexOf(separator);
        return index <= 0 ? separator.ToString() : path[..(index + (index == 2 && path[1] == ':' ? 1 : 0))];
    }

    public async Task OpenWorkspaceFileAsync(WorkspaceOperation context, CancellationToken token)
    {
        EnsureWorkspaceOperation(context);
        if (context.Endpoint is { } endpoint) await OpenRemoteFileAsync(endpoint, context.User!, context.Path, token, context.Target, context);
        else OpenFileFromPath(context.Path);
    }
    public sealed record WorkspaceOperation(long Generation, string Root, RemoteDocumentEndpoint? Endpoint,
        string? User, PsesExecutionTargetInfo? Target, string Path, string? Destination = null,
        bool IsRemoteBrowserOperation = false, string[]? ProtectedRoots = null);
    public bool IsRemoteWorkspaceReady => !HasRemoteWorkspace ||
        (_verifiedFilesystemTarget == _psesExecutionTarget && _psesExecutionTarget.IsVerified && _psesExecutionTarget.IsRemote &&
         _remoteWorkspaceEndpoint!.Matches(_verifiedFilesystemEndpoint));
    public Func<EditorTabViewModel, Task<bool>>? RemoteSaveAsRequested { get; set; }

    public async Task<bool> TryPrepareRemoteDocumentsForCloseAsync()
    {
        foreach (var tab in OpenTabs.Where(t => t.IsRemoteOwned && t.IsDirty).ToArray())
            if (!await TryHandleRemoteUnsavedChangesAsync(tab)) return false;
        return true;
    }

    private async Task<bool> TryHandleRemoteUnsavedChangesAsync(EditorTabViewModel tab)
    {
        if (!tab.IsDirty) return true;
        FlushRecoverySnapshot(tab, "RemoteUnsavedChangesPrompt");
        var decision = _userPromptService.ShowUnsavedChangesPrompt(tab.Title);
        if (decision == UnsavedChangesDecision.Discard)
        {
            ClearRecoveryStateForTab(tab, "DiscardedByUser");
            tab.MarkSaved();
            return true;
        }
        if (decision != UnsavedChangesDecision.Save) return false;
        try
        {
            if (tab.RemoteDocument?.Path is { } path)
                return await SaveRemoteDocumentAsync(tab, path, true, CancellationToken.None) && !tab.IsDirty;
            return RemoteSaveAsRequested is not null && await RemoteSaveAsRequested(tab) && !tab.IsDirty;
        }
        catch (Exception ex) { SetImportantStatus("Remote operation failed: " + ex.Message, "Error"); return false; }
    }

    public async Task SaveAllDocumentsAsync()
    {
        foreach (var tab in OpenTabs.Where(t => t.IsDirty && t is not DiffTabViewModel).ToArray())
        {
            try
            {
                if (tab.IsRemoteOwned)
                {
                    if (tab.RemoteDocument?.Path is { } path)
                        await SaveRemoteDocumentAsync(tab, path, true, CancellationToken.None);
                    else if (RemoteSaveAsRequested is not null) await RemoteSaveAsRequested(tab);
                }
                else if (string.IsNullOrWhiteSpace(tab.FilePath))
                {
                    var path = _userPromptService.ShowSaveFileDialog(GetSuggestedSaveFileName(tab));
                    if (path is not null) SaveTabAsCore(tab, path);
                }
                else SaveTabCore(tab);
            }
            catch (Exception ex) { StatusText = $"Save failed for {tab.Title}: {ex.Message}"; }
        }
    }

    public WorkspaceOperation CaptureWorkspaceOperation(string path, string? destination = null)
    {
        var root = _currentWorkspaceFolderPath ?? throw new IOException("No workspace is open.");
        var target = HasRemoteWorkspace ? _psesExecutionTarget : null;
        var context = new WorkspaceOperation(_workspaceOwnershipGeneration, root, _remoteWorkspaceEndpoint,
            _remoteWorkspaceUser, target, path, destination);
        EnsureWorkspaceOperation(context);
        return context;
    }

    public bool CanMutateExplorerContext(string path) => IsWorkspaceMutationEnabled && IsRemoteWorkspaceReady &&
        _currentWorkspaceFolderPath is { } root && (_remoteWorkspaceEndpoint is { } endpoint
            ? WithinRoot(root, path, endpoint.FileSystem)
            : IsExplorerPathWithinRoot(root, path));

    public bool IsProtectedExplorerOperationRoot(string path)
    {
        try
        {
            var context = CaptureWorkspaceOperation(path);
            return IsProtectedOperationRoot(context, path);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException) { return true; }
    }

    public WorkspaceOperation CaptureRemoteBrowserOperation(PsesExecutionTargetInfo target, RemoteDocumentEndpoint endpoint,
        string user, IReadOnlyList<string> protectedRoots, string path, string? destination = null)
    {
        if (!IsRemoteFilesystemTargetCurrent(target, endpoint, user))
            throw new InvalidOperationException("The original remote browser target is unavailable.");
        if (string.IsNullOrWhiteSpace(path)) throw new IOException("A remote browser path is required.");
        var roots = (protectedRoots ?? []).Where(root => !string.IsNullOrWhiteSpace(root)).Distinct(
            endpoint.FileSystem == RemoteFileSystemKind.Unix ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase).ToArray();
        return new WorkspaceOperation(_workspaceOwnershipGeneration, roots.FirstOrDefault() ?? path,
            endpoint, user, target, path, destination, IsRemoteBrowserOperation: true, ProtectedRoots: roots);
    }

    private bool IsWorkspaceOperationCurrent(WorkspaceOperation context) => context.IsRemoteBrowserOperation
        ? context.Endpoint is { } browserEndpoint && context.User is { } browserUser && context.Target is { IsVerified: true, IsRemote: true } browserTarget &&
          browserTarget == _psesExecutionTarget && browserTarget == _psesExecutionTargetSource?.CurrentExecutionTarget &&
          browserTarget == _verifiedFilesystemTarget && browserEndpoint.Matches(_verifiedFilesystemEndpoint) && browserUser == _verifiedFilesystemUser
        :
        context.Generation == _workspaceOwnershipGeneration && context.Root == _currentWorkspaceFolderPath &&
        context.Endpoint == _remoteWorkspaceEndpoint && context.User == _remoteWorkspaceUser &&
        (context.Endpoint is null || (context.Target is { IsVerified: true, IsRemote: true } target &&
            target == _psesExecutionTarget && target == _psesExecutionTargetSource?.CurrentExecutionTarget &&
            target == _verifiedFilesystemTarget && context.Endpoint.Matches(_verifiedFilesystemEndpoint)));

    private bool IsWorkspaceClipboardOwnerCurrent(WorkspaceClipboard clipboard)
    {
        if (clipboard.OwnerGeneration != _filesystemClipboardOwnerGeneration) return false;
        if (!clipboard.IsRemoteBrowserOwner &&
            (clipboard.Endpoint != _remoteWorkspaceEndpoint || clipboard.User != _remoteWorkspaceUser)) return false;
        if (clipboard.Endpoint is null) return !HasRemoteWorkspace;
        return clipboard.Target is { IsVerified: true, IsRemote: true } target && target == _psesExecutionTarget &&
            target == _psesExecutionTargetSource?.CurrentExecutionTarget && target == _verifiedFilesystemTarget &&
            clipboard.Endpoint.Matches(_verifiedFilesystemEndpoint) && clipboard.User == _verifiedFilesystemUser;
    }

    private void EnsureWorkspaceOperation(WorkspaceOperation context)
    {
        if (!IsWorkspaceOperationCurrent(context))
            throw new InvalidOperationException("The original workspace or remote target is unavailable.");
    }

    private Task<FilesystemResult> WorkspaceFilesystemAsync(WorkspaceOperation context, FilesystemRequest request,
        CancellationToken token, Action? beforeAdmission = null)
    {
        EnsureWorkspaceOperation(context);
        void Admit() { EnsureWorkspaceOperation(context); beforeAdmission?.Invoke(); }
        if (context.Endpoint is { } endpoint)
            return RemoteFilesystemAsync(endpoint, context.User!, request, token, context.Target, Admit);
        Admit();
        return Task.Run(() => LocalWorkspaceFilesystem.Execute(request, token), token);
    }

    public string WorkspaceChildPath(WorkspaceOperation context, string parent, string name)
    {
        var windows = context.Endpoint?.FileSystem != RemoteFileSystemKind.Unix;
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Contains('/') ||
            (windows && (name.Contains('\\') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)))
            throw new IOException("Enter a valid single filename.");
        if (context.Endpoint is null) return Path.Combine(parent, name);
        var separator = windows ? '\\' : '/';
        return parent.TrimEnd(separator) + separator + name;
    }

    public async Task<FilesystemItem> WorkspacePropertiesAsync(WorkspaceOperation context, CancellationToken token)
    {
        var operationId = "PropertiesRead-" + Guid.NewGuid().ToString("N");
        using var diagnostics = DeveloperDiagnostics.BeginTimedOperation("RemoteFilesystem", "PropertiesMetadataRead",
            "Retrieving native filesystem properties.", operationId: operationId,
            additionalProperties: new Dictionary<string, object?>
            {
                ["IsRemote"] = context.Endpoint is not null,
                ["Generation"] = context.Generation
            });
        try
        {
            EnsureWorkspaceOperation(context);
            DeveloperDiagnostics.LogInfo("RemoteFilesystem", "Native properties request admitted for the captured target.",
                new Dictionary<string, object?> { ["OperationId"] = operationId, ["IsRemote"] = context.Endpoint is not null });
            var result = await WorkspaceFilesystemAsync(context, new("properties", context.Path), token);
            EnsureWorkspaceOperation(context);
            var item = result.Item ?? throw new IOException("Item no longer exists.");
            DeveloperDiagnostics.LogInfo("RemoteFilesystem", "Native properties and edit capabilities retrieved.",
                new Dictionary<string, object?>
                {
                    ["OperationId"] = operationId, ["PermissionsStatus"] = item.PermissionsStatus,
                    ["SecurityStatus"] = item.SecurityStatus, ["CanEditAttributes"] = item.CanEditAttributes,
                    ["CanEditUnixMode"] = item.CanEditUnixMode, ["CanEditAcl"] = item.CanEditAcl
                });
            return item;
        }
        catch (OperationCanceledException)
        {
            DeveloperDiagnostics.LogInfo("RemoteFilesystem", "Native filesystem properties retrieval was cancelled.",
                new Dictionary<string, object?> { ["OperationId"] = operationId });
            throw;
        }
        catch (Exception ex)
        {
            DeveloperDiagnostics.LogWarning("RemoteFilesystem", "Native filesystem property retrieval failed.",
                new Dictionary<string, object?> { ["OperationId"] = operationId, ["ExceptionType"] = ex.GetType().FullName });
            throw;
        }
    }

    public async Task<FilesystemItem> ApplyWorkspacePropertiesAsync(WorkspaceOperation context, string expectedIdentity,
        string[] attributesToSet, string[] attributesToClear, int? unixModeValue,
        FilesystemAclChange[] aclChanges, CancellationToken token)
    {
        var operationId = "PropertiesApply-" + Guid.NewGuid().ToString("N");
        using var diagnostics = DeveloperDiagnostics.BeginTimedOperation("RemoteFilesystem", "PropertiesNativeApply",
            "Applying native filesystem property changes.", operationId: operationId,
            additionalProperties: new Dictionary<string, object?>
            {
                ["IsRemote"] = context.Endpoint is not null,
                ["Generation"] = context.Generation,
                ["AttributeSetCount"] = attributesToSet.Length,
                ["AttributeClearCount"] = attributesToClear.Length,
                ["HasUnixPermissionChange"] = unixModeValue is not null,
                ["AclChangeCount"] = aclChanges.Length
            });
        try
        {
            EnsureWorkspaceOperation(context);
            if (string.IsNullOrWhiteSpace(expectedIdentity)) throw new IOException("The native property baseline is unavailable.");
            DeveloperDiagnostics.LogInfo("RemoteFilesystem", "Native property mutation passed captured-target validation.",
                new Dictionary<string, object?> { ["OperationId"] = operationId, ["IsRemote"] = context.Endpoint is not null });
            var result = await WorkspaceFilesystemAsync(context, new("applyProperties", context.Path,
                ExpectedIdentity: expectedIdentity, AttributesToSet: attributesToSet,
                AttributesToClear: attributesToClear, UnixModeValue: unixModeValue, AclChanges: aclChanges), token,
                () => EnsureWorkspaceOperation(context));
            EnsureWorkspaceOperation(context);
            var item = result.Item ?? throw new IOException("Native property changes could not be confirmed.");
            DeveloperDiagnostics.LogInfo("RemoteFilesystem", "Native property mutation was confirmed by read-back.",
                new Dictionary<string, object?>
                {
                    ["OperationId"] = operationId, ["PermissionsStatus"] = item.PermissionsStatus,
                    ["SecurityStatus"] = item.SecurityStatus, ["CanEditAttributes"] = item.CanEditAttributes,
                    ["CanEditUnixMode"] = item.CanEditUnixMode, ["CanEditAcl"] = item.CanEditAcl
                });
            return item;
        }
        catch (OperationCanceledException)
        {
            DeveloperDiagnostics.LogInfo("RemoteFilesystem", "Native property mutation was cancelled; the outcome must be refreshed.",
                new Dictionary<string, object?> { ["OperationId"] = operationId });
            throw;
        }
        catch (Exception ex)
        {
            DeveloperDiagnostics.LogWarning("RemoteFilesystem", "Native filesystem property update did not complete with a verified result.",
                new Dictionary<string, object?> { ["OperationId"] = operationId, ["ExceptionType"] = ex.GetType().FullName });
            throw;
        }
    }
    public Task MutateWorkspaceItemAsync(string operation, string path, string? destination, CancellationToken token) =>
        MutateWorkspaceItemAsync(operation, CaptureWorkspaceOperation(path, destination), token);

    public async Task MutateWorkspaceItemAsync(string operation, WorkspaceOperation context, CancellationToken token,
        string? expectedSourceHash = null, string? expectedSourceModified = null, string? expectedSourceIdentityToken = null,
        string? expectedSourceNativeIdentity = null, bool verifySourceSnapshot = false)
    {
        EnsureWorkspaceOperation(context);
        var path = context.Path;
        var destination = context.Destination;
        var isRemote = context.Endpoint is not null;
        var unix = context.Endpoint?.FileSystem == RemoteFileSystemKind.Unix;
        var comparer = unix ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var separator = unix ? '/' : '\\';
        bool Within(string candidate, string root) => candidate.Equals(root, comparer) ||
            candidate.StartsWith(root.TrimEnd(separator) + separator, comparer);
        bool Owned(EditorTabViewModel tab) => context.Endpoint is { } endpoint
            ? tab.RemoteDocument?.Endpoint.Matches(endpoint) == true : !tab.IsRemoteOwned;
        var nativeAffected = new RemoteMutationAffectedState();
        void ValidateMutation()
        {
            EnsureWorkspaceOperation(context);
            if (operation is "move" or "delete" && !isRemote && IsProtectedOperationRoot(context, path))
                throw new IOException("The filesystem or workspace root is protected.");
            if (!isRemote && operation == "delete" && OpenTabs.Any(t => t.IsDirty && Owned(t) &&
                t.FilePath is { } f && Within(f, path)))
                throw new IOException("Save or close affected modified documents before deleting.");
            if (!isRemote && operation == "move" && destination is not null && OpenTabs.Any(t => Owned(t) &&
                t.FilePath is { } f && Within(f, destination) && !Within(f, path)))
                throw new IOException("The destination conflicts with an open document.");
            if (isRemote && operation == "delete" && nativeAffected.Tabs.Keys.Any(tab => tab.IsDirty))
                throw new IOException("Save or close affected modified documents before deleting.");
            foreach (var (tab, state) in nativeAffected.Tabs)
            {
                if (!OpenTabs.Contains(tab) || tab.RemoteDocument != state.Identity || tab.DocumentRevision != state.Revision)
                    throw new IOException("An affected document changed while the filesystem operation was being prepared.");
                if (operation == "delete" && tab.IsDirty)
                    throw new IOException("Save or close affected modified documents before deleting.");
            }
        }
        ValidateMutation();
        if (isRemote && operation is "move" or "delete")
        {
            if (context.IsRemoteBrowserOperation)
            {
                foreach (var protectedRoot in context.ProtectedRoots ?? [])
                {
                    var protectedRelation = await GetRemotePathRelationAsync(context, path, protectedRoot, token);
                    if (protectedRelation.IsWithinRoot && protectedRelation.RelativePath!.Length == 0)
                        throw new IOException("The filesystem or workspace root is protected.");
                }
            }
            else
            {
                var workspaceRelation = await GetRemotePathRelationAsync(context, context.Root, path, token);
                if (workspaceRelation.IsWithinRoot)
                    throw new IOException("The filesystem or workspace root is protected.");
            }
        }
        var stat = operation is "move" or "copy" or "delete"
            ? await WorkspaceFilesystemAsync(context, new("stat", path), token) : null;
        if (stat is not null && stat.Item is null) throw new IOException("Source no longer exists.");
        if (stat is not null && verifySourceSnapshot &&
            (stat.Hash != expectedSourceHash || stat.Item!.Modified != expectedSourceModified ||
             stat.Item!.IdentityToken != expectedSourceIdentityToken || stat.Item!.NativeIdentity != expectedSourceNativeIdentity))
            throw new IOException("The source changed after validation. Refresh the selection and try again.");
        if (isRemote && operation is "move" or "delete")
        {
            nativeAffected = await CaptureRemoteMutationAffectedStateAsync(context, path, token);
            ValidateMutation();
        }
        await WorkspaceFilesystemAsync(context, new(operation, path, destination, ExpectedHash: stat?.Hash,
                ExpectedIdentity: stat?.Item?.IdentityToken, ExpectedNativeIdentity: verifySourceSnapshot ? expectedSourceNativeIdentity : null),
            token, ValidateMutation);
        if (!IsWorkspaceOperationCurrent(context))
            throw new InvalidOperationException("The workspace changed. Verify the operation outcome before retrying.");
        ApplySuccessfulWorkspaceMutation(operation, context, path, destination, isRemote, Within, nativeAffected);
        if (!context.IsRemoteBrowserOperation ||
            (_remoteWorkspaceEndpoint is { } workspaceEndpoint && context.Endpoint is { } operationEndpoint && workspaceEndpoint.Matches(operationEndpoint)))
            await ReloadWorkspaceItemsAsync(false);
    }

    private async Task<RemoteMutationAffectedState> CaptureRemoteMutationAffectedStateAsync(
        WorkspaceOperation context, string path, CancellationToken token)
    {
        var affected = new RemoteMutationAffectedState();
        foreach (var tab in OpenTabs.Where(t => t.RemoteDocument?.Endpoint.Matches(context.Endpoint!) == true &&
                     t.RemoteDocument.Path is not null && t.FilePath is not null).ToArray())
        {
            var identity = tab.RemoteDocument!;
            var relation = await GetRemotePathRelationAsync(context, identity.Path!, path, token);
            if (relation.IsWithinRoot)
                affected.Tabs.Add(tab, (relation.RelativePath!, identity, tab.DocumentRevision));
        }
        foreach (var recent in _remoteRecent.Where(d => d.Endpoint.Matches(context.Endpoint!) && d.Path is not null).ToArray())
        {
            try
            {
                var relation = await GetRemotePathRelationAsync(context, recent.Path!, path, token);
                if (relation.IsWithinRoot) affected.Recents[recent] = relation.RelativePath!;
            }
            catch (IOException)
            {
                // A stale recent entry cannot authorize editor-state rewriting.
                // It will be pruned after a successful destructive operation.
                affected.Recents[recent] = "<unverified>";
            }
        }
        return affected;
    }

    private void ApplySuccessfulWorkspaceMutation(
        string operation,
        WorkspaceOperation context,
        string path,
        string? destination,
        bool isRemote,
        Func<string, string, bool> within,
        RemoteMutationAffectedState affected)
    {
        if (operation == "move" && destination is not null)
            ApplyWorkspaceMoveState(context, path, destination, isRemote, within, affected);
        if (operation != "delete") return;

        var deletedTabs = isRemote
            ? affected.Tabs.Keys.ToArray()
            : OpenTabs.Where(t => (context.Endpoint is { } endpoint
                    ? t.RemoteDocument?.Endpoint.Matches(endpoint) == true : !t.IsRemoteOwned) &&
                t.FilePath is { } file && within(file, path)).ToArray();
        foreach (var tab in deletedTabs)
            if (!tab.IsDirty) CloseTabCore(tab);
        if (context.Endpoint is { } remoteEndpoint)
            _remoteRecent.RemoveAll(item => item.Endpoint.Matches(remoteEndpoint) && affected.Recents.ContainsKey(item));
        else
            _recentFilePaths.RemoveAll(file => within(file, path));
    }

    private void ApplyWorkspaceMoveState(
        WorkspaceOperation context,
        string path,
        string destination,
        bool isRemote,
        Func<string, string, bool> within,
        RemoteMutationAffectedState affected)
    {
        var movedTabs = isRemote
            ? affected.Tabs.Keys.ToArray()
            : OpenTabs.Where(t => (context.Endpoint is { } endpoint
                    ? t.RemoteDocument?.Endpoint.Matches(endpoint) == true : !t.IsRemoteOwned) &&
                t.FilePath is { } file && within(file, path)).ToArray();
        foreach (var tab in movedTabs)
        {
            var updated = isRemote
                ? CombineRemotePath(destination, affected.Tabs[tab].RelativePath, context.Endpoint!.FileSystem)
                : destination + tab.FilePath![path.Length..];
            if (tab.RemoteDocument is { } remote)
                tab.CommitRemoteIdentity(remote with { Path = updated }, RemoteName(updated, remote.Endpoint.FileSystem));
            else
                tab.SetFilePath(updated);
        }
        if (context.Endpoint is null)
        {
            for (var i = 0; i < _recentFilePaths.Count; i++)
                if (within(_recentFilePaths[i], path)) _recentFilePaths[i] = destination + _recentFilePaths[i][path.Length..];
            return;
        }
        for (var i = _remoteRecent.Count - 1; i >= 0; i--)
        {
            var recent = _remoteRecent[i];
            if (!recent.Endpoint.Matches(context.Endpoint) || !affected.Recents.TryGetValue(recent, out var relative)) continue;
            if (relative == "<unverified>") _remoteRecent.RemoveAt(i);
            else _remoteRecent[i] = recent with { Path = CombineRemotePath(destination, relative, context.Endpoint.FileSystem) };
        }
    }

    private sealed class RemoteMutationAffectedState
    {
        public Dictionary<EditorTabViewModel, (string RelativePath, RemoteDocumentIdentity Identity, long Revision)> Tabs { get; } = [];
        public Dictionary<RemoteDocumentIdentity, string> Recents { get; } = [];
    }

    private async Task<(bool IsWithinRoot, string? RelativePath)> GetRemotePathRelationAsync(
        WorkspaceOperation context, string candidate, string root, CancellationToken token)
    {
        var result = await WorkspaceFilesystemAsync(context, new("pathRelation", candidate, root), token);
        if (result.IsWithinRoot is not bool isWithin)
            throw new IOException("Native document ancestry could not be verified. Refresh or close the affected document before continuing.");
        if (isWithin && result.RelativePath is null)
            throw new IOException("Native document ancestry returned no relative path. Refresh or close the affected document before continuing.");
        return (isWithin, result.RelativePath);
    }

    private static string CombineRemotePath(string destination, string relativePath, RemoteFileSystemKind fileSystem)
    {
        if (relativePath.Length == 0) return destination;
        var separator = fileSystem == RemoteFileSystemKind.Unix ? '/' : '\\';
        return destination.TrimEnd(separator) + separator + relativePath;
    }

    private bool IsProtectedOperationRoot(WorkspaceOperation context, string path)
    {
        if (!context.IsRemoteBrowserOperation) return WithinRoot(path, context.Root, context.Endpoint?.FileSystem);
        var comparer = context.Endpoint?.FileSystem == RemoteFileSystemKind.Unix ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return (context.ProtectedRoots ?? []).Any(root => string.Equals(root, path, comparer));
    }

    private static bool WithinRoot(string root, string candidate, RemoteFileSystemKind? fileSystem)
    {
        var unix = fileSystem == RemoteFileSystemKind.Unix;
        var separator = unix ? '/' : '\\';
        var comparison = unix ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return candidate.Equals(root, comparison) || candidate.StartsWith(root.TrimEnd(separator) + separator, comparison);
    }

    public async Task SetRemoteWorkspaceAsync(RemoteDocumentEndpoint endpoint, string user, string path, CancellationToken token,
        PsesExecutionTargetInfo? expectedTarget = null)
    {
        var generation = _workspaceOwnershipGeneration;
        var target = expectedTarget ?? _psesExecutionTarget;
        if (target != _psesExecutionTarget || target != _psesExecutionTargetSource?.CurrentExecutionTarget)
            throw new InvalidOperationException("The original remote target is unavailable.");
        var listing = await RemoteFilesystemAsync(endpoint, user, new("list", path), token, target);
        if (listing.Path is null) throw new IOException("The remote folder could not be verified.");
        await PostToUiAsync(() =>
        {
            if (generation != _workspaceOwnershipGeneration || target != _psesExecutionTarget ||
                _verifiedFilesystemTarget != _psesExecutionTarget || !endpoint.Matches(_verifiedFilesystemEndpoint))
                throw new InvalidOperationException("The remote target changed.");
            if (_remoteWorkspaceEndpoint is null) _localWorkspaceBeforeRemote = _currentWorkspaceFolderPath;
            var sameOwner = _remoteWorkspaceEndpoint?.Matches(endpoint) == true && _remoteWorkspaceUser == user &&
                _remoteWorkspaceOwnerTarget == target;
            _workspaceOwnershipGeneration++;
            if (!sameOwner)
            {
                _filesystemClipboardOwnerGeneration++;
                _workspaceClipboard = null;
                OnPropertyChanged(nameof(CanPasteWorkspaceItem));
                OnPropertyChanged(nameof(CanExplorerPaste));
            }
            _remoteWorkspaceEndpoint = endpoint;
            _remoteWorkspaceUser = user;
            _remoteWorkspaceOwnerTarget = target;
            _currentWorkspaceFolderPath = listing.Path;
            ResetExplorerNavigation();
            _workspaceAllItems = (listing.Items ?? []).Select(ToWorkspaceItem).ToArray();
            WorkspaceItems = new(_workspaceAllItems.Select(i => new WorkspaceTreeItemViewModel(i)));
            UpdateWorkspaceCounts();
            SetWorkspaceListingState(true);
            WorkspaceText = $"Workspace: {endpoint.Host} — {listing.Path}";
            IsExplorerVisible = true;
            OnPropertyChanged(nameof(HasRemoteWorkspace));
            OnPropertyChanged(nameof(ExplorerWindowTitle));
            OnPropertyChanged(nameof(ExplorerEndpointIdentityText));
            OnPropertyChanged(nameof(CurrentWorkspaceText));
        });
        await NavigateExplorerDirectoryAsync(listing.Path, token, persistLocation: false);
        await InitializeExplorerNavigationRootsAsync(token);
    }

    private static WorkspaceItem ToWorkspaceItem(FilesystemItem item) =>
        new(item.Name, item.Path, item.Name, item.Directory, canExpand: item.Directory);

    public async Task LoadRemoteChildrenAsync(WorkspaceTreeItemViewModel item, CancellationToken token)
    {
        if (_remoteWorkspaceEndpoint is not { } endpoint || _remoteWorkspaceUser is not { } user ||
            !item.TryBeginChildLoad()) return;
        var root = _currentWorkspaceFolderPath;
        try
        {
            var result = await RemoteFilesystemAsync(endpoint, user, new("list", item.FullPath), token);
            if (root == _currentWorkspaceFolderPath && endpoint == _remoteWorkspaceEndpoint)
            {
                item.SetChildren((result.Items ?? []).Select(ToWorkspaceItem));
                UpdateWorkspaceCounts();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { StatusText = "Remote directory could not be loaded: " + ex.Message; }
        finally { item.CompleteChildLoadWithoutChanges(); }
    }

    public async Task RefreshRemoteWorkspaceAsync(CancellationToken token)
    {
        if (_remoteWorkspaceEndpoint is not { } endpoint || _remoteWorkspaceUser is not { } user || _currentWorkspaceFolderPath is not { } path) return;
        var generation = Interlocked.Increment(ref _remoteWorkspaceRefreshGeneration);
        var filter = _workspaceFilterText.Trim();
        await PostToUiAsync(() => { IsWorkspaceLoading = true; SetWorkspaceListingState(false, "Refreshing remote workspace…"); });
        try
        {
            var items = new List<WorkspaceItem>();
            var directories = new Queue<string>();
            directories.Enqueue(path);
            var visited = 0;
            while (directories.TryDequeue(out var directory))
            {
                if (generation != _remoteWorkspaceRefreshGeneration) return;
                var listing = await RemoteFilesystemAsync(endpoint, user, new("list", directory), token);
                foreach (var item in listing.Items ?? [])
                {
                    if (++visited > 10000) throw new IOException("Workspace search exceeds the item limit.");
                    if (filter.Length == 0 || item.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                        items.Add(ToWorkspaceItem(item));
                    if (filter.Length != 0 && item.Directory && !(item.Attributes?.Contains("ReparsePoint", StringComparison.OrdinalIgnoreCase) ?? false))
                        directories.Enqueue(item.Path);
                }
            }
            await PostToUiAsync(() =>
            {
                if (generation != _remoteWorkspaceRefreshGeneration || path != _currentWorkspaceFolderPath || endpoint != _remoteWorkspaceEndpoint) return;
                _workspaceAllItems = items.ToArray();
                WorkspaceItems = new(items.Select(i => new WorkspaceTreeItemViewModel(i)));
                UpdateWorkspaceCounts();
                SelectedWorkspaceItem = null;
                WorkspaceText = $"Workspace: {endpoint.Host} — {path}";
                SetWorkspaceListingState(true);
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            var missing = IsConfirmedMissingWorkspace(ex);
            await PostToUiAsync(() =>
            {
                SetWorkspaceListingState(false,
                    missing ? "The current folder no longer exists. Navigate to a verified parent or reopen a folder."
                        : "The listing could not be refreshed. Existing rows are stale and file actions are disabled.",
                    clearRows: missing);
                StatusText = missing ? "Remote workspace folder is missing." : "Remote workspace is unavailable; displayed rows are stale.";
            });
            throw;
        }
        finally { await PostToUiAsync(() => { if (generation == _remoteWorkspaceRefreshGeneration) IsWorkspaceLoading = false; }); }
    }

    public Task RefreshWorkspaceAsyncForFilesystem() => ReloadWorkspaceItemsAsync(true);

    public async Task SaveLocalCopyAsync(EditorTabViewModel tab, string path, CancellationToken token)
    {
        if (!tab.IsRemoteOwned) throw new IOException("Select a remote document.");
        var bytes = tab.RemoteEncoding.GetPreamble().Concat(tab.RemoteEncoding.GetBytes(tab.Content)).ToArray();
        await Task.Run(() =>
        {
            var state = LocalWorkspaceFilesystem.Execute(new("stat", path), token);
            LocalWorkspaceFilesystem.Execute(new("save", path, Data: Convert.ToBase64String(bytes), ExpectedHash: state.Hash), token);
        }, token);
    }

    public async Task OpenWorkspaceRemoteItemAsync(string path, CancellationToken token)
    {
        if (_remoteWorkspaceEndpoint is { } endpoint && _remoteWorkspaceUser is { } user)
            await OpenRemoteFileAsync(endpoint, user, path, token);
    }

    private async Task OpenSelectedRemoteWorkspaceItemAsync(string path)
    {
        try { await OpenWorkspaceRemoteItemAsync(path, CancellationToken.None); }
        catch (Exception ex) { StatusText = "Remote open failed: " + ex.Message; }
    }

    private void RestoreLocalWorkspaceAfterRemote()
    {
        if (_remoteWorkspaceEndpoint is null) return;
        if (_currentWorkspaceFolderPath is { } path) _pendingRemoteWorkspace = new(_remoteWorkspaceEndpoint, path);
        _workspaceOwnershipGeneration++;
        _filesystemClipboardOwnerGeneration++;
        _workspaceClipboard = null;
        OnPropertyChanged(nameof(CanPasteWorkspaceItem));
        OnPropertyChanged(nameof(CanExplorerPaste));
        _remoteWorkspaceEndpoint = null;
        _remoteWorkspaceUser = null;
        _remoteWorkspaceOwnerTarget = null;
        _currentWorkspaceFolderPath = _localWorkspaceBeforeRemote;
        ResetExplorerNavigation();
        OnPropertyChanged(nameof(HasRemoteWorkspace));
        OnPropertyChanged(nameof(ExplorerWindowTitle));
        OnPropertyChanged(nameof(ExplorerEndpointIdentityText));
        _ = InitializeExplorerNavigationRootsAsync();
        _ = ReloadWorkspaceItemsAsync(false);
    }

    public async Task<(PsesExecutionTargetInfo Target, RemoteDocumentEndpoint Endpoint, FilesystemResult Capabilities)> GetRemoteFilesystemAsync(CancellationToken token)
    {
        var target = _psesExecutionTarget;
        if (_liveConsoleService is not IWorkspaceFilesystem fs || !target.IsVerified || !target.IsRemote ||
            target.ConnectionMethod is null || string.IsNullOrWhiteSpace(target.ConnectionHost) || target.ConnectionPort is null)
            throw new InvalidOperationException("A verified remote connection is required.");
        var capabilities = await fs.ExecuteAsync(target, new("capabilities"), token);
        if (target != _psesExecutionTarget || string.IsNullOrWhiteSpace(capabilities.User))
            throw new InvalidOperationException("The remote target changed.");
        var endpoint = new RemoteDocumentEndpoint(target.ConnectionMethod.Value, target.ConnectionHost,
            target.ConnectionPort.Value, target.ConfigurationName, target.UseSsl == true,
            $"{target.SshUserName ?? ""}|{capabilities.User}", capabilities.Windows ? RemoteFileSystemKind.Windows : RemoteFileSystemKind.Unix,
            target.WinRmAuthentication, target.SshKeyFilePath, target.SshSubsystem);
        _verifiedFilesystemTarget = target;
        _verifiedFilesystemEndpoint = endpoint;
        _verifiedFilesystemUser = capabilities.User;
        _verifiedFilesystemCapabilities = capabilities;
        OnPropertyChanged(nameof(ExplorerEndpointIdentityText));
        foreach (var tab in OpenTabs.Where(t => t.RemoteDocument?.Endpoint.Matches(endpoint) == true))
            tab.IsRemoteEndpointAvailable = true;
        return (target, endpoint, capabilities);
    }

    public bool IsRemoteFilesystemTargetCurrent(PsesExecutionTargetInfo target, RemoteDocumentEndpoint endpoint, string user) =>
        target.IsVerified && target.IsRemote && target == _psesExecutionTarget &&
        target == _psesExecutionTargetSource?.CurrentExecutionTarget && target == _verifiedFilesystemTarget &&
        endpoint.Matches(_verifiedFilesystemEndpoint) && user == _verifiedFilesystemUser;

    public async Task<FilesystemResult> RemoteFilesystemAsync(RemoteDocumentEndpoint endpoint, string user,
        FilesystemRequest request, CancellationToken token, PsesExecutionTargetInfo? expectedTarget = null, Action? beforeAdmission = null)
    {
        await _remoteFilesystemGate.WaitAsync(token);
        try
        {
            if (expectedTarget is not null && (_psesExecutionTarget != expectedTarget ||
                _psesExecutionTargetSource?.CurrentExecutionTarget != expectedTarget))
                throw new InvalidOperationException("The original remote target is unavailable.");
            var target = _psesExecutionTarget;
            if (!target.IsVerified || !target.IsRemote || _psesExecutionTargetSource?.CurrentExecutionTarget != target)
                throw new InvalidOperationException("The original remote target is unavailable.");
            if (_verifiedFilesystemTarget != target || _verifiedFilesystemEndpoint?.Matches(endpoint) != true ||
                _verifiedFilesystemCapabilities is null)
                await GetRemoteFilesystemAsync(token);
            if (target != _psesExecutionTarget || (expectedTarget is not null && target != expectedTarget) ||
                !endpoint.Matches(_verifiedFilesystemEndpoint) || user != _verifiedFilesystemUser ||
                _liveConsoleService is not IWorkspaceFilesystem fs)
                throw new InvalidOperationException("The original remote endpoint is unavailable.");
            beforeAdmission?.Invoke();
            var result = await fs.ExecuteAsync(target, request with { User = user }, token);
            if (target != _psesExecutionTarget || _psesExecutionTargetSource?.CurrentExecutionTarget != target)
                throw new InvalidOperationException("The remote target changed. Verify the filesystem outcome before retrying.");
            return result;
        }
        finally { _remoteFilesystemGate.Release(); }
    }

    public async Task OpenRemoteFileAsync(RemoteDocumentEndpoint endpoint, string user, string path, CancellationToken token,
        PsesExecutionTargetInfo? expectedTarget = null, WorkspaceOperation? workspaceOperation = null)
    {
        if (workspaceOperation is not null) EnsureWorkspaceOperation(workspaceOperation);
        var identity = new RemoteDocumentIdentity(endpoint, path);
        var existing = OpenTabs.FirstOrDefault(t => identity.Matches(t.RemoteDocument));
        if (existing is not null) { SelectedTab = existing; return; }
        var target = expectedTarget ?? _psesExecutionTarget;
        var result = await RemoteFilesystemAsync(endpoint, user, new("read", path), token, target);
        var bytes = Convert.FromBase64String(result.Data ?? throw new IOException("Missing remote content."));
        using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false, true), true);
        var content = await reader.ReadToEndAsync(token);
        var encoding = reader.CurrentEncoding;
        if (target != _psesExecutionTarget || _psesExecutionTargetSource?.CurrentExecutionTarget != target)
            throw new InvalidOperationException("The remote target changed before opening the document.");
        if (workspaceOperation is not null) EnsureWorkspaceOperation(workspaceOperation);
        identity = identity with { Path = result.Item?.Path ?? path, NativeIdentity = result.Item?.NativeIdentity,
            PathCaseSensitive = result.Item?.PathCaseSensitive };
        var canonical = OpenTabs.FirstOrDefault(t => identity.Matches(t.RemoteDocument));
        if (canonical is not null) { SelectedTab = canonical; return; }
        var tab = new EditorTabViewModel(result.Item?.Name ?? RemoteName(identity.Path!, endpoint.FileSystem), content,
            remoteDocument: identity) { RemoteContentHash = result.Hash, RemoteEncoding = encoding };
        tab.IsRemoteEndpointAvailable = true;
        OpenTabs.Add(tab);
        SelectedTab = tab;
        AddRemoteRecent(identity);
        OnPropertyChanged(nameof(OpenTabCountText));
    }

    public void NewRemoteDocument(RemoteDocumentEndpoint endpoint)
    {
        var tab = new EditorTabViewModel($"Untitled{_untitledCounter++}.ps1", "",
            remoteDocument: new(endpoint, null));
        OpenTabs.Add(tab);
        SelectedTab = tab;
        OnPropertyChanged(nameof(OpenTabCountText));
    }

    private async Task CreateRemoteScriptAsync()
    {
        try
        {
            var context = await GetRemoteFilesystemAsync(CancellationToken.None);
            NewRemoteDocument(context.Endpoint);
        }
        catch (Exception ex) { StatusText = "Remote New failed: " + ex.Message; }
    }

    public async Task<bool> SaveRemoteDocumentAsync(EditorTabViewModel tab, string path, bool changeIdentity,
        CancellationToken token, PsesExecutionTargetInfo? expectedTarget = null)
    {
        if (tab.RemoteDocument is not { } identity) return false;
        var revision = tab.DocumentRevision;
        var content = tab.Content;
        var bytes = tab.RemoteEncoding.GetPreamble().Concat(tab.RemoteEncoding.GetBytes(content)).ToArray();
        var context = await GetRemoteFilesystemAsync(token);
        if (expectedTarget is not null && context.Target != expectedTarget)
            throw new InvalidOperationException("The original remote target is unavailable.");
        if (!identity.Endpoint.Matches(context.Endpoint)) throw new InvalidOperationException("The original remote endpoint is unavailable.");
        var destinationIdentity = new RemoteDocumentIdentity(identity.Endpoint, path);
        if (OpenTabs.Any(t => t != tab && destinationIdentity.Matches(t.RemoteDocument)))
            throw new IOException("The destination is already open in another tab.");
        var stat = await RemoteFilesystemAsync(identity.Endpoint, context.Capabilities.User, new("stat", path), token, context.Target);
        path = stat.Item?.Path ?? path;
        var currentDestination = new RemoteDocumentIdentity(identity.Endpoint, path, stat.Item?.NativeIdentity,
            stat.Item?.PathCaseSensitive);
        var samePath = identity.HasSameLogicalPath(currentDestination);
        if (samePath && identity.NativeIdentity is not null && stat.Item?.NativeIdentity is not null &&
            !string.Equals(identity.NativeIdentity, stat.Item.NativeIdentity, StringComparison.Ordinal))
            throw new IOException("The remote file identity changed externally. Refresh the document before saving.");
        destinationIdentity = currentDestination;
        if (OpenTabs.Any(t => t != tab && destinationIdentity.Matches(t.RemoteDocument)))
            throw new IOException("The destination is already open in another tab.");
        var same = samePath || identity.Matches(destinationIdentity);
        if (same && tab.RemoteContentHash != stat.Hash)
            throw new IOException("The remote file changed externally. Save As to a different path.");
        if (!same && stat.Item is not null && !_userPromptService.ShowConfirmation("Replace remote file",
            $"Replace {path} on {identity.Endpoint.Host}?", "Replace", "Cancel", true)) return false;
        if (!OpenTabs.Contains(tab) || tab.RemoteDocument != identity)
            throw new IOException("The document identity changed before saving.");
        var saved = await RemoteFilesystemAsync(identity.Endpoint, context.Capabilities.User,
            new("save", path, Data: Convert.ToBase64String(bytes), ExpectedHash: stat.Hash,
                ExpectedNativeIdentity: stat.Item?.NativeIdentity), token, context.Target,
            () =>
            {
                if (!OpenTabs.Contains(tab) || tab.RemoteDocument != identity)
                    throw new IOException("The document identity changed before saving.");
            });
        if (saved.Hash is null) throw new IOException("The remote write could not be confirmed.");
        if (!OpenTabs.Contains(tab) || tab.RemoteDocument != identity)
            throw new IOException("The write completed but the document identity changed.");
        var refreshedIdentity = changeIdentity || samePath
            ? new RemoteDocumentIdentity(identity.Endpoint,
                changeIdentity ? path : identity.Path, saved.Item?.NativeIdentity, saved.Item?.PathCaseSensitive)
            : identity;
        tab.CommitRemoteIdentity(refreshedIdentity,
            changeIdentity ? RemoteName(path, identity.Endpoint.FileSystem) : RemoteName(identity.Path!, identity.Endpoint.FileSystem));
        tab.RemoteContentHash = saved.Hash;
        AddRemoteRecent(tab.RemoteDocument!);
        if (tab.DocumentRevision == revision) { tab.MarkSaved(); ClearRecoveryStateForTab(tab, "RemoteSaveConfirmed"); }
        return !tab.IsDirty;
    }

    private static string RemoteName(string path, RemoteFileSystemKind kind) =>
        path[(path.LastIndexOf(kind == RemoteFileSystemKind.Windows ? '\\' : '/') + 1)..];

    private readonly List<RemoteDocumentIdentity> _remoteRecent = new();
    private readonly List<RemoteDocumentIdentity> _pendingRemoteOpen = new();
    private RemoteDocumentIdentity? _pendingRemoteWorkspace;

    private void AddRemoteRecent(RemoteDocumentIdentity document)
    {
        if (document.Path is null) return;
        _remoteRecent.RemoveAll(d => d.Matches(document));
        _remoteRecent.Insert(0, document);
        var sameEndpoint = _remoteRecent.Where(d => d.Endpoint.Matches(document.Endpoint)).ToList();
        foreach (var extra in sameEndpoint.Skip(MaximumRecentFiles)) _remoteRecent.Remove(extra);
    }

    public IReadOnlyList<RemoteDocumentIdentity> GetRemoteRecentFiles() => _remoteRecent.ToArray();
    public IReadOnlyList<RemoteDocumentIdentity> GetCurrentRemoteRecentFiles() =>
        _verifiedFilesystemTarget == _psesExecutionTarget && _psesExecutionTarget.IsVerified && _psesExecutionTarget.IsRemote &&
        _verifiedFilesystemEndpoint is { } endpoint
            ? _remoteRecent.Where(d => d.Endpoint.Matches(endpoint)).ToArray() : [];

    public async Task OpenRecentRemoteFileAsync(RemoteDocumentIdentity document)
    {
        if (document.Path is null || _verifiedFilesystemUser is null) throw new IOException("The remote endpoint is unavailable.");
        await OpenRemoteFileAsync(document.Endpoint, _verifiedFilesystemUser, document.Path, CancellationToken.None);
    }

    private async Task RestoreRemoteContextAsync()
    {
        try
        {
            var context = await GetRemoteFilesystemAsync(CancellationToken.None);
            foreach (var document in _pendingRemoteOpen.Where(d => d.Endpoint.Matches(context.Endpoint)).ToArray())
            {
                if (document.Path is null) continue;
                try
                {
                    var state = await RemoteFilesystemAsync(document.Endpoint, context.Capabilities.User,
                        new("stat", document.Path), CancellationToken.None, context.Target);
                    if (state.Item is null || state.Item.Length is > 1_048_576)
                    {
                        StatusText = state.Item is null
                            ? "A previously open remote document is no longer available; reconnect completed."
                            : "A previously open remote document exceeds the automatic restore limit; reconnect completed.";
                        continue;
                    }
                    await OpenRemoteFileAsync(document.Endpoint, context.Capabilities.User, document.Path, CancellationToken.None);
                    _pendingRemoteOpen.Remove(document);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    StatusText = "A previously open remote document could not be restored; reconnect completed.";
                }
            }
            if (_pendingRemoteWorkspace is { } workspace && workspace.Endpoint.Matches(context.Endpoint) && workspace.Path is not null)
            {
                await SetRemoteWorkspaceAsync(workspace.Endpoint, context.Capabilities.User, workspace.Path, CancellationToken.None, context.Target);
                _pendingRemoteWorkspace = null;
            }
            var explorerLocation = FindRemoteExplorerLocation(context.Endpoint, context.Capabilities.User);
            if (explorerLocation?.Path is { } savedExplorerPath && HasRemoteWorkspace &&
                _remoteWorkspaceEndpoint?.Matches(context.Endpoint) == true &&
                !string.Equals(savedExplorerPath, ExplorerCurrentPath, RemotePathComparison()))
            {
                try { await NavigateExplorerBrowserDirectoryAsync(savedExplorerPath, CancellationToken.None, persistLocation: false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    StatusText = "The saved remote Explorer location is unavailable; the verified workspace location was restored.";
                    if (_currentWorkspaceFolderPath is { } fallback &&
                        (!string.Equals(fallback, ExplorerCurrentPath, RemotePathComparison()) || !IsExplorerListingCurrent))
                    {
                        try { await NavigateExplorerBrowserDirectoryAsync(fallback, CancellationToken.None, persistLocation: false); }
                        catch (Exception fallbackError) when (fallbackError is IOException or UnauthorizedAccessException) { }
                    }
                }
            }
        }
        catch (Exception ex) { StatusText = "Remote restoration deferred: " + ex.Message; }
    }

    private static Encoding RestoreRemoteEncoding(int? codePage, bool preamble) => codePage switch
    {
        1200 => new UnicodeEncoding(false, preamble, true),
        1201 => new UnicodeEncoding(true, preamble, true),
        12000 => new UTF32Encoding(false, preamble, true),
        12001 => new UTF32Encoding(true, preamble, true),
        _ => new UTF8Encoding(preamble, true)
    };
}

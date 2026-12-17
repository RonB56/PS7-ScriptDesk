using System.Text;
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
    private string? _localWorkspaceBeforeRemote;
    private PsesExecutionTargetInfo? _verifiedFilesystemTarget;
    private RemoteDocumentEndpoint? _verifiedFilesystemEndpoint;
    private string? _verifiedFilesystemUser;
    private FilesystemResult? _verifiedFilesystemCapabilities;
    private long _remoteWorkspaceRefreshGeneration;
    private long _workspaceOwnershipGeneration;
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
    public sealed record WorkspaceClipboard(WorkspaceOperation Context, bool Cut, string? Hash, string? Modified);
    private WorkspaceClipboard? _workspaceClipboard;
    public bool CanPasteWorkspaceItem => _workspaceClipboard is { } source &&
        IsWorkspaceOperationCurrent(source.Context);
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
    public async Task SetWorkspaceClipboardAsync(string path, bool cut, CancellationToken token) =>
        await SetWorkspaceClipboardAsync(CaptureWorkspaceOperation(path), cut, token);

    public async Task SetWorkspaceClipboardAsync(WorkspaceOperation context, bool cut, CancellationToken token)
    {
        if (cut && IsProtectedOperationRoot(context, context.Path)) throw new IOException("The filesystem root is protected.");
        var stat = await WorkspaceFilesystemAsync(context, new("stat", context.Path), token);
        EnsureWorkspaceOperation(context);
        var item = stat.Item ?? throw new IOException("Item no longer exists.");
        _workspaceClipboard = new(context, cut, stat.Hash, item.Modified);
    }

    public async Task PasteWorkspaceItemAsync(string parent, CancellationToken token) =>
        await PasteWorkspaceItemAsync(CaptureWorkspaceOperation(parent), token);

    public async Task PasteWorkspaceItemAsync(WorkspaceOperation destinationContext, CancellationToken token)
    {
        var source = _workspaceClipboard ?? throw new IOException("The workspace clipboard is empty.");
        EnsureWorkspaceOperation(destinationContext);
        EnsureWorkspaceOperation(source.Context);
        var stat = await WorkspaceFilesystemAsync(source.Context, new("stat", source.Context.Path), token);
        EnsureWorkspaceOperation(source.Context);
        if (stat.Item is null || stat.Hash != source.Hash || stat.Item.Modified != source.Modified)
            throw new IOException("The clipboard source changed.");
        var destination = WorkspaceChildPath(destinationContext, destinationContext.Path, stat.Item.Name);
        await MutateWorkspaceItemAsync(source.Cut ? "move" : "copy",
            source.Context with { Destination = destination }, token);
        if (source.Cut && ReferenceEquals(_workspaceClipboard, source)) _workspaceClipboard = null;
    }

    public Task MutateWorkspaceItemAsync(string operation, string path, string? destination, CancellationToken token) =>
        MutateWorkspaceItemAsync(operation, CaptureWorkspaceOperation(path, destination), token);

    public async Task MutateWorkspaceItemAsync(string operation, WorkspaceOperation context, CancellationToken token)
    {
        EnsureWorkspaceOperation(context);
        var path = context.Path;
        var destination = context.Destination;
        var unix = context.Endpoint?.FileSystem == RemoteFileSystemKind.Unix;
        var comparer = unix ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var separator = unix ? '/' : '\\';
        bool Within(string candidate, string root) => candidate.Equals(root, comparer) ||
            candidate.StartsWith(root.TrimEnd(separator) + separator, comparer);
        bool Owned(EditorTabViewModel tab) => context.Endpoint is { } endpoint
            ? tab.RemoteDocument?.Endpoint.Matches(endpoint) == true : !tab.IsRemoteOwned;
        void ValidateMutation()
        {
            EnsureWorkspaceOperation(context);
            if (operation is "move" or "delete" && IsProtectedOperationRoot(context, path))
                throw new IOException("The filesystem or workspace root is protected.");
            if (operation == "delete" && OpenTabs.Any(t => t.IsDirty && Owned(t) &&
                t.FilePath is { } f && Within(f, path)))
                throw new IOException("Save or close affected modified documents before deleting.");
            if (operation == "move" && destination is not null && OpenTabs.Any(t => Owned(t) &&
                t.FilePath is { } f && Within(f, destination) && !Within(f, path)))
                throw new IOException("The destination conflicts with an open document.");
        }
        ValidateMutation();
        var stat = operation is "move" or "copy" or "delete"
            ? await WorkspaceFilesystemAsync(context, new("stat", path), token) : null;
        if (stat is not null && stat.Item is null) throw new IOException("Source no longer exists.");
        await WorkspaceFilesystemAsync(context, new(operation, path, destination, ExpectedHash: stat?.Hash),
            token, ValidateMutation);
        if (!IsWorkspaceOperationCurrent(context))
            throw new InvalidOperationException("The workspace changed. Verify the operation outcome before retrying.");
        if (operation == "move" && destination is not null)
        {
            foreach (var tab in OpenTabs.Where(t => Owned(t) && t.FilePath is { } f && Within(f, path)).ToArray())
            {
                var updated = destination + tab.FilePath![path.Length..];
                if (tab.RemoteDocument is { } remote) tab.CommitRemoteIdentity(remote with { Path = updated }, RemoteName(updated, remote.Endpoint.FileSystem));
                else tab.SetFilePath(updated);
            }
            if (context.Endpoint is null)
            {
                for (var i = 0; i < _recentFilePaths.Count; i++)
                    if (Within(_recentFilePaths[i], path)) _recentFilePaths[i] = destination + _recentFilePaths[i][path.Length..];
            }
            else
            {
                for (var i = 0; i < _remoteRecent.Count; i++)
                    if (_remoteRecent[i] is { Path: { } f } recent && recent.Endpoint.Matches(context.Endpoint) && Within(f, path))
                        _remoteRecent[i] = recent with { Path = destination + f[path.Length..] };
            }
        }
        if (operation == "delete")
        {
            foreach (var tab in OpenTabs.Where(t => Owned(t) && t.FilePath is { } f && Within(f, path)).ToArray())
                if (!tab.IsDirty) CloseTabCore(tab);
            if (context.Endpoint is { } endpoint) _remoteRecent.RemoveAll(d => d.Endpoint.Matches(endpoint) && d.Path is { } f && Within(f, path));
            else _recentFilePaths.RemoveAll(f => Within(f, path));
        }
        if (!context.IsRemoteBrowserOperation ||
            (_remoteWorkspaceEndpoint is { } workspaceEndpoint && context.Endpoint is { } operationEndpoint && workspaceEndpoint.Matches(operationEndpoint)))
            await ReloadWorkspaceItemsAsync(false);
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
        await PostToUiAsync(() =>
        {
            if (generation != _workspaceOwnershipGeneration || target != _psesExecutionTarget ||
                _verifiedFilesystemTarget != _psesExecutionTarget || !endpoint.Matches(_verifiedFilesystemEndpoint))
                throw new InvalidOperationException("The remote target changed.");
            if (_remoteWorkspaceEndpoint is null) _localWorkspaceBeforeRemote = _currentWorkspaceFolderPath;
            _workspaceOwnershipGeneration++;
            _remoteWorkspaceEndpoint = endpoint;
            _remoteWorkspaceUser = user;
            _currentWorkspaceFolderPath = listing.Path;
            _workspaceAllItems = (listing.Items ?? []).Select(ToWorkspaceItem).ToArray();
            WorkspaceItems = new(_workspaceAllItems.Select(i => new WorkspaceTreeItemViewModel(i)));
            UpdateWorkspaceCounts();
            WorkspaceText = $"Workspace: {endpoint.Host} — {listing.Path}";
            IsExplorerVisible = true;
            OnPropertyChanged(nameof(HasRemoteWorkspace));
            OnPropertyChanged(nameof(CurrentWorkspaceText));
        });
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
        await PostToUiAsync(() => IsWorkspaceLoading = true);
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
            });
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
        _remoteWorkspaceEndpoint = null;
        _remoteWorkspaceUser = null;
        _currentWorkspaceFolderPath = _localWorkspaceBeforeRemote;
        OnPropertyChanged(nameof(HasRemoteWorkspace));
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
            target.WinRmAuthentication, target.SshKeyFilePath);
        _verifiedFilesystemTarget = target;
        _verifiedFilesystemEndpoint = endpoint;
        _verifiedFilesystemUser = capabilities.User;
        _verifiedFilesystemCapabilities = capabilities;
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
        identity = identity with { Path = result.Item?.Path ?? path };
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
        destinationIdentity = new(identity.Endpoint, path);
        if (OpenTabs.Any(t => t != tab && destinationIdentity.Matches(t.RemoteDocument)))
            throw new IOException("The destination is already open in another tab.");
        var same = identity.Matches(destinationIdentity);
        if (same && tab.RemoteContentHash != stat.Hash)
            throw new IOException("The remote file changed externally. Save As to a different path.");
        if (!same && stat.Item is not null && !_userPromptService.ShowConfirmation("Replace remote file",
            $"Replace {path} on {identity.Endpoint.Host}?", "Replace", "Cancel", true)) return false;
        if (!OpenTabs.Contains(tab) || tab.RemoteDocument != identity)
            throw new IOException("The document identity changed before saving.");
        var saved = await RemoteFilesystemAsync(identity.Endpoint, context.Capabilities.User,
            new("save", path, Data: Convert.ToBase64String(bytes), ExpectedHash: stat.Hash), token, context.Target,
            () =>
            {
                if (!OpenTabs.Contains(tab) || tab.RemoteDocument != identity)
                    throw new IOException("The document identity changed before saving.");
            });
        if (saved.Hash is null) throw new IOException("The remote write could not be confirmed.");
        if (!OpenTabs.Contains(tab) || tab.RemoteDocument != identity)
            throw new IOException("The write completed but the document identity changed.");
        if (changeIdentity) tab.CommitRemoteIdentity(new(identity.Endpoint, path), RemoteName(path, identity.Endpoint.FileSystem));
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
                await OpenRemoteFileAsync(document.Endpoint, context.Capabilities.User, document.Path, CancellationToken.None);
                _pendingRemoteOpen.Remove(document);
            }
            if (_pendingRemoteWorkspace is { } workspace && workspace.Endpoint.Matches(context.Endpoint) && workspace.Path is not null)
            {
                await SetRemoteWorkspaceAsync(workspace.Endpoint, context.Capabilities.User, workspace.Path, CancellationToken.None, context.Target);
                _pendingRemoteWorkspace = null;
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

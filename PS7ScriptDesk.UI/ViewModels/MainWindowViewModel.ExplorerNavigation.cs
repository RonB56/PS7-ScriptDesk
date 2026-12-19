using System.Collections.ObjectModel;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.UI.ViewModels;

public partial class MainWindowViewModel
{
    private ExplorerNavigationController? _explorerNavigationController;
    private long _explorerBrowserGeneration;
    private ExplorerNavigationNode? _selectedExplorerNavigationLocation;
    private bool _isSynchronizingExplorerNavigationSelection;
    private bool _localExplorerRestoreAttempted;
    private string? _lastLocalExplorerPath;
    private readonly List<RemoteDocumentIdentity> _remoteExplorerLocations = new();
    private ExplorerNavigationController ExplorerNavigation => _explorerNavigationController ??= new(
        GetExplorerNavigationRemoteContext, ListExplorerNavigationRemoteDirectoryAsync, ReportExplorerNavigationFailure);

    public ObservableCollection<ExplorerNavigationNode> ExplorerNavigationRoots => ExplorerNavigation.Roots;
    public IReadOnlyList<ExplorerNavigationNode> ExplorerNavigationLocations => ExplorerNavigation.Locations;
    public ExplorerNavigationNode? SelectedExplorerNavigationLocation
    {
        get => _selectedExplorerNavigationLocation;
        private set
        {
            if (ReferenceEquals(_selectedExplorerNavigationLocation, value)) return;
            _selectedExplorerNavigationLocation = value;
            OnPropertyChanged();
        }
    }
    public bool IsSynchronizingExplorerNavigationSelection => _isSynchronizingExplorerNavigationSelection;
    public bool IsExplorerBrowsePathWithinWorkspace => _currentWorkspaceFolderPath is { } root &&
        _explorerCurrentPath is { } path && (_remoteWorkspaceEndpoint is { } endpoint
            ? WithinRoot(root, path, endpoint.FileSystem)
            : IsExplorerPathWithinRoot(root, path));

    public async Task InitializeExplorerNavigationRootsAsync(CancellationToken token = default)
    {
        await ExplorerNavigation.InitializeRootsAsync(token);
        await PostToUiAsync(() =>
        {
            OnPropertyChanged(nameof(ExplorerNavigationRoots));
            OnPropertyChanged(nameof(ExplorerNavigationLocations));
            if ((_explorerCurrentPath ?? _currentWorkspaceFolderPath) is { } path)
                SynchronizeExplorerNavigationTreeSelection(path);
        });
        if (_explorerCurrentPath is { } currentPath)
            await SynchronizeExplorerNavigationTreeSelectionAsync(currentPath, token);
        if (!_localExplorerRestoreAttempted && _remoteWorkspaceEndpoint is null)
        {
            _localExplorerRestoreAttempted = true;
            if (_lastLocalExplorerPath is { } saved && Directory.Exists(saved) &&
                !string.Equals(saved, _explorerCurrentPath, StringComparison.OrdinalIgnoreCase))
                await NavigateExplorerBrowserDirectoryAsync(saved, token, persistLocation: false);
        }
    }

    public Task LoadExplorerNavigationChildrenAsync(ExplorerNavigationNode node, CancellationToken token = default) =>
        ExplorerNavigation.LoadChildrenAsync(node, token);

    public bool SelectExplorerNavigationNode(ExplorerNavigationNode node)
    {
        if (!IsCurrentExplorerNavigationNode(node) || node.Path is null || !node.IsDirectory) return false;
        SynchronizeExplorerNavigationTreeSelection(node.Path);
        return true;
    }

    public bool IsCurrentExplorerNavigationNode(ExplorerNavigationNode node) =>
        ExplorerNavigation.IsCurrentNode(node);

    public async Task RefreshExplorerNavigationNodeAsync(string path, CancellationToken token = default)
    {
        var node = ExplorerNavigation.TraverseNodes().FirstOrDefault(candidate =>
            string.Equals(candidate.Path, path, RemotePathComparison()));
        if (node is not null)
        {
            node.InvalidateChildren();
            await LoadExplorerNavigationChildrenAsync(node, token);
        }
    }

    public void CancelExplorerNavigationTreeLoad(ExplorerNavigationNode node) => node.CancelLoad();

    public async Task NavigateExplorerBrowserDirectoryAsync(string path, CancellationToken token = default, int historyDirection = 0,
        bool persistLocation = true)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var generation = Interlocked.Increment(ref _explorerBrowserGeneration);
        var navigationGeneration = Interlocked.Increment(ref _explorerNavigationGeneration);
        var previous = Interlocked.Exchange(ref _explorerNavigationCancellation, null);
        previous?.Cancel();
        previous?.Dispose();
        var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        _explorerNavigationCancellation = linked;
        var ownerGeneration = _workspaceOwnershipGeneration;
        var endpoint = _remoteWorkspaceEndpoint;
        var user = _remoteWorkspaceUser;
        var target = _remoteWorkspaceOwnerTarget;
        try
        {
            await PostToUiAsync(() =>
            {
                if (!IsCurrentExplorerListingRequest(generation, navigationGeneration, ownerGeneration, endpoint, user, target)) return;
                _isExplorerListingCurrent = false;
                SelectedExplorerItems = [];
                OnPropertyChanged(nameof(IsExplorerListingCurrent));
                NotifyExplorerCommandStates();
                OnPropertyChanged(nameof(ExplorerSelectionStatusText));
            });
            if (!IsCurrentExplorerListingRequest(generation, navigationGeneration, ownerGeneration, endpoint, user, target) || linked.IsCancellationRequested) return;
            var listing = await ExplorerNavigation.ListDirectoryAsync(path.Trim(), linked.Token);
            if (listing is null || !IsCurrentExplorerListingRequest(generation, navigationGeneration, ownerGeneration, endpoint, user, target)) return;
            await ApplyExplorerBrowserListingAsync(generation, navigationGeneration, ownerGeneration,
                endpoint, user, target, listing.Value.Path, listing.Value.Items, historyDirection, persistLocation);
            await SynchronizeExplorerNavigationTreeSelectionAsync(listing.Value.Path, linked.Token);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!IsCurrentExplorerListingRequest(generation, navigationGeneration, ownerGeneration, endpoint, user, target)) return;
            var missing = IsConfirmedMissingWorkspace(exception);
            await PostToUiAsync(() =>
            {
                if (!IsCurrentExplorerListingRequest(generation, navigationGeneration, ownerGeneration, endpoint, user, target)) return;
                _isExplorerListingCurrent = false;
                ExplorerNavigationStatusText = missing
                    ? "This folder no longer exists. Navigate to a verified parent."
                    : "The listing is unavailable. Existing rows are stale and file actions are disabled.";
                if (missing)
                {
                    WorkspaceDirectoryItems.Clear();
                    SelectedExplorerItems = [];
                }
                OnPropertyChanged(nameof(IsExplorerListingCurrent));
                OnPropertyChanged(nameof(ExplorerNavigationStatusText));
                OnPropertyChanged(nameof(ExplorerSelectionStatusText));
                NotifyExplorerCommandStates();
            });
            throw;
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _explorerNavigationCancellation, null, linked), linked)) linked.Dispose();
        }
    }

    public async Task OpenExplorerBrowserFileAsync(string path, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A file path is required.", nameof(path));
        if (_remoteWorkspaceEndpoint is { } endpoint)
        {
            if (_remoteWorkspaceUser is not { } user || _remoteWorkspaceOwnerTarget is not { } target ||
                !IsRemoteFilesystemTargetCurrent(target, endpoint, user))
                throw new IOException("The authenticated remote filesystem is no longer available.");
            await OpenRemoteFileAsync(endpoint, user, path, token, target);
            return;
        }
        OpenFileFromPath(path);
    }

    private ExplorerNavigationController.RemoteContext? GetExplorerNavigationRemoteContext()
    {
        if (_remoteWorkspaceEndpoint is not { } endpoint) return null;
        var verified = _remoteWorkspaceUser is { } user && _remoteWorkspaceOwnerTarget is { } target &&
            IsRemoteFilesystemTargetCurrent(target, endpoint, user) && _verifiedFilesystemCapabilities is not null;
        var capabilities = verified ? _verifiedFilesystemCapabilities : null;
        return new(endpoint, _remoteWorkspaceUser, _remoteWorkspaceOwnerTarget, verified,
            capabilities?.Windows ?? endpoint.FileSystem == RemoteFileSystemKind.Windows, capabilities?.Roots ?? Array.Empty<string>(),
            endpoint.FileSystem != RemoteFileSystemKind.Windows && capabilities?.Location is { Length: > 0 } location && location.StartsWith("/", StringComparison.Ordinal)
                ? location : null);
    }

    private Task<FilesystemResult> ListExplorerNavigationRemoteDirectoryAsync(
        ExplorerNavigationController.RemoteContext context, string path, CancellationToken token)
    {
        if (!context.IsVerified || context.User is null || context.Target is null)
            throw new IOException("The verified remote filesystem owner is no longer current.");
        return RemoteFilesystemAsync(context.Endpoint, context.User, new("list", path), token, context.Target);
    }

    private void ReportExplorerNavigationFailure(Exception exception) =>
        StatusText = "Explorer folder could not be listed: " + exception.Message;

    private async Task ApplyExplorerBrowserListingAsync(long generation, long navigationGeneration, long ownerGeneration,
        RemoteDocumentEndpoint? endpoint, string? user, PsesExecutionTargetInfo? target,
        string path, IReadOnlyList<FilesystemItem> items, int historyDirection, bool persistLocation)
    {
        await PostToUiAsync(() =>
        {
            if (!IsCurrentExplorerListingRequest(generation, navigationGeneration, ownerGeneration, endpoint, user, target)) return;
            _explorerCurrentPath = path;
            if (persistLocation) RecordExplorerLocation(path, endpoint, user);
            _isExplorerListingCurrent = true;
            WorkspaceDirectoryItems.Clear();
            foreach (var item in items) WorkspaceDirectoryItems.Add(item);
            RefreshExplorerBreadcrumbs(path);
            SelectedExplorerItems = [];
            ExplorerNavigationStatusText = IsExplorerBrowsePathWithinWorkspace
                ? $"{WorkspaceDirectoryItems.Count} items"
                : $"{WorkspaceDirectoryItems.Count} items · outside the admitted workspace; file actions are limited";
            RecordExplorerHistory(path, historyDirection);
            OnPropertyChanged(nameof(ExplorerCurrentPath));
            OnPropertyChanged(nameof(IsExplorerListingCurrent));
            OnPropertyChanged(nameof(IsExplorerBrowsePathWithinWorkspace));
            OnPropertyChanged(nameof(CanNavigateExplorerBack));
            OnPropertyChanged(nameof(CanNavigateExplorerForward));
            OnPropertyChanged(nameof(CanNavigateExplorerUp));
            OnPropertyChanged(nameof(ExplorerNavigationStatusText));
            OnPropertyChanged(nameof(ExplorerSelectionStatusText));
            NotifyExplorerCommandStates();
        });
    }

    private void RecordExplorerLocation(string path, RemoteDocumentEndpoint? endpoint, string? user)
    {
        if (endpoint is null)
        {
            _lastLocalExplorerPath = path;
            return;
        }
        if (string.IsNullOrWhiteSpace(user) || !IsRemoteWorkspaceReady) return;
        var location = new RemoteDocumentIdentity(endpoint, path);
        _remoteExplorerLocations.RemoveAll(item => item.Endpoint.Matches(location.Endpoint));
        _remoteExplorerLocations.Add(location);
    }

    private RemoteDocumentIdentity? FindRemoteExplorerLocation(RemoteDocumentEndpoint endpoint, string user) =>
        string.IsNullOrWhiteSpace(user) ? null : _remoteExplorerLocations.LastOrDefault(item => item.Endpoint.Matches(endpoint));

    private void SynchronizeExplorerNavigationTreeSelection(string path)
    {
        _isSynchronizingExplorerNavigationSelection = true;
        try
        {
            var selected = FindExplorerNavigationNode(ExplorerNavigationRoots, path);
            foreach (var node in ExplorerNavigation.TraverseNodes()) node.IsSelected = false;
            if (selected is not null)
            {
                for (var parent = selected.Parent; parent is not null; parent = parent.Parent) parent.IsExpanded = true;
                selected.IsSelected = true;
            }
            SelectedExplorerNavigationLocation = ExplorerNavigationLocations
                .Where(location => location.Path is { } root && IsExplorerPathAtOrBelow(root, path))
                .OrderByDescending(location => location.Path!.Length).FirstOrDefault();
        }
        finally { _isSynchronizingExplorerNavigationSelection = false; }
    }

    private bool IsExplorerPathAtOrBelow(string root, string candidate)
    {
        if (string.Equals(root, candidate, RemotePathComparison())) return true;
        var separator = _remoteWorkspaceEndpoint?.FileSystem == RemoteFileSystemKind.Unix ? '/' : Path.DirectorySeparatorChar;
        var prefix = root.EndsWith(separator) ? root : root + separator;
        return candidate.StartsWith(prefix, RemotePathComparison());
    }

    private async Task SynchronizeExplorerNavigationTreeSelectionAsync(string path, CancellationToken token)
    {
        var location = ExplorerNavigationLocations
            .Where(node => node.Path is { } root && IsExplorerPathAtOrBelow(root, path))
            .OrderByDescending(node => node.Path!.Length).FirstOrDefault();
        if (location is null) return;

        var remoteUnix = _remoteWorkspaceEndpoint?.FileSystem == RemoteFileSystemKind.Unix;
        var separator = remoteUnix ? '/' : Path.DirectorySeparatorChar;
        string[] segments;
        if (remoteUnix)
            segments = path[location.Path!.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        else
            segments = Path.GetRelativePath(location.Path!, path).Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

        var current = location;
        current.IsExpanded = true;
        var currentPath = location.Path!;
        foreach (var segment in segments)
        {
            token.ThrowIfCancellationRequested();
            await LoadExplorerNavigationChildrenAsync(current, token);
            currentPath = currentPath.EndsWith(separator) ? currentPath + segment : currentPath + separator + segment;
            var next = current.Children.FirstOrDefault(node => node.Path is { } candidate &&
                string.Equals(candidate, currentPath, RemotePathComparison()));
            if (next is null) break;
            current = next;
            current.IsExpanded = true;
        }

        if (!string.Equals(ExplorerCurrentPath, path, RemotePathComparison())) return;
        await PostToUiAsync(() => SynchronizeExplorerNavigationTreeSelection(path));
    }

    private bool IsCurrentExplorerListingRequest(long generation, long navigationGeneration, long ownerGeneration,
        RemoteDocumentEndpoint? endpoint, string? user, PsesExecutionTargetInfo? target) =>
        generation == Volatile.Read(ref _explorerBrowserGeneration) &&
        navigationGeneration == Volatile.Read(ref _explorerNavigationGeneration) &&
        ownerGeneration == _workspaceOwnershipGeneration && endpoint == _remoteWorkspaceEndpoint &&
        user == _remoteWorkspaceUser && target == _remoteWorkspaceOwnerTarget &&
        (endpoint is null || IsRemoteWorkspaceReady);

    private ExplorerNavigationNode? FindExplorerNavigationNode(IEnumerable<ExplorerNavigationNode> nodes, string path)
    {
        foreach (var node in nodes)
        {
            if (node.Path is { } candidate && string.Equals(candidate, path, RemotePathComparison())) return node;
            var child = FindExplorerNavigationNode(node.Children, path);
            if (child is not null) return child;
        }
        return null;
    }

    private static bool IsExplorerPathWithinRoot(string root, string candidate)
    {
        try
        {
            var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullCandidate = Path.GetFullPath(candidate);
            return fullCandidate.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) ||
                   fullCandidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException) { return false; }
    }
}

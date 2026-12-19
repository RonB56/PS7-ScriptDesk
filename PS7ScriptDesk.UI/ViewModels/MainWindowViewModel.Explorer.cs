using System.Collections.ObjectModel;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Application.Diagnostics;

namespace PS7ScriptDesk.UI.ViewModels;

public partial class MainWindowViewModel
{
    private long _filesystemClipboardOwnerGeneration;
    private string? _explorerCurrentPath;
    private long _explorerNavigationGeneration;
    private CancellationTokenSource? _explorerNavigationCancellation;
    private readonly List<string> _explorerHistory = [];
    private int _explorerHistoryIndex = -1;
    private bool _isExplorerListingCurrent;
    private IReadOnlyList<FilesystemItem> _selectedExplorerItems = [];
    public ObservableCollection<FilesystemItem> WorkspaceDirectoryItems { get; } = [];
    public sealed record ExplorerBreadcrumb(string Label, string Path, bool IsCurrent);
    public ObservableCollection<ExplorerBreadcrumb> ExplorerBreadcrumbs { get; } = [];
    public string ExplorerCurrentPath => _explorerCurrentPath ?? _currentWorkspaceFolderPath ?? string.Empty;
    public string ExplorerComputerIdentityText => _remoteWorkspaceEndpoint is { } endpoint
        ? $"{(_remoteWorkspaceOwnerTarget?.ComputerName is { Length: > 0 } computer ? computer : endpoint.Host)} · {endpoint.Host}:{endpoint.Port}"
        : $"This PC · {Environment.MachineName}";
    public string ExplorerWindowTitle => HasRemoteWorkspace && !string.IsNullOrWhiteSpace(RemoteWorkspaceHost)
        ? $"Explorer — {RemoteWorkspaceHost}" : "Explorer";
    public string ExplorerEndpointIdentityText
    {
        get
        {
            if (_remoteWorkspaceEndpoint is not { } endpoint) return "Local filesystem";
            var user = _remoteWorkspaceUser ?? "user unavailable";
            var os = _verifiedFilesystemCapabilities?.RemoteOperatingSystem ?? "OS unavailable";
            var version = _verifiedFilesystemCapabilities?.RemotePowerShellVersion ?? "PowerShell version unavailable";
            var state = IsRemoteWorkspaceReady ? "Connected" : "Connection unavailable";
            return $"{endpoint.Host}:{endpoint.Port} · {endpoint.Method} · {state} · {user} · {os} · {version}";
        }
    }
    public string ExplorerNavigationStatusText { get; private set; } = "Choose a workspace folder to begin.";
    public bool IsExplorerListingCurrent => _isExplorerListingCurrent && IsRemoteWorkspaceReady;
    public bool CanNavigateExplorerBack => _explorerHistoryIndex > 0;
    public bool CanNavigateExplorerForward => _explorerHistoryIndex >= 0 && _explorerHistoryIndex + 1 < _explorerHistory.Count;
    public bool CanNavigateExplorerUp => _explorerCurrentPath is { } path &&
        !string.Equals(path, WorkspaceParentPath(path), RemotePathComparison());
    public IReadOnlyList<FilesystemItem> SelectedExplorerItems
    {
        get => _selectedExplorerItems;
        set
        {
            _selectedExplorerItems = value ?? [];
            SelectedWorkspaceItem = _selectedExplorerItems.FirstOrDefault() is { } item
                ? new WorkspaceTreeItemViewModel(new WorkspaceItem(item.Name, item.Path, item.Name, item.Directory, canExpand: item.Directory))
                : null;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ExplorerSelectionStatusText));
            OnPropertyChanged(nameof(HasExplorerSelection));
            OnPropertyChanged(nameof(HasSingleExplorerSelection));
            OnPropertyChanged(nameof(CanExplorerCopyCut));
            OnPropertyChanged(nameof(CanExplorerRenameProperties));
            OnPropertyChanged(nameof(CanExplorerDelete));
        }
    }
    public string ExplorerSelectionStatusText
    {
        get
        {
            var files = _selectedExplorerItems.Where(item => !item.Directory).ToArray();
            var selected = files.Length == 0 ? string.Empty : files.Any(item => item.Length is null)
                ? " · size unknown" : $" · {FormatExplorerSize(files.Sum(item => item.Length ?? 0))}";
            var status = IsExplorerListingCurrent ? string.Empty : ExplorerNavigationStatusText + " · ";
            return $"{status}{WorkspaceDirectoryItems.Count} items · {_selectedExplorerItems.Count} selected{selected}";
        }
    }
    public bool HasExplorerSelection => _selectedExplorerItems.Count > 0;
    public bool HasSingleExplorerSelection => _selectedExplorerItems.Count == 1;
    public bool CanExplorerCopyCut => IsExplorerListingCurrent && IsExplorerBrowsePathWithinWorkspace && HasExplorerSelection;
    public bool CanExplorerRenameProperties => IsExplorerListingCurrent && IsExplorerBrowsePathWithinWorkspace && HasSingleExplorerSelection;
    public bool CanExplorerDelete => IsExplorerListingCurrent && IsExplorerBrowsePathWithinWorkspace && HasExplorerSelection;
    public bool CanExplorerPaste => CanPasteWorkspaceItem && IsExplorerListingCurrent && IsExplorerBrowsePathWithinWorkspace;
    public void RefreshExplorerSelectionStatus() => OnPropertyChanged(nameof(ExplorerSelectionStatusText));

    private void NotifyExplorerCommandStates()
    {
        OnPropertyChanged(nameof(CanExplorerCopyCut));
        OnPropertyChanged(nameof(CanExplorerRenameProperties));
        OnPropertyChanged(nameof(CanExplorerDelete));
        OnPropertyChanged(nameof(CanExplorerPaste));
    }

    private StringComparison RemotePathComparison() => _remoteWorkspaceEndpoint?.FileSystem == RemoteFileSystemKind.Unix
        ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private static string FormatExplorerSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes:N0} B",
        < 1024L * 1024 => $"{(bytes / 1024d):N1} KB",
        < 1024L * 1024 * 1024 => $"{(bytes / (1024d * 1024)):N1} MB",
        < 1024L * 1024 * 1024 * 1024 => $"{(bytes / (1024d * 1024 * 1024)):N1} GB",
        _ => $"{(bytes / (1024d * 1024 * 1024 * 1024)):N1} TB"
    };

    public async Task NavigateExplorerDirectoryAsync(string path, CancellationToken token, int historyDirection = 0,
        bool persistLocation = true)
    {
        if (string.IsNullOrWhiteSpace(path) || _currentWorkspaceFolderPath is not { } root)
            throw new IOException("Choose a workspace folder first.");
        path = path.Trim();
        var withinAdmittedRoot = _remoteWorkspaceEndpoint is { } browseEndpoint
            ? WithinRoot(root, path, browseEndpoint.FileSystem)
            : IsExplorerPathWithinRoot(root, path);
        if (!withinAdmittedRoot)
        {
            await NavigateExplorerBrowserDirectoryAsync(path, token, historyDirection, persistLocation);
            return;
        }
        Interlocked.Increment(ref _explorerBrowserGeneration);
        if (_remoteWorkspaceEndpoint is { } endpoint)
        {
            if (!WithinRoot(root, path, endpoint.FileSystem)) throw new IOException("Explorer navigation must stay within the selected remote workspace.");
        }
        else
        {
            var full = Path.GetFullPath(path);
            var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!full.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) &&
                !full.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Explorer navigation must stay within the selected local workspace.");
            path = full;
        }

        var generation = Interlocked.Increment(ref _explorerNavigationGeneration);
        var prior = Interlocked.Exchange(ref _explorerNavigationCancellation, null);
        prior?.Cancel();
        prior?.Dispose();
        var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        _explorerNavigationCancellation = linked;
        await PostToUiAsync(() =>
        {
            _isExplorerListingCurrent = false;
            ExplorerNavigationStatusText = "Loading folder…";
            SelectedExplorerItems = [];
            OnPropertyChanged(nameof(IsExplorerListingCurrent));
            NotifyExplorerCommandStates();
            OnPropertyChanged(nameof(ExplorerNavigationStatusText));
        });
        try
        {
            var context = CaptureWorkspaceOperation(path);
            var result = await WorkspaceFilesystemAsync(context, new("list", path), linked.Token);
            if (generation != _explorerNavigationGeneration) return;
            if (result.Path is null) throw new IOException("The selected folder could not be verified.");
            await PostToUiAsync(() =>
            {
                if (generation != _explorerNavigationGeneration) return;
                _explorerCurrentPath = result.Path;
                if (persistLocation) RecordExplorerLocation(result.Path, _remoteWorkspaceEndpoint, _remoteWorkspaceUser);
                RefreshExplorerBreadcrumbs(result.Path);
                WorkspaceDirectoryItems.Clear();
                foreach (var item in result.Items ?? []) WorkspaceDirectoryItems.Add(item);
                _isExplorerListingCurrent = true;
                ExplorerNavigationStatusText = result.Items is null ? "The folder returned no listing." : $"{WorkspaceDirectoryItems.Count} items";
                RecordExplorerHistory(result.Path, historyDirection);
                OnPropertyChanged(nameof(ExplorerCurrentPath));
                OnPropertyChanged(nameof(ExplorerComputerIdentityText));
                OnPropertyChanged(nameof(IsExplorerListingCurrent));
                NotifyExplorerCommandStates();
                OnPropertyChanged(nameof(CanNavigateExplorerBack));
                OnPropertyChanged(nameof(CanNavigateExplorerForward));
                OnPropertyChanged(nameof(CanNavigateExplorerUp));
                OnPropertyChanged(nameof(ExplorerNavigationStatusText));
                OnPropertyChanged(nameof(ExplorerSelectionStatusText));
            });
            await SynchronizeExplorerNavigationTreeSelectionAsync(result.Path, linked.Token);
        }
        catch (OperationCanceledException) when (generation != _explorerNavigationGeneration || linked.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (generation != _explorerNavigationGeneration) return;
            var missing = IsConfirmedMissingWorkspace(exception);
            await PostToUiAsync(() =>
            {
                if (generation != _explorerNavigationGeneration) return;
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
                NotifyExplorerCommandStates();
                OnPropertyChanged(nameof(ExplorerNavigationStatusText));
                OnPropertyChanged(nameof(ExplorerSelectionStatusText));
            });
            throw;
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _explorerNavigationCancellation, null, linked), linked)) linked.Dispose();
        }
    }

    public Task NavigateExplorerBackAsync(CancellationToken token) => CanNavigateExplorerBack
        ? NavigateExplorerDirectoryAsync(_explorerHistory[_explorerHistoryIndex - 1], token, -1) : Task.CompletedTask;
    public Task NavigateExplorerForwardAsync(CancellationToken token) => CanNavigateExplorerForward
        ? NavigateExplorerDirectoryAsync(_explorerHistory[_explorerHistoryIndex + 1], token, 1) : Task.CompletedTask;
    public Task NavigateExplorerUpAsync(CancellationToken token) => CanNavigateExplorerUp && _explorerCurrentPath is { } path
        ? NavigateExplorerDirectoryAsync(WorkspaceParentPath(path), token) : Task.CompletedTask;

    private void ResetExplorerNavigation()
    {
        _explorerNavigationController?.InvalidatePendingLoads();
        Interlocked.Increment(ref _explorerBrowserGeneration);
        Interlocked.Increment(ref _explorerNavigationGeneration);
        var pendingNavigation = Interlocked.Exchange(ref _explorerNavigationCancellation, null);
        pendingNavigation?.Cancel();
        pendingNavigation?.Dispose();
        _explorerCurrentPath = null;
        ExplorerBreadcrumbs.Clear();
        _explorerHistory.Clear();
        _explorerHistoryIndex = -1;
        _isExplorerListingCurrent = false;
        SelectedExplorerNavigationLocation = null;
        WorkspaceDirectoryItems.Clear();
        SelectedExplorerItems = [];
        ExplorerNavigationStatusText = "Loading workspace folder…";
        OnPropertyChanged(nameof(ExplorerCurrentPath));
        OnPropertyChanged(nameof(ExplorerComputerIdentityText));
        OnPropertyChanged(nameof(ExplorerNavigationStatusText));
        OnPropertyChanged(nameof(IsExplorerListingCurrent));
        NotifyExplorerCommandStates();
        OnPropertyChanged(nameof(CanNavigateExplorerBack));
        OnPropertyChanged(nameof(CanNavigateExplorerForward));
        OnPropertyChanged(nameof(CanNavigateExplorerUp));
    }

    private void RefreshExplorerBreadcrumbs(string path)
    {
        SynchronizeExplorerNavigationTreeSelection(path);
        ExplorerBreadcrumbs.Clear();
        var unix = _remoteWorkspaceEndpoint?.FileSystem == RemoteFileSystemKind.Unix;
        var separator = unix ? '/' : '\\';
        var root = unix ? "/" : Path.GetPathRoot(path) ?? string.Empty;
        var segments = path[root.Length..].Split([separator], StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        if (root.Length > 0) ExplorerBreadcrumbs.Add(new(root.TrimEnd(separator) is { Length: > 0 } label ? label : root, root, segments.Length == 0));
        foreach (var (segment, index) in segments.Select((value, index) => (value, index)))
        {
            current = current.Length == 0 || current.EndsWith(separator) ? current + segment : current + separator + segment;
            ExplorerBreadcrumbs.Add(new(segment, current, index == segments.Length - 1));
        }
    }

    private void RecordExplorerHistory(string path, int historyDirection)
    {
        if (historyDirection != 0)
        {
            var targetIndex = _explorerHistoryIndex + historyDirection;
            if (targetIndex >= 0 && targetIndex < _explorerHistory.Count &&
                string.Equals(_explorerHistory[targetIndex], path, RemotePathComparison()))
                _explorerHistoryIndex = targetIndex;
            return;
        }

        if (_explorerHistoryIndex >= 0 &&
            string.Equals(_explorerHistory[_explorerHistoryIndex], path, RemotePathComparison())) return;
        if (_explorerHistoryIndex + 1 < _explorerHistory.Count)
            _explorerHistory.RemoveRange(_explorerHistoryIndex + 1, _explorerHistory.Count - _explorerHistoryIndex - 1);
        _explorerHistory.Add(path);
        _explorerHistoryIndex = _explorerHistory.Count - 1;
    }
    public sealed record WorkspaceClipboardEntry(WorkspaceOperation Context, string? Hash, string? Modified,
        string? IdentityToken = null, string? NativeIdentity = null);
    public sealed record WorkspaceClipboard(IReadOnlyList<WorkspaceClipboardEntry> Entries, bool Cut,
        long OwnerGeneration, RemoteDocumentEndpoint? Endpoint, string? User, PsesExecutionTargetInfo? Target,
        bool IsRemoteBrowserOwner);
    private WorkspaceClipboard? _workspaceClipboard;
    public bool CanPasteWorkspaceItem => _workspaceClipboard is { } source &&
        IsWorkspaceClipboardOwnerCurrent(source);
    public async Task SetWorkspaceClipboardAsync(string path, bool cut, CancellationToken token) =>
        await SetWorkspaceClipboardAsync(CaptureWorkspaceOperation(path), cut, token);

    public async Task SetWorkspaceClipboardAsync(WorkspaceOperation context, bool cut, CancellationToken token)
    {
        await SetWorkspaceClipboardAsync([context], cut, token);
    }

    public async Task SetWorkspaceClipboardAsync(IReadOnlyList<WorkspaceOperation> contexts, bool cut, CancellationToken token)
    {
        if (contexts is null || contexts.Count == 0 || contexts.Count > 10000)
            throw new IOException("Select between one and 10,000 items.");
        var ownerGeneration = _filesystemClipboardOwnerGeneration;
        var first = contexts[0];
        EnsureWorkspaceOperation(first);
        var entries = new List<WorkspaceClipboardEntry>(contexts.Count);
        var comparer = first.Endpoint?.FileSystem == RemoteFileSystemKind.Unix ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        if (contexts.Any(context => !SameWorkspaceEndpoint(context.Endpoint, first.Endpoint) ||
                                    context.User != first.User || context.Target != first.Target ||
                                    context.IsRemoteBrowserOperation != first.IsRemoteBrowserOperation))
            throw new IOException("Selected items must belong to the same verified filesystem owner.");
        var selected = contexts.Select(context => context.Path).ToArray();
        if (selected.Distinct(comparer).Count() != selected.Length)
            throw new IOException("The selection contains duplicate filesystem items.");
        foreach (var context in contexts)
        {
            EnsureWorkspaceOperation(context);
            if (cut && IsProtectedOperationRoot(context, context.Path)) throw new IOException("The filesystem root is protected.");
            var stat = await WorkspaceFilesystemAsync(context, new("stat", context.Path), token);
            EnsureWorkspaceOperation(context);
            var item = stat.Item ?? throw new IOException("A selected item no longer exists.");
            entries.Add(new(context, stat.Hash, item.Modified, item.IdentityToken, item.NativeIdentity));
        }
        if (ownerGeneration != _filesystemClipboardOwnerGeneration || !IsWorkspaceOperationCurrent(first))
            throw new InvalidOperationException("The filesystem owner changed while the selection was captured.");
        _workspaceClipboard = new(entries, cut, ownerGeneration, first.Endpoint, first.User, first.Target,
            first.IsRemoteBrowserOperation);
        OnPropertyChanged(nameof(CanPasteWorkspaceItem));
        OnPropertyChanged(nameof(CanExplorerPaste));
    }

    public async Task PasteWorkspaceItemAsync(string parent, CancellationToken token) =>
        await PasteWorkspaceItemAsync(CaptureWorkspaceOperation(parent), token);

    public async Task PasteWorkspaceItemAsync(WorkspaceOperation destinationContext, CancellationToken token)
    {
        var source = _workspaceClipboard ?? throw new IOException("The workspace clipboard is empty.");
        ValidateWorkspacePasteOwner(source, destinationContext);
        var entries = await PrepareWorkspacePasteEntriesAsync(source, destinationContext, token);
        await EnsureWorkspacePasteDestinationsAvailableAsync(source, destinationContext, entries, token);
        await ApplyWorkspacePasteEntriesAsync(source, destinationContext, entries, token);
    }

    private void ValidateWorkspacePasteOwner(WorkspaceClipboard source, WorkspaceOperation destinationContext)
    {
        if (!IsWorkspaceClipboardOwnerCurrent(source))
            throw new InvalidOperationException("The original filesystem owner is unavailable.");
        EnsureWorkspaceOperation(destinationContext);
        if (!SameWorkspaceEndpoint(source.Endpoint, destinationContext.Endpoint) ||
            source.User != destinationContext.User || source.Target != destinationContext.Target)
            throw new InvalidOperationException("Copy and paste must use the same verified filesystem owner.");
    }

    private async Task<List<(WorkspaceClipboardEntry Entry, FilesystemItem Item, string Destination)>>
        PrepareWorkspacePasteEntriesAsync(WorkspaceClipboard source, WorkspaceOperation destinationContext, CancellationToken token)
    {
        var entries = new List<(WorkspaceClipboardEntry, FilesystemItem, string)>(source.Entries.Count);
        foreach (var entry in source.Entries)
        {
            EnsureWorkspaceClipboardOwnerCurrent(source);
            var statContext = WorkspaceClipboardStatContext(source, entry, destinationContext);
            var stat = await WorkspaceFilesystemAsync(statContext, new("stat", statContext.Path), token);
            EnsureWorkspaceClipboardOwnerCurrent(source);
            if (stat.Item is null || stat.Hash != entry.Hash || stat.Item.Modified != entry.Modified ||
                (entry.IdentityToken is not null && stat.Item.IdentityToken != entry.IdentityToken))
                throw new IOException("A clipboard source changed. Refresh the selection and try again.");
            var destination = WorkspaceChildPath(destinationContext, destinationContext.Path, stat.Item.Name);
            if (destination.Equals(statContext.Path, WorkspacePathComparison(statContext)))
                throw new IOException("An item cannot be pasted onto itself.");
            entries.Add((entry, stat.Item, destination));
        }
        return entries;
    }

    private static WorkspaceOperation WorkspaceClipboardStatContext(WorkspaceClipboard source,
        WorkspaceClipboardEntry entry, WorkspaceOperation destinationContext) => source.IsRemoteBrowserOwner
        ? entry.Context
        : entry.Context with
        {
            Generation = destinationContext.Generation,
            Root = destinationContext.Root,
            Endpoint = destinationContext.Endpoint,
            User = destinationContext.User,
            Target = destinationContext.Target,
            IsRemoteBrowserOperation = destinationContext.IsRemoteBrowserOperation,
            ProtectedRoots = destinationContext.ProtectedRoots
        };

    private static StringComparison WorkspacePathComparison(WorkspaceOperation context) =>
        context.Endpoint?.FileSystem == RemoteFileSystemKind.Unix
            ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private async Task EnsureWorkspacePasteDestinationsAvailableAsync(WorkspaceClipboard source,
        WorkspaceOperation destinationContext,
        List<(WorkspaceClipboardEntry Entry, FilesystemItem Item, string Destination)> entries, CancellationToken token)
    {
        var comparer = destinationContext.Endpoint?.FileSystem == RemoteFileSystemKind.Unix
            ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        if (entries.Select(entry => entry.Destination).Distinct(comparer).Count() != entries.Count)
            throw new IOException("The selected items contain duplicate names and cannot be pasted together.");
        foreach (var entry in entries)
        {
            EnsureWorkspaceClipboardOwnerCurrent(source);
            var context = destinationContext with { Path = entry.Destination };
            var result = await WorkspaceFilesystemAsync(context, new("stat", entry.Destination), token);
            if (result.Item is not null)
                throw new IOException($"An item named '{entry.Item.Name}' already exists at the destination.");
        }
    }

    private async Task ApplyWorkspacePasteEntriesAsync(WorkspaceClipboard source, WorkspaceOperation destinationContext,
        List<(WorkspaceClipboardEntry Entry, FilesystemItem Item, string Destination)> entries, CancellationToken token)
    {
        var completed = 0;
        var expectedClipboard = source;
        foreach (var (entry, _, destination) in entries)
        {
            EnsureWorkspaceClipboardOwnerCurrent(source);
            if (source.Cut && !ReferenceEquals(_workspaceClipboard, expectedClipboard))
                throw new IOException("The Cut clipboard changed while the batch was in progress. Review completed moves before retrying.");
            var operationContext = destinationContext with { Path = entry.Context.Path, Destination = destination };
            try
            {
                await MutateWorkspaceItemAsync(source.Cut ? "move" : "copy", operationContext, token,
                entry.Hash, entry.Modified, entry.IdentityToken, entry.NativeIdentity, verifySourceSnapshot: true);
                completed++;
                if (source.Cut && ReferenceEquals(_workspaceClipboard, expectedClipboard))
                {
                    var remaining = expectedClipboard.Entries.Where(candidate => !ReferenceEquals(candidate, entry)).ToArray();
                    expectedClipboard = remaining.Length == 0 ? expectedClipboard with { Entries = [] } : expectedClipboard with { Entries = remaining };
                    _workspaceClipboard = remaining.Length == 0 ? null : expectedClipboard;
                    NotifyWorkspaceClipboardChanged();
                }
            }
            catch (Exception exception) when (completed > 0)
            {
                throw new IOException($"{completed} of {entries.Count} items completed before the batch stopped. " +
                    (source.Cut ? "The remaining Cut items are still on the clipboard. " : "The Copy clipboard is unchanged. ") +
                    $"Review the destination before retrying. {exception.Message}", exception);
            }
        }
        if (source.Cut && ReferenceEquals(_workspaceClipboard, expectedClipboard))
        {
            _workspaceClipboard = null;
            NotifyWorkspaceClipboardChanged();
        }
    }

    private static bool SameWorkspaceEndpoint(RemoteDocumentEndpoint? left, RemoteDocumentEndpoint? right) =>
        left is null ? right is null : left.Matches(right);

    private void NotifyWorkspaceClipboardChanged()
    {
        OnPropertyChanged(nameof(CanPasteWorkspaceItem));
        OnPropertyChanged(nameof(CanExplorerPaste));
    }

    private void EnsureWorkspaceClipboardOwnerCurrent(WorkspaceClipboard source)
    {
        if (!IsWorkspaceClipboardOwnerCurrent(source))
            throw new InvalidOperationException("The original filesystem owner changed.");
    }

}

using System.Collections.ObjectModel;
using System.IO;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.UI.ViewModels;

/// <summary>Owns Explorer drive discovery and lazy, read-only navigation listings.</summary>
internal sealed class ExplorerNavigationController(
    Func<ExplorerNavigationController.RemoteContext?> getRemoteContext,
    Func<ExplorerNavigationController.RemoteContext, string, CancellationToken, Task<FilesystemResult>> listRemoteDirectory,
    Action<Exception> reportFailure)
{
    private static readonly StringComparer FolderComparer = StringComparer.OrdinalIgnoreCase;
    private long _rootsGeneration;
    private RemoteContext? _rootsRemoteOwner;

    internal sealed record RemoteContext(RemoteDocumentEndpoint Endpoint, string? User,
        PsesExecutionTargetInfo? Target, bool IsVerified, bool Windows, string[] Roots, string? HomePath);

    public ObservableCollection<ExplorerNavigationNode> Roots { get; } = [];
    public IReadOnlyList<ExplorerNavigationNode> Locations => Roots.FirstOrDefault()?.Children.ToArray() ?? [];
    public long CurrentRootsGeneration => Volatile.Read(ref _rootsGeneration);

    public bool IsCurrentNode(ExplorerNavigationNode node)
    {
        if (node.RootsGeneration != CurrentRootsGeneration || !TraverseNodes().Contains(node)) return false;
        var currentOwner = getRemoteContext();
        if (_rootsRemoteOwner is null) return currentOwner is null;
        return _rootsRemoteOwner.IsVerified && currentOwner is { IsVerified: true } current &&
            _rootsRemoteOwner.Endpoint.Matches(current.Endpoint) &&
            _rootsRemoteOwner.User == current.User && _rootsRemoteOwner.Target == current.Target;
    }

    public void InvalidatePendingLoads()
    {
        Interlocked.Increment(ref _rootsGeneration);
        foreach (var node in TraverseNodes()) node.CancelLoad();
    }

    public async Task InitializeRootsAsync(CancellationToken token)
    {
        var generation = Interlocked.Increment(ref _rootsGeneration);
        var remote = getRemoteContext();
        var roots = new List<ExplorerNavigationNode>();
        string rootName;
        if (remote is not null)
        {
            rootName = remote.Windows ? "This PC" : remote.Endpoint.Host;
            if (remote.IsVerified)
            {
                var remoteRoots = remote.Windows
                    ? remote.Roots
                    : new[] { "/" }.Concat(remote.HomePath is { Length: > 0 } home ? [home] : [])
                        .Concat(remote.Roots.Where(IsMeaningfulUnixStorageRoot))
                        .Distinct(StringComparer.Ordinal).ToArray();
        foreach (var path in remoteRoots.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            var label = !remote.Windows && string.Equals(path, remote.HomePath, StringComparison.Ordinal)
                ? $"Home ({path})" : RemoteRootLabel(path, remote.Windows);
            roots.Add(new ExplorerNavigationNode(label, path, true, isRoot: true));
        }
            }
        }
        else
        {
            roots.AddRange(await Task.Run(DiscoverLocalDriveRoots, token));
            rootName = "This PC";
        }

        if (generation != Volatile.Read(ref _rootsGeneration) || !Equals(remote, getRemoteContext())) return;
        Roots.Clear();
        _rootsRemoteOwner = remote;
        var root = new ExplorerNavigationNode(rootName, null, true, isRoot: true);
        root.IsExpanded = true;
        root.SetRootsGeneration(generation);
        root.SetChildren(roots);
        Roots.Add(root);
    }

    public async Task LoadChildrenAsync(ExplorerNavigationNode node, CancellationToken token)
    {
        if (node is null) return;
        if (!node.TryBeginLoad(token, out var loadToken, out var pendingLoad))
        {
            if (pendingLoad is not null) await pendingLoad.WaitAsync(token);
            return;
        }
        var rootsGeneration = Volatile.Read(ref _rootsGeneration);
        var remoteOwner = getRemoteContext();
        try
        {
            ExplorerNavigationNode[] children;
            if (node.Path is { } path && remoteOwner is { } remote)
            {
                if (!remote.IsVerified) throw new IOException("The verified remote filesystem owner is no longer current.");
                var result = await listRemoteDirectory(remote, path, loadToken);
                children = (result.Items ?? []).Where(item => item.Directory)
                    .OrderBy(item => item.Name, FolderComparer).ThenBy(item => item.Name, StringComparer.Ordinal)
                    .Select(item => new ExplorerNavigationNode(item.Name, item.Path, true)).ToArray();
            }
            else if (node.Path is { } localPath)
            {
                children = await Task.Run(() => EnumerateAccessibleDirectories(localPath), loadToken);
            }
            else children = [];

            if (rootsGeneration == Volatile.Read(ref _rootsGeneration) && Equals(remoteOwner, getRemoteContext()))
            {
                foreach (var child in children) child.SetRootsGeneration(rootsGeneration);
                node.SetChildren(children);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (rootsGeneration == Volatile.Read(ref _rootsGeneration) && Equals(remoteOwner, getRemoteContext()))
                node.SetLoadFailed();
            reportFailure(exception);
        }
        finally { node.CompleteLoad(); }
    }

    public async Task<(string Path, FilesystemItem[] Items)?> ListDirectoryAsync(string path, CancellationToken token)
    {
        if (getRemoteContext() is { } remote)
        {
            if (!remote.IsVerified) throw new IOException("The verified remote filesystem owner is no longer current.");
            var result = await listRemoteDirectory(remote, path, token);
            if (result.Path is null) throw new IOException("The selected remote folder could not be verified.");
            var ordered = (result.Items ?? []).OrderBy(item => item.Directory ? 0 : 1)
                .ThenBy(item => item.Name, FolderComparer).ThenBy(item => item.Name, StringComparer.Ordinal).ToArray();
            return (result.Path, ordered);
        }

        var fullPath = Path.GetFullPath(path);
        var items = await Task.Run(() => EnumerateAccessibleItems(fullPath, token), token);
        return (fullPath, items);
    }

    public IEnumerable<ExplorerNavigationNode> TraverseNodes()
    {
        foreach (var node in Traverse(Roots)) yield return node;
    }

    private static ExplorerNavigationNode[] DiscoverLocalDriveRoots()
    {
        var roots = new List<ExplorerNavigationNode>();
        foreach (var drive in DriveInfo.GetDrives().OrderBy(drive => drive.Name, FolderComparer))
        {
            try
            {
                var label = drive.IsReady && !string.IsNullOrWhiteSpace(drive.VolumeLabel)
                    ? $"{drive.VolumeLabel} ({drive.Name.TrimEnd(Path.DirectorySeparatorChar)})"
                    : drive.Name;
                roots.Add(new ExplorerNavigationNode(label, drive.RootDirectory.FullName, true, isRoot: true));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (InvalidOperationException) { }
        }
        return roots.ToArray();
    }

    private static ExplorerNavigationNode[] EnumerateAccessibleDirectories(string path)
    {
        var result = new List<ExplorerNavigationNode>();
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(path))
            {
                try
                {
                    var info = new DirectoryInfo(directory);
                    result.Add(new ExplorerNavigationNode(info.Name, info.FullName, true));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return result.OrderBy(node => node.DisplayName, FolderComparer)
            .ThenBy(node => node.DisplayName, StringComparer.Ordinal).ToArray();
    }

    private static FilesystemItem[] EnumerateAccessibleItems(string path, CancellationToken token)
    {
        var info = new DirectoryInfo(path);
        if (!info.Exists) throw new DirectoryNotFoundException("The selected folder could not be verified.");
        var entries = new List<FilesystemItem>();
        try
        {
            foreach (var entry in info.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var directory = (entry.Attributes & FileAttributes.Directory) != 0;
                    long? length = !directory && entry is FileInfo file && file.Exists ? file.Length : null;
                    entries.Add(new FilesystemItem(entry.Name, entry.FullName, directory, length, null,
                        entry.LastWriteTimeUtc.ToString("O"), entry.Attributes.ToString()));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return entries.OrderBy(item => item.Directory ? 0 : 1)
            .ThenBy(item => item.Name, FolderComparer).ThenBy(item => item.Name, StringComparer.Ordinal).ToArray();
    }

    private static IEnumerable<ExplorerNavigationNode> Traverse(IEnumerable<ExplorerNavigationNode> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;
            foreach (var child in Traverse(node.Children)) yield return child;
        }
    }

    private static string RemoteRootLabel(string path, bool windows) => windows
        ? path.TrimEnd('\\', '/')
        : path == "/" ? "/" : path;

    private static bool IsMeaningfulUnixStorageRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith("/", StringComparison.Ordinal)) return false;
        var normalized = path.TrimEnd('/');
        if (normalized.Length == 0) return false;
        string[] nonStorageRoots = ["/proc", "/sys", "/dev", "/run", "/snap", "/var/lib/snapd/snap", "/var/lib/docker", "/var/lib/containers"];
        return !nonStorageRoots.Any(root => normalized.Equals(root, StringComparison.Ordinal) ||
            normalized.StartsWith(root + "/", StringComparison.Ordinal));
    }
}

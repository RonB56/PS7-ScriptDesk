using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace PS7ScriptDesk.UI.ViewModels;

/// <summary>A lazily populated location in the Explorer drive and directory navigation tree.</summary>
public sealed class ExplorerNavigationNode : INotifyPropertyChanged
{
    private bool _childrenLoaded;
    private bool _loadingChildren;
    private bool _isExpanded;
    private bool _isSelected;
    private CancellationTokenSource? _childrenLoadCancellation;
    private TaskCompletionSource? _childrenLoadCompletion;
    private long _rootsGeneration;

    public ExplorerNavigationNode(string displayName, string? path, bool isDirectory, bool isRoot = false)
    {
        DisplayName = displayName;
        Path = path;
        IsDirectory = isDirectory;
        IsRoot = isRoot;
        if (isRoot)
        {
            Children.Add(new ExplorerNavigationNode("Loading…", null, false));
            _childrenLoaded = false;
        }
        else
        {
            _childrenLoaded = !isDirectory;
        }
    }

    public string DisplayName { get; }
    public string? Path { get; }
    public bool IsDirectory { get; }
    public bool IsRoot { get; }
    internal long RootsGeneration => _rootsGeneration;
    public ObservableCollection<ExplorerNavigationNode> Children { get; } = [];
    public bool CanExpand => IsRoot || IsDirectory;
    public ExplorerNavigationNode? Parent { get; private set; }
    public bool IsExpanded
    {
        get => _isExpanded;
        set { if (_isExpanded == value) return; _isExpanded = value; OnPropertyChanged(); }
    }
    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected == value) return; _isSelected = value; OnPropertyChanged(); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;

    public bool TryBeginLoad(CancellationToken cancellationToken, out CancellationToken loadToken, out Task? pendingLoad)
    {
        loadToken = default;
        pendingLoad = null;
        if (!CanExpand || _childrenLoaded) return false;
        if (_loadingChildren)
        {
            pendingLoad = _childrenLoadCompletion?.Task;
            return false;
        }
        _childrenLoadCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _childrenLoadCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        loadToken = _childrenLoadCancellation.Token;
        _loadingChildren = true;
        return true;
    }

    public void CancelLoad() => _childrenLoadCancellation?.Cancel();

    public void SetChildren(IEnumerable<ExplorerNavigationNode> children)
    {
        var childNodes = children.ToArray();
        Children.Clear();
        foreach (var child in childNodes)
        {
            child.Parent = this;
            child.SetRootsGeneration(_rootsGeneration);
            Children.Add(child);
        }
        _childrenLoaded = true;
        _loadingChildren = false;
    }

    internal void SetRootsGeneration(long generation)
    {
        _rootsGeneration = generation;
        foreach (var child in Children) child.SetRootsGeneration(generation);
    }

    public void InvalidateChildren()
    {
        CancelLoad();
        Children.Clear();
        if (CanExpand) Children.Add(new ExplorerNavigationNode("Loading…", null, false) { Parent = this });
        _childrenLoaded = !CanExpand;
        _loadingChildren = false;
    }

    public void SetLoadFailed(string displayName = "Unavailable — collapse to retry")
    {
        Children.Clear();
        Children.Add(new ExplorerNavigationNode(displayName, null, false) { Parent = this });
        _childrenLoaded = false;
        _loadingChildren = false;
    }

    public void CompleteLoad()
    {
        _loadingChildren = false;
        Interlocked.Exchange(ref _childrenLoadCompletion, null)?.TrySetResult();
        var cancellation = Interlocked.Exchange(ref _childrenLoadCancellation, null);
        cancellation?.Dispose();
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

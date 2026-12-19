using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.UI.ViewModels;
using WorkspaceOperation = PS7ScriptDesk.UI.ViewModels.MainWindowViewModel.WorkspaceOperation;

namespace PS7ScriptDesk.Shell.Dialogs;

public sealed class RemoteFilesystemBrowser : Window
{
    private readonly MainWindowViewModel _model;
    private readonly RemoteDocumentEndpoint _endpoint;
    private readonly PsesExecutionTargetInfo _target;
    private readonly string _user;
    private readonly string[] _protectedRoots;
    private readonly bool _folder, _save;
    private readonly TextBox _path = new(), _name = new();
    private readonly ListView _items = new();
    private readonly TreeView _tree = new();
    private readonly TextBlock _status = new();
    private readonly ComboBox _filter = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, FilesystemResult> _cache = new(StringComparer.Ordinal);
    private readonly List<string> _history = [];
    private FilesystemItem[] _listing = [];
    private int _index = -1;
    private bool _busy;
    private bool _listingCurrent;
    private string? _parent;
    private string? _currentPath;
    private readonly Button _back = new(), _forward = new(), _up = new(), _refresh = new();
    public string? Result { get; private set; }

    public RemoteFilesystemBrowser(Window owner, MainWindowViewModel model, PsesExecutionTargetInfo target, RemoteDocumentEndpoint endpoint,
        FilesystemResult capabilities, bool folder, bool save, string? name = null, string? documentPath = null)
    {
        Owner = owner; _model = model; _target = target; _endpoint = endpoint; _user = capabilities.User;
        _protectedRoots = capabilities.Windows ? capabilities.Roots ?? [] : ["/"];
        _folder = folder; _save = save;
        Title = save ? "Save As" : folder ? "Open Folder" : "Open File";
        Width = 850; Height = 570; MinWidth = 580; MinHeight = 380;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(StyleProperty, "IdeSecondaryWindowStyle");
        var panel = new DockPanel { Margin = new Thickness(14) };
        Content = panel;
        var top = new StackPanel();
        DockPanel.SetDock(top, Dock.Top); panel.Children.Add(top);
        top.Children.Add(new TextBlock { Text = endpoint.Host + "  ·  " + capabilities.User, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0,0,0,8) });
        var nav = new DockPanel { Margin = new Thickness(0,0,0,8) };
        top.Children.Add(nav);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(buttons, Dock.Left);
        nav.Children.Add(buttons);
        void Configure(Button button, string label, Action action)
        {
            button.Content = label; button.Margin = new Thickness(0,0,4,0); button.Padding = new Thickness(8,3,8,3);
            button.Click += (_, _) => action(); buttons.Children.Add(button);
        }
        Configure(_back, "Back", () => { if (_index > 0) _ = Navigate(_history[_index-1], -1); });
        Configure(_forward, "Forward", () => { if (_index + 1 < _history.Count) _ = Navigate(_history[_index+1], 1); });
        Configure(_up, "Up", () => { if (_parent is not null) _ = Navigate(_parent); });
        Configure(_refresh, "Refresh", () => _ = Navigate(_path.Text, 0, true));
        _path.VerticalContentAlignment = VerticalAlignment.Center;
        _path.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; _ = Navigate(_path.Text); } };
        nav.Children.Add(_path);
        var bottom = new StackPanel { Margin = new Thickness(0,8,0,0) };
        DockPanel.SetDock(bottom, Dock.Bottom); panel.Children.Add(bottom);
        if (save)
        {
            bottom.Children.Add(new TextBlock { Text = "File name", Margin = new Thickness(0,0,0,3) });
            _name.Text = name ?? "Untitled.ps1"; bottom.Children.Add(_name);
            _name.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Select(); } };
        }
        if (!folder)
        {
            _filter.ItemsSource = new[] { "PowerShell files", "Text files", "All files" };
            _filter.SelectedIndex = 0;
            _filter.SelectionChanged += (_, _) => ApplyFilter();
            bottom.Children.Add(_filter);
        }
        bottom.Children.Add(_status);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        bottom.Children.Add(actions);
        var accept = new Button { Content = save ? "Save" : folder ? "Select Folder" : "Open", IsDefault = true, MinWidth = 90, Margin = new Thickness(4) };
        accept.SetResourceReference(StyleProperty, "IdePrimaryButtonStyle");
        accept.Click += (_, _) => Select(); actions.Children.Add(accept);
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90, Margin = new Thickness(4) };
        cancel.SetResourceReference(StyleProperty, "IdeSecondaryButtonStyle"); actions.Children.Add(cancel);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210), MinWidth = 120 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 220 });
        panel.Children.Add(grid);
        _tree.SetResourceReference(Control.BackgroundProperty, "Theme.Surface.Primary");
        _tree.SetResourceReference(Control.ForegroundProperty, "Theme.Text.Primary");
        _tree.SetResourceReference(Control.BorderBrushProperty, "Theme.Border.Subtle");
        _items.SetResourceReference(Control.BackgroundProperty, "Theme.Surface.Primary");
        _items.SetResourceReference(Control.ForegroundProperty, "Theme.Text.Primary");
        _items.SetResourceReference(Control.BorderBrushProperty, "Theme.Border.Subtle");
        var roots = capabilities.Windows ? capabilities.Roots ?? [] : ["/"];
        foreach (var root in roots) _tree.Items.Add(Node(root, root));
        _tree.SelectedItemChanged += (_, e) => { if (e.NewValue is TreeViewItem node && node.Tag is string path) _ = Navigate(path); };
        grid.Children.Add(_tree);
        var splitter = new GridSplitter { Width = 6, HorizontalAlignment = HorizontalAlignment.Stretch, ResizeDirection = GridResizeDirection.Columns, ResizeBehavior = GridResizeBehavior.PreviousAndNext };
        splitter.SetResourceReference(StyleProperty, "IdeColumnSplitterStyle"); Grid.SetColumn(splitter, 1); grid.Children.Add(splitter);
        var headerStyle = new Style(typeof(GridViewColumnHeader));
        headerStyle.Setters.Add(new Setter(Control.BackgroundProperty, FindResource("Theme.Surface.Secondary")));
        headerStyle.Setters.Add(new Setter(Control.ForegroundProperty, FindResource("Theme.Text.Primary")));
        headerStyle.Setters.Add(new Setter(Control.BorderBrushProperty, FindResource("Theme.Border.Subtle")));
        var view = new GridView { ColumnHeaderContainerStyle = headerStyle };
        var icon = new FrameworkElementFactory(typeof(StackPanel));
        icon.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        var glyph = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path));
        glyph.SetValue(FrameworkElement.WidthProperty, 15d);
        glyph.SetValue(FrameworkElement.HeightProperty, 15d);
        glyph.SetValue(FrameworkElement.MarginProperty, new Thickness(0,0,7,0));
        glyph.SetValue(System.Windows.Shapes.Shape.FillProperty, FindResource("Theme.Text.Secondary"));
        glyph.SetBinding(System.Windows.Shapes.Path.DataProperty, new Binding { Converter = new ItemIconConverter() });
        icon.AppendChild(glyph);
        var label = new FrameworkElementFactory(typeof(TextBlock));
        label.SetBinding(TextBlock.TextProperty, new Binding(nameof(FilesystemItem.Name)));
        label.SetBinding(FrameworkElement.ToolTipProperty, new Binding(nameof(FilesystemItem.Name)));
        icon.AppendChild(label);
        view.Columns.Add(new GridViewColumn { Header = "Name", Width = 230, CellTemplate = new DataTemplate { VisualTree = icon } });
        view.Columns.Add(new GridViewColumn { Header = "Type", Width = 125, DisplayMemberBinding = new Binding { Converter = new ItemTypeConverter() } });
        view.Columns.Add(new GridViewColumn { Header = "Size", Width = 75, DisplayMemberBinding = new Binding(nameof(FilesystemItem.Length)) { Converter = new ItemSizeConverter() } });
        view.Columns.Add(new GridViewColumn { Header = "Modified", Width = 150, DisplayMemberBinding = new Binding(nameof(FilesystemItem.Modified)) { Converter = new ItemDateConverter() } });
        _items.View = view; Grid.SetColumn(_items, 2); grid.Children.Add(_items);
        _items.SelectionMode = SelectionMode.Extended;
        _items.MouseDoubleClick += (_, _) => {
            if (_items.SelectedItem is FilesystemItem item)
            { if (item.Directory) _ = Navigate(item.Path); else if (!folder && !save) Select(); }
        };
        _items.PreviewMouseRightButtonDown += (_, e) =>
        {
            var row = FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject);
            if (row is not null) row.IsSelected = true;
            ShowItemContextMenu(row?.DataContext as FilesystemItem, _items);
            e.Handled = true;
        };
        _tree.PreviewMouseRightButtonDown += (_, e) =>
        {
            var row = FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject);
            if (row?.Tag is string path) row.IsSelected = true;
            ShowTreeContextMenu(row?.Tag as string ?? _currentPath, _tree);
            e.Handled = true;
        };
        _items.SelectionChanged += (_, _) => { if (save && _items.SelectedItem is FilesystemItem { Directory: false } item) _name.Text = item.Name; };
        Closed += (_, _) => _lifetime.Cancel();
        Loaded += (_, _) => _ = Navigate(documentPath is null ? capabilities.Location ?? "" : ParentOf(documentPath, endpoint.FileSystem) ?? capabilities.Location ?? "");
    }

    public static string? ParentOf(string path, RemoteFileSystemKind kind)
    {
        char separator = kind == RemoteFileSystemKind.Windows ? '\\' : '/';
        int index = path.LastIndexOf(separator);
        if (index < 0) return null;
        if (index == 0) return separator.ToString();
        if (kind == RemoteFileSystemKind.Windows && index == 2 && path[1] == ':') return path[..3];
        return path[..index];
    }

    private TreeViewItem Node(string name, string path)
    {
        var node = new TreeViewItem { Header = name, Tag = path };
        node.Items.Add(new TreeViewItem { Header = "Loading…" });
        node.Expanded += async (_, e) => {
            if (!ReferenceEquals(e.OriginalSource, node) || node.Items.Count != 1 || node.Items[0] is not TreeViewItem { Tag: null }) return;
            try
            {
                var result = await List(path, false);
                node.Items.Clear();
                foreach (var item in (result.Items ?? []).Where(i => i.Directory).OrderBy(i => i.Name))
                    node.Items.Add(Node(item.Name, item.Path));
            }
            catch (Exception ex) { if (!_lifetime.IsCancellationRequested) _status.Text = ex.Message; }
        };
        return node;
    }

    private async Task<FilesystemResult> List(string path, bool refresh)
    {
        if (!refresh && _cache.TryGetValue(path, out var cached)) return cached;
        EnsureTarget();
        var result = await _model.RemoteFilesystemAsync(_endpoint, _user, new("list", path), _lifetime.Token, _target);
        if (result.Path is { } canonical) _cache[canonical] = result;
        _cache[path] = result;
        return result;
    }

    private async Task Navigate(string path, int direction = 0, bool refresh = false)
    {
        if (_busy || string.IsNullOrWhiteSpace(path)) return;
        _busy = true; _listingCurrent = false; UpdateButtons(); _status.Text = "Loading…";
        try
        {
            var result = await List(path, refresh);
            if (result.Path is null) throw new IOException("The directory could not be resolved.");
            _currentPath = result.Path; _path.Text = result.Path; _parent = result.Parent;
            _listing = result.Items ?? []; ApplyFilter();
            _listingCurrent = true;
            if (direction != 0) _index += direction;
            else if (_index < 0 || _history[_index] != result.Path)
            { if (_index + 1 < _history.Count) _history.RemoveRange(_index + 1, _history.Count - _index - 1); _history.Add(result.Path); _index++; }
            UpdateCountStatus();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _cache.Remove(path);
            if (IsConfirmedMissing(ex))
            {
                _listing = [];
                _items.ItemsSource = _listing;
                _items.SelectedItems.Clear();
                _status.Text = "This folder no longer exists. Navigate to a verified parent or choose another folder.";
            }
            else _status.Text = ex is InvalidOperationException
                ? "The remote session is unavailable. Reconnect before using these stale rows."
                : "The listing could not be refreshed. Existing rows are stale and file actions are disabled.";
        }
        finally { _busy = false; UpdateButtons(); }
    }

    private static bool IsConfirmedMissing(Exception exception) =>
        exception is FileNotFoundException or DirectoryNotFoundException ||
        exception is IOException && exception.Data["FilesystemErrorKind"] is string kind &&
        kind is "FileNotFoundException" or "DirectoryNotFoundException" or "MissingItem";

    private void EnsureTarget()
    {
        if (!_model.IsRemoteFilesystemTargetCurrent(_target, _endpoint, _user))
            throw new IOException("The original remote connection changed. Reopen the browser before continuing.");
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T result) return result;
            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private void ShowItemContextMenu(FilesystemItem? item, FrameworkElement placement)
    {
        var path = item?.Path ?? _currentPath;
        if (path is null) return;
        var context = CaptureOperation(path);
        var createParent = item is { Directory: true } ? item.Path : _currentPath ?? path;
        var menu = new ContextMenu();
        var selectedItems = _items.SelectedItems.OfType<FilesystemItem>().ToArray();
        if (item is not null)
            AddMenuItem(menu, item.Directory ? "Open folder" : _save ? "Use file name" : "Open", async () =>
            {
                EnsureTarget();
                if (item.Directory) await Navigate(item.Path);
                else if (_save) _name.Text = item.Name;
                else if (!_folder)
                {
                    await _model.OpenWorkspaceFileAsync(context with { Path = item.Path }, _lifetime.Token);
                    Result = item.Path;
                    DialogResult = true;
                }
            });
        AddMenuItem(menu, "New file", () => CreateItemAsync("newFile", createParent, context with { Path = createParent }));
        AddMenuItem(menu, "New folder", () => CreateItemAsync("newFolder", createParent, context with { Path = createParent }));
        if (item is not null)
        {
            AddMenuItem(menu, "Cut", () => SetClipboardAsync(selectedItems.Length > 1 && selectedItems.Contains(item)
                ? selectedItems : [item], true), _listingCurrent);
            AddMenuItem(menu, "Copy", () => SetClipboardAsync(selectedItems.Length > 1 && selectedItems.Contains(item)
                ? selectedItems : [item], false), _listingCurrent);
            AddMenuItem(menu, "Rename", () => RenameItemAsync(item, context with { Path = item.Path }));
            AddMenuItem(menu, "Delete", () => DeleteItemAsync(item, context with { Path = item.Path }));
        }
        AddMenuItem(menu, "Paste", () => PasteAsync(createParent, context with { Path = createParent }), _model.CanPasteWorkspaceItem);
        AddMenuItem(menu, "Copy path", () => { EnsureTarget(); Clipboard.SetText(path); return Task.CompletedTask; });
        AddMenuItem(menu, "Refresh", () => Navigate(_currentPath ?? path, 0, true));
        AddMenuItem(menu, "Properties", () => ShowPropertiesAsync(path, context));
        menu.PlacementTarget = placement;
        foreach (var entry in menu.Items.OfType<MenuItem>())
            if (!string.Equals(entry.Header?.ToString(), "Refresh", StringComparison.Ordinal))
                entry.IsEnabled &= _listingCurrent;
        menu.IsOpen = true;
    }

    private void ShowTreeContextMenu(string? path, FrameworkElement placement)
    {
        if (path is null) return;
        var context = CaptureOperation(path);
        var menu = new ContextMenu();
        AddMenuItem(menu, _folder ? "Select folder" : "Open folder", async () =>
        {
            EnsureTarget();
            await Navigate(path);
            if (_folder && string.Equals(path, _currentPath, StringComparison.Ordinal)) Select();
        });
        AddMenuItem(menu, "New file", () => CreateItemAsync("newFile", path, context));
        AddMenuItem(menu, "New folder", () => CreateItemAsync("newFolder", path, context));
        AddMenuItem(menu, "Cut", () => SetClipboardAsync(context, true));
        AddMenuItem(menu, "Copy", () => SetClipboardAsync(context, false));
        AddMenuItem(menu, "Rename", () => RenameTreeDirectoryAsync(path, context));
        AddMenuItem(menu, "Delete", () => DeleteTreeDirectoryAsync(path, context));
        AddMenuItem(menu, "Paste", () => PasteAsync(path, context), _model.CanPasteWorkspaceItem);
        AddMenuItem(menu, "Copy path", () => { EnsureTarget(); Clipboard.SetText(path); return Task.CompletedTask; });
        AddMenuItem(menu, "Properties", () => ShowPropertiesAsync(path, context));
        AddMenuItem(menu, "Refresh", () => Navigate(path, 0, true));
        menu.PlacementTarget = placement;
        foreach (var entry in menu.Items.OfType<MenuItem>()) entry.IsEnabled &= _listingCurrent;
        menu.IsOpen = true;
    }

    private static void AddMenuItem(ContextMenu menu, string label, Func<Task> action, bool isEnabled = true)
    {
        var entry = new MenuItem { Header = label, IsEnabled = isEnabled };
        entry.Click += async (_, _) =>
        {
            try { await action(); }
            catch (OperationCanceledException) { }
            catch (Exception exception) { MessageBox.Show(exception.Message, label, MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        menu.Items.Add(entry);
    }

    private WorkspaceOperation CaptureOperation(string path) =>
        _model.CaptureRemoteBrowserOperation(_target, _endpoint, _user, _protectedRoots, path);

    private async Task CreateItemAsync(string operation, string? parentPath, WorkspaceOperation context)
    {
        EnsureTarget();
        if (parentPath is null) return;
        var label = operation == "newFile" ? "New file" : "New folder";
        var dialog = new TextInputDialog(this, label, "Enter a name");
        if (dialog.ShowDialog() != true) return;
        EnsureTarget();
        var name = dialog.Result;
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Contains('/') ||
            (_endpoint.FileSystem == RemoteFileSystemKind.Windows && name.Contains('\\')))
            throw new IOException("Enter a valid single name.");
        var createdPath = _model.WorkspaceChildPath(context, parentPath, name);
        var createdContext = context with { Path = createdPath };
        await _model.MutateWorkspaceItemAsync(operation, createdContext, _lifetime.Token);
        if (operation == "newFile") await _model.OpenWorkspaceFileAsync(createdContext, _lifetime.Token);
        InvalidateCache();
        await Navigate(parentPath, 0, true);
    }

    private async Task SetClipboardAsync(WorkspaceOperation context, bool cut)
    {
        EnsureTarget();
        await _model.SetWorkspaceClipboardAsync(context, cut, _lifetime.Token);
    }

    private async Task SetClipboardAsync(IReadOnlyList<FilesystemItem> items, bool cut)
    {
        EnsureTarget();
        var contexts = items.Select(item => CaptureOperation(item.Path)).ToArray();
        await _model.SetWorkspaceClipboardAsync(contexts, cut, _lifetime.Token);
    }

    private async Task PasteAsync(string parentPath, WorkspaceOperation context)
    {
        EnsureTarget();
        await _model.PasteWorkspaceItemAsync(context with { Path = parentPath }, _lifetime.Token);
        InvalidateCache();
        await Navigate(parentPath, 0, true);
    }

    private async Task RenameItemAsync(FilesystemItem item, WorkspaceOperation context) =>
        await RenamePathAsync(item.Path, item.Name, context);

    private async Task RenameTreeDirectoryAsync(string path, WorkspaceOperation context)
    {
        var item = await _model.WorkspacePropertiesAsync(context, _lifetime.Token);
        if (!item.Directory) throw new IOException("The selected tree item is no longer a directory.");
        await RenamePathAsync(path, item.Name, context);
    }

    private async Task RenamePathAsync(string path, string currentName, WorkspaceOperation context)
    {
        EnsureTarget();
        var dialog = new TextInputDialog(this, "Rename", "Enter a new name", currentName);
        if (dialog.ShowDialog() != true || dialog.Result == currentName) return;
        EnsureTarget();
        var parent = ParentOf(path, _endpoint.FileSystem) ?? throw new IOException("The filesystem root cannot be renamed.");
        var destination = _model.WorkspaceChildPath(context, parent, dialog.Result!);
        await _model.MutateWorkspaceItemAsync("move", context with { Path = path, Destination = destination }, _lifetime.Token);
        InvalidateCache();
        await Navigate(_currentPath ?? parent, 0, true);
    }

    private async Task DeleteItemAsync(FilesystemItem item, WorkspaceOperation context) =>
        await DeletePathAsync(item.Path, item.Name, item.Directory, context);

    private async Task DeleteTreeDirectoryAsync(string path, WorkspaceOperation context)
    {
        var item = await _model.WorkspacePropertiesAsync(context, _lifetime.Token);
        if (!item.Directory) throw new IOException("The selected tree item is no longer a directory.");
        await DeletePathAsync(path, item.Name, true, context);
    }

    private async Task DeletePathAsync(string path, string name, bool directory, WorkspaceOperation context)
    {
        EnsureTarget();
        var warning = $"Remote {(directory ? "directory and all contents" : "file")}\n{path}\nThis deletion is permanent.";
        if (MessageBox.Show(this, warning, "Confirm deletion", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        EnsureTarget();
        await _model.MutateWorkspaceItemAsync("delete", context with { Path = path }, _lifetime.Token);
        InvalidateCache();
        await Navigate(_currentPath ?? ParentOf(path, _endpoint.FileSystem) ?? path, 0, true);
    }

    private async Task ShowPropertiesAsync(string path, WorkspaceOperation context)
    {
        EnsureTarget();
        var item = await _model.WorkspacePropertiesAsync(context with { Path = path }, _lifetime.Token);
        EnsureTarget();
        var propertiesContext = context with { Path = path };
        new WorkspacePropertiesDialog(this, item, item.Path, _endpoint.Host,
            token => _model.WorkspacePropertiesAsync(propertiesContext, token),
            (_, expectedIdentity, attributesToSet, attributesToClear, unixModeValue, aclChanges, token) =>
                _model.ApplyWorkspacePropertiesAsync(propertiesContext, expectedIdentity, attributesToSet, attributesToClear, unixModeValue, aclChanges, token))
            .ShowDialog();
    }

    private void InvalidateCache()
    {
        _cache.Clear();
        foreach (TreeViewItem root in _tree.Items) ResetChildren(root);
    }

    private static void ResetChildren(TreeViewItem node)
    {
        foreach (var child in node.Items.OfType<TreeViewItem>()) ResetChildren(child);
        node.Items.Clear();
        node.Items.Add(new TreeViewItem { Header = "Loading…" });
    }

    private void UpdateButtons()
    {
        _back.IsEnabled = !_busy && _index > 0;
        _forward.IsEnabled = !_busy && _index + 1 < _history.Count;
        _up.IsEnabled = !_busy && _parent is not null;
        _refresh.IsEnabled = !_busy;
    }

    private void ApplyFilter()
    {
        var filtered = _listing.Where(i => i.Directory || (!_folder && (_filter.SelectedIndex switch
        {
            0 => i.Name.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase),
            1 => i.Name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase),
            _ => true
        }))).OrderByDescending(i => i.Directory).ThenBy(i => i.Name).ToArray();
        _items.ItemsSource = filtered;
        UpdateCountStatus(filtered.Length);
    }

    private void UpdateCountStatus(int? shown = null)
    {
        var displayed = shown ?? _items.Items.Count;
        _status.Text = displayed == _listing.Length ? $"{displayed} items" : $"{displayed} shown of {_listing.Length} items";
    }

    private void Select()
    {
        if (_busy || string.IsNullOrWhiteSpace(_currentPath)) return;
        if (!_listingCurrent) { _status.Text = "Refresh this folder successfully before selecting a result."; return; }
        if (!_model.IsRemoteFilesystemTargetCurrent(_target, _endpoint, _user))
        { _status.Text = "The original remote connection changed. Reopen the browser before continuing."; return; }
        if (!string.Equals(_path.Text, _currentPath, StringComparison.Ordinal)) { _status.Text = "Press Enter to navigate to the entered path first."; return; }
        if (_save)
        {
            var name = _name.Text;
            if (string.IsNullOrWhiteSpace(name) || name.Contains('/') || (_endpoint.FileSystem == RemoteFileSystemKind.Windows && name.Contains('\\')) || name is "." or "..")
            { _status.Text = "Enter a valid filename."; return; }
            char separator = _endpoint.FileSystem == RemoteFileSystemKind.Windows ? '\\' : '/';
            Result = _path.Text.TrimEnd(separator) + separator + name;
        }
        else if (_items.SelectedItem is FilesystemItem item && item.Directory == _folder) Result = item.Path;
        else if (_folder) Result = _path.Text;
        else return;
        DialogResult = true;
    }

    private sealed class ItemIconConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            var key = value is FilesystemItem { Directory: true } ? "Filesystem.FolderIcon" :
                value is FilesystemItem item && item.Name.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
                    ? "Filesystem.PowerShellIcon" : "Filesystem.FileIcon";
            return System.Windows.Application.Current?.TryFindResource(key) as Geometry ?? Geometry.Empty;
        }
        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
    }
    private sealed class ItemTypeConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => value is FilesystemItem item ? item.Directory ? "Folder" : System.IO.Path.GetExtension(item.Name).ToLowerInvariant() switch { ".ps1" => "PowerShell script", ".txt" => "Text file", _ => "File" } : "";
        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
    }

    private sealed class ItemSizeConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            FilesystemDisplayFormatting.FormatSize(value is long length ? length : null);
        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
    }

    private sealed class ItemDateConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            FilesystemDisplayFormatting.FormatDate(value as string);
        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
    }
}

public static class FilesystemDisplayFormatting
{
    public static string FormatSize(long? length)
    {
        if (length is null) return "Unavailable";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = length.Value;
        var index = 0;
        while (size >= 1024 && index < units.Length - 1) { size /= 1024; index++; }
        return index == 0 ? $"{size:N0} {units[index]}" : $"{size:N1} {units[index]}";
    }

    public static string FormatDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !DateTimeOffset.TryParse(value,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out var utc)) return "Unavailable";
        var local = utc.ToLocalTime();
        return local.ToString("d", System.Globalization.CultureInfo.CurrentCulture) + " " +
            local.ToString("t", System.Globalization.CultureInfo.CurrentCulture) + " " + local.ToString("zzz", System.Globalization.CultureInfo.InvariantCulture);
    }
}

using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using PS7ScriptDesk.Application.Diagnostics;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Shell.Dialogs;

namespace PS7ScriptDesk.Shell.Features.WorkspaceProperties;

public class WorkspacePropertiesWindow : Window
{
    private static readonly string[] AttributeNames = ["ReadOnly", "Hidden", "Archive", "System", "NotContentIndexed"];
    private readonly Func<CancellationToken, Task<FilesystemItem>> _reload;
    private readonly Func<FilesystemItem, string, string[], string[], int?, FilesystemAclChange[], CancellationToken, Task<FilesystemItem>> _apply;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly WorkspacePropertiesDraft _draft;
    private readonly string _path;
    private readonly string? _host;
    private readonly Dictionary<string, CheckBox> _attributeChecks = new(StringComparer.Ordinal);
    private readonly CheckBox[,] _permissionChecks = new CheckBox[3, 3];
    private TextBlock _modeText = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, MinWidth = 200 };
    private readonly Button _applyButton;
    private readonly TabControl _tabs;
    private DataGrid? _aclList;
    private Button? _removeAclButton;
    private bool _busy;
    private bool _suppressPermissionEvents;
    private bool _presentationStale;

    public WorkspacePropertiesWindow(Window owner, FilesystemItem item, string path, string? host,
        Func<CancellationToken, Task<FilesystemItem>> reload,
        Func<FilesystemItem, string, string[], string[], int?, FilesystemAclChange[], CancellationToken, Task<FilesystemItem>> apply)
    {
        Owner = owner;
        Title = "Properties";
        Width = 740;
        Height = Math.Min(610, Math.Max(440, SystemParameters.WorkArea.Height - 80));
        MinWidth = 560;
        MinHeight = 420;
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height);
        ResizeMode = ResizeMode.CanResize;
        SizeToContent = SizeToContent.Manual;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(StyleProperty, "IdeSecondaryWindowStyle");
        _reload = reload;
        _apply = apply;
        _draft = new WorkspacePropertiesDraft(item);
        _path = path;
        _host = host;
        Closing += OnClosing;

        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Content = root;

        _tabs = new TabControl { TabStripPlacement = Dock.Top, Margin = new Thickness(0, 0, 0, 10), Background = Brushes.Transparent };
        PopulateTabs(item);
        Grid.SetRow(_tabs, 0);
        root.Children.Add(_tabs);

        Grid.SetRow(_status, 1);
        _status.Margin = new Thickness(2, 0, 2, 2);
        _status.SetResourceReference(StyleProperty, "IdeDialogFieldHelpStyle");
        root.Children.Add(_status);

        var footer = new Border();
        footer.SetResourceReference(StyleProperty, "IdeDialogFooterStyle");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = CreateButton("OK", "Accept property changes and close the dialog");
        ok.SetResourceReference(StyleProperty, "IdeDialogPrimaryButtonStyle");
        ok.IsDefault = true;
        ok.Click += async (_, _) => await ApplyAsync(closeAfterApply: true);
        buttons.Children.Add(ok);
        var cancel = CreateButton("Cancel", "Discard unapplied property changes");
        cancel.SetResourceReference(StyleProperty, "IdeDialogTertiaryButtonStyle");
        cancel.IsCancel = true;
        cancel.Margin = new Thickness(8, 0, 0, 0);
        cancel.Click += (_, _) => { if (!_busy) DialogResult = false; };
        buttons.Children.Add(cancel);
        _applyButton = CreateButton("Apply", "Apply supported property changes and keep this dialog open");
        _applyButton.SetResourceReference(StyleProperty, "IdeDialogSecondaryButtonStyle");
        _applyButton.Margin = new Thickness(8, 0, 0, 0);
        _applyButton.Click += async (_, _) => await ApplyAsync(closeAfterApply: false);
        buttons.Children.Add(_applyButton);
        footer.Child = buttons;
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        UpdateControls();
    }

    private TabItem CreateGeneralTab(FilesystemItem item, string path, string? host)
    {
        var content = new StackPanel { Margin = new Thickness(14, 12, 14, 14) };
        content.Children.Add(CreatePropertySection("File information", [
            ("Name", item.Name, false),
            ("Type", item.IsSymbolicLink == true ? "Symbolic link" : item.Directory ? "Folder" : "File", false),
            ("Location", host is null ? "Local computer" : "Remote computer — " + host, false),
            ("Size", item.Directory ? "Not applicable (folder size is not scanned)" : FilesystemDisplayFormatting.FormatSize(item.Length), false),
            ("Full path", path, true),
            ("Symbolic link target", LinkValue(item), true)
        ]));
        content.Children.Add(CreatePropertySection("Timestamps", [
            ("Created", DateValue(item.Created), false),
            ("Modified", DateValue(item.Modified), false),
            ("Accessed", DateValue(item.Accessed), false)
        ]));

        var attributesPanel = new StackPanel();
        AddPropertyRow(attributesPanel, "Current values", StateValue(item.Attributes), false);
        var attributeGrid = new UniformGrid { Columns = 2, Margin = new Thickness(0, 4, 0, 0) };
        foreach (var name in AttributeNames)
        {
            var check = new CheckBox
            {
                Content = name,
                Margin = new Thickness(0, 7, 12, 7),
                Padding = new Thickness(0, 1, 0, 1),
                IsEnabled = item.CanEditAttributes == true,
                IsChecked = _draft.Attributes.GetValueOrDefault(name)
            };
            check.Checked += (_, _) => SetAttribute(name, true);
            check.Unchecked += (_, _) => SetAttribute(name, false);
            AutomationProperties.SetName(check, name + " attribute");
            _attributeChecks.Add(name, check);
            attributeGrid.Children.Add(check);
        }
        attributesPanel.Children.Add(attributeGrid);
        var attributeHelp = new TextBlock
        {
            Text = item.CanEditAttributes == true
                ? "Changes are checked against the current native file identity before they are saved."
                : "Native attributes are available for review but cannot be changed for this item.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        };
        attributeHelp.SetResourceReference(StyleProperty, "IdeDialogFieldHelpStyle");
        attributesPanel.Children.Add(attributeHelp);
        content.Children.Add(CreateSection("Native attributes", attributesPanel));

        return Tab("General", content);
    }

    private Border CreatePropertySection(string title, (string Name, string? Value, bool Multiline)[] values)
    {
        var rows = new StackPanel();
        foreach (var (name, value, multiline) in values) AddPropertyRow(rows, name, value, multiline);
        return CreateSection(title, rows);
    }

    private static Border CreateSection(string title, UIElement content)
    {
        var section = new Border { Margin = new Thickness(0, 0, 0, 12), Padding = new Thickness(14, 12, 14, 12) };
        section.SetResourceReference(StyleProperty, "IdeDialogSectionStyle");
        var layout = new StackPanel();
        var header = new Border();
        header.SetResourceReference(StyleProperty, "IdeSectionHeaderBorderStyle");
        var heading = new TextBlock { Text = title };
        heading.SetResourceReference(StyleProperty, "IdeSectionHeaderTextStyle");
        header.Child = heading;
        layout.Children.Add(header);
        layout.Children.Add(content);
        section.Child = layout;
        return section;
    }

    private static void AddPropertyRow(Panel panel, string name, string? value, bool multiline)
    {
        var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(128) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var label = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 4, 12, 4) };
        label.SetResourceReference(StyleProperty, "IdeDialogFieldLabelStyle");
        var display = new TextBox
        {
            Text = value ?? "Unavailable",
            IsReadOnly = true,
            IsTabStop = true,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = multiline,
            MinHeight = 26,
            MaxHeight = multiline ? 78 : 42,
            VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(2, 3, 2, 3),
            Margin = new Thickness(0, 1, 0, 1),
            ToolTip = value ?? "Unavailable"
        };
        AutomationProperties.SetName(display, name);
        Grid.SetColumn(label, 0);
        Grid.SetColumn(display, 1);
        row.Children.Add(label);
        row.Children.Add(display);
        panel.Children.Add(row);
    }

    private TabItem CreatePermissionsTab(FilesystemItem item)
    {
        var panel = new StackPanel { Margin = new Thickness(14, 12, 14, 14) };
        if (item.PermissionsStatus == "Available" && item.UnixModeValue is { } mode)
        {
            var identity = new StackPanel();
            AddPropertyRow(identity, "Owner", FormatPrincipal(item.Owner, item.OwnerId), false);
            AddPropertyRow(identity, "Group", FormatPrincipal(item.Group, item.GroupId), false);
            _modeText.Text = "Octal permissions: " + (item.UnixMode ?? "Unavailable");
            _modeText.Margin = new Thickness(0, 5, 0, 6);
            _modeText.SetResourceReference(StyleProperty, "IdeSectionHeaderTextStyle");
            identity.Children.Add(_modeText);
            var modeHelp = new TextBlock { Text = "Special permission bits are preserved when ordinary permissions change." };
            modeHelp.SetResourceReference(StyleProperty, "IdeDialogFieldHelpStyle");
            identity.Children.Add(modeHelp);
            panel.Children.Add(CreateSection("Ownership and octal mode", identity));

            var matrix = new Grid { Margin = new Thickness(0, 2, 0, 4), MaxWidth = 580 };
            matrix.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
            foreach (var _ in Enumerable.Range(0, 3)) matrix.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            foreach (var _ in Enumerable.Range(0, 4)) matrix.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            AddMatrixText(matrix, "Principal", 0, 0, true);
            AddMatrixText(matrix, "Read", 0, 1, true);
            AddMatrixText(matrix, "Write", 0, 2, true);
            AddMatrixText(matrix, "Execute", 0, 3, true);
            var principals = new[] { "Owner", "Group", "Others" };
            for (var row = 0; row < 3; row++)
            {
                if (row > 0)
                {
                    var separator = new Border { Height = 1, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 0, 0) };
                    separator.SetResourceReference(Border.BackgroundProperty, "Theme.Border.Subtle");
                    Grid.SetRow(separator, row + 1);
                    Grid.SetColumnSpan(separator, 4);
                    matrix.Children.Add(separator);
                }
                AddMatrixText(matrix, principals[row], row + 1, 0, false);
                for (var column = 0; column < 3; column++)
                {
                    var check = new CheckBox { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                        IsEnabled = item.CanEditUnixMode == true, Margin = new Thickness(10, 8, 10, 8) };
                    AutomationProperties.SetName(check, principals[row] + " " + new[] { "read", "write", "execute" }[column] + " permission");
                    var permissionRow = row;
                    var permissionColumn = column;
                    check.Checked += (_, _) => { if (!_suppressPermissionEvents) UpdatePermission(permissionRow, permissionColumn, true); };
                    check.Unchecked += (_, _) => { if (!_suppressPermissionEvents) UpdatePermission(permissionRow, permissionColumn, false); };
                    _permissionChecks[row, column] = check;
                    Grid.SetRow(check, row + 1); Grid.SetColumn(check, column + 1); matrix.Children.Add(check);
                }
            }
            var matrixSection = new StackPanel();
            matrixSection.Children.Add(matrix);
            panel.Children.Add(CreateSection("Owner / Group / Others", matrixSection));
            UpdatePermissionChecks();
        }
        else if (item.SecurityStatus is "Available" or "AccessDenied" or "RetrievalFailed")
        {
            var windowsPanel = new StackPanel();
            var description = new TextBlock { Text = "Unix permission bits do not apply to this Windows item. Native owner and access entries remain available on the Security tab.", TextWrapping = TextWrapping.Wrap };
            description.SetResourceReference(StyleProperty, "IdeDialogDescriptionStyle");
            windowsPanel.Children.Add(description);
            AddPropertyRow(windowsPanel, "Platform", "Windows", false);
            panel.Children.Add(CreateSection("Windows permissions", windowsPanel));
        }
        else
        {
            var unavailable = new TextBlock { Text = "Unix permission information: " + StatusText(item.PermissionsStatus), TextWrapping = TextWrapping.Wrap };
            unavailable.SetResourceReference(StyleProperty, "IdeDialogDescriptionStyle");
            panel.Children.Add(CreateSection("Permissions", unavailable));
        }
        return Tab("Permissions", panel);
    }

    private TabItem CreateSecurityTab(FilesystemItem item)
    {
        var panel = new StackPanel { Margin = new Thickness(14, 12, 14, 14) };
        var securityDetails = new StackPanel();
        var status = new TextBlock { Text = StatusText(item.SecurityStatus), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
        status.SetResourceReference(StyleProperty, "IdeDialogDescriptionStyle");
        securityDetails.Children.Add(status);
        if (item.Owner is not null) AddPropertyRow(securityDetails, "Owner", FormatPrincipal(item.Owner, item.OwnerId), true);
        if (item.Group is not null) AddPropertyRow(securityDetails, "Group", FormatPrincipal(item.Group, item.GroupId), true);
        panel.Children.Add(CreateSection("Native security", securityDetails));
        if (item.Acl is { Length: > 0 } entries)
        {
            var list = new DataGrid
            {
                ItemsSource = entries,
                MinHeight = 170,
                MaxHeight = 300,
                MinRowHeight = 32,
                RowHeight = double.NaN,
                ColumnHeaderHeight = 40,
                SelectionMode = DataGridSelectionMode.Single,
                SelectionUnit = DataGridSelectionUnit.FullRow,
                IsReadOnly = true,
                AutoGenerateColumns = false,
                CanUserAddRows = false,
                CanUserDeleteRows = false,
                CanUserReorderColumns = false,
                CanUserSortColumns = true,
                HeadersVisibility = DataGridHeadersVisibility.Column,
                GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                Margin = new Thickness(0, 2, 0, 0)
            };
            list.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
            list.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
            list.SetResourceReference(StyleProperty, "IdeToolWindowDataGridStyle");
            var headerStyle = new Style(typeof(DataGridColumnHeader), TryFindResource(typeof(DataGridColumnHeader)) as Style);
            headerStyle.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 38d));
            headerStyle.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
            headerStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Left));
            headerStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 6, 8, 6)));
            list.ColumnHeaderStyle = headerStyle;
            var cellStyle = new Style(typeof(TextBlock));
            cellStyle.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
            cellStyle.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
            cellStyle.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(2, 4, 2, 4)));
            var unix = item.IsWindows == false;
            list.Columns.Add(new DataGridTextColumn { Header = "Principal", Binding = new Binding(nameof(FilesystemAclEntry.Identity)), Width = new DataGridLength(2, DataGridLengthUnitType.Star), MinWidth = 130, ElementStyle = cellStyle });
            list.Columns.Add(new DataGridTextColumn { Header = unix ? "ACL entry" : "Access", Binding = new Binding(nameof(FilesystemAclEntry.Type)), Width = new DataGridLength(0.9, DataGridLengthUnitType.Star), MinWidth = 88 });
            list.Columns.Add(new DataGridTextColumn { Header = unix ? "Permissions" : "Rights", Binding = new Binding(unix ? nameof(FilesystemAclEntry.RightsDisplay) : nameof(FilesystemAclEntry.Rights)), Width = new DataGridLength(1.8, DataGridLengthUnitType.Star), MinWidth = 130, ElementStyle = cellStyle });
            list.Columns.Add(new DataGridTextColumn { Header = unix ? "Scope" : "Inheritance", Binding = unix
                ? new Binding(nameof(FilesystemAclEntry.Type)) { Converter = new UnixAclScopeTextConverter() }
                : new Binding(nameof(FilesystemAclEntry.IsInherited)) { Converter = new BooleanTextConverter() },
                Width = new DataGridLength(1.1, DataGridLengthUnitType.Star), MinWidth = unix ? 90 : 100 });
            AutomationProperties.SetName(list, "Native access control entries");
            _aclList = list;
            var aclSection = new StackPanel();
            aclSection.Children.Add(list);
            panel.Children.Add(CreateSection("Access entries", aclSection));
        }
        else
        {
            var empty = new TextBlock
            {
                Text = item.NativeAclKind == "DarwinExtendedAclUnqualified"
                    ? "macOS extended ACL details are unavailable because native ACL reading has not been qualified."
                    : item.SecurityStatus == "Available" ? "No extended ACL entries were reported by this platform." : "Access entries are unavailable.",
                TextWrapping = TextWrapping.Wrap
            };
            empty.SetResourceReference(StyleProperty, "IdeDialogDescriptionStyle");
            panel.Children.Add(CreateSection("Access entries", empty));
        }
        if (item.CanEditAcl == true)
        {
            var editButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
            var add = CreateButton("Add entry", "Add a native access control entry");
            add.SetResourceReference(StyleProperty, "IdeDialogSecondaryButtonStyle");
            add.Click += (_, _) => AddAclEntry(item);
            editButtons.Children.Add(add);
            _removeAclButton = CreateButton("Remove explicit entry", "Remove only the selected explicit access control entry");
            _removeAclButton.SetResourceReference(StyleProperty, "IdeDialogSecondaryButtonStyle");
            _removeAclButton.Margin = new Thickness(8, 0, 0, 0);
            _removeAclButton.IsEnabled = false;
            _removeAclButton.Click += (_, _) => RemoveAclEntry();
            editButtons.Children.Add(_removeAclButton);
            if (_aclList is not null) _aclList.SelectionChanged += (_, _) => UpdateControls();
            panel.Children.Add(editButtons);
        }
        return Tab("Security", panel);
    }

    private void AddAclEntry(FilesystemItem item)
    {
        if (_busy || item.CanEditAcl != true) return;
        var dialog = new AccessRuleDialog(this, item.IsWindows == true, item.Directory);
        if (dialog.ShowDialog() != true || dialog.Change is null) return;
        _draft.AddAclChange(dialog.Change);
        _status.Text = "An access entry change is pending. Apply to save it.";
        UpdateControls();
    }

    private void RemoveAclEntry()
    {
        if (_busy || _aclList?.SelectedItem is not FilesystemAclEntry entry || entry.IsInherited ||
            _draft.Baseline.CanEditAcl != true || entry.Type is "MASK" or "OTHER" or "Default") return;
        try
        {
            _draft.RemoveAclEntry(entry);
            _status.Text = "The selected explicit access entry removal is pending. Apply to save it.";
            UpdateControls();
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private async Task ApplyAsync(bool closeAfterApply)
    {
        if (_busy) return;
        if (!_draft.HasChanges)
        {
            if (closeAfterApply) DialogResult = true;
            return;
        }
        var changes = _draft.CreateChanges();
        _busy = true;
        _status.Text = "Applying changes and verifying native read-back…";
        UpdateControls();
        var closeAfterSuccessfulApply = false;
        try
        {
            FilesystemItem updated;
            try
            {
                var baseline = _draft.Baseline;
                updated = await _apply(baseline, changes.ExpectedIdentity, changes.AttributesToSet,
                    changes.AttributesToClear, changes.UnixModeValue, changes.AclChanges, _lifetime.Token);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                var error = ex.Message;
                try
                {
                    var actual = await _reload(_lifetime.Token);
                    _draft.Accept(actual);
                    PopulateTabs(actual);
                    _presentationStale = false;
                    UpdateControls();
                    _status.Text = IsNativeReadBackFailure(error)
                        ? "Native read-back did not confirm the requested change. A fresh properties read succeeded, so the current native values are shown. Review them before continuing. " + error
                        : "The native property operation did not return a confirmed result. A fresh properties read succeeded, so the current native values are shown. Review them before continuing. " + error;
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
                catch (Exception refreshError)
                {
                    _presentationStale = true;
                    UpdateControls();
                    LogRefreshFailure("OperationOrReadBackUnconfirmed", refreshError);
                    _status.Text = "The native operation and read-back could not be confirmed. Displayed properties are stale, and further edits are disabled. Reopen Properties when the workspace is available. " + error + " Refresh error: " + refreshError.Message;
                }
                return;
            }
            _draft.Accept(updated);
            try
            {
                PopulateTabs(updated);
                _presentationStale = false;
                UpdateControls();
                _status.Text = "Native properties were updated and verified by read-back.";
                closeAfterSuccessfulApply = closeAfterApply;
            }
            catch (Exception refreshError)
            {
                _presentationStale = true;
                UpdateControls();
                LogRefreshFailure("ConfirmedMutationPresentationRefresh", refreshError);
                _status.Text = "The native change was confirmed by read-back, but the Properties view could not refresh. Displayed values may be stale and further edits are disabled. Close and reopen Properties to review the current values. " + refreshError.Message;
            }
        }
        finally
        {
            _busy = false;
            UpdateControls();
        }
        if (closeAfterSuccessfulApply) DialogResult = true;
    }

    private static void LogRefreshFailure(string stage, Exception exception)
    {
        if (!DeveloperDiagnostics.IsEnabled) return;
        try
        {
            DeveloperDiagnostics.LogWarning("WorkspaceProperties",
                "Properties presentation refresh failed after a native operation.",
                new Dictionary<string, object?>
                {
                    ["stage"] = stage,
                    ["exceptionType"] = exception.GetType().Name
                });
        }
        catch { }
    }

    private void SetAttribute(string name, bool value)
    {
        _draft.SetAttribute(name, value);
        UpdateControls();
    }

    private void UpdatePermission(int row, int column, bool enabled)
    {
        var current = _draft.Permissions;
        _draft.Permissions = (row, column) switch
        {
            (0, 0) => current with { OwnerRead = enabled }, (0, 1) => current with { OwnerWrite = enabled }, (0, 2) => current with { OwnerExecute = enabled },
            (1, 0) => current with { GroupRead = enabled }, (1, 1) => current with { GroupWrite = enabled }, (1, 2) => current with { GroupExecute = enabled },
            (2, 0) => current with { OtherRead = enabled }, (2, 1) => current with { OtherWrite = enabled }, _ => current with { OtherExecute = enabled }
        };
        UpdateControls();
    }

    private void UpdateControls()
    {
        if (_draft.Baseline.UnixModeValue is { } mode)
        {
            var octal = _draft.Permissions.ToOctalString(mode);
            _modeText.Text = $"Mode: {octal} (special bits are preserved)";
            UpdatePermissionChecks();
        }
        _applyButton.IsEnabled = !_busy && !_presentationStale && _draft.HasChanges;
        foreach (var check in _attributeChecks.Values)
            check.IsEnabled = !_busy && !_presentationStale && _draft.Baseline.CanEditAttributes == true;
        foreach (var check in _permissionChecks)
            if (check is not null) check.IsEnabled = !_busy && !_presentationStale && _draft.Baseline.CanEditUnixMode == true;
        if (_removeAclButton is not null)
            _removeAclButton.IsEnabled = !_busy && !_presentationStale && _draft.Baseline.CanEditAcl == true &&
                _aclList?.SelectedItem is FilesystemAclEntry { IsInherited: false } selected &&
                selected.Type is not ("MASK" or "OTHER" or "Default") &&
                (_draft.Baseline.IsWindows == true || (selected.Type is "USER" or "GROUP") &&
                    selected.IdentityId is { Length: > 0 } id && id.All(char.IsAsciiDigit));
        _tabs.IsEnabled = !_busy && !_presentationStale;
    }

    private void PopulateTabs(FilesystemItem item)
    {
        var previousIndex = _tabs.SelectedIndex;
        var previousHeader = (_tabs.SelectedItem as TabItem)?.Header;
        var previousTabs = _tabs.Items.Cast<TabItem>().ToArray();
        var previousAttributes = _attributeChecks.ToArray();
        var previousPermissions = (CheckBox[,])_permissionChecks.Clone();
        var previousModeText = _modeText;
        var previousAclList = _aclList;
        var previousRemoveButton = _removeAclButton;

        TabItem[] replacement;
        try
        {
            _attributeChecks.Clear();
            Array.Clear(_permissionChecks);
            _modeText = new TextBlock();
            _aclList = null;
            _removeAclButton = null;
            replacement = [CreateGeneralTab(item, _path, _host), CreatePermissionsTab(item), CreateSecurityTab(item)];
        }
        catch
        {
            RestorePresentationReferences(previousAttributes, previousPermissions, previousModeText, previousAclList, previousRemoveButton);
            throw;
        }

        try
        {
            _tabs.Items.Clear();
            foreach (var tab in replacement) _tabs.Items.Add(tab);
            var selectedIndex = replacement.Select((tab, index) => (tab, index))
                .Where(pair => Equals(pair.tab.Header, previousHeader)).Select(pair => pair.index)
                .DefaultIfEmpty(Math.Clamp(previousIndex, 0, replacement.Length - 1)).First();
            _tabs.SelectedIndex = selectedIndex;
        }
        catch
        {
            _tabs.Items.Clear();
            foreach (var tab in previousTabs) _tabs.Items.Add(tab);
            _tabs.SelectedIndex = Math.Clamp(previousIndex, 0, Math.Max(0, previousTabs.Length - 1));
            RestorePresentationReferences(previousAttributes, previousPermissions, previousModeText, previousAclList, previousRemoveButton);
            throw;
        }
    }

    private void RestorePresentationReferences(KeyValuePair<string, CheckBox>[] attributes, CheckBox[,] permissions,
        TextBlock modeText, DataGrid? aclList, Button? removeButton)
    {
        _attributeChecks.Clear();
        foreach (var (name, check) in attributes) _attributeChecks.Add(name, check);
        Array.Copy(permissions, _permissionChecks, permissions.Length);
        _modeText = modeText;
        _aclList = aclList;
        _removeAclButton = removeButton;
    }

    private static bool IsNativeReadBackFailure(string error) =>
        error.Contains("read-back", StringComparison.OrdinalIgnoreCase) ||
        error.Contains("could not be confirmed", StringComparison.OrdinalIgnoreCase);

    private void UpdatePermissionChecks()
    {
        var p = _draft.Permissions;
        var values = new[,]
        {
            { p.OwnerRead, p.OwnerWrite, p.OwnerExecute },
            { p.GroupRead, p.GroupWrite, p.GroupExecute },
            { p.OtherRead, p.OtherWrite, p.OtherExecute }
        };
        _suppressPermissionEvents = true;
        try
        {
            for (var r = 0; r < 3; r++) for (var c = 0; c < 3; c++)
                if (_permissionChecks[r, c] is { } check) check.IsChecked = values[r, c];
        }
        finally { _suppressPermissionEvents = false; }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_busy) { e.Cancel = true; return; }
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private Button CreateButton(string label, string description)
    {
        var button = new Button { Content = label, MinWidth = 96, MinHeight = 30, Margin = new Thickness(0, 0, 0, 0), ToolTip = description };
        button.SetResourceReference(StyleProperty, "IdeDialogSecondaryButtonStyle");
        AutomationProperties.SetName(button, label);
        return button;
    }

    private static TextBlock AddMatrixText(Grid grid, string text, int row, int column, bool header)
    {
        var block = new TextBlock
        {
            Text = text,
            FontWeight = header ? FontWeights.SemiBold : FontWeights.Normal,
            HorizontalAlignment = header ? HorizontalAlignment.Center : HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 7, 8, 7)
        };
        block.SetResourceReference(StyleProperty, header ? "IdeSectionHeaderTextStyle" : "IdeDialogFieldLabelStyle");
        Grid.SetRow(block, row); Grid.SetColumn(block, column); grid.Children.Add(block);
        return block;
    }

    private static TabItem Tab(string header, UIElement content) => new()
    {
        Header = header,
        Content = new ScrollViewer
        {
            Content = content,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = true,
            Focusable = false
        }
    };

    private static string DateValue(string? value) => FilesystemDisplayFormatting.FormatDate(value) ?? "Unavailable";
    private static string StateValue(string? value) => string.IsNullOrWhiteSpace(value) ? "Unavailable" : value;
    private static string LinkValue(FilesystemItem item) => item.IsSymbolicLink == false ? "Does not apply" : item.LinkTarget ?? "Unavailable";
    private static string FormatPrincipal(string? name, string? id) => name is null ? "Unavailable" : id is null ? name : $"{name} ({id})";
    private static string StatusText(string? status) => status switch
    {
        "Available" => "Available",
        "Unsupported" => "Unsupported by this remote platform or its installed native tools",
        "AccessDenied" => "Access denied",
        "RetrievalFailed" => "Retrieval failed",
        "NotApplicable" => "Does not apply",
        _ => "Unavailable"
    };

    private sealed class BooleanTextConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            value is true ? "Inherited" : "Explicit";
        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            throw new NotSupportedException();
    }

    private sealed class UnixAclScopeTextConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            value as string == "Default" ? "Default ACL" : "Access ACL";
        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            throw new NotSupportedException();
    }
}

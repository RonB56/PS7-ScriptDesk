using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

using PS7ScriptDesk.Application.Interfaces;

namespace PS7ScriptDesk.Shell.Features.WorkspaceProperties;

internal sealed class AccessRuleDialog : Window
{
    private static readonly string[] WindowsRights = ["Read", "Write", "Modify", "FullControl"];
    private static readonly string[] UnixRights = ["---", "r--", "-w-", "--x", "rw-", "r-x", "-wx", "rwx"];
    private readonly bool _windows;
    private readonly bool _directory;
    private readonly TextBox _identity = new() { Margin = new Thickness(0, 0, 0, 8), HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _type = new() { Margin = new Thickness(0, 0, 0, 8), HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _rights = new() { Margin = new Thickness(0, 0, 0, 8), HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly CheckBox _inherit = new() { Content = "Apply to child files and folders", Margin = new Thickness(0, 0, 0, 8) };
    private readonly TextBlock _validation = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 2, 0, 0) };

    public FilesystemAclChange? Change { get; private set; }

    public AccessRuleDialog(Window owner, bool windows, bool directory)
    {
        Owner = owner;
        _windows = windows;
        _directory = directory;
        Title = "Add access entry";
        Width = 440;
        SizeToContent = SizeToContent.Height;
        MinWidth = 380;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(StyleProperty, "IdeSecondaryWindowStyle");

        var root = new Grid { Margin = new Thickness(18) };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(124) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Content = root;
        AddRow(root, "Principal", _identity, 0);
        _identity.Text = "";
        _identity.ToolTip = windows ? "Enter a Windows account name or SID." : "Enter a Linux username or numeric UID, or a group name or numeric GID.";
        AutomationProperties.SetName(_identity, "Principal");
        _identity.TextChanged += (_, _) => ClearValidation();
        AddRow(root, windows ? "Access" : "Principal type", _type, 1);
        _type.ItemsSource = windows ? new[] { "Allow", "Deny" } : new[] { "User", "Group" };
        _type.SelectedIndex = 0;
        AutomationProperties.SetName(_type, windows ? "Access type" : "Principal type");
        _type.SelectionChanged += (_, _) => ClearValidation();
        AddRow(root, "Rights", _rights, 2);
        _rights.ItemsSource = windows ? WindowsRights : UnixRights;
        _rights.SelectedIndex = windows ? 0 : UnixRights.Length - 1;
        AutomationProperties.SetName(_rights, "Rights");
        _rights.SelectionChanged += (_, _) => ClearValidation();
        if (_windows && _directory)
        {
            _inherit.IsChecked = true;
            AddRow(root, "Inheritance", _inherit, 3);
        }
        else if (_windows) _inherit.IsEnabled = false;
        else _inherit.Visibility = Visibility.Collapsed;

        var validationRow = root.RowDefinitions.Count;
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _validation.SetResourceReference(StyleProperty, "IdeDialogFieldHelpStyle");
        _validation.SetResourceReference(ForegroundProperty, "Theme.Status.Warning.Foreground");
        Grid.SetRow(_validation, validationRow);
        Grid.SetColumnSpan(_validation, 2);
        root.Children.Add(_validation);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var add = CreateButton("Add");
        add.IsDefault = true;
        add.Click += (_, _) => Save();
        buttons.Children.Add(add);
        var cancel = CreateButton("Cancel");
        cancel.IsCancel = true;
        cancel.Margin = new Thickness(8, 0, 0, 0);
        cancel.Click += (_, _) => DialogResult = false;
        buttons.Children.Add(cancel);
        var buttonRow = root.RowDefinitions.Count;
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(buttons, buttonRow); Grid.SetColumnSpan(buttons, 2); root.Children.Add(buttons);
        Loaded += (_, _) => _identity.Focus();
    }

    private void Save()
    {
        var principal = _identity.Text.Trim();
        if (principal.Length == 0)
        {
            ShowValidation("Enter a principal before adding this access entry.");
            _identity.Focus();
            return;
        }
        string identity;
        string? identityId;
        string type;
        string rights;
        if (_windows)
        {
            identity = principal;
            identityId = null;
            type = _type.SelectedItem as string ?? "Allow";
            rights = _rights.SelectedItem as string ?? "Read";
        }
        else
        {
            if (principal.Contains(':', StringComparison.Ordinal) || principal.Any(char.IsControl))
            {
                ShowValidation("Enter a valid Linux account name without colons or control characters.");
                _identity.Focus();
                return;
            }
            if (_type.SelectedItem is not string selectedType || selectedType is not ("User" or "Group"))
            {
                ShowValidation("Choose whether this Linux principal is a user or group.");
                _type.Focus();
                return;
            }
            if (_rights.SelectedItem is not string selectedRights || !UnixRights.Contains(selectedRights, StringComparer.Ordinal))
            {
                ShowValidation("Choose a valid native Linux permission set.");
                _rights.Focus();
                return;
            }
            type = selectedType;
            identityId = Regex.IsMatch(principal, "^[0-9]+$") ? principal : null;
            identity = principal;
            rights = selectedRights;
        }
        if (_windows && (_type.SelectedItem is not string windowsType || windowsType is not ("Allow" or "Deny") ||
            _rights.SelectedItem is not string windowsRights || !WindowsRights.Contains(windowsRights, StringComparer.Ordinal)))
        {
            ShowValidation("Choose a supported access type and rights level.");
            _type.Focus();
            return;
        }
        var inheritance = _windows && _directory && _inherit.IsChecked == true ? "ContainerInherit, ObjectInherit" : "None";
        rights = _rights.SelectedItem as string ?? "Read";
        Change = new FilesystemAclChange("Add", identity, type, rights, identityId, inheritance, "None");
        DialogResult = true;
    }

    private void ShowValidation(string message)
    {
        _validation.Text = message;
        _validation.Visibility = Visibility.Visible;
    }

    private void ClearValidation()
    {
        _validation.Text = "";
        _validation.Visibility = Visibility.Collapsed;
    }

    private static void AddRow(Grid grid, string label, UIElement control, int row)
    {
        while (grid.RowDefinitions.Count <= row) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var caption = new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 5, 10, 5), VerticalAlignment = VerticalAlignment.Center };
        caption.SetResourceReference(StyleProperty, "IdeDialogFieldLabelStyle");
        Grid.SetRow(caption, row); Grid.SetColumn(caption, 0);
        Grid.SetRow(control, row); Grid.SetColumn(control, 1);
        grid.Children.Add(caption); grid.Children.Add(control);
    }

    private Button CreateButton(string label)
    {
        var button = new Button { Content = label, MinWidth = 90, MinHeight = 30, Padding = new Thickness(10, 4, 10, 4) };
        button.SetResourceReference(StyleProperty, "IdeDialogSecondaryButtonStyle");
        AutomationProperties.SetName(button, label + " access entry");
        return button;
    }
}

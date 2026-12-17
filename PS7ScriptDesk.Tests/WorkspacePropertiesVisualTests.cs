using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Reflection;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Shell;
using PS7ScriptDesk.Shell.Features.WorkspaceProperties;
using PS7ScriptDesk.Shell.Themes;

namespace PS7ScriptDesk.Tests;

[Collection("WpfUi")]
public sealed class WorkspacePropertiesVisualTests
{
    [Fact]
    public void PropertiesDialogRendersScrollableContentAcrossThemesAndSimulatedDpi()
    {
        WpfTestDispatcher.Run(() =>
        {
            if (System.Windows.Application.Current is null) new App().InitializeComponent();
            var themes = new ThemeService();
            var owner = new Window { ShowInTaskbar = false, Opacity = 0, Width = 1, Height = 1, ShowActivated = false };
            owner.Show();
            var path = @"C:\\long\\workspace\\" + string.Join("\\", Enumerable.Repeat("directory-with-a-long-name", 8)) + "\\report Ω.txt";
            var acl = Enumerable.Range(1, 18).Select(index => new FilesystemAclEntry(
                $"EXAMPLE\\A very long principal name {index:D2}", index % 3 == 0 ? "Deny" : "Allow",
                "ReadData, WriteData, Synchronize", index % 5 == 0, $"S-1-5-21-1000-{index}",
                "ContainerInherit, ObjectInherit", "None")).ToArray();
            var item = new FilesystemItem("report Ω.txt", path, false, 1280,
                "2026-12-16T11:30:00.0000000Z", "2026-12-16T12:45:00.0000000Z", "Archive, ReadOnly",
                "2026-12-16T12:40:00.0000000Z", Owner: "EXAMPLE\\A very long owner principal name",
                OwnerId: "S-1-5-21-1000-1", Group: "EXAMPLE\\A very long group principal name",
                GroupId: "S-1-5-21-1000-2", Acl: acl, IdentityToken: "visual-baseline",
                SecurityStatus: "Available", CanEditAttributes: true, CanEditAcl: true, IsWindows: true);
            var output = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_REMOTE_TASK_DIRECTORY");
            if (!string.IsNullOrWhiteSpace(output))
            {
                output = Path.GetFullPath(output);
                var authorized = TestRepositoryPaths.GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work");
                if (!output.StartsWith(authorized + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Properties screenshots must remain inside the authorized task evidence directory.");
                Directory.CreateDirectory(output);
            }
            try
            {
                foreach (var theme in new[] { "Light", "Dark" })
                {
                    themes.ApplyTheme(theme);
                    foreach (var (scale, dpi) in new[] { (1d, 96), (1.5d, 144), (2d, 192) })
                    {
                        var dialog = CreateDialog(owner, item, path);
                        Render(dialog, 740, 610, scale);
                        Assert.True(dialog.ActualHeight <= SystemParameters.WorkArea.Height || dialog.MaxHeight <= SystemParameters.WorkArea.Height);
                        if (output is not null) Save(dialog.Content, output, $"synthetic-Windows-{theme}-General-{dpi}dpi.png", 740, 610, scale);
                        GetTabs(dialog).SelectedIndex = 2;
                        dialog.UpdateLayout();
                        if (output is not null) Save(dialog.Content, output, $"synthetic-Windows-{theme}-Security-{dpi}dpi.png", 740, 610, scale);
                        dialog.Close();
                    }

                    var reduced = CreateDialog(owner, item, path);
                    Render(reduced, 740, 420, 1d);
                    var tabs = GetTabs(reduced);
                    Assert.Equal(3, tabs.Items.Count);
                    var selectedContent = Assert.IsType<ScrollViewer>(tabs.SelectedContent);
                    Assert.Equal(ScrollBarVisibility.Auto, selectedContent.VerticalScrollBarVisibility);
                    Assert.Equal(ScrollBarVisibility.Disabled, selectedContent.HorizontalScrollBarVisibility);
                    Assert.True(selectedContent.ActualHeight > 0);
                    Assert.True(selectedContent.ExtentHeight > selectedContent.ViewportHeight,
                        "Long metadata must remain reachable through the tab's vertical scrollbar at reduced height.");
                    if (output is not null) Save(reduced.Content, output, $"synthetic-Windows-{theme}-General-Reduced.png", 740, 420, 1d);
                    tabs.SelectedIndex = 1;
                    Assert.IsAssignableFrom<FrameworkElement>(reduced.Content).UpdateLayout();
                    tabs.SelectedIndex = 2;
                    Assert.IsAssignableFrom<FrameworkElement>(reduced.Content).UpdateLayout();
                    if (output is not null) Save(reduced.Content, output, $"synthetic-Windows-{theme}-Security-Reduced.png", 740, 420, 1d);
                    var aclList = Assert.IsType<DataGrid>(typeof(WorkspacePropertiesWindow)
                        .GetField("_aclList", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(reduced));
                    Assert.Equal(18, aclList.Items.Count);
                    Assert.Equal("Principal", aclList.Columns[0].Header);
                    Assert.Equal("Rights", aclList.Columns[2].Header);
                    Assert.True(aclList.Columns[0].ActualWidth >= 130);
                    Assert.True(aclList.Columns[2].ActualWidth >= 130);
                    Assert.Equal(ScrollBarVisibility.Auto, ScrollViewer.GetHorizontalScrollBarVisibility(aclList));
                    Assert.Equal(ScrollBarVisibility.Auto, ScrollViewer.GetVerticalScrollBarVisibility(aclList));
                    Assert.True(aclList.ColumnHeaderHeight >= 38);
                    reduced.Close();

                    var windowsTabs = CreateDialog(owner, item, path);
                    Render(windowsTabs, 740, 610, 1d);
                    var fullTabs = GetTabs(windowsTabs);
                    fullTabs.SelectedIndex = 1;
                    windowsTabs.UpdateLayout();
                    if (output is not null) Save(windowsTabs.Content, output, $"synthetic-Windows-{theme}-Permissions.png", 740, 610, 1d);
                    fullTabs.SelectedIndex = 2;
                    windowsTabs.UpdateLayout();
                    if (output is not null) Save(windowsTabs.Content, output, $"synthetic-Windows-{theme}-Security.png", 740, 610, 1d);
                    windowsTabs.Close();

                    var unixAcl = new[]
                    {
                        new FilesystemAclEntry("user:1001", "USER", "rwx", false, "1001"),
                        new FilesystemAclEntry("group:1002", "GROUP", "r-x", false, "1002")
                    };
                    var unix = item with
                    {
                        IsWindows = false,
                        Owner = "1001",
                        OwnerId = "1001",
                        Group = "1002",
                        GroupId = "1002",
                        PermissionsStatus = "Available",
                        SecurityStatus = "Available",
                        CanEditAttributes = false,
                        CanEditAcl = true,
                        Acl = unixAcl,
                        UnixMode = "4750",
                        UnixModeValue = 0x9e8,
                        CanEditUnixMode = true
                    };
                    var unixDialog = CreateDialog(owner, unix, path);
                    Render(unixDialog, 740, 610, 1d);
                    if (output is not null) Save(unixDialog.Content, output, $"synthetic-Linux-{theme}-General.png", 740, 610, 1d);
                    var unixTabs = GetTabs(unixDialog);
                    unixTabs.SelectedIndex = 1;
                    unixDialog.UpdateLayout();
                    if (output is not null) Save(unixDialog.Content, output, $"synthetic-Linux-{theme}-Permissions.png", 740, 610, 1d);
                    foreach (var (scale, dpi) in new[] { (1d, 96), (1.5d, 144), (2d, 192) })
                    {
                        unixTabs.SelectedIndex = 2;
                        unixDialog.UpdateLayout();
                        if (output is not null) Save(unixDialog.Content, output, $"synthetic-Linux-{theme}-Security-{dpi}dpi.png", 740, 610, scale);
                    }
                    var unixAclList = Assert.IsType<DataGrid>(typeof(WorkspacePropertiesWindow)
                        .GetField("_aclList", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(unixDialog));
                    Assert.Equal("ACL entry", unixAclList.Columns[1].Header);
                    Assert.Equal("Permissions", unixAclList.Columns[2].Header);
                    Assert.Equal("Scope", unixAclList.Columns[3].Header);
                    if (output is not null) Save(unixDialog.Content, output, $"synthetic-Linux-{theme}-Security.png", 740, 610, 1d);
                    unixDialog.Close();

                    var reducedUnixDialog = CreateDialog(owner, unix, path);
                    Render(reducedUnixDialog, 740, 420, 1d);
                    GetTabs(reducedUnixDialog).SelectedIndex = 2;
                    reducedUnixDialog.UpdateLayout();
                    if (output is not null) Save(reducedUnixDialog.Content, output, $"synthetic-Linux-{theme}-Security-Reduced.png", 740, 420, 1d);
                    reducedUnixDialog.Close();

                    foreach (var (windows, os) in new[] { (true, "Windows"), (false, "Linux") })
                    foreach (var (scale, dpi) in new[] { (1d, 96), (1.5d, 144), (2d, 192) })
                    {
                        var addDialog = CreateAccessDialog(owner, windows, width: 440);
                        addDialog.Show();
                        addDialog.UpdateLayout();
                        if (output is not null) Save(addDialog.Content, output, $"synthetic-{os}-{theme}-AddAccess-{dpi}dpi.png", 440, (int)Math.Ceiling(addDialog.ActualHeight), scale);
                        addDialog.Close();
                    }
                    foreach (var (windows, os) in new[] { (true, "Windows"), (false, "Linux") })
                    {
                        var reducedAccessDialog = CreateAccessDialog(owner, windows, width: 380);
                        reducedAccessDialog.Show();
                        reducedAccessDialog.UpdateLayout();
                        if (output is not null) Save(reducedAccessDialog.Content, output, $"synthetic-{os}-{theme}-AddAccess-Reduced.png", 380, (int)Math.Ceiling(reducedAccessDialog.ActualHeight), 1d);
                        reducedAccessDialog.Close();
                    }
                }
            }
            finally
            {
                themes.ApplyTheme("Dark");
                owner.Close();
            }
        });
    }

    [Fact]
    public void PropertiesDialogApplyUsesDraftAndButtonsExposeOkCancelSemantics()
    {
        WpfTestDispatcher.Run(() =>
        {
            var themes = new ThemeService();
            var owner = new Window { ShowInTaskbar = false, Opacity = 0, Width = 1, Height = 1, ShowActivated = false };
            owner.Show();
            owner.Hide();
            var path = @"C:\work\properties-dialog.txt";
            var baseline = new FilesystemItem("properties-dialog.txt", path, false, 8, null, null,
                "Archive", IdentityToken: "dialog-baseline", CanEditAttributes: true, IsWindows: true);
            var applied = new List<(string[] Set, string[] Clear)>();
            FilesystemItem Apply(FilesystemItem item, string expectedIdentity, string[] set, string[] clear, int? unixMode,
                FilesystemAclChange[] aclChanges, CancellationToken cancellationToken)
            {
                applied.Add((set, clear));
                var attributes = new HashSet<string>((item.Attributes ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
                foreach (var name in set) attributes.Add(name);
                foreach (var name in clear) attributes.Remove(name);
                return item with { Attributes = string.Join(", ", attributes.Order(StringComparer.OrdinalIgnoreCase)), IdentityToken = "dialog-updated-" + applied.Count };
            }

            try
            {
                var dialog = new WorkspacePropertiesWindow(owner, baseline, path, null,
                    _ => Task.FromResult(baseline), (item, identity, set, clear, mode, acl, token) =>
                        Task.FromResult(Apply(item, identity, set, clear, mode, acl, token)));
                var footer = Assert.Single(Assert.IsType<Grid>(dialog.Content).Children.OfType<Border>(), border => border.Child is StackPanel);
                var buttons = Assert.IsType<StackPanel>(footer.Child).Children.OfType<Button>().ToArray();
                var apply = Assert.Single(buttons, button => Equals(button.Content, "Apply"));
                var ok = Assert.Single(buttons, button => Equals(button.Content, "OK"));
                var cancel = Assert.Single(buttons, button => Equals(button.Content, "Cancel"));
                Assert.True(ok.IsDefault);
                Assert.True(cancel.IsCancel);
                var attributes = (Dictionary<string, CheckBox>)typeof(WorkspacePropertiesWindow)
                    .GetField("_attributeChecks", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(dialog)!;
                attributes["Hidden"].IsChecked = true;
                Assert.Empty(applied);
                apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Single(applied);
                Assert.Equal(new[] { "Hidden" }, applied[0].Set);
                Assert.Empty(applied[0].Clear);
                Assert.False(apply.IsEnabled);
                attributes["ReadOnly"].IsChecked = true;
                Assert.Single(applied); // Pending edits do not reach the native apply callback until Apply or OK is invoked.
                dialog.Close();
            }
            finally
            {
                themes.ApplyTheme("Dark");
                owner.Close();
            }
        });
    }

    private static WorkspacePropertiesWindow CreateDialog(Window owner, FilesystemItem item, string path) =>
        new(owner, item, path, "remote.example.test", _ => Task.FromResult(item),
            (_, _, _, _, _, _, _) => Task.FromResult(item));

    private static Window CreateAccessDialog(Window owner, bool windows, double width)
    {
        var type = typeof(WorkspacePropertiesWindow).Assembly.GetType("PS7ScriptDesk.Shell.Features.WorkspaceProperties.AccessRuleDialog")
            ?? throw new InvalidOperationException("The production Add access entry dialog type was not found.");
        var dialog = (Window)(Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null, args: [owner, windows, true], culture: null)
            ?? throw new InvalidOperationException("The production Add access entry dialog could not be created."));
        dialog.Width = width;
        var identity = (TextBox)type.GetField("_identity", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
        identity.Text = windows ? "EXAMPLE\\A very long principal name for layout review" : "100100100100100100100100100100";
        return dialog;
    }

    private static void Render(WorkspacePropertiesWindow dialog, double width, double height, double scale)
    {
        dialog.Show();
        dialog.UpdateLayout();
        dialog.Hide();
        dialog.Width = width;
        dialog.Height = height;
        var content = Assert.IsType<Grid>(dialog.Content);
        content.Measure(new Size(width, height));
        content.Arrange(new Rect(0, 0, width, height));
        content.UpdateLayout();
        Assert.InRange(content.ActualWidth, width - 64, width);
        Assert.True(content.ActualHeight > 0);
    }

    private static TabControl GetTabs(WorkspacePropertiesWindow dialog) =>
        Assert.IsType<TabControl>(typeof(WorkspacePropertiesWindow)
            .GetField("_tabs", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(dialog));

    private static void Save(object? visual, string directory, string name, int width, int height, double scale)
    {
        if (visual is not System.Windows.Media.Visual visualContent) return;
        var bitmap = new RenderTargetBitmap((int)(width * scale), (int)(height * scale), 96 * scale, 96 * scale,
            System.Windows.Media.PixelFormats.Pbgra32);
        var background = new System.Windows.Media.DrawingVisual();
        using (var drawing = background.RenderOpen())
            drawing.DrawRectangle((System.Windows.Media.Brush)System.Windows.Application.Current!.FindResource("Theme.App.Background"),
                null, new Rect(0, 0, width, height));
        bitmap.Render(background);
        bitmap.Render(visualContent);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, name));
        encoder.Save(stream);
    }
}

using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Shell.Features.WorkspaceProperties;

namespace PS7ScriptDesk.Tests;

[Collection("WpfUi")]
public sealed class WorkspacePropertiesInteractionTests
{
    [Fact]
    public void PermissionMatrixControlPatternsAndRepeatedApplyKeepDialogUsable()
    {
        Window? owner = null;
        var item = new FilesystemItem("permissions.txt", "C:\\r6\\permissions.txt", false, 1, null, null, null,
            Owner: "1000", OwnerId: "1000", Group: "1000", GroupId: "1000", UnixMode: "644", UnixModeValue: 0x1a4,
            IdentityToken: "r6-mode-0", PermissionsStatus: "Available", SecurityStatus: "Available",
            CanEditUnixMode: true, CanEditAcl: true, Acl: [], IsWindows: false);
        var actual = item;
        var applyCount = 0;
        WorkspacePropertiesWindow? dialog = null;

        WpfTestDispatcher.Run(() =>
        {
            owner = new Window { Title = "R6 interaction fixture owner", Width = 320, Height = 180, Left = 80, Top = 80, ShowInTaskbar = false };
            owner.Show();
            dialog = new WorkspacePropertiesWindow(owner, item, item.Path, "fixture.local",
                _ => Task.FromResult(actual), (_, _, _, _, mode, aclChanges, _) =>
                {
                    applyCount++;
                    var updatedAcl = actual.Acl ?? [];
                    foreach (var change in aclChanges)
                    {
                        if (change.Action == "Add")
                            updatedAcl = updatedAcl.Append(new FilesystemAclEntry(change.Identity, change.Type, change.Rights,
                                false, change.IdentityId, change.InheritanceFlags, change.PropagationFlags)).ToArray();
                    }
                    actual = actual with
                    {
                        UnixModeValue = mode is { } proposed ? (actual.UnixModeValue!.Value & UnixPermissionMode.SpecialMask) | proposed : actual.UnixModeValue,
                        UnixMode = mode is { } value ? Convert.ToString((actual.UnixModeValue!.Value & UnixPermissionMode.SpecialMask) | value, 8) : actual.UnixMode,
                        Acl = updatedAcl,
                        IdentityToken = "r6-mode-" + applyCount
                    };
                    return Task.FromResult(actual);
                });
        });
        OpenModal(dialog!);
        Activate(GetTab(dialog!, "Permissions"));

        var maskByPosition = new[,] { { 0x100, 0x80, 0x40 }, { 0x20, 0x10, 0x8 }, { 0x4, 0x2, 0x1 } };
        for (var row = 0; row < 3; row++)
        for (var column = 0; column < 3; column++)
        {
            var check = GetPermission(dialog!, row, column);
            Assert.False(string.IsNullOrWhiteSpace(ReadOnUi(() => AutomationProperties.GetName(check))));
            var before = GetMode(dialog!);
            Activate(check);
            Assert.Equal(before ^ maskByPosition[row, column], GetMode(dialog!));
            Activate(check);
            Assert.Equal(before, GetMode(dialog!));
        }

        var ownerExecute = GetPermission(dialog!, 0, 2);
        Activate(ownerExecute);
        Assert.Equal(0x1e4, GetMode(dialog!));
        Activate(GetPermission(dialog!, 1, 2));
        Activate(GetPermission(dialog!, 2, 2));
        Assert.Equal(0x1ed, GetMode(dialog!));

        Activate(GetPermission(dialog!, 0, 2));
        Activate(GetPermission(dialog!, 1, 2));
        Activate(GetPermission(dialog!, 2, 2));
        Assert.Equal(0x1a4, GetMode(dialog!));
        Assert.False(ReadOnUi(() => GetApplyButton(dialog!).IsEnabled));

        Activate(GetPermission(dialog!, 2, 2));
        Assert.Equal(0x1a5, GetMode(dialog!)); // 644 -> 645.
        Activate(GetApplyButton(dialog!));
        Assert.Equal(1, ReadOnUi(() => applyCount));
        Assert.Equal(3, ReadOnUi(() => GetTabs(dialog!).Items.Count));
        Assert.Equal(1, ReadOnUi(() => GetTabs(dialog!).SelectedIndex));
        Assert.False(ReadOnUi(() => GetApplyButton(dialog!).IsEnabled));
        CaptureVisibleWindow(dialog!, "interaction-Linux-After-Apply-1.png");

        Activate(GetPermission(dialog!, 1, 2));
        Assert.Equal(0x1ad, GetMode(dialog!));
        Activate(GetApplyButton(dialog!));
        Assert.Equal(2, ReadOnUi(() => applyCount));

        Activate(GetTab(dialog!, "Security"));
        Assert.Equal("Security", ReadOnUi(() => (GetTabs(dialog!).SelectedItem as TabItem)?.Header as string));
        Activate(GetTab(dialog!, "Permissions"));
        Activate(GetPermission(dialog!, 2, 1));
        Activate(GetApplyButton(dialog!));
        Assert.Equal(3, ReadOnUi(() => applyCount));
        Assert.Equal("Permissions", ReadOnUi(() => (GetTabs(dialog!).SelectedItem as TabItem)?.Header as string));
        Assert.False(ReadOnUi(() => GetApplyButton(dialog!).IsEnabled));
        CaptureVisibleWindow(dialog!, "interaction-Linux-After-Apply-3.png");

        Activate(GetPermission(dialog!, 2, 1)); // Leave an unapplied change, then cancel.
        Activate(GetFooterButton(dialog!, "Cancel"));
        Assert.Equal(3, ReadOnUi(() => applyCount));
        Assert.Equal(0x1af, actual.UnixModeValue);
        CloseOwner(owner!);
    }

    [Fact]
    public void ApplyDistinguishesOperationAndReadBackFailuresAndRetainsContentWhenReloadFails()
    {
        Window? owner = null;
        var item = new FilesystemItem("failure.txt", "C:\\r6\\failure.txt", false, 1, null, null, null,
            Owner: "1000", OwnerId: "1000", Group: "1000", GroupId: "1000", UnixMode: "644", UnixModeValue: 0x1a4,
            IdentityToken: "r6-failure-0", PermissionsStatus: "Available", SecurityStatus: "Available",
            CanEditUnixMode: true, CanEditAcl: true, Acl: [], IsWindows: false);
        var failureMessage = "fixture native operation failure";
        var reloadFails = false;
        WorkspacePropertiesWindow? dialog = null;
        WpfTestDispatcher.Run(() =>
        {
            owner = new Window { Title = "R6 failure fixture owner", Width = 320, Height = 180, Left = 80, Top = 80, ShowInTaskbar = false };
            owner.Show();
            dialog = new WorkspacePropertiesWindow(owner, item, item.Path, "fixture.local",
                _ => reloadFails
                    ? Task.FromException<FilesystemItem>(new IOException("fixture refresh failure"))
                    : Task.FromResult(item),
                (_, _, _, _, _, _, _) => Task.FromException<FilesystemItem>(new IOException(failureMessage)));
        });
        OpenModal(dialog!);
        Activate(GetTab(dialog!, "Permissions"));

        Activate(GetPermission(dialog!, 2, 2));
        Activate(GetApplyButton(dialog!));
        WaitForStatus(dialog!, "native property operation did not return a confirmed result");
        Assert.Equal(3, ReadOnUi(() => GetTabs(dialog!).Items.Count));
        Assert.False(ReadOnUi(() => GetApplyButton(dialog!).IsEnabled));
        Assert.Equal(0x1a4, ReadOnUi(() => GetMode(dialog!)));

        failureMessage = "Native read-back could not be confirmed: fixture mismatch";
        Activate(GetPermission(dialog!, 2, 1));
        Activate(GetApplyButton(dialog!));
        WaitForStatus(dialog!, "Native read-back did not confirm");
        Assert.Equal(3, ReadOnUi(() => GetTabs(dialog!).Items.Count));
        Assert.False(ReadOnUi(() => GetApplyButton(dialog!).IsEnabled));

        reloadFails = true;
        failureMessage = "fixture native operation failure";
        Activate(GetPermission(dialog!, 0, 2));
        Activate(GetApplyButton(dialog!));
        WaitForStatus(dialog!, "Displayed properties are stale");
        Assert.Equal(3, ReadOnUi(() => GetTabs(dialog!).Items.Count));
        Assert.False(ReadOnUi(() => GetTabs(dialog!).IsEnabled));
        Assert.False(ReadOnUi(() => GetApplyButton(dialog!).IsEnabled));
        CloseOwner(owner!);
    }

    [Fact]
    public void AddAccessEntryControlPatternsShowValidationBeforeStaging()
    {
        Window? owner = null;
        var item = new FilesystemItem("acl.txt", "C:\\r6\\acl.txt", false, 1, null, null, null,
            UnixMode: "644", UnixModeValue: 0x1a4, IdentityToken: "r6-acl-0", PermissionsStatus: "Available",
            SecurityStatus: "Available", CanEditUnixMode: true, CanEditAcl: true, Acl: [], IsWindows: false);
        var applyCount = 0;
        WorkspacePropertiesWindow? dialog = null;
        WpfTestDispatcher.Run(() =>
        {
            owner = new Window { Title = "R6 ACL fixture owner", Width = 320, Height = 180, Left = 80, Top = 80, ShowInTaskbar = false };
            owner.Show();
            dialog = new WorkspacePropertiesWindow(owner, item, item.Path, "fixture.local",
                _ => Task.FromResult(item), (_, _, _, _, _, _, _) => { applyCount++; return Task.FromResult(item); });
        });
        OpenModal(dialog!);
        Activate(GetTab(dialog!, "Security"));
        Activate(GetSecurityButton(dialog!, "Add entry"));
        var addDialog = WaitForAccessDialog();
        SetValue(FindControl<TextBox>(addDialog, control => AutomationProperties.GetName(control) == "Principal"), "nobody:invalid");
        Activate(GetFooterButton(addDialog, "Add"));
        Assert.True(ReadOnUi(() => addDialog.IsVisible));
        Assert.Contains("without colons", ReadOnUi(() => FindValidation(addDialog).Text), StringComparison.OrdinalIgnoreCase);
        CaptureVisibleWindow(addDialog, "interaction-Linux-Add-Access-Validation.png");
        Assert.False(ReadOnUi(() => GetApplyButton(dialog!).IsEnabled));

        SetValue(FindControl<TextBox>(addDialog, control => AutomationProperties.GetName(control) == "Principal"), "65534");
        var rights = FindControl<ComboBox>(addDialog, control => AutomationProperties.GetName(control) == "Rights");
        SelectRightsForFixture(rights, "r--");
        Activate(GetFooterButton(addDialog, "Add"));
        Assert.False(ReadOnUi(() => addDialog.IsVisible));
        Assert.True(ReadOnUi(() => GetApplyButton(dialog!).IsEnabled));
        var changes = ReadOnUi(() => ((WorkspacePropertiesDraft)typeof(WorkspacePropertiesWindow)
            .GetField("_draft", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(dialog!)!).AclChanges.ToArray());
        Assert.Single(changes);
        Assert.Equal("65534", changes[0].Identity);
        Assert.Equal("65534", changes[0].IdentityId);
        Assert.Equal("User", changes[0].Type);
        Assert.Equal("r--", changes[0].Rights);
        Assert.Equal(0, applyCount); // Staging an entry does not mutate the native item.

        Activate(GetFooterButton(dialog!, "Cancel"));
        Assert.Equal(0, ReadOnUi(() => applyCount));
        CloseOwner(owner!);
    }

    [Fact]
    public void OkAppliesPendingAccessEntryAndClosesWhileNoChangeOkOnlyCloses()
    {
        Window? owner = null;
        var item = new FilesystemItem("ok-acl.txt", "C:\\r6\\ok-acl.txt", false, 1, null, null, null,
            UnixMode: "644", UnixModeValue: 0x1a4, IdentityToken: "r6-ok-acl-0", PermissionsStatus: "Available",
            SecurityStatus: "Available", CanEditUnixMode: true, CanEditAcl: true, Acl: [], IsWindows: false);
        var actual = item;
        var appliedChanges = new List<FilesystemAclChange[]>();
        WorkspacePropertiesWindow CreateDialog() => new(owner!, item, item.Path, "fixture.local",
            _ => Task.FromResult(actual), (_, _, _, _, mode, changes, _) =>
            {
                appliedChanges.Add(changes);
                var updatedAcl = (actual.Acl ?? []).Concat(changes.Select(change => new FilesystemAclEntry(
                    change.Identity, change.Type, change.Rights, false, change.IdentityId,
                    change.InheritanceFlags, change.PropagationFlags))).ToArray();
                actual = actual with
                {
                    UnixModeValue = mode is { } value ? (actual.UnixModeValue!.Value & UnixPermissionMode.SpecialMask) | value : actual.UnixModeValue,
                    Acl = updatedAcl,
                    IdentityToken = "r6-ok-acl-" + appliedChanges.Count
                };
                return Task.FromResult(actual);
            });

        WpfTestDispatcher.Run(() =>
        {
            owner = new Window { Title = "R6 OK ACL fixture owner", Width = 320, Height = 180, Left = 80, Top = 80, ShowInTaskbar = false };
            owner.Show();
        });
        WorkspacePropertiesWindow? dialog = null;
        WpfTestDispatcher.Run(() => dialog = CreateDialog());
        OpenModal(dialog!);
        Activate(GetTab(dialog!, "Security"));
        Activate(GetSecurityButton(dialog!, "Add entry"));
        var addDialog = WaitForAccessDialog();
        SetValue(FindControl<TextBox>(addDialog, control => AutomationProperties.GetName(control) == "Principal"), "1001");
        SelectRightsForFixture(FindControl<ComboBox>(addDialog, control => AutomationProperties.GetName(control) == "Rights"), "r--");
        Activate(GetFooterButton(addDialog, "Add"));
        Assert.Empty(appliedChanges);
        Assert.True(ReadOnUi(() => GetApplyButton(dialog!).IsEnabled));
        Activate(GetTab(dialog!, "Permissions"));
        Activate(GetPermission(dialog!, 2, 2));
        Activate(GetFooterButton(dialog!, "OK"));
        WaitForStatus(dialog!, "Native properties were updated and verified by read-back");
        WaitForWindowClose(dialog!);
        var change = Assert.Single(Assert.Single(appliedChanges));
        Assert.Equal("1001", change.IdentityId);
        Assert.Equal("User", change.Type);
        Assert.Equal("r--", change.Rights);
        Assert.Equal(0x1a5, actual.UnixModeValue);
        Assert.Contains(actual.Acl!, entry => entry.IdentityId == "1001");

        WorkspacePropertiesWindow? noChangeDialog = null;
        WpfTestDispatcher.Run(() => noChangeDialog = CreateDialog());
        OpenModal(noChangeDialog!);
        Activate(GetFooterButton(noChangeDialog!, "OK"));
        WaitForWindowClose(noChangeDialog!);
        Assert.Single(appliedChanges);
        CloseOwner(owner!);
    }

    private static void OpenModal(Window dialog)
    {
        using var started = new ManualResetEventSlim();
        Exception? failure = null;
        WpfTestDispatcher.Dispatcher.BeginInvoke(new Action(() =>
        {
            started.Set();
            try { dialog.ShowDialog(); }
            catch (Exception exception) { failure = exception; }
        }));
        if (!started.Wait(TimeSpan.FromSeconds(3))) throw new TimeoutException("The WPF dispatcher did not start the modal Properties dialog.");
        Thread.Sleep(250);
        if (failure is not null) throw new InvalidOperationException("The WPF Properties dialog failed while opening.", failure);
        Assert.True(ReadOnUi(() => dialog.IsVisible), "The WPF Properties dialog did not become visible.");
        WpfTestDispatcher.Dispatcher.Invoke(() => dialog.Activate());
    }

    private static void CloseOwner(Window owner) => WpfTestDispatcher.Run(() => owner.Close());

    private static void WaitForStatus(WorkspacePropertiesWindow dialog, string expected)
    {
        for (var attempt = 0; attempt < 60; attempt++)
        {
            var status = ReadStatus(dialog);
            if (status.Contains(expected, StringComparison.OrdinalIgnoreCase)) return;
            Thread.Sleep(50);
        }
        throw new TimeoutException("Properties status did not reach the expected lifecycle result '" + expected + "'. Actual status: " + ReadStatus(dialog));
    }

    private static string ReadStatus(WorkspacePropertiesWindow dialog) => ReadOnUi(() => ((TextBlock)typeof(WorkspacePropertiesWindow)
        .GetField("_status", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
        .GetValue(dialog)!).Text);

    private static void WaitForWindowClose(Window window)
    {
        for (var attempt = 0; attempt < 60; attempt++)
        {
            if (!ReadOnUi(() => window.IsVisible)) return;
            Thread.Sleep(50);
        }
        throw new TimeoutException("The Properties dialog did not close after OK was invoked. Current status: " + ReadStatus((WorkspacePropertiesWindow)window));
    }

    private static void CaptureVisibleWindow(Window window, string name)
    {
        var directory = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_REMOTE_TASK_DIRECTORY");
        if (string.IsNullOrWhiteSpace(directory)) return;
        var authorized = TestRepositoryPaths.GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work");
        directory = Path.GetFullPath(directory);
        if (!directory.StartsWith(authorized + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Properties interaction screenshots must remain inside the authorized task evidence directory.");
        WpfTestDispatcher.Dispatcher.Invoke(() =>
        {
            window.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight),
                96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(window);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(directory, name));
            encoder.Save(stream);
        });
    }

    private static CheckBox GetPermission(WorkspacePropertiesWindow dialog, int row, int column) =>
        ReadOnUi(() => ((CheckBox[,])typeof(WorkspacePropertiesWindow)
            .GetField("_permissionChecks", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(dialog)!)[row, column]);

    private static Button GetApplyButton(WorkspacePropertiesWindow dialog) =>
        ReadOnUi(() => (Button)typeof(WorkspacePropertiesWindow)
            .GetField("_applyButton", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(dialog)!);

    private static TabControl GetTabs(WorkspacePropertiesWindow dialog) =>
        (TabControl)typeof(WorkspacePropertiesWindow)
            .GetField("_tabs", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(dialog)!;

    private static TabItem GetTab(Window window, string header) => ReadOnUi(() => Descendants(window)
        .OfType<TabItem>().Single(tab => Equals(tab.Header, header)));

    private static Button GetSecurityButton(WorkspacePropertiesWindow dialog, string label) =>
        ReadOnUi(() => Descendants(dialog).OfType<Button>().Single(button => Equals(button.Content, label)));

    private static Button GetFooterButton(Window window, string label) =>
        ReadOnUi(() => Descendants(window).OfType<Button>().Single(button => Equals(button.Content, label)));

    private static T FindControl<T>(Window window, Func<T, bool> predicate) where T : Control =>
        ReadOnUi(() => Descendants(window).OfType<T>().Single(predicate));

    private static TextBlock FindValidation(Window window) => ReadOnUi(() => Descendants(window).OfType<TextBlock>()
        .Single(block => block.Visibility == Visibility.Visible && block.Text.Contains("without colons", StringComparison.OrdinalIgnoreCase)));

    private static Window WaitForAccessDialog()
    {
        for (var attempt = 0; attempt < 60; attempt++)
        {
            var window = ReadOnUi(() => System.Windows.Application.Current!.Windows.OfType<Window>()
                .FirstOrDefault(candidate => candidate.Title == "Add access entry" && candidate.IsVisible));
            if (window is not null) return window;
            Thread.Sleep(50);
        }
        throw new TimeoutException("The Add access entry dialog did not open after the Add entry button was activated.");
    }

    private static int GetMode(WorkspacePropertiesWindow dialog) => ReadOnUi(() =>
        Convert.ToInt32(((TextBlock)typeof(WorkspacePropertiesWindow)
            .GetField("_modeText", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(dialog)!).Text.Split(' ')[1], 8));

    private static T ReadOnUi<T>(Func<T> action)
    {
        T? result = default;
        WpfTestDispatcher.Dispatcher.Invoke(() => result = action());
        return result!;
    }

    private static void Activate(FrameworkElement element)
    {
        var window = ReadOnUi(() => Window.GetWindow(element));
        if (window is not null) FocusWindow(window);
        ActivateWithAutomation(element, window ?? throw new InvalidOperationException("The WPF control has no owner window."));
        RecordActivation("UIAutomation");
        Thread.Sleep(100);
    }

    private static void ActivateWithAutomation(FrameworkElement element, Window window)
    {
        var handle = WpfTestDispatcher.Dispatcher.Invoke(() => new WindowInteropHelper(window).Handle);
        var root = AutomationElement.FromHandle(handle);
        var name = ReadOnUi(() => AutomationProperties.GetName(element));
        if (string.IsNullOrWhiteSpace(name))
            name = ReadOnUi(() => element switch { Button button => button.Content?.ToString(), TabItem tab => tab.Header?.ToString(), _ => null });
        var controlType = element switch
        {
            Button => ControlType.Button,
            CheckBox => ControlType.CheckBox,
            TabItem => ControlType.TabItem,
            TextBox => ControlType.Edit,
            ComboBox => ControlType.ComboBox,
            _ => ControlType.Custom
        };
        var automation = string.IsNullOrWhiteSpace(name) ? null : root.FindFirst(TreeScope.Descendants,
            new AndCondition(new PropertyCondition(AutomationElement.NameProperty, name),
                new PropertyCondition(AutomationElement.ControlTypeProperty, controlType)));
        if (automation is null) throw new InvalidOperationException("UI Automation could not locate the named visible WPF control: " + name);

        if (element is CheckBox)
            ((TogglePattern)automation.GetCurrentPattern(TogglePattern.Pattern)).Toggle();
        else if (element is Button)
        {
            if (automation.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke)) ((InvokePattern)invoke).Invoke();
            else throw new InvalidOperationException("The named WPF button does not expose InvokePattern: " + name);
        }
        else if (element is TabItem)
            ((SelectionItemPattern)automation.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        else
            automation.SetFocus();
    }

    private static void SetValue(FrameworkElement element, string value)
    {
        var window = ReadOnUi(() => Window.GetWindow(element))!;
        var handle = WpfTestDispatcher.Dispatcher.Invoke(() => new WindowInteropHelper(window).Handle);
        var name = ReadOnUi(() => AutomationProperties.GetName(element));
        var automation = AutomationElement.FromHandle(handle).FindFirst(TreeScope.Descendants,
            new AndCondition(new PropertyCondition(AutomationElement.NameProperty, name),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit)));
        if (automation is null) throw new InvalidOperationException("UI Automation could not locate the text field: " + name);
        ((ValuePattern)automation.GetCurrentPattern(ValuePattern.Pattern)).SetValue(value);
    }

    private static void SelectRightsForFixture(ComboBox combo, string choice) =>
        WpfTestDispatcher.Dispatcher.Invoke(() => combo.SelectedItem = choice);

    private static void RecordActivation(string mode) => Console.WriteLine("R6 visible WPF control activation: " + mode);

    private static void FocusWindow(Window window)
    {
        WpfTestDispatcher.Dispatcher.Invoke(() => window.Activate());
        var handle = WpfTestDispatcher.Dispatcher.Invoke(() => new WindowInteropHelper(window).Handle);
        _ = SetForegroundWindow(handle);
        Thread.Sleep(50);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var seen = new HashSet<DependencyObject>();
        var pending = new Stack<DependencyObject>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!seen.Add(current)) continue;
            yield return current;
            foreach (var child in LogicalTreeHelper.GetChildren(current).OfType<DependencyObject>()) pending.Push(child);
            if (current is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D)
                for (var index = 0; index < System.Windows.Media.VisualTreeHelper.GetChildrenCount(current); index++)
                    pending.Push(System.Windows.Media.VisualTreeHelper.GetChild(current, index));
        }
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

}

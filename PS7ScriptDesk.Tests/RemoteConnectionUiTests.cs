using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.Infrastructure.Services;
using PS7ScriptDesk.Shell;
using PS7ScriptDesk.Shell.Themes;
using PS7ScriptDesk.UI.ViewModels;

namespace PS7ScriptDesk.Tests;

[Collection("WpfUi")]
public sealed class RemoteConnectionUiTests
{
    [Theory]
    [InlineData("transport")]
    [InlineData("port")]
    [InlineData("endpoint")]
    [InlineData("method")]
    public void ManuallyVerifiedWinRmChangesPersistHistoryAndAuthentication(string change)
    {
        WpfTestDispatcher.Run(() =>
        {
            var root = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_REMOTE_TASK_DIRECTORY")
                ?? throw new InvalidOperationException("Task evidence directory is required.");
            var directory = Path.Combine(root, "manual-winrm-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "settings.json");
            ApplicationSettingsService Service()
            {
                var service = new ApplicationSettingsService();
                typeof(ApplicationSettingsService).GetField("_settingsFilePath",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(service, path);
                return service;
            }
            var settingsService = Service();
            var settings = settingsService.LoadSettings();
            var original = new RemoteComputer { Nickname = "Server", Address = "server.example",
                NormalizedAddress = "server.example", Method = change == "method" ? RemoteConnectionMethod.Ssh : RemoteConnectionMethod.WinRm,
                Username = "user", Port = change == "method" ? 22 : 5985, LastConnectedUtc = DateTimeOffset.UnixEpoch };
            settings.RemoteComputers.Add(original);
            settingsService.SaveSettings(settings);
            var console = new RecordingLiveConsoleService();
            console.PrimeSession(1);
            var terminal = new PS7ScriptDesk.Application.Services.InteractiveTerminalCoordinator();
            terminal.SetState(InteractiveTerminalState.InteractiveIdleAtPrompt, "Ready");
            using var vm = new MainWindowViewModel(new FakeWorkspaceService(), new FakeRuntimeService(),
                new FileDocumentService(), new FakeWorkspaceFolderService(), new FakeUserPromptService(),
                console, new FakeExeExportService(), initialSettings: settings, interactiveTerminalCoordinator: terminal);
            vm.RemoteComputersChanged += () =>
            {
                settings.RemoteComputers = vm.RemoteComputers.ToList();
                settingsService.SaveSettings(settings);
            };
            console.SetExecutionTarget(new PsesExecutionTargetInfo(Guid.NewGuid(), 2, true, "server.example",
                ConnectionMethod: RemoteConnectionMethod.WinRm, ConnectionHost: "server.example",
                ConnectionPort: change == "port" ? 12345 : 5985, UseSsl: change == "transport",
                ConfigurationName: change == "endpoint" ? "PowerShell.7" : "Microsoft.PowerShell",
                WinRmAuthentication: "Kerberos", HasExplicitCredential: true));
            FlushBindings();
            var restored = Assert.Single(Service().LoadSettings().RemoteComputers);
            Assert.Equal(original.Id, restored.Id);
            Assert.True(restored.LastConnectedUtc > original.LastConnectedUtc);
            Assert.Equal("Kerberos", restored.WinRmAuthentication);
            Assert.True(restored.UseExplicitCredential);
            Assert.Contains("-Authentication Kerberos", PS7ScriptDesk.Application.Services.RemoteComputerPolicy.ConnectCommand(restored));
        });
    }

    [Fact]
    public Task DisconnectAvailabilityReturnsAfterRemoteFilesystemBusyTransition() => WpfTestDispatcher.RunAsync(async () =>
    {
        if (System.Windows.Application.Current is null)
        {
            var app = new App();
            app.InitializeComponent();
        }

        var settings = new ApplicationSettings();
        var console = new RecordingLiveConsoleService();
        console.PrimeSession(1);
        var terminal = new PS7ScriptDesk.Application.Services.InteractiveTerminalCoordinator();
        terminal.SetState(InteractiveTerminalState.InteractiveIdleAtPrompt, "Ready");
        using var vm = new MainWindowViewModel(new FakeWorkspaceService(), new FakeRuntimeService(),
            new FileDocumentService(), new FakeWorkspaceFolderService(), new FakeUserPromptService(),
            console, new FakeExeExportService(), initialSettings: settings, interactiveTerminalCoordinator: terminal);
        var main = new MainWindow(new MemorySettings(settings), settings);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        main.AttachViewModel(vm);
        main.Show();
        try
        {
            var target = new PsesExecutionTargetInfo(Guid.NewGuid(), 2, true, "REMOTE01",
                ConnectionMethod: RemoteConnectionMethod.Ssh, ConnectionHost: "remote.example",
                ConnectionPort: 22, SshHost: "remote.example", SshUserName: "test-user", SshPort: 22,
                RemotePowerShellVersion: "7.7.1");
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            console.FilesystemHandler = async (_, request, token) =>
            {
                if (request.Operation == "capabilities")
                    return new FilesystemResult("test-user", false, "/home/test-user", ["/"], null, null, null, null, null, null);
                if (request.Operation != "list") throw new NotSupportedException(request.Operation);
                console.SetFilesystemCommandInProgress(true);
                vm.RefreshCommandStates(); // Models an unrelated UI refresh sampling the real busy interval.
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                console.SetFilesystemCommandInProgress(false);
                return new FilesystemResult("test-user", false, "/home/test-user", null,
                    "/home/test-user", "/home", [], null, null, null);
            };
            console.SetExecutionTarget(target);
            FlushBindings();
            var button = Assert.IsType<Button>(main.FindName("RemoteConnectionButton"));
            main.UpdateLayout();
            Assert.True(vm.IsVerifiedRemoteConnection);
            Assert.True(button.IsEnabled);

            var context = await vm.GetRemoteFilesystemAsync(CancellationToken.None);
            var workspaceLoad = vm.SetRemoteWorkspaceAsync(context.Endpoint, context.Capabilities.User,
                "/home/test-user", CancellationToken.None);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            FlushBindings();
            Assert.False(button.IsEnabled);

            release.TrySetResult();
            await workspaceLoad;
            FlushBindings();
            Assert.True(vm.IsVerifiedRemoteConnection);
            Assert.True(console.IsSessionRunning);
            Assert.True(console.IsInputWritable);
            Assert.False(console.IsCommandInProgress);
            Assert.Equal(InteractiveTerminalState.InteractiveIdleAtPrompt, terminal.State);
            Assert.True(button.IsEnabled,
                "The actual WPF Disconnect button should re-enable after the authoritative filesystem operation releases its busy state.");

            terminal.SetState(InteractiveTerminalState.InteractiveCommandRunning, "Busy guard regression");
            FlushBindings();
            Assert.False(button.IsEnabled, "Disconnect must remain unavailable while the terminal coordinator reports a running command.");
            terminal.SetState(InteractiveTerminalState.InteractiveIdleAtPrompt, "Ready");
            FlushBindings();
            Assert.True(button.IsEnabled);

            Assert.True(button.IsEnabled, "The real WPF Disconnect control must be enabled after the verified idle transition.");
        }
        finally
        {
            release.TrySetResult();
            main.Close();
        }
    });

    [Fact]
    public void ProductionDialogsAndToolbarUseThemesAndScale()
    {
        WpfTestDispatcher.Run(() =>
        {
            if (System.Windows.Application.Current is null)
            {
                var app = new App();
                app.InitializeComponent();
            }
            var themes = new ThemeService();
            var settings = new ApplicationSettings
            {
                RemoteComputers = new()
                {
                    new() { Nickname = "Development", Address = "dev.example", NormalizedAddress = "dev.example", Username = "admin", LastConnectedUtc = DateTimeOffset.UnixEpoch },
                    new() { Nickname = "Lab", Address = "192.0.2.10", NormalizedAddress = "192.0.2.10", Username = "user", Port = 2222, LastConnectedUtc = DateTimeOffset.UnixEpoch.AddHours(1) }
                }
            };
            var console = new RecordingLiveConsoleService();
            console.PrimeSession(1);
            var terminal = new PS7ScriptDesk.Application.Services.InteractiveTerminalCoordinator();
            terminal.SetState(InteractiveTerminalState.InteractiveIdleAtPrompt, "Ready");
            using var vm = new MainWindowViewModel(new FakeWorkspaceService(), new FakeRuntimeService(),
                new FileDocumentService(), new FakeWorkspaceFolderService(), new FakeUserPromptService(),
                console, new FakeExeExportService(), initialSettings: settings, interactiveTerminalCoordinator: terminal,
                startupRuntimeInfo: new PowerShellRuntimeInfo("PowerShell", "Core", "7.7.1", new Version(7, 7, 1),
                    "x64", "pwsh.exe", "test", true, false, true, true));
            var main = new MainWindow(new MemorySettings(settings), settings);
            main.AttachViewModel(vm);
            try
            {
                foreach (var theme in new[] { "Dark", "Light" })
                {
                    themes.ApplyTheme(theme);
                    Capture((FrameworkElement)main.Content, 1900, 800, theme + "-local-main", 1);
                    FlushBindings();
                    var recentButton = Assert.IsType<Button>(main.FindName("RemoteRecentButton"));
                    var recentMenu = Assert.IsType<MenuItem>(main.FindName("RemoteRecentMenuItem"));
                    recentMenu.RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent, recentMenu));
                    recentButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var dropdown = Assert.IsType<ContextMenu>(recentButton.ContextMenu);
                    dropdown.IsOpen = false;
                    Assert.Equal(2, recentMenu.Items.Count);
                    Assert.Equal(recentMenu.Items.Cast<MenuItem>().Select(i => i.Header),
                        dropdown.Items.Cast<object>().OfType<MenuItem>().Take(2).Select(i => i.Header));
                    var connectionButton = Assert.IsType<Button>(main.FindName("RemoteConnectionButton"));
                    var endpoint = Assert.IsType<TextBlock>(main.FindName("ConsoleRemoteEndpointTextBlock"));
                    Assert.Equal(Visibility.Collapsed, endpoint.Visibility);
                    Assert.False(connectionButton.HasAnimatedProperties);
                    console.SetExecutionTarget(new PsesExecutionTargetInfo(Guid.NewGuid(), 2, true,
                        "Raspberry Pi", "192.168.3.127", "user", 2222, RemotePowerShellVersion: "7.7.1"));
                    FlushBindings();
                    Assert.True(vm.IsVerifiedRemoteConnection);
                    Assert.Equal("Raspberry Pi — 192.168.3.127:2222", endpoint.Text);
                    Assert.Equal(Visibility.Visible, endpoint.Visibility);
                    Assert.Equal(Visibility.Collapsed, recentButton.Visibility);
                    Assert.Equal(Color.FromRgb(0x17, 0x69, 0xAA), Assert.IsType<SolidColorBrush>(connectionButton.Background).Color);
                    Assert.True(connectionButton.HasAnimatedProperties);
                    Assert.Equal("7.7.1", Assert.IsType<TextBlock>(main.FindName("ConsoleRuntimeVersionTextBlock")).Text);
                    Capture((FrameworkElement)main.Content, 1900, 800, theme + "-connected-main", 1);
                    console.SetExecutionTarget(new PsesExecutionTargetInfo(Guid.NewGuid(), 3, true, "SERVER01",
                        ConnectionMethod: RemoteConnectionMethod.WinRm, ConnectionHost: "server01.example",
                        ConnectionPort: 5986, UseSsl: true, ConfigurationName: "Microsoft.PowerShell",
                        RemotePowerShellVersion: "5.1.26100.1"));
                    FlushBindings();
                    Assert.True(vm.IsVerifiedRemoteConnection);
                    Assert.Equal("SERVER01 — https://server01.example", endpoint.Text);
                    Assert.Equal("5.1.26100.1", Assert.IsType<TextBlock>(main.FindName("ConsoleRuntimeVersionTextBlock")).Text);
                    Assert.True(connectionButton.HasAnimatedProperties);
                    Capture((FrameworkElement)main.Content, 1900, 800, theme + "-winrm-main", 1);
                    console.SetExecutionTarget(PsesExecutionTargetInfo.Local);
                    FlushBindings();
                    Assert.Equal(Visibility.Collapsed, endpoint.Visibility);
                    Assert.Equal(Visibility.Visible, recentButton.Visibility);
                    Assert.False(connectionButton.HasAnimatedProperties);
                    vm.DeleteRemoteComputer(vm.RemoteComputers.Single(c => c.Address == "192.168.3.127").Id);
                    vm.DeleteRemoteComputer(vm.RemoteComputers.Single(c => c.Address == "server01.example").Id);
                    var manager = new RemoteConnectionsWindow(vm);
                    try
                    {
                        manager.Show();
                        manager.UpdateLayout();
                        var grid = Assert.IsType<DataGrid>(manager.FindName("ComputerList"));
                        Assert.Equal(2, grid.Items.Count);
                        Assert.True(VirtualizingPanel.GetIsVirtualizing(grid));
                        foreach (var column in grid.Columns)
                        {
                            var header = FindHeader(grid, column);
                            Assert.NotNull(header);
                            Assert.True(header!.ActualHeight >= header.FontSize + header.Padding.Top + header.Padding.Bottom);
                        }
                        var sort = Assert.IsType<ComboBox>(manager.FindName("SortBox"));
                        sort.SelectedIndex = 1;
                        Assert.Equal("192.0.2.10", Assert.IsType<RemoteComputer>(grid.Items[0]).Address);
                        sort.SelectedIndex = 2;
                        Assert.Equal("Lab", Assert.IsType<RemoteComputer>(grid.Items[0]).Nickname);
                        sort.SelectedIndex = 0;
                        var added = new RemoteComputer { Nickname = "Temporary", Address = "temp.example", Username = "user" };
                        vm.SaveRemoteComputer(added);
                        Assert.Equal(3, grid.Items.Count);
                        vm.SaveRemoteComputer(added with { Nickname = "Edited" });
                        Assert.Contains(grid.Items.Cast<RemoteComputer>(), c => c.Nickname == "Edited");
                        vm.DeleteRemoteComputer(added.Id);
                        Assert.Equal(2, grid.Items.Count);
                        var search = Assert.IsType<TextBox>(manager.FindName("SearchBox"));
                        search.Text = "dev.example";
                        Assert.Single(grid.Items);
                        search.Text = "";
                        manager.Width = 700;
                        manager.Height = 420;
                        manager.UpdateLayout();
                        search.Focus();
                        Assert.True(search.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
                        Capture((FrameworkElement)manager.Content, 700, 420, theme + "-manager", 1.5);
                    }
                    finally { manager.Close(); }
                    var config = new RemoteComputerWindow(settings.RemoteComputers[0], false);
                    try
                    {
                        config.Show();
                        config.UpdateLayout();
                        Assert.Equal("Development", Assert.IsType<TextBox>(config.FindName("Nickname")).Text);
                        Assert.False(Assert.IsType<Button>(config.FindName("ConnectButton")).IsEnabled);
                        var method = Assert.IsType<ComboBox>(config.FindName("Method"));
                        method.SelectedIndex = 1;
                        Assert.Equal("5985", Assert.IsType<TextBox>(config.FindName("Port")).Text);
                        Assert.Equal(Visibility.Collapsed, Assert.IsType<TextBox>(config.FindName("Username")).Visibility);
                        Assert.IsType<ComboBox>(config.FindName("Transport")).SelectedIndex = 1;
                        Assert.Equal("5986", Assert.IsType<TextBox>(config.FindName("Port")).Text);
                        Assert.IsType<ComboBox>(config.FindName("Endpoint")).SelectedIndex = 2;
                        Assert.Equal(Visibility.Visible, Assert.IsType<TextBox>(config.FindName("CustomEndpoint")).Visibility);
                        Capture((FrameworkElement)config.Content, 500, 350, theme + "-configuration", 1);
                    }
                    finally { config.Close(); }
                }
            }
            finally { themes.ApplyTheme("Dark"); main.Close(); }
        });
    }

    private static void FlushBindings() =>
        Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));

    private static DataGridColumnHeader? FindHeader(DependencyObject root, DataGridColumn column)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is DataGridColumnHeader header && header.Column == column) return header;
            if (FindHeader(child, column) is { } found) return found;
        }
        return null;
    }

    private static void Capture(FrameworkElement content, int width, int height, string name, double scale)
    {
        content.Measure(new Size(width, height));
        content.Arrange(new Rect(0, 0, width, height));
        content.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)(width * scale), (int)(height * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var drawing = background.RenderOpen())
            drawing.DrawRectangle((Brush)System.Windows.Application.Current.FindResource("Theme.App.Background"), null,
                new Rect(0, 0, width, height));
        bitmap.Render(background);
        bitmap.Render(content);
        var directory = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_REMOTE_TASK_DIRECTORY");
        if (directory is null) return;
        var authorized = TestRepositoryPaths.GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work");
        if (!Path.GetFullPath(directory).StartsWith(authorized + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Screenshot directory must be task-local.");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, name + ".png"));
        encoder.Save(stream);
    }

    private sealed class MemorySettings(ApplicationSettings settings) : PS7ScriptDesk.Application.Interfaces.IApplicationSettingsService
    {
        public string SettingsFilePath => "test-settings.json";
        public ApplicationSettings LoadSettings() => settings;
        public void SaveSettings(ApplicationSettings value) { }
    }
}

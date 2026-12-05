using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.Shell;
using PS7ScriptDesk.Shell.Dialogs;
using PS7ScriptDesk.Shell.Editor;
using PS7ScriptDesk.Shell.Presentation;

namespace PS7ScriptDesk.Tests;

[Collection("WpfUi")]
public sealed class UiScaleWpfBehaviorTests
{
    [Fact]
    public void DeveloperDiagnosticsMenuController_ReflectsSettingsAndEnabledState()
    {
        RunOnStaThread(() =>
        {
            var settings = new ApplicationSettings
            {
                IsDeveloperDiagnosticsEnabled = true,
                IsDeveloperDiagnosticsVerboseUiEnabled = true,
                IsDeveloperDiagnosticsVerboseDebuggerEnabled = false,
                IsDeveloperDiagnosticsVerboseTerminalEnabled = false,
                IsDeveloperDiagnosticsVerboseEditorEnabled = true
            };
            var enabled = new MenuItem();
            var ui = new MenuItem();
            var debugger = new MenuItem();
            var terminal = new MenuItem();
            var editor = new MenuItem();
            var layout = new MenuItem();
            var controller = new DeveloperDiagnosticsMenuController(settings,
                new DeveloperDiagnosticsMenuControls(enabled, ui, debugger, terminal, editor, layout),
                () => { }, _ => { });

            controller.UpdateMenuState();
            Assert.True(enabled.IsChecked);
            Assert.True(ui.IsChecked);
            Assert.False(debugger.IsChecked);
            Assert.False(terminal.IsChecked);
            Assert.True(editor.IsChecked);
            Assert.All(new[] { ui, debugger, terminal, editor, layout }, item => Assert.True(item.IsEnabled));

            settings.IsDeveloperDiagnosticsEnabled = false;
            controller.UpdateMenuState();
            Assert.False(enabled.IsChecked);
            Assert.True(ui.IsChecked);
            Assert.True(editor.IsChecked);
            Assert.All(new[] { ui, debugger, terminal, editor, layout }, item => Assert.False(item.IsEnabled));
        });
    }

    [Fact]
    public void UiScaleMenuController_BuildsPresetsSynchronizesChecksAndUnsubscribesOnDispose()
    {
        RunOnStaThread(() =>
        {
            var service = new TrackingUiScaleService();
            var menu = new MenuItem();
            var controller = new UiScaleMenuController(service, menu);
            controller.Initialize();

            var presets = menu.Items.Cast<MenuItem>().ToArray();
            controller.Initialize();
            Assert.Equal(presets.Length, menu.Items.Count);
            Assert.All(presets, item => Assert.Contains(item, menu.Items.Cast<MenuItem>()));
            Assert.Equal(1, service.SubscriptionCount);
            Assert.Equal(service.SupportedPercentages, presets.Select(item => (int)item.Tag).ToArray());
            Assert.All(presets, item =>
            {
                var percentage = (int)item.Tag;
                Assert.Equal($"{percentage}%", item.Header);
                Assert.True(item.IsCheckable);
                Assert.Equal($"Set application UI Scale to {percentage}%", item.ToolTip);
                Assert.Equal($"UI Scale {percentage} percent", AutomationProperties.GetName(item));
                Assert.Equal(percentage == 100, item.IsChecked);
            });

            var preset = presets.Single(item => (int)item.Tag == 150);
            preset.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, preset));
            Assert.Equal(150, service.CurrentPercentage);
            Assert.True(preset.IsChecked);
            Assert.False(presets.Single(item => (int)item.Tag == 100).IsChecked);

            controller.Dispose();
            controller.Dispose();
            Assert.Equal(0, service.SubscriptionCount);
            controller.Initialize();
            Assert.Equal(presets.Length, menu.Items.Count);
            Assert.Equal(0, service.SubscriptionCount);
            service.SetPercentage(125, "UnitTest");
            Assert.True(preset.IsChecked);
            Assert.False(presets.Single(item => (int)item.Tag == 125).IsChecked);
        });
    }

    [Fact]
    public void UiScaleMenuController_DoesNotRefreshFromQueuedScaleChangeAfterDispose()
    {
        RunOnStaThread(() =>
        {
            var service = new TrackingUiScaleService();
            var menu = new MenuItem();
            var controller = new UiScaleMenuController(service, menu);
            controller.Initialize();
            var presets = menu.Items.Cast<MenuItem>().ToArray();

            Task.Run(() => service.SetPercentage(150, "UnitTest")).GetAwaiter().GetResult();
            controller.Dispose();
            service.SetPercentageWithoutNotification(125);

            WpfTestDispatcher.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

            Assert.True(presets.Single(item => (int)item.Tag == 100).IsChecked);
            Assert.False(presets.Single(item => (int)item.Tag == 125).IsChecked);
            Assert.False(presets.Single(item => (int)item.Tag == 150).IsChecked);
            Assert.Equal(0, service.SubscriptionCount);
        });
    }

    [Fact]
    public void AttachedWindowRoot_UpdatesVisualBoundsWhenScaleServiceChanges()
    {
        RunOnStaThread(() =>
        {
            var service = new UiScaleService();
            UiScaleServiceHost.SetCurrent(service);

            var measuredElement = new Border
            {
                Width = 100,
                Height = 40
            };
            var root = new Grid
            {
                Width = 240,
                Height = 120
            };
            root.Children.Add(measuredElement);

            var window = CreateTestWindow(root);
            try
            {
                UiScaleBehavior.SetIsEnabled(window, true);
                window.Show();
                DrainLayout(window);

                AssertTransformedWidth(window, measuredElement, 100);

                service.SetPercentage(150, "UnitTest");
                DrainLayout(window);

                AssertScaleTransform(root, 1.5);
                AssertTransformedWidth(window, measuredElement, 150);

                service.SetPercentage(75, "UnitTest");
                DrainLayout(window);

                AssertScaleTransform(root, 0.75);
                AssertTransformedWidth(window, measuredElement, 75);

                service.Reset("UnitTest");
                DrainLayout(window);

                Assert.True(root.LayoutTransform is null || root.LayoutTransform == Transform.Identity);
                AssertTransformedWidth(window, measuredElement, 100);
            }
            finally
            {
                UiScaleBehavior.SetIsEnabled(window, false);
                window.Close();
                UiScaleServiceHost.SetCurrent(new UiScaleService());
            }
        });
    }

    [Fact]
    public void NewlyAttachedWindowRoot_ReceivesCurrentScaleAndDoesNotStackScaleTransforms()
    {
        RunOnStaThread(() =>
        {
            var service = new UiScaleService(150);
            UiScaleServiceHost.SetCurrent(service);

            var measuredElement = new Border
            {
                Width = 100,
                Height = 40
            };
            var originalTransform = new TranslateTransform(3, 4);
            var root = new Grid
            {
                Width = 240,
                Height = 120,
                LayoutTransform = originalTransform
            };
            root.Children.Add(measuredElement);

            var window = CreateTestWindow(root);
            try
            {
                UiScaleBehavior.SetIsEnabled(window, true);
                window.Show();
                DrainLayout(window);

                var firstTransform = Assert.IsType<TransformGroup>(root.LayoutTransform);
                Assert.Same(originalTransform, firstTransform.Children[0]);
                AssertScaleTransform(firstTransform.Children[1], 1.5);
                AssertTransformedWidth(window, measuredElement, 150);

                service.SetPercentage(175, "UnitTest");
                DrainLayout(window);

                var secondTransform = Assert.IsType<TransformGroup>(root.LayoutTransform);
                Assert.Equal(2, secondTransform.Children.Count);
                Assert.Same(originalTransform, secondTransform.Children[0]);
                AssertScaleTransform(secondTransform.Children[1], 1.75);

                UiScaleBehavior.SetIsEnabled(window, false);
                DrainLayout(window);
                Assert.Same(originalTransform, root.LayoutTransform);

                service.SetPercentage(200, "UnitTest");
                DrainLayout(window);
                Assert.Same(originalTransform, root.LayoutTransform);
            }
            finally
            {
                if (window.IsVisible)
                {
                    window.Close();
                }

                UiScaleServiceHost.SetCurrent(new UiScaleService());
            }
        });
    }

    [Fact]
    public void ApplicationWindowHook_AttachesNewWindowsToTheCurrentScaleService()
    {
        RunOnStaThread(() =>
        {
            var application = EnsureShellApplication();
            var service = new UiScaleService(125);
            UiScaleServiceHost.SetCurrent(service);
            UiScaleBehavior.EnableForApplication(application);

            var measuredElement = new Border
            {
                Width = 100,
                Height = 40
            };
            var root = new Grid
            {
                Width = 240,
                Height = 120
            };
            root.Children.Add(measuredElement);

            var window = CreateTestWindow(root);
            try
            {
                window.Show();
                DrainLayout(window);

                AssertScaleTransform(root, 1.25);
                AssertTransformedWidth(window, measuredElement, 125);

                service.SetPercentage(150, "UnitTest");
                DrainLayout(window);

                AssertScaleTransform(root, 1.5);
                AssertTransformedWidth(window, measuredElement, 150);
            }
            finally
            {
                UiScaleBehavior.SetIsEnabled(window, false);
                window.Close();
                UiScaleServiceHost.SetCurrent(new UiScaleService());
            }
        });
    }

    [Fact]
    public void PublishAsApiWindow_ReceivesCurrentApplicationUiScaleOnCreationAndLiveChanges()
    {
        RunOnStaThread(() =>
        {
            var application = EnsureShellApplication();
            var service = new UiScaleService(150);
            UiScaleServiceHost.SetCurrent(service);
            UiScaleBehavior.EnableForApplication(application);

            var window = CreatePublishAsApiWindow();
            try
            {
                PositionOffscreen(window);
                window.Show();
                DrainLayout(window);

                var root = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
                AssertScaleTransform(root, 1.5);

                service.SetPercentage(200, "UnitTest");
                DrainLayout(window);

                AssertScaleTransform(root, 2.0);
                var transform = root.LayoutTransform!;
                Assert.Equal(2.0, transform.Value.M11, 3);
                Assert.Equal(2.0, transform.Value.M22, 3);

                service.Reset("UnitTest");
                DrainLayout(window);

                Assert.True(root.LayoutTransform is null || root.LayoutTransform == Transform.Identity);
            }
            finally
            {
                if (window.IsVisible)
                {
                    window.Close();
                }

                UiScaleServiceHost.SetCurrent(new UiScaleService());
            }
        });
    }

    [Fact]
    public void OtherCustomDialog_ReceivesApplicationUiScaleThroughSharedWindowHook()
    {
        RunOnStaThread(() =>
        {
            var application = EnsureShellApplication();
            var service = new UiScaleService(200);
            UiScaleServiceHost.SetCurrent(service);
            UiScaleBehavior.EnableForApplication(application);

            var owner = CreateTestWindow(new Grid { Width = 100, Height = 40 });
            PositionOffscreen(owner);
            owner.Show();
            DrainLayout(owner);
            var dialog = new GoToLineDialog(owner, currentLine: 1, maxLine: 20);
            try
            {
                PositionOffscreen(dialog);
                dialog.Show();
                DrainLayout(dialog);

                var root = Assert.IsAssignableFrom<FrameworkElement>(dialog.Content);
                AssertScaleTransform(root, 2.0);
            }
            finally
            {
                if (dialog.IsVisible)
                {
                    dialog.Close();
                }

                if (owner.IsVisible)
                {
                    owner.Close();
                }

                UiScaleServiceHost.SetCurrent(new UiScaleService());
            }
        });
    }

    [Fact]
    public void AttachedWindow_ReappliesScaleWhenContentRootIsReplaced()
    {
        RunOnStaThread(() =>
        {
            var service = new UiScaleService(150);
            UiScaleServiceHost.SetCurrent(service);

            var firstRoot = new Grid { Width = 240, Height = 120 };
            var secondRoot = new Grid { Width = 240, Height = 120 };
            var window = CreateTestWindow(firstRoot);
            try
            {
                UiScaleBehavior.SetIsEnabled(window, true);
                window.Show();
                DrainLayout(window);

                AssertScaleTransform(firstRoot, 1.5);

                window.Content = secondRoot;
                DrainLayout(window);

                Assert.True(firstRoot.LayoutTransform is null || firstRoot.LayoutTransform == Transform.Identity);
                AssertScaleTransform(secondRoot, 1.5);
            }
            finally
            {
                if (window.IsVisible)
                {
                    window.Close();
                }

                UiScaleServiceHost.SetCurrent(new UiScaleService());
            }
        });
    }

    private static Window CreateTestWindow(FrameworkElement root)
        => new()
        {
            Width = 400,
            Height = 300,
            Content = root,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -2000,
            Top = -2000
        };

    private static RestApiPublishWizardWindow CreatePublishAsApiWindow()
    {
        var request = new ApiPublishWizardRequest("Widget API", @"C:\Temp\Widget.ps1", "function Get-Widget {}");
        var extent = new ApiSourceExtent(1, 1, 1, 22, 0, 21, "function Get-Widget {}");
        var metadata = new ApiMetadataResult(
            parsedSuccessfully: true,
            sourcePath: request.SourceScriptPath,
            syntaxErrors: [],
            functions:
            [
                new ApiFunctionMetadata(
                    "Get-Widget",
                    ApiFunctionConstructKind.Function,
                    isAdvancedFunction: false,
                    isTopLevel: true,
                    parentFunctionName: null,
                    isPublishable: true,
                    extent,
                    parameters: [],
                    commentHelp: null,
                    declaredOutputTypes: [],
                    warnings: [])
            ],
            warnings: []);
        var configuration = ApiPublishConfiguration.CreateDefaultForScriptPath(request.SourceScriptPath);
        configuration.Endpoints.Add(ApiEndpointConfiguration.CreateRest("Get-Widget", ApiHttpMethod.Get, "/api/get-widget"));
        return new RestApiPublishWizardWindow(
            request,
            metadata,
            configuration,
            new FakeApiPublishConfigurationStore(),
            new FakeApiLocalTestHostService(),
            new FakeApiBuildPublishService())
        {
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
    }

    private static App EnsureShellApplication()
    {
        if (System.Windows.Application.Current is App existingApp)
        {
            return existingApp;
        }

        var app = new App();
        app.InitializeComponent();
        return app;
    }

    private static void PositionOffscreen(Window window)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -2000;
        window.Top = -2000;
        window.ShowInTaskbar = false;
    }

    private static void AssertScaleTransform(FrameworkElement root, double expected)
        => AssertScaleTransform(root.LayoutTransform!, expected);

    private static void AssertScaleTransform(Transform transform, double expected)
    {
        var matrix = transform.Value;
        Assert.Equal(expected, matrix.M11, 3);
        Assert.Equal(expected, matrix.M22, 3);
    }

    private static void AssertTransformedWidth(Window window, FrameworkElement element, double expected)
    {
        var bounds = element.TransformToAncestor(window).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        Assert.InRange(bounds.Width, expected - 1, expected + 1);
    }

    private static void DrainLayout(Window window)
    {
        window.ApplyTemplate();
        window.Measure(new Size(window.Width, window.Height));
        window.Arrange(new Rect(0, 0, window.Width, window.Height));
        window.UpdateLayout();
        window.Dispatcher.Invoke(window.UpdateLayout, DispatcherPriority.Render);
        window.Dispatcher.Invoke(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
    }

    private static void RunOnStaThread(Action action)
        => WpfTestDispatcher.Run(action);

    private sealed class TrackingUiScaleService : IUiScaleService
    {
        private EventHandler? _scaleChanged;
        private int _currentPercentage = 100;

        public IReadOnlyList<int> SupportedPercentages { get; } = [75, 100, 125, 150, 175, 200];

        public int CurrentPercentage => _currentPercentage;

        public double CurrentFactor => CurrentPercentage / 100d;

        public int SubscriptionCount { get; private set; }

        public event EventHandler? ScaleChanged
        {
            add
            {
                _scaleChanged += value;
                SubscriptionCount++;
            }
            remove
            {
                _scaleChanged -= value;
                SubscriptionCount--;
            }
        }

        public void SetPercentage(int percentage, string source = "User")
        {
            _currentPercentage = percentage;
            _scaleChanged?.Invoke(this, EventArgs.Empty);
        }

        public void SetPercentageWithoutNotification(int percentage) => _currentPercentage = percentage;

        public void Increase(string source = "User") => SetPercentage(CurrentPercentage + 25, source);

        public void Decrease(string source = "User") => SetPercentage(CurrentPercentage - 25, source);

        public void Reset(string source = "User") => SetPercentage(100, source);

        public int NormalizePersistedPercentage(int? percentage)
            => SupportedPercentages.Contains(percentage ?? 100) ? percentage ?? 100 : 100;
    }

    private sealed class FakeApiPublishConfigurationStore : IApiPublishConfigurationStore
    {
        public string? GetCompanionPath(string? sourceScriptPath) => Path.ChangeExtension(sourceScriptPath, ".ps7api.json");

        public bool ConfigurationExists(string sourceScriptPath) => false;

        public ApiPublishConfiguration Load(string sourceScriptPath) => throw new InvalidOperationException("The fake store does not load configurations.");

        public void Save(string sourceScriptPath, ApiPublishConfiguration configuration)
        {
        }
    }

    private sealed class FakeApiLocalTestHostService : IApiLocalTestHostService
    {
        public event EventHandler<ApiLocalTestHostStatus>? StatusChanged
        {
            add { }
            remove { }
        }

        public ApiLocalTestHostStatus CurrentStatus { get; } = new();

        public Task<ApiLocalTestHostStartResult> StartAsync(ApiLocalTestHostRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(ApiLocalTestHostStartResult.Failure("Not started by test.", string.Empty, CurrentStatus));

        public Task<ApiLocalTestHostStartResult> RestartAsync(ApiLocalTestHostRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(ApiLocalTestHostStartResult.Failure("Not restarted by test.", string.Empty, CurrentStatus));

        public Task<ApiLocalTestHostStatus> StopAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(CurrentStatus);

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeApiBuildPublishService : IApiBuildPublishService
    {
        public Task<ApiBuildPublishResult> GenerateProjectAsync(ApiBuildPublishRequest request, CancellationToken cancellationToken = default, IProgress<ApiBuildPublishProgressUpdate>? progress = null)
            => Task.FromResult(ApiBuildPublishResult.Failure("Not generated by test.", string.Empty));

        public Task<ApiBuildPublishResult> BuildAsync(ApiBuildPublishRequest request, CancellationToken cancellationToken = default, IProgress<ApiBuildPublishProgressUpdate>? progress = null)
            => Task.FromResult(ApiBuildPublishResult.Failure("Not built by test.", string.Empty));

        public Task<ApiBuildPublishResult> PublishAsync(ApiBuildPublishRequest request, CancellationToken cancellationToken = default, IProgress<ApiBuildPublishProgressUpdate>? progress = null)
            => Task.FromResult(ApiBuildPublishResult.Failure("Not published by test.", string.Empty));
    }
}

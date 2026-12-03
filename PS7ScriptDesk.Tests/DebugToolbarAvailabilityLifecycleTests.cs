using System.Reflection;
using System.Windows;
using System.ComponentModel;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.Shell;
using PS7ScriptDesk.Shell.Debug;

namespace PS7ScriptDesk.Tests;

[Collection("WpfUi")]
public sealed class DebugToolbarAvailabilityLifecycleTests
{
    [Fact]
    public void RunAvailabilityChangesProjectActiveAndStoppedDebuggerStatesToToolbar()
    {
        WpfTestDispatcher.Run(() =>
        {
            EnsureShellApplication();
            var settings = new ApplicationSettings { IsDeveloperDiagnosticsEnabled = false };
            var window = new MainWindow(new InMemorySettingsService(settings), settings);
            var debugSession = DispatchProxy.Create<IDebugSession, DebugSessionStub>();
            var sessionStub = (DebugSessionStub)(object)debugSession;
            sessionStub.State = DebugSessionState.Running;
            var sessionField = typeof(MainWindow).GetField("_debugSession", BindingFlags.Instance | BindingFlags.NonPublic)!;

            try
            {
                sessionField.SetValue(window, debugSession);
                RaiseRunAvailabilityChanged(window);

                var debugButton = Assert.IsType<System.Windows.Controls.Button>(window.FindName("DebugToggleButton"));
                Assert.True(debugButton.IsEnabled);

                sessionStub.State = DebugSessionState.Stopped;
                RaiseRunAvailabilityChanged(window);
                Assert.False(debugButton.IsEnabled);
            }
            finally
            {
                sessionField.SetValue(window, null);
                window.Close();
            }
        });
    }

    private static void RaiseRunAvailabilityChanged(MainWindow window)
    {
        var handler = typeof(MainWindow).GetMethod("ViewModel_PropertyChanged", BindingFlags.Instance | BindingFlags.NonPublic)!;
        handler.Invoke(window, [null, new PropertyChangedEventArgs("IsRunAvailable")]);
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

    private sealed class InMemorySettingsService(ApplicationSettings settings) : IApplicationSettingsService
    {
        public string SettingsFilePath => "debug-toolbar-availability.settings.json";
        public ApplicationSettings LoadSettings() => settings;
        public void SaveSettings(ApplicationSettings settings) { }
    }

    public class DebugSessionStub : DispatchProxy
    {
        public DebugSessionState State { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "get_CurrentState") return State;
            if (targetMethod?.ReturnType == typeof(void)) return null;
            if (targetMethod?.ReturnType == typeof(Guid)) return Guid.Empty;
            if (targetMethod?.ReturnType == typeof(long)) return 0L;
            if (targetMethod?.ReturnType == typeof(Task)) return Task.CompletedTask;
            if (targetMethod?.ReturnType == typeof(Task<bool>)) return Task.FromResult(true);
            return targetMethod?.ReturnType?.IsValueType == true
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
        }
    }
}

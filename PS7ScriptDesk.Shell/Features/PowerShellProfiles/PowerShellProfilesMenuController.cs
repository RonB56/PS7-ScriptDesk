using System.IO;
using System.Windows;
using System.Windows.Threading;
using PS7ScriptDesk.Application.Diagnostics;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.UI.ViewModels;

namespace PS7ScriptDesk.Shell.Features.PowerShellProfiles;

internal sealed class PowerShellProfilesMenuController : IDisposable
{
    private readonly Window _window;
    private readonly Dispatcher _dispatcher;
    private readonly MainWindowViewModel _viewModel;
    private readonly ApplicationSettings _settings;
    private readonly IPowerShellProfileSessionControl _profiles;
    private readonly Action _saveSettings;
    private int _disposed;

    public PowerShellProfilesMenuController(
        Window window,
        MainWindowViewModel viewModel,
        ApplicationSettings settings,
        IPowerShellProfileSessionControl profiles,
        Action saveSettings)
    {
        _window = window;
        _dispatcher = window.Dispatcher;
        _viewModel = viewModel;
        _settings = settings;
        _profiles = profiles;
        _saveSettings = saveSettings;
        _profiles.EditorOpenRequested += OpenEditorFileAsync;
        _profiles.ProfileStartupStatusChanged += ProfileStartupStatusChanged;
    }

    public void SetLoadProfilesAtStartup(bool enabled)
    {
        _settings.LoadProfilesAtStartup = enabled;
        _profiles.LoadProfilesAtStartup = enabled;
        _saveSettings();
        _viewModel.StatusText = enabled
            ? "PowerShell profiles will load in new console sessions"
            : "PowerShell profiles will not load automatically";
    }

    public async Task EditProfileAsync()
    {
        string path;
        const string resolveOperation = "resolve the native current-user/current-host profile path";
        try
        {
            path = await _profiles.GetCurrentUserCurrentHostProfilePathAsync().ConfigureAwait(false);
            path = Path.GetFullPath(path);
        }
        catch (Exception ex)
        {
            await _dispatcher.InvokeAsync(() =>
                MessageBox.Show(
                    _window,
                    NativeProfileErrorPresentation.FormatFailure(resolveOperation, null, ex),
                    "Edit PowerShell Profile",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error));
            LogProfileFailure(resolveOperation, null, ex);
            return;
        }

        var generation = _profiles.CurrentSessionGeneration;
        await NativeProfileEditorWorkflow.OpenOrCreateAsync(
            path,
            () => _dispatcher.InvokeAsync(() => MessageBox.Show(
                _window,
                $"The native current-user/current-host profile does not exist yet.\n\nCreate an empty profile at:\n{path}",
                "Create PowerShell Profile",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) == MessageBoxResult.Yes).Task,
            (profilePath, ex) => ReportProfileFailureAsync("create the PowerShell profile", profilePath, ex, "Create PowerShell Profile"),
            profilePath => OpenEditorFileAsync(generation, profilePath, preview: false, reportProfileFailure: true)).ConfigureAwait(false);
    }

    public void RestartConsoleWithoutProfiles()
    {
        var restartAllowed = _viewModel.RestartConsoleCommand.CanExecute(null);
        if (!restartAllowed && !_profiles.IsSessionStartupInProgress)
        {
            _viewModel.StatusText = "The console cannot be restarted right now";
            return;
        }

        var startupCancelled = _profiles.CancelStartupAndSuppressProfilesForNextSession();
        _viewModel.StatusText = "Restarting the console without loading profiles…";
        if (startupCancelled)
            _ = _viewModel.RestartConsoleAfterProfileStartupRecoveryAsync();
        else if (restartAllowed)
            _viewModel.RestartConsoleCommand.Execute(null);
        else
            _viewModel.StatusText = "The console startup already settled; retry Reset Console";
    }

    private int GetCurrentGeneration() => _profiles.CurrentSessionGeneration;

    private Task<bool> OpenEditorFileAsync(int generation, string path, bool preview)
        => OpenEditorFileAsync(generation, path, preview, reportProfileFailure: false);

    private async Task<bool> OpenEditorFileAsync(int generation, string path, bool preview, bool reportProfileFailure)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        try
        {
            var opened = await _dispatcher.InvokeAsync(() =>
            {
                if (Volatile.Read(ref _disposed) != 0 || generation != GetCurrentGeneration()) return false;
                return _viewModel.TryOpenFileFromPath(path, out _);
            }).Task.ConfigureAwait(false);
            if (!opened && reportProfileFailure)
            {
                var ex = new IOException("The editor did not accept the profile file open request.");
                await ReportProfileFailureAsync("open the PowerShell profile in the editor", path, ex, "Edit PowerShell Profile").ConfigureAwait(false);
            }

            return opened;
        }
        catch (Exception ex)
        {
            if (reportProfileFailure)
            {
                await ReportProfileFailureAsync("open the PowerShell profile in the editor", path, ex, "Edit PowerShell Profile").ConfigureAwait(false);
                return false;
            }

            await _dispatcher.InvokeAsync(() => _viewModel.StatusText = "PSES could not open the requested file in the editor");
            PS7ScriptDesk.Application.Diagnostics.DeveloperDiagnostics.LogException("PSES", ex, "The editor rejected a PSES open-file request.");
            return false;
        }
    }

    private async Task ReportProfileFailureAsync(string operation, string profilePath, Exception exception, string title)
    {
        LogProfileFailure(operation, profilePath, exception);
        await _dispatcher.InvokeAsync(() => MessageBox.Show(
            _window,
            NativeProfileErrorPresentation.FormatFailure(operation, profilePath, exception),
            title,
            MessageBoxButton.OK,
            MessageBoxImage.Error)).Task.ConfigureAwait(false);
    }

    private static void LogProfileFailure(string operation, string? profilePath, Exception exception)
    {
        DeveloperDiagnostics.LogOperationFailure(
            "PowerShellProfiles",
            "NativeProfileOperationFailed",
            $"ScriptDesk could not {operation}.",
            exception,
            additionalProperties: NativeProfileErrorPresentation.CreateDiagnosticProperties(operation, profilePath, exception));
    }

    private void ProfileStartupStatusChanged(int generation, string status)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _ = _dispatcher.InvokeAsync(() =>
        {
            if (Volatile.Read(ref _disposed) == 0 && generation == GetCurrentGeneration())
                _viewModel.StatusText = status;
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _profiles.EditorOpenRequested -= OpenEditorFileAsync;
        _profiles.ProfileStartupStatusChanged -= ProfileStartupStatusChanged;
    }
}

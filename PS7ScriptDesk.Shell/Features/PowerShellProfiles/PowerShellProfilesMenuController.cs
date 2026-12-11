using System.IO;
using System.Windows;
using System.Windows.Threading;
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
        try
        {
            path = await _profiles.GetCurrentUserCurrentHostProfilePathAsync().ConfigureAwait(false);
            path = Path.GetFullPath(path);
        }
        catch (Exception ex)
        {
            await _dispatcher.InvokeAsync(() =>
                MessageBox.Show(_window, ex.Message, "Edit PowerShell Profile", MessageBoxButton.OK, MessageBoxImage.Error));
            return;
        }

        if (!File.Exists(path))
        {
            var create = await _dispatcher.InvokeAsync(() => MessageBox.Show(
                _window,
                $"The native current-user/current-host profile does not exist yet.\n\nCreate an empty profile at:\n{path}",
                "Create PowerShell Profile",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) == MessageBoxResult.Yes);
            if (!create) return;

            try
            {
                var directory = Path.GetDirectoryName(path);
                if (string.IsNullOrWhiteSpace(directory)) throw new InvalidOperationException("The native profile path has no parent directory.");
                Directory.CreateDirectory(directory);
                using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { }
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another process created it after the consent prompt; never replace it.
            }
            catch (Exception ex)
            {
                await _dispatcher.InvokeAsync(() =>
                    MessageBox.Show(_window, ex.Message, "Create PowerShell Profile", MessageBoxButton.OK, MessageBoxImage.Error));
                return;
            }
        }

        await OpenEditorFileAsync(_profiles.CurrentSessionGeneration, path, preview: false);
    }

    public void RestartConsoleWithoutProfiles()
    {
        if (!_viewModel.RestartConsoleCommand.CanExecute(null))
        {
            _viewModel.StatusText = "The console cannot be restarted right now";
            return;
        }

        _profiles.CancelStartupAndSuppressProfilesForNextSession();
        _viewModel.StatusText = "Restarting the console without loading profiles…";
        _viewModel.RestartConsoleCommand.Execute(null);
    }

    private int GetCurrentGeneration() => _profiles.CurrentSessionGeneration;

    private async Task<bool> OpenEditorFileAsync(int generation, string path, bool preview)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        try
        {
            return await _dispatcher.InvokeAsync(() =>
            {
                if (Volatile.Read(ref _disposed) != 0 || generation != GetCurrentGeneration()) return false;
                return _viewModel.TryOpenFileFromPath(path, out _);
            }).Task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _dispatcher.InvokeAsync(() => _viewModel.StatusText = "PSES could not open the requested file in the editor");
            PS7ScriptDesk.Application.Diagnostics.DeveloperDiagnostics.LogException("PSES", ex, "The editor rejected a PSES open-file request.");
            return false;
        }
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

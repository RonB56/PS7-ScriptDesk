using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using PS7ScriptDesk.Application.Utilities;

namespace PS7ScriptDesk.Shell.Services;

internal sealed class SessionLaunchService
{
    private const string PackagedApplicationId = "App";
    private readonly Func<ProcessStartInfo, Process?> _startProcess;
    private readonly Func<string, string, bool> _executeInExplorer;
    private readonly Func<string, bool> _activatePackagedApplication;
    private readonly Func<bool?> _isElevated;
    private readonly Func<string?> _packageFamilyName;

    internal SessionLaunchService(
        Func<ProcessStartInfo, Process?>? startProcess = null,
        Func<string, string, bool>? executeInExplorer = null,
        Func<string, bool>? activatePackagedApplication = null,
        Func<bool?>? isElevated = null,
        Func<string?>? packageFamilyName = null)
    {
        _startProcess = startProcess ?? Process.Start;
        _executeInExplorer = executeInExplorer ?? ExecuteInExplorer;
        _activatePackagedApplication = activatePackagedApplication ?? ActivatePackagedApplication;
        _isElevated = isElevated ?? CurrentProcessElevation.TryGetIsElevated;
        _packageFamilyName = packageFamilyName ?? ExternalProcessPathContract.TryGetCurrentPackageFamilyName;
    }

    internal SessionLaunchResult LaunchScriptDesk(bool administrator)
    {
        try
        {
            var packageFamilyName = _packageFamilyName();
            if (!string.IsNullOrWhiteSpace(packageFamilyName))
            {
                if (administrator)
                {
                    return SessionLaunchResult.Failed(
                        "Windows packaged-app elevation is not enabled for this package. The current manifest declares runFullTrust but not the restricted allowElevation capability. The package identity and manifest were left unchanged.");
                }

                var aumid = $"{packageFamilyName}!{PackagedApplicationId}";
                if (_isElevated() == true)
                {
                    return _executeInExplorer("explorer.exe", $"shell:AppsFolder\\{aumid}")
                        ? SessionLaunchResult.Started("ScriptDesk activation was requested through the unelevated Explorer shell.")
                        : SessionLaunchResult.Failed("Windows Explorer could not start the packaged ScriptDesk application at normal integrity.");
                }

                return _activatePackagedApplication(aumid)
                    ? SessionLaunchResult.Started("Packaged ScriptDesk activation was requested through Windows.")
                    : SessionLaunchResult.Failed("Windows could not activate the packaged ScriptDesk application.");
            }

            var executablePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
                return SessionLaunchResult.Failed("The current ScriptDesk executable could not be resolved.");

            var resolvedExecutablePath = executablePath!;
            var elevated = _isElevated();
            if (elevated is null)
                return SessionLaunchResult.Failed("Windows could not determine the current process privilege level, so the requested ScriptDesk launch was not started.");

            if (administrator && !elevated.Value)
                return StartWithShell(resolvedExecutablePath, "runas", Path.GetDirectoryName(resolvedExecutablePath));

            if (!administrator && elevated.Value)
            {
                return _executeInExplorer(resolvedExecutablePath, string.Empty)
                    ? SessionLaunchResult.Started("ScriptDesk launch was requested through the unelevated Explorer shell.")
                    : SessionLaunchResult.Failed("Windows Explorer could not start ScriptDesk at normal integrity.");
            }

            return StartWithShell(resolvedExecutablePath, null, Path.GetDirectoryName(resolvedExecutablePath));
        }
        catch (Exception ex)
        {
            return SessionLaunchResult.FromException(ex, administrator && IsUacCancellation(ex));
        }
    }

    internal SessionLaunchResult LaunchPowerShell(string? executablePath, bool administrator)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(executablePath) || !Path.IsPathFullyQualified(executablePath) || !File.Exists(executablePath))
                return SessionLaunchResult.Failed("The selected PowerShell runtime executable is unavailable. Refresh runtime discovery or select a valid PowerShell 7 runtime.");

            var resolvedExecutablePath = executablePath!;
            var elevated = _isElevated();
            if (elevated is null)
                return SessionLaunchResult.Failed("Windows could not determine the current process privilege level, so the requested PowerShell launch was not started.");

            if (!administrator && elevated.Value)
            {
                return _executeInExplorer(resolvedExecutablePath, string.Empty)
                    ? SessionLaunchResult.Started("PowerShell launch was requested through the unelevated Explorer shell.")
                    : SessionLaunchResult.Failed("Windows Explorer could not start the selected PowerShell runtime at normal integrity.");
            }

            return StartWithShell(resolvedExecutablePath, administrator && !elevated.Value ? "runas" : null, Path.GetDirectoryName(resolvedExecutablePath));
        }
        catch (Exception ex)
        {
            return SessionLaunchResult.FromException(ex, administrator && IsUacCancellation(ex));
        }
    }

    private SessionLaunchResult StartWithShell(string executablePath, string? verb, string? workingDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = workingDirectory ?? string.Empty,
            UseShellExecute = true,
            Verb = verb ?? string.Empty,
            WindowStyle = ProcessWindowStyle.Normal
        };
        var process = _startProcess(startInfo);
        if (process is null)
            return SessionLaunchResult.Failed("Windows did not return a process for the requested launch.");
        process.Dispose();
        return SessionLaunchResult.Started("Windows accepted the launch request.");
    }

    private static bool IsUacCancellation(Exception exception)
        => exception is Win32Exception win32 && win32.NativeErrorCode == 1223;

    private static bool ExecuteInExplorer(string executablePath, string arguments)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var shellType = Type.GetTypeFromProgID("Shell.Application", throwOnError: true)!;
        object? shell = null;
        try
        {
            shell = Activator.CreateInstance(shellType);
            if (shell is null) return false;
            ((dynamic)shell).ShellExecute(executablePath, arguments, string.Empty, string.Empty, 1);
            return true;
        }
        finally
        {
            if (shell is not null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
        }
    }

    private static bool ActivatePackagedApplication(string aumid)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var type = Type.GetTypeFromCLSID(ApplicationActivationManagerClassId, throwOnError: true)!;
        var managerObject = Activator.CreateInstance(type);
        if (managerObject is not IApplicationActivationManager manager) return false;
        try
        {
            var result = manager.ActivateApplication(aumid, null, 0, out _);
            Marshal.ThrowExceptionForHR(result);
            return true;
        }
        finally
        {
            Marshal.FinalReleaseComObject(managerObject);
        }
    }

    private static readonly Guid ApplicationActivationManagerClassId = new("45BA127D-10A8-46EA-8AB7-56EA9078943C");

    [ComImport]
    [Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [PreserveSig]
        int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [MarshalAs(UnmanagedType.LPWStr)] string? arguments, uint options, out uint processId);
    }
}

internal sealed record SessionLaunchResult(bool Succeeded, string Message, bool WasCancelled = false)
{
    internal static SessionLaunchResult Started(string message) => new(true, message);
    internal static SessionLaunchResult Failed(string message) => new(false, message);
    internal static SessionLaunchResult FromException(Exception exception, bool cancelled)
        => Failed(cancelled
            ? "Windows elevation was cancelled. No new session was started."
            : $"Windows could not start the requested session: {exception.Message}") with { WasCancelled = cancelled };
}

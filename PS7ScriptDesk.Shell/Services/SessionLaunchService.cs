using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using PS7ScriptDesk.Application.Utilities;

namespace PS7ScriptDesk.Shell.Services;

internal sealed class SessionLaunchService
{
    private const string PackagedApplicationId = "App";
    private const string PackagedAdministratorGuidance = "Use the Windows Start menu, right-click PS7 ScriptDesk, and choose Run as administrator.";
    private const uint TokenQuery = 0x0008;
    private const int TokenElevationInformation = 20;
    private readonly Func<ProcessStartInfo, Process?> _startProcess;
    private readonly Func<string, string, bool> _executeInExplorer;
    private readonly Func<string, bool> _activatePackagedApplication;
    private readonly Func<string, Task<SessionLaunchResult>> _activatePackagedApplicationAsAdministrator;
    private readonly Func<bool?> _isElevated;
    private readonly Func<string?> _packageFamilyName;

    internal SessionLaunchService(
        Func<ProcessStartInfo, Process?>? startProcess = null,
        Func<string, string, bool>? executeInExplorer = null,
        Func<string, bool>? activatePackagedApplication = null,
        Func<bool?>? isElevated = null,
        Func<string?>? packageFamilyName = null,
        Func<string, Task<SessionLaunchResult>>? activatePackagedApplicationAsAdministrator = null)
    {
        _startProcess = startProcess ?? Process.Start;
        _executeInExplorer = executeInExplorer ?? ExecuteInExplorer;
        _activatePackagedApplication = activatePackagedApplication ?? ActivatePackagedApplication;
        _activatePackagedApplicationAsAdministrator = activatePackagedApplicationAsAdministrator ?? ActivatePackagedApplicationAsAdministrator;
        _isElevated = isElevated ?? CurrentProcessElevation.TryGetIsElevated;
        _packageFamilyName = packageFamilyName ?? ExternalProcessPathContract.TryGetCurrentPackageFamilyName;
    }

    internal async Task<SessionLaunchResult> LaunchScriptDeskAsync(bool administrator)
    {
        try
        {
            var packageFamilyName = _packageFamilyName();
            if (!string.IsNullOrWhiteSpace(packageFamilyName))
            {
                var aumid = $"{packageFamilyName}!{PackagedApplicationId}";
                if (administrator)
                    return await RequestPackagedAdministratorActivationAsync(aumid).ConfigureAwait(true);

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
        => exception switch
        {
            Win32Exception win32 => win32.NativeErrorCode == 1223,
            COMException com => unchecked((uint)com.HResult) == 0x800704C7,
            _ => false
        };

    private async Task<SessionLaunchResult> RequestPackagedAdministratorActivationAsync(string aumid)
    {
        try
        {
            return await _activatePackagedApplicationAsAdministrator(aumid).ConfigureAwait(false);
        }
        catch (Win32Exception ex) when (IsUacCancellation(ex))
        {
            return SessionLaunchResult.Failed("Windows elevation was cancelled. No new session was started.", wasCancelled: true);
        }
        catch (COMException ex) when (IsUacCancellation(ex))
        {
            return SessionLaunchResult.Failed("Windows elevation was cancelled. No new session was started.", wasCancelled: true);
        }
        catch (NotSupportedException ex)
        {
            return SessionLaunchResult.Failed(
                $"{ex.Message} {PackagedAdministratorGuidance}");
        }
        catch (Exception ex)
        {
            return SessionLaunchResult.Failed(
                $"Windows rejected the packaged administrator activation request: {ex.Message} {PackagedAdministratorGuidance}");
        }
    }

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

    private static Task<SessionLaunchResult> ActivatePackagedApplicationAsAdministrator(string aumid)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Task.FromException<SessionLaunchResult>(new NotSupportedException("Windows Shell activation is only available on Windows."));
        }

        var completion = new TaskCompletionSource<SessionLaunchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.TrySetResult(ActivatePackagedApplicationAsAdministratorOnSta(aumid));
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        })
        {
            IsBackground = true,
            Name = "ScriptDesk packaged administrator activation"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static SessionLaunchResult ActivatePackagedApplicationAsAdministratorOnSta(string aumid)
    {
        object? shell = null;
        object? appsFolder = null;
        object? app = null;
        object? verbs = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application", throwOnError: true)!;
            shell = Activator.CreateInstance(shellType)
                ?? throw new COMException("Windows Shell did not create the Shell.Application object.");
            appsFolder = ((dynamic)shell).Namespace("shell:AppsFolder")
                ?? throw new NotSupportedException("Windows could not open the registered applications folder.");
            app = ((dynamic)appsFolder).ParseName(aumid)
                ?? throw new NotSupportedException("The registered ScriptDesk application was not found in shell:AppsFolder.");
            verbs = ((dynamic)app).Verbs()
                ?? throw new NotSupportedException("The registered ScriptDesk application does not expose Shell operations.");

            var count = Convert.ToInt32(((dynamic)verbs).Count, CultureInfo.InvariantCulture);
            for (var index = 0; index < count; index++)
            {
                object? verb = null;
                try
                {
                    verb = ((dynamic)verbs).Item(index);
                    if (verb is null)
                        continue;

                    var name = Convert.ToString(((dynamic)verb).Name, CultureInfo.CurrentCulture) ?? string.Empty;
                    if (!IsEnglishAdministratorVerb(name))
                        continue;

                    ((dynamic)verb).DoIt();
                    return SessionLaunchResult.ActivationSubmitted(
                        "Windows accepted the packaged administrator activation request. The resulting process identity and elevation state were not confirmed.");
                }
                finally
                {
                    ReleaseComObject(verb);
                }
            }

            throw new NotSupportedException(
                "Windows did not expose an identifiable Run as administrator operation for the registered ScriptDesk application. The Shell operation name may be localized. Use the Windows Start menu to run PS7 ScriptDesk as administrator.");
        }
        finally
        {
            ReleaseComObject(verbs);
            ReleaseComObject(app);
            ReleaseComObject(appsFolder);
            ReleaseComObject(shell);
        }
    }

    internal static bool IsEnglishAdministratorVerb(string name)
        => string.Equals(name.Replace("&", string.Empty, StringComparison.Ordinal).Trim(), "Run as administrator", StringComparison.OrdinalIgnoreCase);

    private static void ReleaseComObject(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
            Marshal.FinalReleaseComObject(value);
    }

    private static (int? ProcessId, bool? IsElevated) TryGetProcessIdentity(IntPtr processHandle)
    {
        var processId = GetProcessId(processHandle);
        if (processId == 0)
            return (null, null);

        if (!OpenProcessToken(processHandle, TokenQuery, out var tokenHandle))
            return ((int)processId, null);

        using (tokenHandle)
        {
            return GetTokenInformation(
                tokenHandle,
                TokenElevationInformation,
                out var elevation,
                (uint)Marshal.SizeOf<TokenElevation>(),
                out _)
                ? ((int)processId, elevation.TokenIsElevated != 0)
                : ((int)processId, null);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenElevation
    {
        public uint TokenIsElevated;
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern uint GetProcessId(IntPtr process);

    [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out SafeAccessTokenHandle tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        SafeAccessTokenHandle tokenHandle,
        int tokenInformationClass,
        out TokenElevation tokenInformation,
        uint tokenInformationLength,
        out uint returnLength);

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

internal sealed record SessionLaunchResult(bool Succeeded, string Message, bool WasCancelled = false, int? ProcessId = null, bool? IsElevated = null, bool ActivationRequestSubmitted = false)
{
    internal static SessionLaunchResult Started(string message, int? processId = null, bool? isElevated = null)
        => new(true, message, ProcessId: processId, IsElevated: isElevated);
    internal static SessionLaunchResult Failed(string message, bool wasCancelled = false) => new(false, message, wasCancelled);
    internal static SessionLaunchResult ActivationSubmitted(string message) => new(true, message, ActivationRequestSubmitted: true);
    internal static SessionLaunchResult FromException(Exception exception, bool cancelled)
        => Failed(cancelled
            ? "Windows elevation was cancelled. No new session was started."
            : $"Windows could not start the requested session: {exception.Message}", cancelled);
}

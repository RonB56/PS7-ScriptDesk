using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using PS7ScriptDesk.Shell.Services;

namespace PS7ScriptDesk.Tests;

public sealed class SessionLaunchServiceTests
{
    [Fact]
    public void PowerShellLaunchUsesOnlyTheSelectedAbsoluteRuntimeAndNativeStartup()
    {
        var runtime = Path.GetFullPath(Environment.ProcessPath!);
        ProcessStartInfo? observed = null;
        var service = new SessionLaunchService(
            startProcess: info => { observed = info; return new Process(); },
            isElevated: () => false,
            packageFamilyName: () => null);

        var result = service.LaunchPowerShell(runtime, administrator: false);

        Assert.True(result.Succeeded);
        Assert.NotNull(observed);
        Assert.Equal(runtime, observed.FileName);
        Assert.Empty(observed.ArgumentList);
        Assert.True(observed.UseShellExecute);
        Assert.Equal(Path.GetDirectoryName(runtime), observed.WorkingDirectory);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "runas")]
    public async Task DevelopmentScriptDeskLaunchUsesCurrentExecutableAndRequestedShellVerb(bool administrator, string expectedVerb)
    {
        var executable = Path.GetFullPath(Environment.ProcessPath!);
        ProcessStartInfo? observed = null;
        var service = new SessionLaunchService(
            startProcess: info => { observed = info; return new Process(); },
            isElevated: () => false,
            packageFamilyName: () => null);

        var result = await service.LaunchScriptDeskAsync(administrator);

        Assert.True(result.Succeeded);
        Assert.NotNull(observed);
        Assert.Equal(executable, observed.FileName);
        Assert.Equal(expectedVerb, observed.Verb);
        Assert.Empty(observed.ArgumentList);
        Assert.True(observed.UseShellExecute);
        Assert.Equal(Path.GetDirectoryName(executable), observed.WorkingDirectory);
    }

    [Fact]
    public void MissingSelectedRuntimeDoesNotFallBackToPathOrStartAnything()
    {
        var attempted = false;
        var service = new SessionLaunchService(
            startProcess: _ => { attempted = true; return new Process(); },
            isElevated: () => false,
            packageFamilyName: () => null);

        var result = service.LaunchPowerShell(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "pwsh.exe"), administrator: false);

        Assert.False(result.Succeeded);
        Assert.Contains("selected PowerShell runtime", result.Message);
        Assert.False(attempted);
    }

    [Fact]
    public void AdministratorLaunchUsesRunAsAndReportsUacCancellation()
    {
        ProcessStartInfo? observed = null;
        var service = new SessionLaunchService(
            startProcess: info => { observed = info; return new Process(); },
            isElevated: () => false,
            packageFamilyName: () => null);

        var accepted = service.LaunchPowerShell(Environment.ProcessPath, administrator: true);

        Assert.True(accepted.Succeeded);
        Assert.Equal("runas", observed!.Verb);

        var cancelledService = new SessionLaunchService(
            startProcess: _ => throw new Win32Exception(1223),
            isElevated: () => false,
            packageFamilyName: () => null);
        var cancelled = cancelledService.LaunchPowerShell(Environment.ProcessPath, administrator: true);

        Assert.False(cancelled.Succeeded);
        Assert.True(cancelled.WasCancelled);
        Assert.Contains("cancelled", cancelled.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OrdinaryLaunchFailureReturnsClearResultWithoutChangingTheLaunchRequest()
    {
        var service = new SessionLaunchService(
            startProcess: _ => throw new Win32Exception(5, "controlled access failure"),
            isElevated: () => false,
            packageFamilyName: () => null);

        var result = service.LaunchPowerShell(Environment.ProcessPath, administrator: false);

        Assert.False(result.Succeeded);
        Assert.False(result.WasCancelled);
        Assert.Contains("controlled access failure", result.Message);
    }

    [Fact]
    public async Task UnelevatedLaunchFromElevatedParentUsesExplorerAndNeverStartsElevatedChild()
    {
        var explorerRequested = false;
        var childStarted = false;
        var service = new SessionLaunchService(
            startProcess: _ => { childStarted = true; return new Process(); },
            executeInExplorer: (path, arguments) =>
            {
                explorerRequested = path == Environment.ProcessPath && arguments.Length == 0;
                return explorerRequested;
            },
            isElevated: () => true,
            packageFamilyName: () => null);

        var result = await service.LaunchScriptDeskAsync(administrator: false);

        Assert.True(result.Succeeded);
        Assert.True(explorerRequested);
        Assert.False(childStarted);
    }

    [Fact]
    public async Task PackagedAdministratorLaunchUsesRegisteredShellItemAndRunAsVerb()
    {
        var processStarted = false;
        var normalActivationAttempted = false;
        var explorerActivationAttempted = false;
        string? observedAumid = null;
        var operationCalled = false;
        var service = new SessionLaunchService(
            startProcess: _ => { processStarted = true; return new Process(); },
            executeInExplorer: (_, _) => { explorerActivationAttempted = true; return true; },
            activatePackagedApplication: _ => { normalActivationAttempted = true; return true; },
            isElevated: () => false,
            packageFamilyName: () => "Example.Package_family",
            activatePackagedApplicationAsAdministrator: aumid =>
            {
                observedAumid = aumid;
                operationCalled = true;
                return Task.FromResult(SessionLaunchResult.ActivationSubmitted("Windows accepted the activation request."));
            });

        var result = await service.LaunchScriptDeskAsync(administrator: true);

        Assert.True(result.Succeeded);
        Assert.True(result.ActivationRequestSubmitted);
        Assert.Null(result.ProcessId);
        Assert.Null(result.IsElevated);
        Assert.Equal("Example.Package_family!App", observedAumid);
        Assert.True(operationCalled);
        Assert.False(processStarted);
        Assert.False(normalActivationAttempted);
        Assert.False(explorerActivationAttempted);
    }

    [Fact]
    public async Task PackagedAdministratorWindowsRejectionProvidesStartMenuGuidanceWithoutFallback()
    {
        var fallbackAttempted = false;
        var service = new SessionLaunchService(
            startProcess: _ => { fallbackAttempted = true; return new Process(); },
            executeInExplorer: (_, _) => { fallbackAttempted = true; return true; },
            activatePackagedApplication: _ => { fallbackAttempted = true; return true; },
            isElevated: () => false,
            packageFamilyName: () => "Example.Package_family",
            activatePackagedApplicationAsAdministrator: _ => throw new Win32Exception(5, "Access is denied."));

        var result = await service.LaunchScriptDeskAsync(administrator: true);

        Assert.False(result.Succeeded);
        Assert.False(result.WasCancelled);
        Assert.Contains("Windows rejected", result.Message, StringComparison.Ordinal);
        Assert.Contains("Start menu", result.Message, StringComparison.Ordinal);
        Assert.Contains("Run as administrator", result.Message, StringComparison.Ordinal);
        Assert.False(fallbackAttempted);
    }

    [Fact]
    public async Task PackagedAdministratorUnsupportedShellOperationProvidesStartMenuGuidance()
    {
        var service = new SessionLaunchService(
            isElevated: () => false,
            packageFamilyName: () => "Example.Package_family",
            activatePackagedApplicationAsAdministrator: _ => throw new NotSupportedException("Windows did not expose an identifiable Run as administrator operation."));

        var result = await service.LaunchScriptDeskAsync(administrator: true);

        Assert.False(result.Succeeded);
        Assert.Contains("did not expose an identifiable Run as administrator operation", result.Message, StringComparison.Ordinal);
        Assert.Contains("Run as administrator", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PackagedAdministratorUacCancellationDoesNotFallBackToNormalActivation()
    {
        var normalActivationAttempted = false;
        var service = new SessionLaunchService(
            activatePackagedApplication: _ => { normalActivationAttempted = true; return true; },
            isElevated: () => false,
            packageFamilyName: () => "Example.Package_family",
            activatePackagedApplicationAsAdministrator: _ => throw new Win32Exception(1223, "The operation was canceled."));

        var result = await service.LaunchScriptDeskAsync(administrator: true);

        Assert.False(result.Succeeded);
        Assert.True(result.WasCancelled);
        Assert.Contains("cancelled", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(normalActivationAttempted);
    }

    [Fact]
    public async Task NormalPackagedLaunchUsesPackageActivationIdentity()
    {
        string? observedAumid = null;
        var service = new SessionLaunchService(
            activatePackagedApplication: aumid => { observedAumid = aumid; return true; },
            isElevated: () => false,
            packageFamilyName: () => "Example.Package_family");

        var result = await service.LaunchScriptDeskAsync(administrator: false);

        Assert.True(result.Succeeded);
        Assert.Equal("Example.Package_family!App", observedAumid);
    }

    [Fact]
    public async Task NormalPackagedLaunchFromElevatedParentUsesUnelevatedExplorerWithSameIdentity()
    {
        string? observedPath = null;
        string? observedArguments = null;
        var activationManagerCalled = false;
        var service = new SessionLaunchService(
            executeInExplorer: (path, arguments) =>
            {
                observedPath = path;
                observedArguments = arguments;
                return true;
            },
            activatePackagedApplication: _ => { activationManagerCalled = true; return true; },
            isElevated: () => true,
            packageFamilyName: () => "Example.Package_family");

        var result = await service.LaunchScriptDeskAsync(administrator: false);

        Assert.True(result.Succeeded);
        Assert.Equal("explorer.exe", observedPath);
        Assert.Equal("shell:AppsFolder\\Example.Package_family!App", observedArguments);
        Assert.False(activationManagerCalled);
    }

    [Fact]
    public async Task PackagedAdministratorMissingRegistrationProvidesStartMenuGuidanceWithoutFallback()
    {
        var fallbackAttempted = false;
        var service = new SessionLaunchService(
            startProcess: _ => { fallbackAttempted = true; return new Process(); },
            activatePackagedApplication: _ => { fallbackAttempted = true; return true; },
            isElevated: () => false,
            packageFamilyName: () => "Example.Package_family",
            activatePackagedApplicationAsAdministrator: _ => throw new NotSupportedException("The registered ScriptDesk application was not found in shell:AppsFolder."));

        var result = await service.LaunchScriptDeskAsync(administrator: true);

        Assert.False(result.Succeeded);
        Assert.False(result.ActivationRequestSubmitted);
        Assert.Contains("registered ScriptDesk application", result.Message, StringComparison.Ordinal);
        Assert.Contains("Start menu", result.Message, StringComparison.Ordinal);
        Assert.False(fallbackAttempted);
    }

    [Fact]
    public async Task PackagedAdministratorComFailureIsReportedWithoutFallback()
    {
        var fallbackAttempted = false;
        var service = new SessionLaunchService(
            startProcess: _ => { fallbackAttempted = true; return new Process(); },
            activatePackagedApplication: _ => { fallbackAttempted = true; return true; },
            isElevated: () => false,
            packageFamilyName: () => "Example.Package_family",
            activatePackagedApplicationAsAdministrator: _ => throw new COMException("Controlled COM failure."));

        var result = await service.LaunchScriptDeskAsync(administrator: true);

        Assert.False(result.Succeeded);
        Assert.Contains("Windows rejected", result.Message, StringComparison.Ordinal);
        Assert.Contains("Controlled COM failure", result.Message, StringComparison.Ordinal);
        Assert.False(fallbackAttempted);
    }

    [Fact]
    public void AdministratorVerbIdentificationUsesOnlyTheSupportedEnglishDisplayName()
    {
        Assert.True(SessionLaunchService.IsEnglishAdministratorVerb("Run as administrator"));
        Assert.True(SessionLaunchService.IsEnglishAdministratorVerb("&Run as administrator"));
        Assert.False(SessionLaunchService.IsEnglishAdministratorVerb("Open"));
        Assert.False(SessionLaunchService.IsEnglishAdministratorVerb("Exécuter en tant qu’administrateur"));
    }

    [Fact]
    public async Task PackagedAdministratorComUacCancellationIsReportedWithoutFallback()
    {
        var normalActivationAttempted = false;
        var service = new SessionLaunchService(
            activatePackagedApplication: _ => { normalActivationAttempted = true; return true; },
            isElevated: () => false,
            packageFamilyName: () => "Example.Package_family",
            activatePackagedApplicationAsAdministrator: _ => throw new COMException("Cancelled", unchecked((int)0x800704C7)));

        var result = await service.LaunchScriptDeskAsync(administrator: true);

        Assert.False(result.Succeeded);
        Assert.True(result.WasCancelled);
        Assert.False(result.ActivationRequestSubmitted);
        Assert.False(normalActivationAttempted);
    }

    [Fact]
    public void NativeProcessIdentityQueryReturnsProcessIdAndElevationStateWhenAvailable()
    {
        using var process = Process.GetCurrentProcess();
        var query = typeof(SessionLaunchService).GetMethod("TryGetProcessIdentity", BindingFlags.NonPublic | BindingFlags.Static)!;

        var identity = ((int? ProcessId, bool? IsElevated))query.Invoke(null, [process.Handle])!;

        Assert.Equal(Environment.ProcessId, identity.ProcessId);
        Assert.NotNull(identity.IsElevated);
    }
}

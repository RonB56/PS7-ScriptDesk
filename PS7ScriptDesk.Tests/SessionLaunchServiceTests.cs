using System.ComponentModel;
using System.Diagnostics;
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
    public void UnelevatedLaunchFromElevatedParentUsesExplorerAndNeverStartsElevatedChild()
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

        var result = service.LaunchScriptDesk(administrator: false);

        Assert.True(result.Succeeded);
        Assert.True(explorerRequested);
        Assert.False(childStarted);
    }

    [Fact]
    public void PackagedAdministratorLaunchIsBlockedWithoutChangingPackageIdentity()
    {
        var processStarted = false;
        var activationAttempted = false;
        var service = new SessionLaunchService(
            startProcess: _ => { processStarted = true; return new Process(); },
            activatePackagedApplication: _ => { activationAttempted = true; return true; },
            isElevated: () => false,
            packageFamilyName: () => "Example.Package_family");

        var result = service.LaunchScriptDesk(administrator: true);

        Assert.False(result.Succeeded);
        Assert.Contains("runFullTrust", result.Message);
        Assert.False(processStarted);
        Assert.False(activationAttempted);
    }

    [Fact]
    public void NormalPackagedLaunchUsesPackageActivationIdentity()
    {
        string? observedAumid = null;
        var service = new SessionLaunchService(
            activatePackagedApplication: aumid => { observedAumid = aumid; return true; },
            isElevated: () => false,
            packageFamilyName: () => "Example.Package_family");

        var result = service.LaunchScriptDesk(administrator: false);

        Assert.True(result.Succeeded);
        Assert.Equal("Example.Package_family!App", observedAumid);
    }
}

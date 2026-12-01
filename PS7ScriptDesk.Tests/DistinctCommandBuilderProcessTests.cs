using System.ComponentModel;
using System.Diagnostics;
using PS7ScriptDesk.Shell.Features.CommandBuilder;

namespace PS7ScriptDesk.Tests;

public sealed class DistinctCommandBuilderProcessTests
{
    [Fact]
    public void MissingConfiguredExecutableIsUnavailableWithoutAttemptingLaunch()
    {
        var startAttempted = false;
        using var launcher = new DistinctCommandBuilderProcess(_ =>
        {
            startAttempted = true;
            return null;
        });
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "pwsh.exe");

        Assert.False(launcher.CanLaunch(missing));
        Assert.False(launcher.TryStart(missing, out var failure));
        Assert.Contains("unavailable", failure);
        Assert.False(startAttempted);
    }

    [Fact]
    public void StartInfoUsesConfiguredExecutableNativeArgumentsAndReducedEnvironment()
    {
        var secretName = "SCRIPT_DESK_TEST_SECRET_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(secretName, "test-only");
        try
        {
            var path = Environment.ProcessPath!;
            var startInfo = DistinctCommandBuilderProcess.CreateStartInfo(path);

            Assert.Equal(path, startInfo.FileName);
            Assert.Equal(new[] { "-NoLogo", "-NoProfile", "-STA", "-Command", "Show-Command -PassThru" }, startInfo.ArgumentList);
            Assert.False(startInfo.UseShellExecute);
            Assert.True(startInfo.CreateNoWindow);
            Assert.Equal(ProcessWindowStyle.Hidden, startInfo.WindowStyle);
            Assert.False(startInfo.Environment.ContainsKey(secretName));
            Assert.Contains("PSModulePath", startInfo.Environment.Keys);
        }
        finally
        {
            Environment.SetEnvironmentVariable(secretName, null);
        }
    }

    [Fact]
    public void StartFailureRestoresAvailabilityAndReportsFailure()
    {
        using var launcher = new DistinctCommandBuilderProcess(_ => throw new Win32Exception("controlled launch failure"));
        var executable = Environment.ProcessPath!;

        Assert.True(launcher.CanLaunch(executable));
        Assert.False(launcher.TryStart(executable, out var failure));
        Assert.Contains("controlled launch failure", failure);
        Assert.False(launcher.IsRunning);
        Assert.True(launcher.CanLaunch(executable));
    }

    [Fact]
    public async Task DuplicateLaunchIsRejectedAndNaturalExitRestoresAvailability()
    {
        using var exited = new ManualResetEventSlim();
        using var launcher = new DistinctCommandBuilderProcess(_ => Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "cmd.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            Arguments = "/c timeout /t 2 /nobreak > nul & exit /b 7"
        }));
        launcher.AvailabilityChanged += (_, _) =>
        {
            if (!launcher.IsRunning) exited.Set();
        };
        var executable = Environment.ProcessPath!;

        Assert.True(launcher.TryStart(executable, out var failure), failure);
        Assert.False(launcher.CanLaunch(executable));
        Assert.False(launcher.TryStart(executable, out failure));
        Assert.Contains("already open", failure);
        Assert.True(await Task.Run(() => exited.Wait(TimeSpan.FromSeconds(8))));
        Assert.False(launcher.IsRunning);
        Assert.Equal(7, launcher.LastExitCode);
        Assert.True(launcher.CanLaunch(executable));
    }
}

using System.Text;
using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.PowerShell.Services;

namespace PS7ScriptDesk.Tests;

[Collection(PsesOwnedSessionEnvironmentCollection.Name)]
public sealed class NativeClearScreenProductionIntegrationTests
{
    [Fact(Timeout = 240_000)]
    public async Task NativeClearPreservesEditingAndSharedExecutionAcrossMixedCycles()
    {
        var executable = Environment.GetEnvironmentVariable("PS7SCRIPT_DESK_TEST_PWSH")
            ?? throw new InvalidOperationException("An identity-verified PowerShell runtime is required.");
        var runtime = new PowerShellRuntimeInfo("PowerShell 7", "Core", "7.x", new Version(7, 0),
            "x64", executable, "NativeClearIntegration", true, false, true, true);
        using var service = new PsesOwnedInteractiveSessionService(
            new ExperimentalRunFileBridgeFeatureGate(false),
            new ExperimentalRunSelectionBridgeFeatureGate(true),
            editorBridgeFeatureGate: null, loadProfilesAtStartup: false,
            externalProcessDataRootResolver: TestRepositoryPaths.CreatePsesDataRoot);
        var sync = new object();
        var output = new StringBuilder();
        using var changed = new SemaphoreSlim(0);
        service.RawOutputReceived += (_, text) =>
        {
            lock (sync)
            {
                output.Append(text);
                if (output.Length > 131072) output.Remove(0, output.Length - 65536);
            }
            changed.Release();
        };
        async Task WaitForText(string text)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (true)
            {
                lock (sync)
                    if (output.ToString().Contains(text, StringComparison.Ordinal)) return;
                await changed.WaitAsync(timeout.Token);
            }
        }
        async Task RunCommand(string command)
        {
            var id = Guid.NewGuid();
            var completion = new TaskCompletionSource<LiveConsoleCommandCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Completed(LiveConsoleCommandCompletion value)
            {
                if (value.RequestId == id) completion.TrySetResult(value);
            }
            service.InteractiveCommandCompleted += Completed;
            try
            {
                var submitted = await service.ExecuteConsoleCommandAsync(command, _ => { }, id);
                Assert.Equal(LiveConsoleCommandOutcome.Submitted, submitted.Outcome);
                await completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
            }
            finally { service.InteractiveCommandCompleted -= Completed; }
        }
        try
        {
            await service.StartSessionAsync(runtime, _ => { }, Environment.CurrentDirectory)
                .WaitAsync(TimeSpan.FromSeconds(45));
            var pid = service.ProcessId;
            var generation = service.SessionGeneration;
            await RunCommand("$global:NativeClearValue = 73; $global:NativeClearDirectory = (Get-Location).Path");
            for (var cycle = 0; cycle < 12; cycle++)
            {
                var marker = Guid.NewGuid();
                Assert.True(await service.RequestNativeClearAsync(marker, generation, CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(15)));
                await WaitForText("ScriptDeskClear;" + marker.ToString("N"));
                var second = Guid.NewGuid();
                Assert.True(await service.RequestNativeClearAsync(second, generation, CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(15)));
                await WaitForText("ScriptDeskClear;" + second.ToString("N"));
                var result = await service.ExecuteStructuredScriptAsync(Guid.NewGuid(), generation,
                    "Native clear selection", "Write-Output ('EDITOR_' + $global:NativeClearValue)",
                    true, _ => { }, CancellationToken.None, mode: EditorExecutionMode.RunSelection,
                    directRunSelectionApproved: true).WaitAsync(TimeSpan.FromSeconds(30));
                Assert.Equal(EditorExecutionStatus.Completed, result.Status);
                await WaitForText("EDITOR_73");
                await RunCommand("1..3 | ForEach-Object { Write-Output ('LINE_' + $_) }");
                Assert.Equal(pid, service.ProcessId);
                Assert.Equal(generation, service.SessionGeneration);
            }
            await RunCommand("Write-Output ('STATE_' + $global:NativeClearValue + '|' + ((Get-Location).Path -eq $global:NativeClearDirectory))");
            await WaitForText("STATE_73|True");
        }
        finally { await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using PS7ScriptDesk.Application.Diagnostics;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.PowerShell.Services;
using PS7ScriptDesk.Shell.Debug;

namespace PS7ScriptDesk.Tests;

[Collection(PsesOwnedSessionEnvironmentCollection.Name)]
public sealed class AzPsesDapProductionIntegrationTests
{
    [Fact(Timeout = 150_000)]
    public async Task SameFileBreakpoint_StopRunDebugAgainAndNaturalRun_PreservesAuthoritativeSession()
    {
        Assert.False(DeveloperDiagnostics.IsEnabled, "This regression must run with developer diagnostics disabled.");
        var runtime = FindRuntime() ?? throw new InvalidOperationException("An explicit production PowerShell runtime is required.");
        var root = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT")
            ?? throw new InvalidOperationException("The production PSES root is required.");
        Assert.True(File.Exists(Path.Combine(root, "PowerShellEditorServices", "Start-EditorServices.ps1")));
        var fixtureRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY")
            ?? throw new InvalidOperationException("A task-local fixture directory is required.");
        Assert.True(Path.IsPathFullyQualified(fixtureRoot));
        var directory = Directory.CreateDirectory(Path.Combine(fixtureRoot, $"r8-same-file-{Guid.NewGuid():N}"));
        var scriptPath = Path.Combine(directory.FullName, "r8-debug.ps1");
        var script = "function Get-R8DebugValue {\n" +
            "    param([int]$InputValue)\n" +
            "    $result = $InputValue * 2\n" +
            "    return $result\n" +
            "}\n\n" +
            "$testValue = 21\n" +
            "Write-Host 'R8_DEBUG_START'\n" +
            "$answer = Get-R8DebugValue -InputValue $testValue\n" +
            "Write-Host \"R8_DEBUG_RESULT=$answer\"\n" +
            "Write-Host 'R8_DEBUG_END'\n";
        await File.WriteAllTextAsync(scriptPath, script);
        var breakpointDefinition = new DebugBreakpointInfo(scriptPath, 3);
        var output = new ConcurrentQueue<string>();
        var completionEvents = new ConcurrentQueue<Guid>();
        using var service = new PsesOwnedInteractiveSessionService(
            experimentalRunFileBridge: null, experimentalRunSelectionBridge: null,
            editorBridgeFeatureGate: null, loadProfilesAtStartup: false,
            externalProcessDataRootResolver: TestRepositoryPaths.CreatePsesDataRoot);
        var evidence = new List<object>();
        try
        {
            service.SetRuntimeSessionIdentity(Guid.NewGuid(), generation: 1);
            await service.StartSessionAsync(runtime, record => output.Enqueue(record.Text), directory.FullName)
                .WaitAsync(TimeSpan.FromSeconds(45));
            var processId = service.ProcessId ?? throw new InvalidOperationException("No authoritative PowerShell PID.");
            var terminalGeneration = service.SessionGeneration;
            var identityPath = Path.Combine(directory.FullName, "runtime-identity.json");
            var identityScript =
                "$assemblies = @([AppDomain]::CurrentDomain.GetAssemblies() | Where-Object { $_.GetName().Name -like 'Microsoft.PowerShell.EditorServices*' } | ForEach-Object { " +
                "[pscustomobject]@{ Name = $_.GetName().Name; Version = $_.GetName().Version.ToString(); Location = $_.Location; SHA256 = (Get-FileHash -LiteralPath $_.Location -Algorithm SHA256).Hash } }); " +
                "$identity = [pscustomobject]@{ PowerShellVersion = $PSVersionTable.PSVersion.ToString(); ExecutablePath = (Get-Process -Id $PID).Path; " +
                "ProcessId = $PID; HostInstanceId = $Host.InstanceId.ToString(); RunspaceInstanceId = [runspace]::DefaultRunspace.InstanceId.ToString(); Assemblies = $assemblies }; " +
                "$identity | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath " + QuoteForPowerShell(identityPath) +
                "; Write-Output 'R8_IDENTITY_READY'";
            var identityCommand = await service.ExecuteConsoleCommandAsync(identityScript, record => output.Enqueue(record.Text))
                .WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(LiveConsoleCommandOutcome.Submitted, identityCommand.Outcome);
            await WaitForAsync(() => File.Exists(identityPath) && TerminalContainsMarkerLine(output, "R8_IDENTITY_READY"),
                TimeSpan.FromSeconds(15));
            using (var identityDocument = JsonDocument.Parse(await File.ReadAllTextAsync(identityPath)))
            {
                var identity = identityDocument.RootElement;
                Assert.Equal("7.7.1", identity.GetProperty("PowerShellVersion").GetString());
                Assert.Equal(runtime.ExecutablePath, identity.GetProperty("ExecutablePath").GetString(), ignoreCase: true);
                Assert.Equal(processId, identity.GetProperty("ProcessId").GetInt32());
                Assert.NotEqual(Guid.Empty, Guid.Parse(identity.GetProperty("HostInstanceId").GetString()!));
                Assert.NotEqual(Guid.Empty, Guid.Parse(identity.GetProperty("RunspaceInstanceId").GetString()!));
                Assert.NotEmpty(identity.GetProperty("Assemblies").EnumerateArray());
                evidence.Add(new { stage = "actual-runtime-identity", identity = identity.Clone() });
            }
            var gate = new EditorExecutionFeatureGate(true);
            var adapter = new AuthoritativeSessionStructuredExecutionAdapter(service, gate);
            var backend = new AuthoritativeSessionStructuredExecutionBackend(adapter);
            var coordinator = new EditorExecutionCoordinator(new IEditorExecutionBackend[] { backend }, gate,
                ExecutionBackendAvailability.Available, new PowerShellExecutionRequestClassifier());
            coordinator.EventPublished += value =>
            {
                if (value.Kind == EditorExecutionEventKind.Completed) completionEvents.Enqueue(value.RequestId);
            };

            async Task RunSameFileAsync(string stage)
            {
                var request = new EditorExecutionRequest(Guid.NewGuid(), service.SessionGeneration,
                    EditorExecutionMode.ScriptCall, "r8-debug.ps1", script, SavedScriptPath: scriptPath,
                    IsSavedClean: true, WorkingDirectory: directory.FullName, ExecuteInCurrentScope: false);
                var before = CountTerminalMarkerLines(output, "R8_DEBUG_END");
                var outputCountBefore = output.Count;
                var result = await coordinator.ExecuteAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
                await WaitForAsync(() => CountTerminalMarkerLines(output, "R8_DEBUG_END") > before, TimeSpan.FromSeconds(10));
                var completionCount = completionEvents.Count(id => id == request.RequestId);
                var unexpectedPromptCount = output.Skip(outputCountBefore)
                    .Count(text => text.Contains("[DBG]", StringComparison.Ordinal));
                evidence.Add(new { stage, result = result.Status.ToString(),
                    completionCount, endCount = CountTerminalMarkerLines(output, "R8_DEBUG_END"),
                    unexpectedPromptCount, processId = service.ProcessId, terminalGeneration = service.SessionGeneration });
                Assert.Equal(EditorExecutionStatus.Completed, result.Status);
                Assert.Equal(1, completionCount);
                Assert.Equal(1, CountTerminalMarkerLines(output, "R8_DEBUG_END") - before);
                Assert.True(TerminalContainsMarkerLine(output, "R8_DEBUG_RESULT=42"));
                Assert.Equal(processId, service.ProcessId);
                Assert.Equal(terminalGeneration, service.SessionGeneration);
                Assert.Equal(0, unexpectedPromptCount);
            }

            async Task VerifyInventoryEmptyAsync(string stage)
            {
                var marker = $"R8_BP_COUNT_{stage}=";
                var requestId = Guid.NewGuid();
                var completion = new TaskCompletionSource<LiveConsoleCommandCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnCompleted(LiveConsoleCommandCompletion value)
                {
                    if (value.RequestId == requestId) completion.TrySetResult(value);
                }
                service.InteractiveCommandCompleted += OnCompleted;
                try
                {
                    var command = await service.ExecuteConsoleCommandAsync(
                        $"Write-Output ('{marker}' + @(Get-PSBreakpoint).Count)", record => output.Enqueue(record.Text), requestId)
                        .WaitAsync(TimeSpan.FromSeconds(15));
                    Assert.Equal(LiveConsoleCommandOutcome.Submitted, command.Outcome);
                    await WaitForAsync(() => TerminalContainsMarkerLine(output, marker + "0"), TimeSpan.FromSeconds(10));
                    await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    evidence.Add(new { stage, breakpointInventory = 0, processId = service.ProcessId });
                }
                finally
                {
                    service.InteractiveCommandCompleted -= OnCompleted;
                }
            }

            await RunSameFileAsync("before-debug-with-editor-definition");
            using (var debugger = new PsesDapDebugSession(service))
            {
                await debugger.StartAsync(runtime, scriptPath, new[] { breakpointDefinition });
                await WaitForAsync(() => debugger.CurrentState == DebugSessionState.Paused, TimeSpan.FromSeconds(30));
                Assert.Equal(DebuggerPauseReason.Breakpoint, debugger.CurrentPauseReason);
                var endBeforeStop = CountTerminalMarkerLines(output, "R8_DEBUG_END");
                Assert.True(await debugger.StopAsync().WaitAsync(TimeSpan.FromSeconds(20)));
                Assert.Equal(endBeforeStop, CountTerminalMarkerLines(output, "R8_DEBUG_END"));
                Assert.Equal(DebuggerLifecycleObservation.Terminated, service.GetDebuggerOwnershipSnapshot().State);
            }
            await VerifyInventoryEmptyAsync("after-stop");
            await RunSameFileAsync("after-stop");

            using (var debugger = new PsesDapDebugSession(service))
            {
                var recorder = new EventRecorder(debugger).Attach();
                await debugger.StartAsync(runtime, scriptPath, new[] { breakpointDefinition });
                await WaitForAsync(() => debugger.CurrentState == DebugSessionState.Paused, TimeSpan.FromSeconds(30));
                Assert.Equal(DebuggerPauseReason.Breakpoint, debugger.CurrentPauseReason);
                await debugger.ContinueAsync().WaitAsync(TimeSpan.FromSeconds(15));
                await recorder.WaitForSessionEndedAsync();
                Assert.True(await debugger.StopAsync().WaitAsync(TimeSpan.FromSeconds(20)));
            }
            await VerifyInventoryEmptyAsync("after-natural-completion");
            await RunSameFileAsync("after-natural-completion");
            Assert.Equal(processId, service.ProcessId);
            Assert.True(await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(15)));
        }
        finally
        {
            var evidencePath = ResolveProductionEvidencePath(nameof(SameFileBreakpoint_StopRunDebugAgainAndNaturalRun_PreservesAuthoritativeSession));
            if (!string.IsNullOrWhiteSpace(evidencePath))
                File.WriteAllText(evidencePath, JsonSerializer.Serialize(new
                {
                    test = nameof(SameFileBreakpoint_StopRunDebugAgainAndNaturalRun_PreservesAuthoritativeSession),
                    runtimePath = runtime.ExecutablePath, stages = evidence, processIdAfter = service.ProcessId,
                    terminalGenerationAfter = service.SessionGeneration
                }, new JsonSerializerOptions { WriteIndented = true }));
            try { await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(15)); } catch { }
            try { directory.Delete(recursive: true); } catch { }
        }
    }

    [Fact(Timeout = 90_000)]
    public async Task IdleShutdown_AdmitsExitAndStopsOwnedProcessWithoutFallback()
    {
        var runtime = FindRuntime() ?? throw new InvalidOperationException("An explicit production PowerShell runtime is required.");
        var root = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT")
            ?? throw new InvalidOperationException("The production PSES root is required.");
        Assert.True(File.Exists(Path.Combine(root, "PowerShellEditorServices", "Start-EditorServices.ps1")));
        var fixtureRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY")
            ?? throw new InvalidOperationException("A task-local fixture directory is required.");
        var directory = Directory.CreateDirectory(Path.Combine(fixtureRoot, $"r8-idle-shutdown-{Guid.NewGuid():N}"));
        var diagnosticDirectory = EnableProductionDeveloperDiagnostics();
        var diagnosticLog = Path.Combine(diagnosticDirectory!, "developer-diagnostics-readable.log");
        var traceId = Guid.NewGuid();
        var priorTraceId = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_R8_SHUTDOWN_TRACE_ID");
        var output = new ConcurrentQueue<string>();
        var taskLocalPsesDataRoot = Path.Combine(directory.FullName, "application-data");
        using var service = new PsesOwnedInteractiveSessionService(
            experimentalRunFileBridge: null,
            experimentalRunSelectionBridge: null,
            editorBridgeFeatureGate: null,
            loadProfilesAtStartup: false,
            externalProcessDataRootResolver: () => taskLocalPsesDataRoot);
        int? processId = null;
        bool? shutdownResult = null;
        bool outerProcessExited = false;
        string? cleanupError = null;
        string[] shutdownLines = [];
        string? shutdownTracePath = null;
        string[] shutdownTraceLines = [];
        try
        {
            service.SetRuntimeSessionIdentity(Guid.NewGuid(), generation: 1);
            Environment.SetEnvironmentVariable("PS7SCRIPTDESK_R8_SHUTDOWN_TRACE_ID", traceId.ToString("D"));
            try
            {
                await service.StartSessionAsync(runtime, record => output.Enqueue(record.Text), directory.FullName)
                    .WaitAsync(TimeSpan.FromSeconds(45));
            }
            finally
            {
                Environment.SetEnvironmentVariable("PS7SCRIPTDESK_R8_SHUTDOWN_TRACE_ID", priorTraceId);
            }
            processId = service.ProcessId ?? throw new InvalidOperationException("No authoritative PowerShell PID.");
            var traceDirectory = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_R8_SHUTDOWN_TRACE_DIRECTORY");
            if (!string.IsNullOrWhiteSpace(traceDirectory))
                shutdownTracePath = Path.Combine(traceDirectory, $"R8ShutdownTrace_{traceId:N}_{processId.Value}.log");
            using var ownedProcess = Process.GetProcessById(processId.Value);
            await WaitForAsync(() => service.IsInputWritable, TimeSpan.FromSeconds(10));
            shutdownResult = await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await ownedProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            outerProcessExited = true;
            string cmdletReturnedMarker = $"PS7SCRIPTDESK_R8_TRACE|{traceId:N}|{processId}|START_EDITOR_SERVICES_CMDLET_RETURNED";
            await WaitForAsync(() =>
                    string.Concat(output).Contains(cmdletReturnedMarker, StringComparison.Ordinal) ||
                    (!string.IsNullOrWhiteSpace(shutdownTracePath) && File.Exists(shutdownTracePath) &&
                        ReadSharedText(shutdownTracePath).Contains(cmdletReturnedMarker, StringComparison.Ordinal)),
                TimeSpan.FromSeconds(5));
            shutdownLines = ReadSharedText(diagnosticLog).Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
            string providerTraceText = string.Concat(output);
            string fileTraceText = !string.IsNullOrWhiteSpace(shutdownTracePath) && File.Exists(shutdownTracePath)
                ? ReadSharedText(shutdownTracePath)
                : string.Empty;
            string[] traceLines = (providerTraceText + Environment.NewLine + fileTraceText)
                .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
                .Where(line => line.Contains($"PS7SCRIPTDESK_R8_TRACE|{traceId:N}|{processId}|", StringComparison.Ordinal))
                .ToArray();
            Assert.True(shutdownResult.Value);
            Assert.Equal(PsesShutdownDisposition.Graceful, service.LastShutdownDisposition);
            Assert.True(ownedProcess.HasExited);
            Assert.False(service.IsSessionRunning);
            Assert.Contains(shutdownLines, line => line.Contains("Authoritative LSP shutdown initiated for the current owned session.", StringComparison.Ordinal));
            Assert.DoesNotContain(shutdownLines, line => line.Contains("EXIT_COMMAND_WRITE_", StringComparison.Ordinal));
            Assert.DoesNotContain(shutdownLines, line => line.Contains("Admitting the generation-bound synthetic keypress required to release PSES ReadKey during graceful shutdown.", StringComparison.Ordinal));
            Assert.Contains(shutdownLines, line => line.Contains("Authoritative LSP shutdown and exit messages were flushed.", StringComparison.Ordinal));
            Assert.Contains(traceLines, line => line.Contains("|OMNISHARP_EXIT_SIGNAL_OBSERVED", StringComparison.Ordinal));
            Assert.Contains(traceLines, line => line.Contains("|PSES_HOST_CANCELLATION_REQUESTED", StringComparison.Ordinal));
            Assert.Contains(traceLines, line => line.Contains("|PSES_HOST_READKEY_WAKEUP_REQUESTED", StringComparison.Ordinal));
            Assert.Contains(traceLines, line => line.Contains("|PSES_HOST_READKEY_RETURNED", StringComparison.Ordinal));
            Assert.Contains(traceLines, line => line.Contains("|PSES_HOST_READLINE_RETURNED", StringComparison.Ordinal));
            Assert.Contains(traceLines, line => line.Contains("|PSES_HOST_STOP_COMPLETED", StringComparison.Ordinal));
            Assert.Contains(traceLines, line => line.Contains("|LANGUAGE_SERVER_WAIT_FOR_EXIT_COMPLETED", StringComparison.Ordinal));
            Assert.Contains(traceLines, line => line.Contains("|EDITOR_BRIDGE_RESOURCES_DISPOSED", StringComparison.Ordinal));
            Assert.Contains(traceLines, line => line.Contains("|EDITOR_BRIDGE_DISPOSE_RETURNED", StringComparison.Ordinal));
            Assert.Contains(traceLines, line => line.Contains("|PSES_HOST_SHUTDOWN_COMPLETED", StringComparison.Ordinal));
            Assert.Contains(traceLines, line => line.Contains("|EDITOR_SERVICES_LANGUAGE_SERVER_WAIT_FOR_SHUTDOWN_COMPLETED", StringComparison.Ordinal));
            Assert.Contains(traceLines, line => line.Contains("|EDITOR_SERVICES_RUNNER_COMPLETED", StringComparison.Ordinal));
            Assert.Contains(traceLines, line => line.Contains("|EDITOR_SERVICES_LOADER_COMPLETED", StringComparison.Ordinal));
            Assert.Contains(traceLines, line => line.Contains("|START_EDITOR_SERVICES_TASK_COMPLETED", StringComparison.Ordinal));
            Assert.Contains(traceLines, line => line.Contains("|START_EDITOR_SERVICES_CMDLET_RETURNED", StringComparison.Ordinal));
            Assert.Contains(shutdownLines, line => line.Contains("Generation-bound outer PowerShell exit command was flushed after LSP shutdown.", StringComparison.Ordinal));
            Assert.Contains(shutdownLines, line => line.Contains("SHUTDOWN_END.", StringComparison.Ordinal));
            Assert.Contains(shutdownLines, line => line.Contains("Graceful owned-process wait completed.", StringComparison.Ordinal));
            Assert.DoesNotContain(shutdownLines, line => line.Contains("fallback termination", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (Exception ex) { cleanupError = ex.ToString(); }
            if (File.Exists(diagnosticLog))
                shutdownLines = ReadSharedText(diagnosticLog).Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
            if (!string.IsNullOrWhiteSpace(shutdownTracePath) && File.Exists(shutdownTracePath))
                shutdownTraceLines = ReadSharedText(shutdownTracePath).Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
            var evidencePath = ResolveProductionEvidencePath(nameof(IdleShutdown_AdmitsExitAndStopsOwnedProcessWithoutFallback));
            if (!string.IsNullOrWhiteSpace(evidencePath))
                File.WriteAllText(evidencePath, JsonSerializer.Serialize(new
                {
                    test = nameof(IdleShutdown_AdmitsExitAndStopsOwnedProcessWithoutFallback),
                    runtimePath = runtime.ExecutablePath, processId, shutdownResult,
                    outerProcessExited,
                    cleanupError,
                    traceId,
                    shutdownTracePath,
                    shutdownTrace = shutdownTraceLines,
                    providerTrace = string.Concat(output),
                    diagnosticSessionDirectory = diagnosticDirectory,
                    shutdownMessages = shutdownLines.Where(line => line.Contains("SHUTDOWN", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("EXIT_COMMAND", StringComparison.Ordinal) || line.Contains("synthetic keypress", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("Graceful owned-process", StringComparison.Ordinal)).ToArray(),
                    allDiagnosticLines = shutdownLines
                }, new JsonSerializerOptions { WriteIndented = true }));
            try { directory.Delete(recursive: true); } catch { }
        }
    }

    [Fact(Timeout = 90_000)]
    public async Task DebugStop_RecoversPromptAndPreservesAuthoritativeSession()
    {
        var runtime = FindRuntime();
        var root = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        if (runtime is null || string.IsNullOrWhiteSpace(root) || !File.Exists(Path.Combine(root, "PowerShellEditorServices", "Start-EditorServices.ps1")))
            throw Xunit.Sdk.SkipException.ForSkip("AZ production PSES integration requires PS7SCRIPTDESK_PSES_ROOT and PowerShell 7.");

        var fixtureRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(fixtureRoot) || !Path.IsPathFullyQualified(fixtureRoot))
            throw new InvalidOperationException("AZ production integration requires a repository-local PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY.");
        Directory.CreateDirectory(fixtureRoot);
        var directory = Directory.CreateDirectory(Path.Combine(fixtureRoot, $"debug-stop-{Guid.NewGuid():N}"));
        var processIdBefore = 0;
        var generationBefore = 0;
        var stopAcknowledged = false;
        var promptRecovered = false;
        var followupExecuted = false;
        var runtimeIdentityValid = false;
        bool? shutdownResult = null;
        string? shutdownException = null;
        bool? fallbackShutdownResult = null;
        string? fallbackShutdownException = null;
        var promptObservationCount = 0;
        var output = new ConcurrentQueue<string>();
        var stateToken = Guid.NewGuid().ToString("N");
        var preBreakpointPath = Path.Combine(directory.FullName, "pre-breakpoint.txt");
        var continuationPath = Path.Combine(directory.FullName, "after-breakpoint.txt");
        var followupPath = Path.Combine(directory.FullName, "followup-state.txt");
        var scriptPath = Path.Combine(directory.FullName, "debug-stop.ps1");

        var diagnosticsSessionDirectory = EnableProductionDeveloperDiagnostics();
        using var service = new PsesOwnedInteractiveSessionService();
        service.PromptReadyObserved += (_, _) => Interlocked.Increment(ref promptObservationCount);
        try
        {
            service.SetRuntimeSessionIdentity(Guid.NewGuid(), generation: 1);
            await service.StartSessionAsync(runtime, record => output.Enqueue(record.Text), directory.FullName)
                .WaitAsync(TimeSpan.FromSeconds(45));
            var initialOwnership = service.GetDebuggerOwnershipSnapshot();
            Assert.True(initialOwnership.IsValid, "The direct production fixture must establish authoritative runtime identity before starting PSES.");
            Assert.NotEqual(Guid.Empty, initialOwnership.RuntimeSessionId);
            Assert.Equal(1L, initialOwnership.RuntimeGeneration);
            runtimeIdentityValid = initialOwnership.IsValid && initialOwnership.RuntimeSessionId != Guid.Empty && initialOwnership.RuntimeGeneration == 1;
            processIdBefore = service.ProcessId ?? throw new InvalidOperationException("The authoritative PSES process ID was not available.");
            generationBefore = service.SessionGeneration;
            await File.WriteAllLinesAsync(scriptPath, new[]
            {
                $"Set-Content -LiteralPath {QuoteForPowerShell(preBreakpointPath)} -Value '{stateToken}'",
                $"$global:IFAA_R1_StopState = '{stateToken}'",
                "$global:IFAA_R1_StopContinuation = 'continued'",
                $"Set-Content -LiteralPath {QuoteForPowerShell(continuationPath)} -Value $global:IFAA_R1_StopContinuation"
            });

            using var debugger = new PsesDapDebugSession(service);
            await debugger.StartAsync(runtime, scriptPath, new[] { new DebugBreakpointInfo(scriptPath, 3) });
            await WaitForAsync(() => debugger.CurrentState == DebugSessionState.Paused, TimeSpan.FromSeconds(30));
            Assert.True(File.Exists(preBreakpointPath), "The pre-breakpoint marker must exist before Stop.");
            Assert.Equal(DebuggerPauseReason.Breakpoint, debugger.CurrentPauseReason);
            var promptObservationsBeforeStop = Volatile.Read(ref promptObservationCount);

            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                stopAcknowledged = await debugger.StopAsync(timeout.Token);

            if (stopAcknowledged)
            {
                try
                {
                    await WaitForAsync(
                        () => Volatile.Read(ref promptObservationCount) > promptObservationsBeforeStop && service.IsInputWritable,
                        TimeSpan.FromSeconds(6));
                    promptRecovered = true;
                }
                catch (Xunit.Sdk.XunitException)
                {
                    promptRecovered = false;
                }
            }
            Assert.True(promptRecovered, "Stop must settle at a usable authoritative PSES prompt.");
            await Task.Delay(300);
            Assert.False(File.Exists(continuationPath), "Statements after the breakpoint must not execute after Stop.");
            Assert.True(service.IsSessionRunning, "The authoritative PSES process must survive debugger Stop.");
            Assert.Equal(processIdBefore, service.ProcessId);
            Assert.Equal(generationBefore, service.SessionGeneration);

            await service.WriteRawInputAsync($"Set-Content -LiteralPath {QuoteForPowerShell(followupPath)} -Value $global:IFAA_R1_StopState\r")
                .WaitAsync(TimeSpan.FromSeconds(10));
            await WaitForAsync(() => File.Exists(followupPath), TimeSpan.FromSeconds(10));
            Assert.Equal(stateToken, (await File.ReadAllTextAsync(followupPath)).Trim());
            followupExecuted = true;

            try { shutdownResult = await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (Exception ex) { shutdownException = ex.GetType().Name; throw; }
            Assert.True(shutdownResult.Value, "The authoritative PSES session must report successful shutdown.");
            Assert.False(service.IsSessionRunning, "The authoritative PSES process must exit after shutdown.");
        }
        finally
        {
            if (shutdownResult != true)
            {
                try { fallbackShutdownResult = await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
                catch (Exception ex) { fallbackShutdownException = ex.GetType().Name; }
            }
            var evidencePath = ResolveProductionEvidencePath(nameof(DebugStop_RecoversPromptAndPreservesAuthoritativeSession));
            if (!string.IsNullOrWhiteSpace(evidencePath))
            {
                File.WriteAllText(evidencePath, JsonSerializer.Serialize(new
                {
                    test = nameof(DebugStop_RecoversPromptAndPreservesAuthoritativeSession),
                    psesRoot = root,
                    stopAcknowledged,
                    promptRecovered,
                    followupExecuted,
                    runtimeIdentityValid,
                    processIdBefore,
                    processIdAfter = service.ProcessId,
                    generationBefore,
                    generationAfter = service.SessionGeneration,
                    continuationExecuted = File.Exists(continuationPath),
                    stateToken,
                    shutdownResult,
                    shutdownException,
                    fallbackShutdownResult,
                    fallbackShutdownException,
                    diagnosticsSessionDirectory,
                    shutdownObserved = shutdownResult == true && !service.IsSessionRunning
                }, new JsonSerializerOptions { WriteIndented = true }));
            }
            try { directory.Delete(recursive: true); } catch { }
        }
    }

    [Fact(Timeout = 240_000)]
    public async Task AuthoritativePsesSession_PreservesMigratedDebuggerBehaviorAcrossDap()
    {
        var runtime = FindRuntime();
        var root = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        if (runtime is null || string.IsNullOrWhiteSpace(root) || !File.Exists(Path.Combine(root, "PowerShellEditorServices", "Start-EditorServices.ps1")))
            throw Xunit.Sdk.SkipException.ForSkip("AZ production PSES integration requires PS7SCRIPTDESK_PSES_ROOT and PowerShell 7.");

        var fixtureRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(fixtureRoot) || !Path.IsPathFullyQualified(fixtureRoot))
            throw new InvalidOperationException("AZ production integration requires a repository-local PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY.");
        Directory.CreateDirectory(fixtureRoot);
        var directory = Directory.CreateDirectory(Path.Combine(fixtureRoot, $"run-{Guid.NewGuid():N}"));
            var evidencePath = ResolveProductionEvidencePath(nameof(AuthoritativePsesSession_PreservesMigratedDebuggerBehaviorAcrossDap));
        var output = new ConcurrentQueue<string>();
        var failures = new ConcurrentQueue<string>();
        var completedScenarios = new ConcurrentQueue<string>();
        var debuggerCycleResults = new ConcurrentQueue<object>();
        var debuggerOutcomeResults = new ConcurrentQueue<object>();
        var editorRouteResults = new ConcurrentQueue<object>();
        EditorExecutionCoordinator? editorCoordinator = null;
        var processId = 0;
        string? processStartTimeUtc = null;
        var sessionGeneration = 0;
        var debugServicePipePublished = false;
        var firstDebuggerSessionId = Guid.Empty;
        var firstPauseFrameCount = 0;
        var firstPauseVariableCount = 0;
        var stepOutObserved = false;
        var stepOverObserved = false;
        var secondDebuggerSessionId = Guid.Empty;
        var exceptionDebuggerSessionId = Guid.Empty;
        var shutdownObserved = false;
        bool? shutdownResult = null;
        string? shutdownException = null;
        bool? fallbackShutdownResult = null;
        string? fallbackShutdownException = null;
        var persistentSessionStateVerified = false;
        var ctrlCCancelled = false;
        var postCtrlCExecutionVerified = false;
        var coordinatedConsoleCommandCancelled = false;
        var coordinatedConsoleFollowupVerified = false;
        var coordinatedStartSentinelObserved = false;
        var coordinatedStartOutputObserved = false;
        var coordinatedStartCommandInProgress = false;
        var coordinatedCommandHistoryObservedAtStart = false;
        var coordinatedCommandHistoryObservedAfterCompletion = false;
        var coordinatedFollowupExecutionObserved = false;
        var coordinatedFollowupOutputObserved = false;
        var structuredStartSentinelObserved = false;
        var structuredStartOutputObserved = false;
        string? coordinatedStartSentinel = null;
        string? coordinatedFollowupSentinel = null;
        string? structuredStartSentinel = null;
        var structuredEditorExecutionCancelled = false;
        var structuredEditorFollowupVerified = false;
        var firstSessionCompletionObserved = false;
        var firstSessionTeardownObserved = false;
        var hostReadyAfterFirstSession = false;
        var postFirstSessionCommandObserved = false;
        var secondSessionStarted = false;
        var laterSessionAllowed = false;
        var ownershipAfterFirstTeardown = "unobserved";
        var fixtureEvidence = new ConcurrentQueue<object>();
        var unreachedScenarios = new ConcurrentQueue<string>();
        var terminalPromptObservationCount = 0;
        var promptObservationsBeforeCompletion = 0;

        var diagnosticsSessionDirectory = EnableProductionDeveloperDiagnostics();
        var loadProfilesAtStartup = bool.TryParse(
            Environment.GetEnvironmentVariable("PS7SCRIPTDESK_TEST_LOAD_PROFILES"), out var profilesEnabled) && profilesEnabled;
        var taskLocalDataRoot = CreateTaskLocalPsesDataRoot();
        var taskLocalHistoryPath = ResolveTaskLocalHistoryPath();
        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        var profilePath = string.IsNullOrWhiteSpace(userProfile)
            ? null
            : Path.Combine(userProfile, "Documents", "PowerShell", "PS7ScriptDesk_profile.ps1");
        var profileLoadState = loadProfilesAtStartup ? "1|True" : "|False";
        using var service = new PsesOwnedInteractiveSessionService(
            experimentalRunFileBridge: null,
            experimentalRunSelectionBridge: null,
            editorBridgeFeatureGate: null,
            loadProfilesAtStartup,
            externalProcessDataRootResolver: () => taskLocalDataRoot);
        try
        {
            if (loadProfilesAtStartup)
            {
                if (profilePath is null || !Path.IsPathFullyQualified(profilePath))
                    throw new InvalidOperationException("Profile-enabled R8 coverage requires a task-local USERPROFILE.");
                Directory.CreateDirectory(Path.GetDirectoryName(profilePath)!);
                if (File.Exists(profilePath))
                    throw new InvalidOperationException("The task-local current-host profile fixture already exists; refusing to overwrite it.");
                await File.WriteAllTextAsync(profilePath,
                    "$global:IFAA_R8_ProfileLoadCount = 1\n" +
                    "function global:Get-IFAA_R8ProfileValue {\n" +
                    "    $profileValue = 'ProfileEnabled'\n" +
                    "    return $profileValue\n" +
                    "}\n");
            }

            // The production coordinator assigns this identity before starting its
            // authoritative console service. This fixture starts the service directly,
            // so supply the same runtime identity contract explicitly.
            service.SetRuntimeSessionIdentity(Guid.NewGuid(), generation: 1);
            await service.StartSessionAsync(runtime, record => output.Enqueue(record.Text), directory.FullName).WaitAsync(TimeSpan.FromSeconds(45));
            Assert.True(service.IsSessionRunning);
            Assert.NotNull(service.ProcessId);
            var initialRuntimeOwnership = service.GetDebuggerOwnershipSnapshot();
            Assert.True(initialRuntimeOwnership.IsValid, "The production fixture must expose a valid runtime identity after initialization.");
            Assert.NotEqual(Guid.Empty, initialRuntimeOwnership.RuntimeSessionId);
            Assert.Equal(1L, initialRuntimeOwnership.RuntimeGeneration);
            Assert.Equal(service.SessionGeneration, initialRuntimeOwnership.TerminalGeneration);
            Assert.Equal(service.ProcessId, initialRuntimeOwnership.ProcessId);
            var editorFeatureGate = new EditorExecutionFeatureGate(true);
            var editorAdapter = new AuthoritativeSessionStructuredExecutionAdapter(service, editorFeatureGate);
            var editorBackend = new AuthoritativeSessionStructuredExecutionBackend(editorAdapter);
            editorCoordinator = new EditorExecutionCoordinator(
                new IEditorExecutionBackend[] { editorBackend },
                editorFeatureGate,
                ExecutionBackendAvailability.Available,
                new PowerShellExecutionRequestClassifier());
            processId = service.ProcessId!.Value;
            processStartTimeUtc = Process.GetProcessById(processId).StartTime.ToUniversalTime().ToString("O");
            sessionGeneration = service.SessionGeneration;
            var historyOptionsPath = Path.Combine(
                Path.GetDirectoryName(ResolveProductionEvidencePath("R7_HistoryAndRuntimeBoundary")!)!,
                "R7_DAP_RUNTIME_BOUNDARY_LATEST.json");
            Directory.CreateDirectory(Path.GetDirectoryName(taskLocalHistoryPath)!);
            var historyOptionsScript =
                "$originalOptions = Get-PSReadLineOption -ErrorAction Stop; " +
                "$originalHistoryPath = [string]$originalOptions.HistorySavePath; Set-PSReadLineOption -HistorySavePath " +
                QuoteForPowerShell(taskLocalHistoryPath) + "; $options = Get-PSReadLineOption -ErrorAction Stop; " +
                "$assemblies = @([AppDomain]::CurrentDomain.GetAssemblies() | Where-Object { $_.GetName().Name -like 'Microsoft.PowerShell.EditorServices*' } | ForEach-Object { " +
                "[pscustomobject]@{ Name = $_.GetName().Name; Version = $_.GetName().Version.ToString(); Location = $_.Location; SHA256 = (Get-FileHash -LiteralPath $_.Location -Algorithm SHA256).Hash } }); " +
                "$historyOptions = [pscustomobject]@{ PowerShellVersion = $PSVersionTable.PSVersion.ToString(); ExecutablePath = (Get-Process -Id $PID).Path; " +
                "ProcessId = $PID; OriginalHistorySavePath = $originalHistoryPath; HistorySavePath = [string]$options.HistorySavePath; " +
                "HistorySaveStyle = [string]$options.HistorySaveStyle; AppData = [Environment]::GetEnvironmentVariable('APPDATA'); " +
                "HostName = $Host.Name; Assemblies = $assemblies }; $historyOptions | ConvertTo-Json -Depth 5 -Compress | Set-Content -LiteralPath " +
                QuoteForPowerShell(historyOptionsPath) + "; Write-Output 'R7_HISTORY_OPTIONS_READY'";
            var historyOptionsSubmission = await service.ExecuteConsoleCommandAsync(
                historyOptionsScript, record => output.Enqueue(record.Text)).WaitAsync(TimeSpan.FromSeconds(15));
            Check(historyOptionsSubmission.Outcome == LiveConsoleCommandOutcome.Submitted,
                "PSReadLine history-path probe is admitted through the PSES console");
            await WaitForAsync(() => File.Exists(historyOptionsPath) && TerminalContainsMarkerLine(output, "R7_HISTORY_OPTIONS_READY"),
                TimeSpan.FromSeconds(15));
            using (var historyOptionsDocument = JsonDocument.Parse(await File.ReadAllTextAsync(historyOptionsPath)))
            {
                var historyOptions = historyOptionsDocument.RootElement;
                var effectiveHistoryPath = historyOptions.GetProperty("HistorySavePath").GetString();
                taskLocalHistoryPath = ResolveTaskLocalHistoryPath(effectiveHistoryPath);
                fixtureEvidence.Enqueue(new
                {
                    stage = "effective-psreadline-history-path",
                    historySavePath = taskLocalHistoryPath,
                    historySaveStyle = historyOptions.GetProperty("HistorySaveStyle").GetString(),
                    appData = historyOptions.GetProperty("AppData").GetString(),
                    hostName = historyOptions.GetProperty("HostName").GetString()
                });
            }
            await VerifyProfileAutoloadAsync("startup");
            debugServicePipePublished = !string.IsNullOrWhiteSpace(service.DebugServicePipeName);
            var escapedFixturePath = directory.FullName.Replace("'", "''", StringComparison.Ordinal);
            await service.WriteRawInputAsync(
                "$global:AzScriptDeskState = 'persisted'; function global:Get-AzScriptDeskState { $global:AzScriptDeskState }; " +
                $"Set-Location -LiteralPath '{escapedFixturePath}'; Write-Output 'AZ_PERSISTENT_STATE_READY'\r")
                .WaitAsync(TimeSpan.FromSeconds(10));
            await WaitForAsync(() => TerminalContainsMarkerLine(output, "AZ_PERSISTENT_STATE_READY"), TimeSpan.FromSeconds(15));
            service.PromptReadyObserved += (generation, _) =>
            {
                if (generation == sessionGeneration) Interlocked.Increment(ref terminalPromptObservationCount);
            };

            await VerifyBreakpointInspectionSteppingAndCompletionAsync();
            if (laterSessionAllowed)
            {
                await VerifyHandledAndUnhandledExceptionsAsync();
                await VerifyStopEventContainmentAndHostContinuityAsync();
            }
            else
            {
                unreachedScenarios.Enqueue("handled/unhandled exception classification and explicit Stop were not run because the production endpoint did not establish eligibility for another DAP session after MainWindow teardown");
            }

            var persistentCheck = $"Write-Output ('AZ_PERSISTENT_STATE|' + $global:AzScriptDeskState + '|' + (Get-AzScriptDeskState) + '|' + $PID)\r";
            await service.WriteRawInputAsync(persistentCheck).WaitAsync(TimeSpan.FromSeconds(10));
            var persistentMarker = $"AZ_PERSISTENT_STATE|persisted|persisted|{processId}";
            await WaitForAsync(() => output.Any(value => value.Contains(persistentMarker, StringComparison.OrdinalIgnoreCase)), TimeSpan.FromSeconds(15));
            persistentSessionStateVerified = output.Any(value => value.Contains(persistentMarker, StringComparison.OrdinalIgnoreCase)) &&
                string.Equals(service.CurrentWorkingDirectory, directory.FullName, StringComparison.OrdinalIgnoreCase) &&
                service.ProcessId == processId && service.SessionGeneration == sessionGeneration;
            Check(persistentSessionStateVerified,
                "persistent PowerShell variable, function, working directory and process identity survive all debugger cycles");

            var rawInterruptMarker = "AZ_RAW_INTERRUPT_STARTED_" + Guid.NewGuid().ToString("N");
            var promptBeforeRawInterrupt = Volatile.Read(ref terminalPromptObservationCount);
            await service.WriteRawInputAsync($"Write-Output '{rawInterruptMarker}'; Start-Sleep -Seconds 30\r").WaitAsync(TimeSpan.FromSeconds(10));
            await WaitForAsync(() => TerminalContainsMarkerLine(output, rawInterruptMarker), TimeSpan.FromSeconds(15));
            Check(Volatile.Read(ref terminalPromptObservationCount) == promptBeforeRawInterrupt,
                "raw terminal marker is observed before prompt recovery, while the sleep remains active");
            await service.WriteRawInputAsync("\u0003").WaitAsync(TimeSpan.FromSeconds(10));
            ctrlCCancelled = await TryWaitForAsync(
                () => Volatile.Read(ref terminalPromptObservationCount) > promptBeforeRawInterrupt,
                TimeSpan.FromSeconds(20));
            Check(ctrlCCancelled, "Ctrl+C cancellation returns to a post-interrupt prompt");
            await service.WriteRawInputAsync("Write-Output 'AZ_AFTER_INTERRUPT'\r").WaitAsync(TimeSpan.FromSeconds(10));
            postCtrlCExecutionVerified = await TryWaitForAsync(
                () => TerminalContainsMarkerLine(output, "AZ_AFTER_INTERRUPT"), TimeSpan.FromSeconds(15));
            Check(postCtrlCExecutionVerified, "the authoritative interactive session accepts a command after Ctrl+C");
            await TryVerifyEditorExecutionRoutesAsync("after-raw-terminal-ctrlc");

            try
            {
                var coordinatedMarker = "AZ_COORDINATED_INTERRUPT_STARTED_" + Guid.NewGuid().ToString("N");
                coordinatedStartSentinel = Path.Combine(directory.FullName, "coordinated-console-started.txt");
                var coordinatedRequestId = Guid.NewGuid();
                var coordinatedCompletion = new TaskCompletionSource<LiveConsoleCommandCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnCoordinatedCompleted(LiveConsoleCommandCompletion value)
                {
                    if (value.RequestId == coordinatedRequestId) coordinatedCompletion.TrySetResult(value);
                }
                service.InteractiveCommandCompleted += OnCoordinatedCompleted;
                try
                {
                    var coordinatedCommand = $"Write-Output '{coordinatedMarker}'; [IO.File]::WriteAllText('{coordinatedStartSentinel.Replace("'", "''", StringComparison.Ordinal)}', 'started'); Start-Sleep -Seconds 30";
                    var coordinatedSubmission = await service.ExecuteConsoleCommandAsync(
                        coordinatedCommand,
                        record => output.Enqueue(record.Text), coordinatedRequestId).WaitAsync(TimeSpan.FromSeconds(10));
                    Check(coordinatedSubmission.Outcome == LiveConsoleCommandOutcome.Submitted,
                        "coordinated console command admission returns Submitted before prompt completion");
                    var coordinatedCommandStarted = await TryWaitForAsync(
                        () => File.Exists(coordinatedStartSentinel) && TerminalContainsMarkerLine(output, coordinatedMarker),
                        TimeSpan.FromSeconds(15));
                    coordinatedStartSentinelObserved = File.Exists(coordinatedStartSentinel);
                    coordinatedStartOutputObserved = TerminalContainsMarkerLine(output, coordinatedMarker);
                    coordinatedStartCommandInProgress = service.IsCommandInProgress;
                    coordinatedCommandHistoryObservedAtStart = TaskLocalHistoryContains(taskLocalHistoryPath, coordinatedCommand);
                    Check(coordinatedCommandStarted && coordinatedStartSentinelObserved && coordinatedStartOutputObserved &&
                        coordinatedStartCommandInProgress,
                        $"coordinated command start observed={coordinatedCommandStarted}, file={coordinatedStartSentinelObserved}, output={coordinatedStartOutputObserved}, inProgress={coordinatedStartCommandInProgress}");
                    var coordinatedInterruptResult = await service.StopConsoleAsync(record => output.Enqueue(record.Text))
                        .WaitAsync(TimeSpan.FromSeconds(20));
                    var coordinatedCompletionObserved = await TryWaitForAsync(
                        () => coordinatedCompletion.Task.IsCompleted, TimeSpan.FromSeconds(20));
                    var coordinatedCommandResult = coordinatedCompletionObserved
                        ? await coordinatedCompletion.Task
                        : null;
                    coordinatedCommandHistoryObservedAfterCompletion = await TryWaitForAsync(
                        () => TaskLocalHistoryContains(taskLocalHistoryPath, coordinatedCommand), TimeSpan.FromSeconds(5));
                    coordinatedConsoleCommandCancelled = coordinatedInterruptResult && coordinatedCompletionObserved &&
                        coordinatedCommandResult?.Outcome == LiveConsoleCommandOutcome.Interrupted;
                    Check(coordinatedCommandHistoryObservedAfterCompletion,
                        $"coordinated console command history is intact after completion (observedAtStart={coordinatedCommandHistoryObservedAtStart})");
                    Check(coordinatedConsoleCommandCancelled,
                        $"coordinated console-command interruption settled as interrupted (interrupt={coordinatedInterruptResult}, completion={coordinatedCompletionObserved}, outcome={coordinatedCommandResult?.Outcome})");
                }
                finally
                {
                    service.InteractiveCommandCompleted -= OnCoordinatedCompleted;
                }

                var coordinatedFollowupMarker = "AZ_AFTER_COORDINATED_INTERRUPT_" + Guid.NewGuid().ToString("N");
                coordinatedFollowupSentinel = Path.Combine(directory.FullName, "coordinated-console-followup-executed.txt");
                var coordinatedFollowupCommand = $"Write-Output '{coordinatedFollowupMarker}'; [IO.File]::WriteAllText('{coordinatedFollowupSentinel.Replace("'", "''", StringComparison.Ordinal)}', 'executed')";
                var coordinatedFollowupId = Guid.NewGuid();
                var coordinatedFollowupCompletion = new TaskCompletionSource<LiveConsoleCommandCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnCoordinatedFollowupCompleted(LiveConsoleCommandCompletion value)
                {
                    if (value.RequestId == coordinatedFollowupId) coordinatedFollowupCompletion.TrySetResult(value);
                }
                service.InteractiveCommandCompleted += OnCoordinatedFollowupCompleted;
                try
                {
                    var coordinatedFollowup = await service.ExecuteConsoleCommandAsync(
                        coordinatedFollowupCommand,
                        record => output.Enqueue(record.Text), coordinatedFollowupId)
                        .WaitAsync(TimeSpan.FromSeconds(20));
                    Check(coordinatedFollowup.Outcome == LiveConsoleCommandOutcome.Submitted,
                        "coordinated console follow-up admission returns Submitted");
                    var completion = await coordinatedFollowupCompletion.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    coordinatedFollowupExecutionObserved = await TryWaitForAsync(
                        () => File.Exists(coordinatedFollowupSentinel), TimeSpan.FromSeconds(15));
                    coordinatedFollowupOutputObserved = await TryWaitForAsync(
                        () => TerminalContainsMarkerLine(output, coordinatedFollowupMarker), TimeSpan.FromSeconds(15));
                    var coordinatedFollowupCommandTextObserved = await TryWaitForAsync(
                        () => TaskLocalHistoryContains(taskLocalHistoryPath, coordinatedFollowupCommand), TimeSpan.FromSeconds(15));
                    var corruptedCoordinatedCommandObserved = TaskLocalHistoryContains(
                        taskLocalHistoryPath, "p" + coordinatedFollowupCommand);
                    var syntheticCommandNotFoundObserved = output.Any(text =>
                        text.Contains("pWrite-Output", StringComparison.OrdinalIgnoreCase) &&
                        text.Contains("CommandNotFoundException", StringComparison.OrdinalIgnoreCase));
                    coordinatedConsoleFollowupVerified = completion.Outcome == LiveConsoleCommandOutcome.PromptObserved &&
                        coordinatedFollowupExecutionObserved && coordinatedFollowupOutputObserved &&
                        coordinatedFollowupCommandTextObserved && !corruptedCoordinatedCommandObserved &&
                        !syntheticCommandNotFoundObserved;
                    Check(coordinatedConsoleFollowupVerified,
                        $"coordinated follow-up completion={completion.Outcome}, scriptExecuted={coordinatedFollowupExecutionObserved}, outputObserved={coordinatedFollowupOutputObserved}, commandTextIntact={coordinatedFollowupCommandTextObserved}, syntheticCharacterObserved={corruptedCoordinatedCommandObserved}, syntheticCommandNotFound={syntheticCommandNotFoundObserved}");
                }
                finally
                {
                    service.InteractiveCommandCompleted -= OnCoordinatedFollowupCompleted;
                }
                await TryVerifyEditorExecutionRoutesAsync("after-coordinated-console-interrupt");
            }
            catch (Exception ex)
            {
                Check(false, $"coordinated console interruption scenario completed: {ex.GetType().Name}: {ex.Message}; stack={ex.StackTrace}");
            }

            try
            {
            var structuredRequestId = Guid.NewGuid();
            var structuredStartMarker = "AZ_STRUCTURED_INTERRUPT_STARTED_" + Guid.NewGuid().ToString("N");
            structuredStartSentinel = Path.Combine(directory.FullName, "structured-interrupt-started.txt");
            var structuredSentinel = Path.Combine(directory.FullName, "structured-interrupt-continued.txt");
            var structuredPromptReady = new TaskCompletionSource<StructuredPromptReadyObservation>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnStructuredPromptReady(StructuredPromptReadyObservation observation)
            {
                if (observation.RequestId == structuredRequestId)
                    structuredPromptReady.TrySetResult(observation);
            }
            service.StructuredPromptReadyObserved += OnStructuredPromptReady;
            try
            {
                using var structuredCancellation = new CancellationTokenSource();
                var structuredScript = $"[IO.File]::WriteAllText('{structuredStartSentinel.Replace("'", "''", StringComparison.Ordinal)}', 'started'); Write-Output '{structuredStartMarker}'; Start-Sleep -Seconds 30; [IO.File]::WriteAllText('{structuredSentinel.Replace("'", "''", StringComparison.Ordinal)}', 'continued')";
                var structuredExecution = service.ExecuteStructuredScriptAsync(
                    structuredRequestId, service.SessionGeneration, "R7 structured interrupt fixture", structuredScript,
                    executeInCurrentScope: false, record => output.Enqueue(record.Text), structuredCancellation.Token);
                var structuredCommandStarted = await TryWaitForAsync(
                    () => File.Exists(structuredStartSentinel), TimeSpan.FromSeconds(15));
                structuredStartSentinelObserved = File.Exists(structuredStartSentinel);
                structuredStartOutputObserved = output.Any(text => text.Contains(structuredStartMarker, StringComparison.Ordinal));
                Check(structuredCommandStarted && structuredStartSentinelObserved && structuredStartOutputObserved,
                    $"structured editor cancellation start observed={structuredCommandStarted}, file={structuredStartSentinelObserved}, output={structuredStartOutputObserved}");
                var structuredOwnership = service.GetDebuggerOwnershipSnapshot();
                var structuredInterruptSent = await service.InterruptStructuredExecutionAsync(
                    structuredRequestId,
                    structuredOwnership.RuntimeSessionId,
                    structuredOwnership.RuntimeGeneration ?? throw new InvalidOperationException("Runtime generation was unavailable during structured interruption."),
                    service.SessionGeneration,
                    service.ProcessId ?? throw new InvalidOperationException("Process identity was unavailable during structured interruption."),
                    structuredCancellation.Cancel).WaitAsync(TimeSpan.FromSeconds(10));
                var structuredResult = await structuredExecution.WaitAsync(TimeSpan.FromSeconds(30));
                var structuredPrompt = await structuredPromptReady.Task.WaitAsync(TimeSpan.FromSeconds(15));
                structuredEditorExecutionCancelled = structuredInterruptSent &&
                    structuredResult.Status == EditorExecutionStatus.Cancelled && structuredResult.CompletionObserved &&
                    structuredPrompt.ProcessId == processId && structuredPrompt.TerminalGeneration == service.SessionGeneration &&
                    !File.Exists(structuredSentinel);
                Check(structuredEditorExecutionCancelled,
                    "structured editor execution cancellation settles at the prompt without running the continuation sentinel");
            }
            finally
            {
                service.StructuredPromptReadyObserved -= OnStructuredPromptReady;
            }
            var structuredFollowupMarker = "AZ_AFTER_STRUCTURED_INTERRUPT_" + Guid.NewGuid().ToString("N");
            var structuredFollowup = await service.ExecuteStructuredScriptAsync(
                Guid.NewGuid(), service.SessionGeneration, "R7 structured interrupt follow-up",
                $"Write-Output '{structuredFollowupMarker}'", executeInCurrentScope: false,
                record => output.Enqueue(record.Text)).WaitAsync(TimeSpan.FromSeconds(30));
            structuredEditorFollowupVerified = structuredFollowup.Status == EditorExecutionStatus.Completed &&
                structuredFollowup.CompletionObserved;
            await WaitForAsync(() => output.Any(text => text.Contains(structuredFollowupMarker, StringComparison.Ordinal)), TimeSpan.FromSeconds(15));
            Check(structuredEditorFollowupVerified,
                "structured editor execution succeeds after structured cancellation");
            await TryVerifyEditorExecutionRoutesAsync("after-structured-editor-cancel");
            }
            catch (Exception ex)
            {
                Check(false, $"structured editor cancellation scenario completed: {ex.GetType().Name}: {ex.Message}; stack={ex.StackTrace}");
            }

            try { shutdownResult = await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
            catch (Exception ex) { shutdownException = ex.GetType().Name; throw; }
            shutdownObserved = shutdownResult == true && !service.IsSessionRunning;
            Check(shutdownObserved, "authoritative PSES process shuts down cleanly after the bounded integration scenario");
            Assert.True(failures.IsEmpty, "Production DAP replacement contract failures:\n" + string.Join("\n", failures));
            Assert.Equal(4, completedScenarios.Count);
            Assert.Equal(5, debuggerCycleResults.Count);
            Assert.Equal(2, debuggerOutcomeResults.Count);
            Assert.Equal(18, editorRouteResults.Count);
        }
        finally
        {
            if (!shutdownObserved)
            {
                try { fallbackShutdownResult = await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
                catch (Exception ex) { fallbackShutdownException = ex.GetType().Name; }
            }
            editorCoordinator?.Dispose();
            if (!string.IsNullOrWhiteSpace(evidencePath))
            {
                File.WriteAllText(evidencePath, JsonSerializer.Serialize(new
                {
                    test = nameof(AuthoritativePsesSession_PreservesMigratedDebuggerBehaviorAcrossDap),
                    passed = failures.IsEmpty && completedScenarios.Count == 4 && debuggerCycleResults.Count == 5 && debuggerOutcomeResults.Count == 2 && editorRouteResults.Count == 18 &&
                        ctrlCCancelled && postCtrlCExecutionVerified && coordinatedConsoleCommandCancelled &&
                        coordinatedConsoleFollowupVerified && structuredEditorExecutionCancelled &&
                        structuredEditorFollowupVerified && shutdownObserved,
                    resultStatus = failures.IsEmpty && completedScenarios.Count == 4 && debuggerCycleResults.Count == 5 && debuggerOutcomeResults.Count == 2 && editorRouteResults.Count == 18 &&
                        ctrlCCancelled && postCtrlCExecutionVerified && coordinatedConsoleCommandCancelled &&
                        coordinatedConsoleFollowupVerified && structuredEditorExecutionCancelled &&
                        structuredEditorFollowupVerified && shutdownObserved
                            ? "PASS"
                            : failures.IsEmpty ? "NOT RUN" : "FAIL",
                    scenariosCompleted = completedScenarios.ToArray(),
                    debuggerCycles = debuggerCycleResults.ToArray(),
                    debuggerOutcomes = debuggerOutcomeResults.ToArray(),
                    productionEditorRoutes = editorRouteResults.ToArray(),
                    contractFailures = failures.ToArray(),
                    psesRoot = root,
                    powershellVersion = runtime.VersionText,
                    processId,
                    processStartTimeUtc,
                    sessionGeneration,
                    loadProfilesAtStartup,
                    taskLocalDataRoot,
                    profilePath,
                    debugServicePipePublished,
                    firstDebuggerSessionId,
                    firstPauseFrameCount,
                    firstPauseVariableCount,
                    stepOutObserved,
                    stepOverObserved,
                    secondDebuggerSessionId,
                    exceptionDebuggerSessionId,
                    firstSessionCompletionObserved,
                    firstSessionTeardownObserved,
                    hostReadyAfterFirstSession,
                    postFirstSessionCommandObserved,
                    secondSessionStarted,
                    laterSessionAllowed,
                    ownershipAfterFirstTeardown,
                    terminalPromptObservationCount,
                    promptObservationsBeforeCompletion,
                    fixtureEvidence = fixtureEvidence.ToArray(),
                    unreachedScenarios = unreachedScenarios.ToArray(),
                    editorRunFile = editorRouteResults.Count >= 12 ? "Production EditorExecutionCoordinator Run File route executed after debugger completion, exception, Stop, raw Ctrl+C, coordinated console interruption, and structured cancellation." : "NOT RUN",
                    editorRunSelection = editorRouteResults.Count >= 18 ? "Production EditorExecutionCoordinator Run Selection route executed after debugger completion, exception, Stop, raw Ctrl+C, coordinated console interruption, and structured cancellation." : "NOT RUN",
                    coordinatedClearConsole = "NOT RUN: this PSES/DAP service harness cannot invoke MainWindowViewModel coordinated Clear Console; see OWNER_UAT.md.",
                    postDebugHostOutputObserved = TerminalContainsMarkerLine(output, "AZ_POST_DEBUG|HOST_CONTINUITY"),
                    processRunningAfterShutdown = service.IsSessionRunning,
                    persistentSessionStateVerified,
                    ctrlCCancelled,
                    postCtrlCExecutionVerified,
                    coordinatedConsoleCommandCancelled,
                    coordinatedConsoleFollowupVerified,
                    coordinatedStartSentinel,
                    coordinatedStartSentinelObserved,
                    coordinatedStartOutputObserved,
                    coordinatedStartCommandInProgress,
                    coordinatedCommandHistoryObservedAtStart,
                    coordinatedCommandHistoryObservedAfterCompletion,
                    coordinatedFollowupSentinel,
                    coordinatedFollowupExecutionObserved,
                    coordinatedFollowupOutputObserved,
                    structuredStartSentinel,
                    structuredStartSentinelObserved,
                    structuredStartOutputObserved,
                    structuredEditorExecutionCancelled,
                    structuredEditorFollowupVerified,
                    shutdownObserved,
                    shutdownResult,
                    shutdownException,
                    fallbackShutdownResult,
                    fallbackShutdownException,
                    diagnosticsSessionDirectory
                }, new JsonSerializerOptions { WriteIndented = true }));
            }
            if (profilePath is not null)
            {
                try { File.Delete(profilePath); } catch { }
            }
            try { directory.Delete(recursive: true); } catch { }
        }

        async Task VerifyProfileAutoloadAsync(string stage)
        {
            var marker = "IFAA_R8_PROFILE_STATE_" + stage + "=";
            var command = $"Write-Output ('{marker}' + [string]$global:IFAA_R8_ProfileLoadCount + '|' + [string]($null -ne (Get-Command Get-IFAA_R8ProfileValue -ErrorAction SilentlyContinue)))";
            var submission = await service.ExecuteConsoleCommandAsync(command, record => output.Enqueue(record.Text))
                .WaitAsync(TimeSpan.FromSeconds(15));
            Check(submission.Outcome == LiveConsoleCommandOutcome.Submitted,
                $"profile load state command is admitted at {stage}");
            var expected = marker + profileLoadState;
            await WaitForAsync(() => TerminalContainsMarkerLine(output, expected), TimeSpan.FromSeconds(15));
            fixtureEvidence.Enqueue(new
            {
                stage = "profile-autoload-state-" + stage,
                loadProfilesAtStartup,
                marker = expected,
                processId = service.ProcessId,
                sessionGeneration = service.SessionGeneration
            });
            Check(TerminalContainsMarkerLine(output, expected),
                $"profile load counter and function remain stable at {stage}");
        }

        async Task VerifyBreakpointInspectionSteppingAndCompletionAsync()
        {
            var script = Path.Combine(directory.FullName, "nested-debug.ps1");
            var profileCall = loadProfilesAtStartup
                ? "    $AfterInner = Get-IFAA_R8ProfileValue"
                : "    $AfterInner = 'AFTER'";
            var lines = new[]
            {
                "function Outer([string]$ParamOuter) {",       // 1
                "    $LocalOuter = 'OUTER'",                   // 2
                "    $ArrayOuter = @(4, 5, 6)",                // 3
                "    $ObjectOuter = [pscustomobject]@{ Name = 'OUTER_OBJ' }", // 4
                "    Inner 'PARAM-INNER'",                     // 5
                profileCall,                                    // 6
                "}",                                           // 7
                "function Inner([string]$ParamInner) {",       // 8
                "    $LocalInner = 'INNER'",                   // 9
                "    $UniqueInner = 'INNER_ONLY'",              // 10
                "    $ArrayInner = @(1, 2, 3)",                // 11
                "    $ObjectInner = [pscustomobject]@{ Name = 'INNER_OBJ' }", // 12
                "    $BreakHere = 'BREAK'",                     // 13
                "    Write-Output '__PSS_DEBUG_SESSION_ENDED__ USER_MARKER'", // 14
                "}",                                           // 15
                "Outer 'PARAM-OUTER'"                           // 16
            };
            await File.WriteAllTextAsync(script, string.Join(Environment.NewLine, lines) + Environment.NewLine);

            using var debugger = new PsesDapDebugSession(service);
            firstDebuggerSessionId = debugger.SessionId;
            var recorder = new EventRecorder(debugger).Attach();
            var stateObserverCalls = 0;
            var typedObserverCalls = 0;
            debugger.StateChanged += _ => throw new InvalidOperationException("synthetic state subscriber failure");
            debugger.StateChanged += _ => Interlocked.Increment(ref stateObserverCalls);
            debugger.TypedEventReceived += _ => throw new InvalidOperationException("synthetic typed-event subscriber failure");
            debugger.TypedEventReceived += _ => Interlocked.Increment(ref typedObserverCalls);

            await debugger.StartAsync(runtime, script, new[] { new DebugBreakpointInfo(script, 14) });
            await WaitForAsync(() => debugger.CurrentState == DebugSessionState.Paused, TimeSpan.FromSeconds(30));
            Check(debugger.CurrentPauseReason == DebuggerPauseReason.Breakpoint, "breakpoint pause reason is preserved");
            var frames = await debugger.GetCallStackAsync().WaitAsync(TimeSpan.FromSeconds(15));
            firstPauseFrameCount = frames.Count;
            var inner = frames.FirstOrDefault(frame => frame.FunctionName == "Inner" &&
                Path.GetFullPath(frame.ScriptName).Equals(Path.GetFullPath(script), StringComparison.OrdinalIgnoreCase) && frame.LineNumber == 14);
            var outer = frames.FirstOrDefault(frame => frame.FunctionName == "Outer" &&
                Path.GetFullPath(frame.ScriptName).Equals(Path.GetFullPath(script), StringComparison.OrdinalIgnoreCase));
            Check(inner is not null && inner.IsCurrentFrame && !string.IsNullOrWhiteSpace(inner.ProviderFrameId) && !string.IsNullOrWhiteSpace(inner.FrameId),
                "nested current frame is identified by provider identity and fixture source location");
            Check(outer is not null && !string.IsNullOrWhiteSpace(outer.ProviderFrameId) && !string.IsNullOrWhiteSpace(outer.FrameId),
                "selected caller frame is identified by provider identity and fixture source location");
            Check(inner is not null && inner.LineNumber == 14,
                "breakpoint reports the exact portable source location after fixture initialization");

            DebuggerVariableInspectionResult? innerVariables = null;
            DebuggerVariableInspectionResult? outerVariables = null;
            DebuggerFrameInspectionIdentity? innerIdentity = null;
            if (inner is not null)
            {
                innerIdentity = Identity(debugger, inner, 1);
                innerVariables = await debugger.GetFrameVariablesAsync(innerIdentity).WaitAsync(TimeSpan.FromSeconds(15));
                firstPauseVariableCount = innerVariables.Variables.Count;
                Check(innerVariables.Availability == DebuggerVariableAvailability.Available, "current-frame DAP scopes are available");
                Check(innerVariables.FrameIdentity.ProviderFrameId == inner.ProviderFrameId && innerVariables.FrameIdentity.FrameId == inner.FrameId,
                    "current-frame inspection result retains the selected provider frame identity");
                Check(HasDisplayValue(innerVariables, "ParamInner", "PARAM-INNER") && HasDisplayValue(innerVariables, "LocalInner", "INNER") && HasDisplayValue(innerVariables, "BreakHere", "BREAK"),
                    "current-frame parameters and locals retain values");
                Check(HasDisplayValue(innerVariables, "UniqueInner", "INNER_ONLY") &&
                    HasDisplayValue(innerVariables, "ArrayInner", "1, 2, 3", "[1, 2, 3]") &&
                    HasDisplayValue(innerVariables, "ObjectInner", "@{Name=INNER_OBJ}"),
                    "current-frame distinct local, array contents and object contents remain inspectable");
                Check(!HasName(innerVariables, "LocalOuter"), "current-frame projection excludes caller locals");
                fixtureEvidence.Enqueue(CreateFixtureInspectionEvidence(inner, innerVariables));
            }
            if (outer is not null)
            {
                outerVariables = await debugger.GetFrameVariablesAsync(Identity(debugger, outer, 2)).WaitAsync(TimeSpan.FromSeconds(15));
                Check(outerVariables.Availability == DebuggerVariableAvailability.Available &&
                    outerVariables.FrameIdentity.ProviderFrameId == outer.ProviderFrameId &&
                    outerVariables.FrameIdentity.FrameId == outer.FrameId && !outer.IsCurrentFrame &&
                    HasDisplayValue(outerVariables, "ParamOuter", "PARAM-OUTER") &&
                    HasDisplayValue(outerVariables, "LocalOuter", "OUTER") &&
                    HasDisplayValue(outerVariables, "ArrayOuter", "4, 5, 6", "[4, 5, 6]") &&
                    HasDisplayValue(outerVariables, "ObjectOuter", "@{Name=OUTER_OBJ}"),
                    "selected caller frame exposes its own parameter, local, array and object values");
                Check(!HasName(outerVariables, "LocalInner"), "caller-frame projection excludes callee locals");
                fixtureEvidence.Enqueue(CreateFixtureInspectionEvidence(outer, outerVariables));
            }
            Check(debugger.CurrentState == DebugSessionState.Paused, "inspection leaves the debugger paused");

            var sourceMap = new DebugSourceMap(debugger.SessionId);
            var documentId = Guid.NewGuid();
            sourceMap.Register(script, documentId, 0, script, string.Join(Environment.NewLine, lines) + Environment.NewLine, isSnapshot: false);
            var mapped = inner is null ? default : sourceMap.Map(inner.ScriptName, inner.LineNumber, _ => 0);
            Check(inner is not null && mapped is not null && mapped.Status == DebugSourceMappingStatus.Exact && mapped.CanNavigate && mapped.SourceDocumentId == documentId,
                "production frame location maps exactly to an editor document");

            var firstPauseGeneration = debugger.PauseGeneration;
            await debugger.StepOutAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await WaitForAsync(() => debugger.CurrentState == DebugSessionState.Paused && debugger.PauseGeneration > firstPauseGeneration, TimeSpan.FromSeconds(20));
            stepOutObserved = true;
            var callerPause = await debugger.GetCallStackAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Check(callerPause.Any(frame => frame.FunctionName == "Outer") && callerPause.All(frame => frame.FunctionName != "Inner"),
                "Step Out returns to the caller with a fresh pause");
            if (innerIdentity is not null)
            {
                var staleInspection = await debugger.GetFrameVariablesAsync(innerIdentity).WaitAsync(TimeSpan.FromSeconds(15));
                Check(staleInspection.Availability == DebuggerVariableAvailability.Stale,
                    "inspection identity from an earlier pause is rejected as stale");
            }
            var stepOutSourceLocationObserved = await TryWaitForAsync(() => recorder.TypedEvents.Any(value =>
                value.Category == DebuggerEventCategory.Step && value.IsNavigable && value.LineNumber == 6 &&
                Path.GetFullPath(value.FilePath ?? string.Empty).Equals(Path.GetFullPath(script), StringComparison.OrdinalIgnoreCase)),
                TimeSpan.FromSeconds(10));
            Check(stepOutSourceLocationObserved,
                "Step Out publishes the caller's source location");

            if (loadProfilesAtStartup)
            {
                var beforeProfileStep = debugger.PauseGeneration;
                await debugger.StepIntoAsync().WaitAsync(TimeSpan.FromSeconds(15));
                await WaitForAsync(() => debugger.CurrentState == DebugSessionState.Paused && debugger.PauseGeneration > beforeProfileStep,
                    TimeSpan.FromSeconds(20));
                var profileFrames = await debugger.GetCallStackAsync().WaitAsync(TimeSpan.FromSeconds(15));
                Check(profileFrames.Any(frame => frame.FunctionName.EndsWith("Get-IFAA_R8ProfileValue", StringComparison.OrdinalIgnoreCase)),
                    "Step Into enters a function defined by the automatically loaded profile");
                fixtureEvidence.Enqueue(new
                {
                    stage = "step-into-profile-defined-function",
                    frames = profileFrames.Select(frame => new { frame.FunctionName, frame.LineNumber, frame.ScriptName }).ToArray(),
                    processId = service.ProcessId,
                    sessionGeneration = service.SessionGeneration
                });
                var profileStepOver = debugger.PauseGeneration;
                await debugger.StepOverAsync().WaitAsync(TimeSpan.FromSeconds(15));
                await WaitForAsync(() => debugger.CurrentState == DebugSessionState.Paused && debugger.PauseGeneration > profileStepOver,
                    TimeSpan.FromSeconds(20));
                stepOverObserved = true;
                var profileFunctionPause = debugger.PauseGeneration;
                await debugger.StepOutAsync().WaitAsync(TimeSpan.FromSeconds(15));
                await WaitForAsync(() => debugger.CurrentState == DebugSessionState.Paused && debugger.PauseGeneration > profileFunctionPause,
                    TimeSpan.FromSeconds(20));
                var returnedFrames = await debugger.GetCallStackAsync().WaitAsync(TimeSpan.FromSeconds(15));
                Check(returnedFrames.Any(frame => frame.FunctionName.Equals("Outer", StringComparison.OrdinalIgnoreCase)),
                    "Step Out returns from the profile function to the script caller");
            }

            if (!loadProfilesAtStartup)
            {
                var callerPauseGeneration = debugger.PauseGeneration;
                await debugger.StepOverAsync().WaitAsync(TimeSpan.FromSeconds(15));
                await WaitForAsync(() => debugger.CurrentState == DebugSessionState.Paused && debugger.PauseGeneration > callerPauseGeneration, TimeSpan.FromSeconds(20));
                stepOverObserved = true;
            }
            promptObservationsBeforeCompletion = Volatile.Read(ref terminalPromptObservationCount);
            await debugger.ContinueAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await recorder.WaitForSessionEndedAsync();
            Check(debugger.TerminationInfo?.Reason == DebugTerminationReason.NormalCompletion, "continue completes the DAP debug session");
            Check(recorder.Terminations.Count == 1 && recorder.SessionEndedCount == 1, "normal completion publishes one terminal notification");
            Check(recorder.TypedEvents.Any(item => item.Category == DebuggerEventCategory.Breakpoint && item.IsNavigable && item.LineNumber == 14),
                "typed breakpoint event retains navigation data");
            Check(recorder.TypedEvents.Zip(recorder.TypedEvents.Skip(1), (left, right) => left.Sequence < right.Sequence).All(value => value),
                "typed event sequence advances monotonically");
            Check(recorder.TypedEvents.All(item => item.SessionId == debugger.SessionId), "typed events retain their debugger session identity");
            Check(Volatile.Read(ref stateObserverCalls) > 0, "a throwing state subscriber does not block later subscribers");
            Check(Volatile.Read(ref typedObserverCalls) > 0, "a throwing typed-event subscriber does not block later subscribers");
            Check(TerminalContainsMarkerLine(output, "__PSS_DEBUG_SESSION_ENDED__ USER_MARKER"),
                "marker-like user output remains ordinary output on the authoritative PSES/ConPTY terminal route");
            Check(service.IsSessionRunning, "PSES interactive session remains alive after debug completion");
            firstSessionCompletionObserved = recorder.SessionEndedCount == 1 && debugger.TerminationInfo?.Reason == DebugTerminationReason.NormalCompletion;

            var firstEndpoint = service as IAuthoritativePsesDebugEndpoint;
            Check(firstEndpoint is not null && firstEndpoint.IsSessionRunning, "first session completion retains the authoritative PSES host");
            var firstTeardown = await debugger.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
            debugger.Dispose();
            firstSessionTeardownObserved = firstTeardown;
            Check(firstSessionTeardownObserved, "first DAP session follows production disconnect and disposal teardown");
            var firstOwnershipAfterSettlement = firstEndpoint?.GetDebuggerOwnershipSnapshot();
            Check(firstOwnershipAfterSettlement is { IsValid: true, State: DebuggerLifecycleObservation.Terminated },
                "first natural-completion debugger cycle settles authoritative ownership");
            debuggerCycleResults.Enqueue(new
            {
                cycle = 1,
                completion = "natural",
                debuggerSessionId = debugger.SessionId,
                stopSucceeded = firstTeardown,
                ownership = firstOwnershipAfterSettlement?.State.ToString(),
                ownershipValid = firstOwnershipAfterSettlement?.IsValid,
                processId = service.ProcessId,
                sessionGeneration = service.SessionGeneration
            });
            await VerifyProfileAutoloadAsync("after-debug-cycle-1");

            hostReadyAfterFirstSession = Volatile.Read(ref terminalPromptObservationCount) > promptObservationsBeforeCompletion && service.IsInputWritable;
            Check(hostReadyAfterFirstSession, "authoritative interactive host reports writable readiness after first teardown");
            try
            {
                await service.WriteRawInputAsync("Write-Output 'AZ_POST_DEBUG_FIRST|HOST_READY'\r").WaitAsync(TimeSpan.FromSeconds(10));
                await WaitForAsync(() => TerminalContainsMarkerLine(output, "AZ_POST_DEBUG_FIRST|HOST_READY"), TimeSpan.FromSeconds(15));
                postFirstSessionCommandObserved = TerminalContainsMarkerLine(output, "AZ_POST_DEBUG_FIRST|HOST_READY");
            }
            catch (Exception ex)
            {
                failures.Enqueue($"post-debug interactive command could not be observed: {ex.GetType().Name}");
            }
            Check(postFirstSessionCommandObserved, "interactive command succeeds through the authoritative terminal after first teardown");

            var nextEndpoint = service as IAuthoritativePsesDebugEndpoint;
            var ownership = nextEndpoint?.GetDebuggerOwnershipSnapshot();
            ownershipAfterFirstTeardown = ownership is null ? "unavailable" : $"{ownership.State};valid={ownership.IsValid};session={ownership.DebuggerSessionId}";
            Check(nextEndpoint is not null && nextEndpoint.IsSessionRunning && nextEndpoint.ProcessId == processId &&
                nextEndpoint.SessionGeneration == sessionGeneration && !string.IsNullOrWhiteSpace(nextEndpoint.DebugServicePipeName),
                "fresh production endpoint lookup retains the same live host, generation and published DAP route");
            var secondSessionAllowed = nextEndpoint is not null && ownership is { IsValid: true } &&
                ownership.State is DebuggerLifecycleObservation.None or DebuggerLifecycleObservation.Terminated;
            Check(secondSessionAllowed,
                "production debugger ownership contract establishes that a second DAP session may start after teardown");
            if (nextEndpoint is not null && secondSessionAllowed)
            {
                var secondPath = Path.Combine(directory.FullName, "second-session.ps1");
                await File.WriteAllTextAsync(secondPath, "Write-Output 'AZ_SECOND_DAP_SESSION'" + Environment.NewLine);
                using var second = new PsesDapDebugSession(nextEndpoint);
                secondDebuggerSessionId = second.SessionId;
                var secondRecorder = new EventRecorder(second).Attach();
                await second.StartAsync(runtime, secondPath, Array.Empty<DebugBreakpointInfo>());
                secondSessionStarted = true;
                await secondRecorder.WaitForSessionEndedAsync();
                Check(second.SessionId != firstDebuggerSessionId && second.TerminationInfo?.Reason == DebugTerminationReason.NormalCompletion,
                    "second DAP session has a fresh identity and completes on the existing host");
                Check(service.IsSessionRunning && service.ProcessId == processId && service.SessionGeneration == sessionGeneration,
                    "second DAP session preserves authoritative PSES process and generation continuity");
                Check(TerminalContainsMarkerLine(output, "AZ_SECOND_DAP_SESSION"),
                    "second-session script output reaches the authoritative interactive terminal");
                var secondTeardown = await second.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Check(secondTeardown, "second DAP session teardown succeeds");
                second.Dispose();
                var postSecondOwnership = nextEndpoint.GetDebuggerOwnershipSnapshot();
                debuggerCycleResults.Enqueue(new
                {
                    cycle = 2,
                    completion = "natural",
                    debuggerSessionId = second.SessionId,
                    stopSucceeded = secondTeardown,
                    ownership = postSecondOwnership.State.ToString(),
                    ownershipValid = postSecondOwnership.IsValid,
                    processId = service.ProcessId,
                    sessionGeneration = service.SessionGeneration
                });
                await VerifyProfileAutoloadAsync("after-debug-cycle-2");
                laterSessionAllowed = postSecondOwnership.IsValid &&
                    postSecondOwnership.State is DebuggerLifecycleObservation.None or DebuggerLifecycleObservation.Terminated;
                completedScenarios.Enqueue("second DAP session identity, host continuity and terminal output");
                if (!laterSessionAllowed)
                    unreachedScenarios.Enqueue($"later DAP exception/Stop scenarios were not started; post-second-session ownership was {postSecondOwnership.State} (valid={postSecondOwnership.IsValid})");
            }
            completedScenarios.Enqueue("breakpoint, frame inspection, source mapping, Step Out/Over, event delivery, output and normal completion");
            await VerifyEditorExecutionRoutesAsync("natural-completion");
        }

        async Task VerifyHandledAndUnhandledExceptionsAsync()
        {
            var handledPath = Path.Combine(directory.FullName, "handled-exception.ps1");
            await File.WriteAllTextAsync(handledPath, "try { throw 'AZ_HANDLED_SOURCE' } catch { Write-Output 'AZ_HANDLED' }" + Environment.NewLine);
            using (var handled = new PsesDapDebugSession(service))
            {
                var recorder = new EventRecorder(handled).Attach();
                await handled.StartAsync(runtime, handledPath, Array.Empty<DebugBreakpointInfo>());
                await recorder.WaitForSessionEndedAsync();
                Check(handled.TerminationInfo?.Reason == DebugTerminationReason.NormalCompletion, "handled exception completes normally");
                Check(!recorder.TypedEvents.Any(value => value.Category == DebuggerEventCategory.Exception), "handled exception is not published as terminating");
                Check(CountTerminalMarkerLines(output, "AZ_HANDLED") == 1,
                    "handled exception script output appears exactly once on the authoritative terminal channel");
                Check(!recorder.Output.Any(value => value.Contains("AZ_HANDLED", StringComparison.Ordinal)),
                    "handled exception script output is not duplicated through DAP output events");
                var settled = await handled.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Check(settled, "handled exception debugger cycle settles successfully");
                var ownership = ((IAuthoritativePsesDebugEndpoint)service).GetDebuggerOwnershipSnapshot();
                Check(ownership.IsValid && ownership.State == DebuggerLifecycleObservation.Terminated,
                    "handled exception cycle releases debugger ownership only after settlement");
                debuggerCycleResults.Enqueue(new { cycle = 3, completion = "natural-handled-exception", debuggerSessionId = handled.SessionId, stopSucceeded = settled, ownership = ownership.State.ToString(), ownershipValid = ownership.IsValid, processId = service.ProcessId, sessionGeneration = service.SessionGeneration });
                await VerifyProfileAutoloadAsync("after-debug-cycle-3");
            }

            var nonTerminatingPath = Path.Combine(directory.FullName, "non-terminating-error.ps1");
            var nonTerminatingMarker = "AZ_AFTER_NONTERMINATING_ERROR";
            await File.WriteAllTextAsync(nonTerminatingPath,
                "Write-Error 'AZ_NONTERMINATING' -ErrorAction Continue; Write-Output '" + nonTerminatingMarker + "'" + Environment.NewLine);
            using (var nonTerminating = new PsesDapDebugSession(service))
            {
                var recorder = new EventRecorder(nonTerminating).Attach();
                await nonTerminating.StartAsync(runtime, nonTerminatingPath, Array.Empty<DebugBreakpointInfo>());
                await recorder.WaitForSessionEndedAsync();
                Check(nonTerminating.TerminationInfo?.Reason == DebugTerminationReason.NormalCompletion,
                    "ordinary non-terminating error preserves normal debugger completion");
                Check(!recorder.TypedEvents.Any(value => value.Category == DebuggerEventCategory.Exception),
                    "ordinary non-terminating error does not publish a terminating-exception event");
                Check(CountTerminalMarkerLines(output, nonTerminatingMarker) == 1,
                    "script execution continues to its marker after a non-terminating error");
                var settled = await nonTerminating.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
                var ownership = ((IAuthoritativePsesDebugEndpoint)service).GetDebuggerOwnershipSnapshot();
                Check(settled && ownership.IsValid && ownership.State == DebuggerLifecycleObservation.Terminated,
                    "non-terminating error execution settles and releases debugger ownership");
                debuggerOutcomeResults.Enqueue(new
                {
                    outcome = "non-terminating-error-continued",
                    terminationReason = nonTerminating.TerminationInfo?.Reason.ToString(),
                    stopSucceeded = settled,
                    ownership = ownership.State.ToString(),
                    ownershipValid = ownership.IsValid,
                    markerCount = CountTerminalMarkerLines(output, nonTerminatingMarker)
                });
            }

            var errorActionStopPath = Path.Combine(directory.FullName, "error-action-stop.ps1");
            var errorActionStopAfterMarker = "AZ_AFTER_ERROR_ACTION_STOP";
            await File.WriteAllTextAsync(errorActionStopPath,
                "Write-Error 'AZ_ERROR_ACTION_STOP' -ErrorAction Stop; Write-Output '" + errorActionStopAfterMarker + "'" + Environment.NewLine);
            using (var errorActionStop = new PsesDapDebugSession(service))
            {
                var recorder = new EventRecorder(errorActionStop).Attach();
                await errorActionStop.StartAsync(runtime, errorActionStopPath, Array.Empty<DebugBreakpointInfo>());
                await recorder.WaitForSessionEndedAsync();
                Check(errorActionStop.TerminationInfo?.Reason == DebugTerminationReason.TerminatingException,
                    "ErrorAction Stop is reported as an authoritative terminating execution outcome");
                Check(recorder.TypedEvents.Any(value => value.Category == DebuggerEventCategory.Exception &&
                    value.DisplayText.Contains("AZ_ERROR_ACTION_STOP", StringComparison.Ordinal)),
                    "ErrorAction Stop publishes a correlated debugger exception diagnostic");
                Check(!output.Any(value => value.Contains(errorActionStopAfterMarker, StringComparison.Ordinal)),
                    "execution does not continue past an ErrorAction Stop failure");
                var settled = await errorActionStop.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
                var ownership = ((IAuthoritativePsesDebugEndpoint)service).GetDebuggerOwnershipSnapshot();
                Check(settled && ownership.IsValid && ownership.State == DebuggerLifecycleObservation.Terminated,
                    "ErrorAction Stop execution settles and releases debugger ownership");
                debuggerOutcomeResults.Enqueue(new
                {
                    outcome = "error-action-stop",
                    terminationReason = errorActionStop.TerminationInfo?.Reason.ToString(),
                    stopSucceeded = settled,
                    ownership = ownership.State.ToString(),
                    ownershipValid = ownership.IsValid,
                    continuationObserved = output.Any(value => value.Contains(errorActionStopAfterMarker, StringComparison.Ordinal))
                });
            }

            var unhandledPath = Path.Combine(directory.FullName, "unhandled-exception.ps1");
            await File.WriteAllTextAsync(unhandledPath, "throw [System.InvalidOperationException]::new('AZ_UNHANDLED_SOURCE')" + Environment.NewLine);
            using (var unhandled = new PsesDapDebugSession(service))
            {
                exceptionDebuggerSessionId = unhandled.SessionId;
                var recorder = new EventRecorder(unhandled).Attach();
                await unhandled.StartAsync(runtime, unhandledPath, Array.Empty<DebugBreakpointInfo>());
                await recorder.WaitForSessionEndedAsync();
                Check(unhandled.TerminationInfo?.Reason == DebugTerminationReason.TerminatingException,
                    "unhandled PowerShell exception retains terminating-exception classification");
                Check(recorder.TypedEvents.Any(value => value.Category == DebuggerEventCategory.Exception && value.DisplayText.Contains("AZ_UNHANDLED_SOURCE", StringComparison.Ordinal)),
                    "unhandled exception carries its diagnostic event");
                Check(unhandled.SessionId != firstDebuggerSessionId && unhandled.SessionId != secondDebuggerSessionId, "repeated debug sessions receive distinct identities");
                Check(recorder.TypedEvents.All(value => value.SessionId == unhandled.SessionId), "repeated-session events use only the new identity");
                var settled = await unhandled.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Check(settled, "unhandled exception debugger cycle settles successfully");
                var ownership = ((IAuthoritativePsesDebugEndpoint)service).GetDebuggerOwnershipSnapshot();
                Check(ownership.IsValid && ownership.State == DebuggerLifecycleObservation.Terminated,
                    "unhandled exception cycle releases debugger ownership only after settlement");
                debuggerCycleResults.Enqueue(new { cycle = 4, completion = "natural-unhandled-exception", debuggerSessionId = unhandled.SessionId, stopSucceeded = settled, ownership = ownership.State.ToString(), ownershipValid = ownership.IsValid, processId = service.ProcessId, sessionGeneration = service.SessionGeneration });
                await VerifyProfileAutoloadAsync("after-debug-cycle-4");
                await VerifyEditorExecutionRoutesAsync("unhandled-exception");
            }
            completedScenarios.Enqueue("handled and unhandled exception behavior plus repeated DAP session identity");
        }

        async Task VerifyStopEventContainmentAndHostContinuityAsync()
        {
            var script = Path.Combine(directory.FullName, "stop-debug.ps1");
            await File.WriteAllTextAsync(script, "while ($true) { Start-Sleep -Milliseconds 100 }" + Environment.NewLine);
            using var debugger = new PsesDapDebugSession(service);
            var recorder = new EventRecorder(debugger).Attach();
            var endedObserverCalls = 0;
            debugger.SessionEnded += () => throw new InvalidOperationException("synthetic ended subscriber failure");
            debugger.SessionEnded += () => Interlocked.Increment(ref endedObserverCalls);
            await debugger.StartAsync(runtime, script, new[] { new DebugBreakpointInfo(script, 1) });
            await WaitForAsync(() => debugger.CurrentState == DebugSessionState.Paused, TimeSpan.FromSeconds(30));
            var explicitStopSucceeded = await debugger.StopAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Check(explicitStopSucceeded, "explicit Stop succeeds");
            await recorder.WaitForSessionEndedAsync();
            Check(debugger.TerminationInfo?.Reason == DebugTerminationReason.UserStop && debugger.TerminationInfo.WasUserRequested,
                "explicit Stop is classified as user requested");
            Check(recorder.Terminations.Count == 1 && recorder.SessionEndedCount == 1, "Stop publishes terminal notification once");
            Check(Volatile.Read(ref endedObserverCalls) > 0,
                "a throwing SessionEnded subscriber does not block later subscribers");
            Check(service.IsSessionRunning, "stopping DAP leaves the authoritative PSES process alive");
            var ownership = ((IAuthoritativePsesDebugEndpoint)service).GetDebuggerOwnershipSnapshot();
            Check(ownership.IsValid && ownership.State == DebuggerLifecycleObservation.Terminated,
                "explicit-stop debugger cycle releases ownership after provider and transport settlement");
            debuggerCycleResults.Enqueue(new { cycle = 5, completion = "explicit-stop", debuggerSessionId = debugger.SessionId, stopSucceeded = explicitStopSucceeded, ownership = ownership.State.ToString(), ownershipValid = ownership.IsValid, processId = service.ProcessId, sessionGeneration = service.SessionGeneration });
            await VerifyProfileAutoloadAsync("after-debug-cycle-5");
            await VerifyEditorExecutionRoutesAsync("breakpoint-stop");
            await service.WriteRawInputAsync("Write-Output 'AZ_POST_DEBUG|HOST_CONTINUITY'\r").WaitAsync(TimeSpan.FromSeconds(10));
            await WaitForAsync(() => TerminalContainsMarkerLine(output, "AZ_POST_DEBUG|HOST_CONTINUITY"), TimeSpan.FromSeconds(15));
            completedScenarios.Enqueue("intentional stop, terminal notification, and interactive host continuity");
        }

        void Check(bool condition, string description)
        {
            if (!condition) failures.Enqueue(description);
        }

        async Task<bool> TryWaitForAsync(Func<bool> condition, TimeSpan timeout)
        {
            try
            {
                await WaitForAsync(condition, timeout);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        async Task TryVerifyEditorExecutionRoutesAsync(string stage)
        {
            try
            {
                await VerifyEditorExecutionRoutesAsync(stage);
            }
            catch (Exception ex)
            {
                Check(false, $"editor execution routes after {stage} completed: {ex.GetType().Name}: {ex.Message}; stack={ex.StackTrace}");
            }
        }

        async Task VerifyEditorExecutionRoutesAsync(string stage)
        {
            var coordinator = editorCoordinator;
            if (coordinator is null)
            {
                Check(false, $"{stage}: production EditorExecutionCoordinator was not composed");
                return;
            }

            var savedPath = Path.Combine(directory.FullName, $"{stage}-saved-runfile.ps1");
            var savedMarker = $"AZ_EDITOR_SAVED_{stage}_{Guid.NewGuid():N}";
            var savedScript = $"Write-Output '{savedMarker}'";
            await File.WriteAllTextAsync(savedPath, savedScript + Environment.NewLine);
            await ExecuteEditorRequestAsync(new EditorExecutionRequest(
                Guid.NewGuid(), service.SessionGeneration, EditorExecutionMode.ScriptCall,
                Path.GetFileName(savedPath), savedScript,
                SavedScriptPath: savedPath,
                IsSavedClean: true,
                WorkingDirectory: directory.FullName,
                ExecuteInCurrentScope: false), savedMarker, $"{stage} saved Run File");

            var dirtyPath = Path.Combine(directory.FullName, $"{stage}-dirty-runfile.ps1");
            var diskMarker = $"AZ_EDITOR_DISK_{stage}_{Guid.NewGuid():N}";
            var dirtyBufferMarker = $"AZ_EDITOR_DIRTY_BUFFER_{stage}_{Guid.NewGuid():N}";
            await File.WriteAllTextAsync(dirtyPath, $"Write-Output '{diskMarker}'" + Environment.NewLine);
            await ExecuteEditorRequestAsync(new EditorExecutionRequest(
                Guid.NewGuid(), service.SessionGeneration, EditorExecutionMode.ScriptCall,
                Path.GetFileName(dirtyPath), $"Write-Output '{dirtyBufferMarker}'",
                SavedScriptPath: dirtyPath,
                IsSavedClean: false,
                WorkingDirectory: directory.FullName,
                ExecuteInCurrentScope: false), dirtyBufferMarker, $"{stage} dirty-buffer Run File");
            Check(!output.Any(value => value.Contains(diskMarker, StringComparison.Ordinal)),
                $"{stage}: dirty Run File executes current editor buffer instead of stale disk contents");

            var selectionMarker = $"AZ_EDITOR_SELECTION_{stage}_{Guid.NewGuid():N}";
            await ExecuteEditorRequestAsync(new EditorExecutionRequest(
                Guid.NewGuid(), service.SessionGeneration, EditorExecutionMode.RunSelection,
                $"{stage} selection", $"$global:IFAA_R7_Selection = '{selectionMarker}'; Write-Output $global:IFAA_R7_Selection",
                SavedScriptPath: savedPath,
                IsSavedClean: false,
                WorkingDirectory: directory.FullName,
                ExecuteInCurrentScope: true), selectionMarker, $"{stage} Run Selection");
        }

        async Task ExecuteEditorRequestAsync(EditorExecutionRequest request, string marker, string description)
        {
            var completionEvents = 0;
            void Observe(EditorExecutionEvent value)
            {
                if (value.RequestId == request.RequestId && value.Kind == EditorExecutionEventKind.Completed)
                    Interlocked.Increment(ref completionEvents);
            }

            var coordinator = editorCoordinator;
            if (coordinator is null)
            {
                Check(false, $"{description}: coordinator is unavailable");
                return;
            }

            coordinator.EventPublished += Observe;
            EditorExecutionResult result;
            var promptObservationAtAdmission = Volatile.Read(ref terminalPromptObservationCount);
            try
            {
                result = await coordinator.ExecuteAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
            }
            finally
            {
                coordinator.EventPublished -= Observe;
            }

            var outputMarkerCount = CountTerminalMarkerLines(output, marker);
            var resultMarkerCount = result.Outputs.Count(value => value.Payload.Contains(marker, StringComparison.Ordinal));
            await WaitForAsync(
                () => Volatile.Read(ref terminalPromptObservationCount) > promptObservationAtAdmission,
                TimeSpan.FromSeconds(15));
            var promptObservationAfterExecution = Volatile.Read(ref terminalPromptObservationCount);
            Check(result.Status == EditorExecutionStatus.Completed && result.RequestId == request.RequestId &&
                result.SessionGeneration == service.SessionGeneration &&
                result.BackendId == EditorExecutionCoordinator.StructuredBackendId,
                $"{description}: production editor coordinator reports a completed authoritative PSES execution");
            Check(completionEvents == 1, $"{description}: exactly one correlated editor completion event is published");
            Check(outputMarkerCount == 1,
                $"{description}: marker output appears exactly once on the authoritative terminal stream");
            editorRouteResults.Enqueue(new
            {
                stage = description,
                requestId = request.RequestId,
                mode = request.Mode.ToString(),
                isSavedClean = request.IsSavedClean,
                status = result.Status.ToString(),
                backend = result.BackendId,
                completionEventCount = completionEvents,
                promptObservationAtAdmission,
                promptObservationAfterExecution,
                promptReturnedAfterExecution = promptObservationAfterExecution > promptObservationAtAdmission,
                terminalMarkerCount = outputMarkerCount,
                resultMarkerCount
            });
        }
    }

    private static DebuggerFrameInspectionIdentity Identity(PsesDapDebugSession debugger, DebugCallStackFrame frame, long requestGeneration)
        => new(debugger.SessionId, debugger.PauseGeneration, requestGeneration, frame.FrameId, frame.FrameIndex)
        {
            ThreadId = frame.ThreadId,
            ProviderFrameId = frame.ProviderFrameId
        };

    private static bool HasDisplayValue(DebuggerVariableInspectionResult result, string name, params string[] acceptedDisplayValues)
        => result.Variables.Any(variable => NormalizeVariableName(variable.Name) == name && acceptedDisplayValues.Contains(variable.Value, StringComparer.Ordinal));

    private static bool HasName(DebuggerVariableInspectionResult result, string name)
        => result.Variables.Any(variable => NormalizeVariableName(variable.Name) == name);

    private static string NormalizeVariableName(string name)
        => name.StartsWith('$') ? name[1..] : name;

    private static object CreateFixtureInspectionEvidence(DebugCallStackFrame frame, DebuggerVariableInspectionResult result)
    {
        var fixtureNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "ParamInner", "LocalInner", "UniqueInner", "ArrayInner", "ObjectInner", "BreakHere",
            "ParamOuter", "LocalOuter", "ArrayOuter", "ObjectOuter", "AfterInner"
        };
        var selected = result.Variables
            .Where(variable => fixtureNames.Contains(NormalizeVariableName(variable.Name)))
            .Take(12)
            .Select(variable => new
            {
                Name = NormalizeVariableName(variable.Name),
                variable.Type,
                Value = variable.Value.Length <= 120 ? variable.Value : variable.Value[..120],
                variable.Scope,
                variable.IsExpandable,
                variable.ProviderFrameId,
                variable.FrameId
            })
            .ToArray();
        return new
        {
            frame.FunctionName,
            availability = result.Availability.ToString(),
            unavailableReason = result.Reason,
            providerFrameId = frame.ProviderFrameId,
            frame.FrameId,
            frame.ThreadId,
            sourceFile = Path.GetFileName(frame.ScriptName),
            frame.LineNumber,
            scopeNames = result.Variables.Select(variable => variable.Scope).Distinct(StringComparer.Ordinal).Take(8).ToArray(),
            matchingFixtureNames = result.Variables.Where(variable => fixtureNames.Contains(NormalizeVariableName(variable.Name))).Select(variable => NormalizeVariableName(variable.Name)).Distinct(StringComparer.Ordinal).Take(16).ToArray(),
            variables = selected,
            rawDapVariablesReferenceIdsAvailable = false
        };
    }

    private static bool TerminalContainsMarkerLine(IEnumerable<string> output, string marker)
        => CountTerminalMarkerLines(output, marker) > 0;

    private static int CountTerminalMarkerLines(IEnumerable<string> output, string marker)
    {
        var terminalText = Regex.Replace(string.Concat(output), "\\x1B\\[[0-?]*[ -/]*[@-~]", string.Empty);
        return terminalText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Count(line => string.Equals(line.Trim(), marker, StringComparison.Ordinal));
    }

    private static string ResolveTaskLocalHistoryPath(string? effectiveHistoryPath = null)
    {
        var appData = Environment.GetEnvironmentVariable("APPDATA");
        if (string.IsNullOrWhiteSpace(appData) || !Path.IsPathFullyQualified(appData))
            throw new InvalidOperationException("The task-local APPDATA path is required for synthetic-command integrity verification.");

        var fullAppData = Path.GetFullPath(appData);
        var taskEvidenceSegment = $"{Path.DirectorySeparatorChar}Codex_Work{Path.DirectorySeparatorChar}";
        if (!fullAppData.Contains(taskEvidenceSegment, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("PSReadLine history inspection is limited to the authorized task-local evidence tree.");

        var expectedHistoryDirectory = Path.GetFullPath(Path.Combine(
            fullAppData, "Microsoft", "Windows", "PowerShell", "PSReadLine"));
        var historyPath = string.IsNullOrWhiteSpace(effectiveHistoryPath)
            ? Path.Combine(expectedHistoryDirectory, "Visual Studio Code Host_history.txt")
            : Path.GetFullPath(effectiveHistoryPath);
        if (!historyPath.StartsWith(expectedHistoryDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The effective PSReadLine history path must remain inside task-local APPDATA.");
        return historyPath;
    }

    private static bool TaskLocalHistoryContains(string historyPath, string expectedCommand)
    {
        if (!File.Exists(historyPath)) return false;
        return File.ReadLines(historyPath).Any(line =>
            string.Equals(line.TrimEnd('\r', '\n'), expectedCommand, StringComparison.Ordinal));
    }

    private static string? ResolveProductionEvidencePath(string testName)
    {
        var configuredPath = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_EVIDENCE_PATH");
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            return null;
        }

        if (!Path.IsPathFullyQualified(configuredPath))
        {
            throw new InvalidOperationException("Production PSES evidence path must be fully qualified.");
        }

        return Directory.Exists(configuredPath)
            ? Path.Combine(configuredPath, $"{testName}.json")
            : configuredPath;
    }

    private static string? EnableProductionDeveloperDiagnostics()
    {
        // DeveloperDiagnostics resolves its root from ApplicationBranding.LocalApplicationDataRoot,
        // not the test process's LOCALAPPDATA environment override. Read and verify that actual
        // authorized destination instead of asserting against an ineffective override.
        var actualRoot = Path.GetFullPath(DeveloperDiagnostics.DeveloperDebuggingSessionsDirectory);
        if (!Path.IsPathFullyQualified(actualRoot))
            throw new InvalidOperationException("The production DeveloperDebugging destination must be fully qualified.");
        DeveloperDiagnostics.Disable(reason: "Start isolated R8 production integration diagnostic session");
        DeveloperDiagnostics.Enable(reason: "IFAA-REVIEW-02-R8 production integration diagnostics");
        var currentDirectory = DeveloperDiagnostics.CurrentSessionDirectory;
        var expectedPrefix = Path.TrimEndingDirectorySeparator(actualRoot) + Path.DirectorySeparatorChar;
        if (string.IsNullOrWhiteSpace(currentDirectory) ||
            !Path.GetFullPath(currentDirectory).StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("DeveloperDebugging did not create its session beneath the actual authorized destination.");
        return currentDirectory;
    }

    private static string CreateTaskLocalPsesDataRoot()
    {
        var taskRoot = Path.GetFullPath(TestRepositoryPaths.GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work"));
        var configuredRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_TEST_APPLICATION_DATA_ROOT")
            ?? throw new InvalidOperationException("Task-local PSES application-data root must be configured.");
        var root = Path.GetFullPath(configuredRoot);
        if (!root.StartsWith(taskRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("PSES application-data root must remain beneath Codex_Work.");
        var sessionRoot = Path.Combine(root, "az-dap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sessionRoot);
        return sessionRoot;
    }

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < deadline)
        {
            if (condition()) return;
            await Task.Delay(50);
        }

        Assert.True(condition(), "The expected production PSES/DAP state was not observed before the timeout.");
    }

    private static string ReadSharedText(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static PowerShellRuntimeInfo? FindRuntime()
    {
        var path = Environment.GetEnvironmentVariable("PS7SCRIPT_DESK_TEST_PWSH");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        var version = FileVersionInfo.GetVersionInfo(path);
        var actualVersion = new Version(version.ProductMajorPart, version.ProductMinorPart, version.ProductBuildPart);
        return new PowerShellRuntimeInfo($"AZ PowerShell {actualVersion}", "Core", actualVersion.ToString(),
            actualVersion, "x64", path, "Phase2C-AZ", true, false, true, true);
    }

    private static string QuoteForPowerShell(string value)
        => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private sealed class EventRecorder(PsesDapDebugSession debugger)
    {
        private readonly ConcurrentQueue<DebuggerEvent> _typedEvents = new();
        private readonly ConcurrentQueue<string> _output = new();
        private readonly ConcurrentQueue<DebugTerminationInfo> _terminations = new();
        private readonly ConcurrentQueue<(string? ScriptPath, int LineNumber)> _locations = new();
        private int _sessionEndedCount;

        public IReadOnlyList<DebuggerEvent> TypedEvents => _typedEvents.ToArray();
        public IReadOnlyList<string> Output => _output.ToArray();
        public IReadOnlyList<DebugTerminationInfo> Terminations => _terminations.ToArray();
        public IReadOnlyList<(string? ScriptPath, int LineNumber)> Locations => _locations.ToArray();
        public int SessionEndedCount => Volatile.Read(ref _sessionEndedCount);

        public TaskCompletionSource<bool> SessionEndedSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public EventRecorder Attach()
        {
            debugger.TypedEventReceived += value => _typedEvents.Enqueue(value);
            debugger.OutputReceived += value => _output.Enqueue(value);
            debugger.Terminated += value => _terminations.Enqueue(value);
            debugger.SessionEnded += () =>
            {
                Interlocked.Increment(ref _sessionEndedCount);
                SessionEndedSignal.TrySetResult(true);
            };
            debugger.BreakpointHit += (path, line) => _locations.Enqueue((path, line));
            return this;
        }

        public async Task WaitForSessionEndedAsync()
        {
            // The event recorder is attached lazily so callers can attach faulting
            // observers first when checking multicast isolation.
            await SessionEndedSignal.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }
}

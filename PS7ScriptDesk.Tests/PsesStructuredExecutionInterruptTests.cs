using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.PowerShell.Services;

namespace PS7ScriptDesk.Tests;

public sealed class PsesStructuredExecutionInterruptTests
{
    [Fact(Timeout = 240_000)]
    public async Task ProductionPsesStructuredInterruptsRecoverReadHostSecureStringSleepAndNativeChild()
    {
        var runtime = FindRuntime();
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        if (runtime is null || string.IsNullOrWhiteSpace(psesRoot) ||
            !File.Exists(Path.Combine(psesRoot, "PowerShellEditorServices", "Start-EditorServices.ps1")))
            throw Xunit.Sdk.SkipException.ForSkip("Structured interruption production group requires the maintained PSES runtime root and PowerShell 7.");

        const long runtimeGeneration = 73;
        var runtimeSessionId = Guid.NewGuid();
        var output = new ConcurrentQueue<string>();
        using var service = new PsesOwnedInteractiveSessionService(
            experimentalRunFileBridge: null,
            experimentalRunSelectionBridge: null,
            editorBridgeFeatureGate: new PsesEditorBridgeFeatureGate(true),
            loadProfilesAtStartup: false,
            externalProcessDataRootResolver: CreateTaskLocalPsesDataRoot);
        await service.StartSessionAsync(runtime, record => output.Enqueue(record.Text), Environment.CurrentDirectory)
            .WaitAsync(TimeSpan.FromSeconds(45));
        service.SetRuntimeSessionIdentity(runtimeSessionId, runtimeGeneration);
        var processId = service.ProcessId!.Value;
        var terminalGeneration = service.CurrentSessionGeneration;
        var cases = new[]
        {
            (Name: "Read-Host Run File", Mode: EditorExecutionMode.ScriptCall, InScope: false,
                Script: "Write-Output 'PS7SD_WAIT_READHOST'; $null = Read-Host 'PS7SD_DISPOSABLE_READHOST_PROMPT'; Write-Output 'PS7SD_AFTER_READHOST'", Marker: "PS7SD_WAIT_READHOST", ActiveMarker: "PS7SD_DISPOSABLE_READHOST_PROMPT", AfterMarker: "PS7SD_AFTER_READHOST"),
            (Name: "SecureString Run File", Mode: EditorExecutionMode.ScriptCall, InScope: false,
                Script: "Write-Output 'PS7SD_WAIT_SECURE'; $null = Read-Host -AsSecureString 'PS7SD_DISPOSABLE_SECURE_PROMPT'; Write-Output 'PS7SD_AFTER_SECURE'", Marker: "PS7SD_WAIT_SECURE", ActiveMarker: "PS7SD_DISPOSABLE_SECURE_PROMPT", AfterMarker: "PS7SD_AFTER_SECURE"),
            (Name: "Start-Sleep Run Selection", Mode: EditorExecutionMode.RunSelection, InScope: true,
                Script: "Write-Output 'PS7SD_WAIT_SLEEP'; Start-Sleep -Seconds 60; Write-Output 'PS7SD_AFTER_SLEEP'", Marker: "PS7SD_WAIT_SLEEP", ActiveMarker: "PS7SD_WAIT_SLEEP", AfterMarker: "PS7SD_AFTER_SLEEP"),
            (Name: "Native child Run File", Mode: EditorExecutionMode.ScriptCall, InScope: false,
                Script: "Write-Output 'PS7SD_WAIT_NATIVE'; ping.exe -t 127.0.0.1; Write-Output 'PS7SD_AFTER_NATIVE'", Marker: "PS7SD_WAIT_NATIVE", ActiveMarker: "Reply from", AfterMarker: "PS7SD_AFTER_NATIVE")
        };

        try
        {
            foreach (var scenario in cases)
            {
                var requestId = Guid.NewGuid();
                var evidenceDirectory = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_R3_EXPERIMENT_DIRECTORY")
                    ?? throw new InvalidOperationException("R3 production sentinel evidence directory must be explicitly configured.");
                Directory.CreateDirectory(evidenceDirectory);
                var sentinelPath = Path.Combine(evidenceDirectory, $"acceptance-{Guid.NewGuid():N}.sentinel");
                var readiness = new TaskCompletionSource<StructuredPromptReadyObservation>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnPromptReady(StructuredPromptReadyObservation observation)
                {
                    if (observation.RequestId == requestId)
                        readiness.TrySetResult(observation);
                }
                service.StructuredPromptReadyObserved += OnPromptReady;
                using var cancellation = new CancellationTokenSource();
                try
                {
                    var sentinelScript = $"[IO.File]::WriteAllText('{sentinelPath.Replace("'", "''")}', 'continued')";
                    var execution = service.ExecuteStructuredScriptAsync(requestId, terminalGeneration,
                        scenario.Name, scenario.Script + "; " + sentinelScript, scenario.InScope, record => output.Enqueue(record.Text),
                        cancellation.Token, mode: scenario.Mode, directRunSelectionApproved: scenario.Mode == EditorExecutionMode.RunSelection);
                    await WaitForAsync(output, scenario.Marker, TimeSpan.FromSeconds(15));
                    if (scenario.ActiveMarker != scenario.Marker)
                        await WaitForAsync(output, scenario.ActiveMarker, TimeSpan.FromSeconds(10));
                    var started = Stopwatch.GetTimestamp();
                    var sent = await service.InterruptStructuredExecutionAsync(requestId, runtimeSessionId,
                        runtimeGeneration, terminalGeneration, processId, cancellation.Cancel).WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.True(sent, $"Native ETX was not admitted for {scenario.Name}.");
                    var result = await execution.WaitAsync(TimeSpan.FromSeconds(30));
                    var latency = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    Assert.True(result.CompletionObserved, $"PSES did not authoritatively settle {scenario.Name}: {result.Status}; {result.ErrorMessage}");
                    var prompt = await readiness.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.Equal(terminalGeneration, prompt.TerminalGeneration);
                    Assert.Equal(processId, prompt.ProcessId);
                    Assert.True(service.IsSessionRunning && service.ProcessId == processId && service.CurrentSessionGeneration == terminalGeneration,
                        $"PowerShell session identity changed during {scenario.Name}.");
                    Assert.True(latency < 30_000, $"Interrupt latency exceeded the bounded interval for {scenario.Name}.");

                    var followupMarker = "PS7SD_FOLLOWUP_" + Guid.NewGuid().ToString("N");
                    var followup = await service.ExecuteStructuredScriptAsync(Guid.NewGuid(), terminalGeneration,
                        "same-session follow-up", $"Write-Output '{followupMarker}'", false,
                        record => output.Enqueue(record.Text)).WaitAsync(TimeSpan.FromSeconds(30));
                    Assert.Equal(EditorExecutionStatus.Completed, followup.Status);
                    Assert.True(followup.CompletionObserved);
                    await WaitForAsync(output, followupMarker, TimeSpan.FromSeconds(10));
                    Assert.DoesNotContain(output, text => text.Contains(scenario.AfterMarker, StringComparison.Ordinal));
                    var continuedAfterInterrupt = File.Exists(sentinelPath);
                    Assert.False(continuedAfterInterrupt, $"Independent sentinel proves statements after {scenario.Name} executed. Captured output: {string.Join("\\n", output)}");
                    Assert.True(service.IsSessionRunning && service.ProcessId == processId && service.CurrentSessionGeneration == terminalGeneration);
                    try { File.Delete(sentinelPath); } catch { }
                }
                finally
                {
                    service.StructuredPromptReadyObserved -= OnPromptReady;
                }
            }
        }
        finally
        {
            await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    [Fact(Timeout = 180_000)]
    public async Task ProductionPsesDirectPromptCancellationStopsOrdinaryAndSecureReadHost()
    {
        var runtime = FindRuntime();
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        if (runtime is null || string.IsNullOrWhiteSpace(psesRoot) ||
            !File.Exists(Path.Combine(psesRoot, "PowerShellEditorServices", "Start-EditorServices.ps1")))
            throw Xunit.Sdk.SkipException.ForSkip("Direct prompt cancellation requires the maintained PSES runtime root and PowerShell 7.");

        var evidenceDirectory = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_R3_EXPERIMENT_DIRECTORY")
            ?? throw new InvalidOperationException("Task-local direct prompt evidence directory must be explicitly configured.");
        Directory.CreateDirectory(evidenceDirectory);
        var output = new ConcurrentQueue<string>();
        using var service = new PsesOwnedInteractiveSessionService(
            experimentalRunFileBridge: null,
            experimentalRunSelectionBridge: null,
            editorBridgeFeatureGate: null,
            loadProfilesAtStartup: false,
            externalProcessDataRootResolver: CreateTaskLocalPsesDataRoot);
        await service.StartSessionAsync(runtime, record => output.Enqueue(record.Text), Environment.CurrentDirectory)
            .WaitAsync(TimeSpan.FromSeconds(45));
        var processId = service.ProcessId!.Value;
        var terminalGeneration = service.CurrentSessionGeneration;
        var evidenceSteps = new List<string> { "session-started" };
        Exception? primaryFailure = null;
        var cases = new[]
        {
            (Name: "ordinary", Prompt: "PS7SD_DIRECT_ORDINARY_PROMPT", Before: "PS7SD_DIRECT_ORDINARY_BEFORE", After: "PS7SD_DIRECT_ORDINARY_AFTER", Secure: false),
            (Name: "secure", Prompt: "PS7SD_DIRECT_SECURE_PROMPT", Before: "PS7SD_DIRECT_SECURE_BEFORE", After: "PS7SD_DIRECT_SECURE_AFTER", Secure: true)
        };

        try
        {
            foreach (var scenario in cases)
            {
                var sentinelPath = Path.Combine(evidenceDirectory, $"direct-{scenario.Name}-{Guid.NewGuid():N}.sentinel");
                var beforePrefix = scenario.Before[..^5];
                var beforeSuffix = scenario.Before[^5..];
                var promptPrefix = scenario.Prompt[..^4];
                var promptSuffix = scenario.Prompt[^4..];
                var beforeExpression = $"'{beforePrefix}' + '{beforeSuffix}'";
                var promptExpression = $"'{promptPrefix}' + '{promptSuffix}'";
                var readHost = scenario.Secure
                    ? $"Read-Host -AsSecureString ({promptExpression})"
                    : $"Read-Host ({promptExpression})";
                var afterPrefix = scenario.After[..^5];
                var afterSuffix = scenario.After[^5..];
                var script = $"$beforeMarker = {beforeExpression}; Write-Output $beforeMarker; $null = {readHost}; $afterMarker = '{afterPrefix}' + '{afterSuffix}'; Write-Output $afterMarker; [IO.File]::WriteAllText('{sentinelPath.Replace("'", "''")}', 'continued')";
                var requestId = Guid.NewGuid();
                var completion = new TaskCompletionSource<LiveConsoleCommandCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnCompleted(LiveConsoleCommandCompletion value)
                {
                    if (value.RequestId == requestId) completion.TrySetResult(value);
                }
                service.InteractiveCommandCompleted += OnCompleted;
                try
                {
                    var submission = await service.ExecuteConsoleCommandAsync(script, record => output.Enqueue(record.Text), requestId)
                        .WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.Equal(LiveConsoleCommandOutcome.Submitted, submission.Outcome);
                    evidenceSteps.Add($"{scenario.Name}-submitted");
                    await WaitForAsync(output, scenario.Before, TimeSpan.FromSeconds(10));
                    await WaitForAsync(output, scenario.Prompt, TimeSpan.FromSeconds(10));
                    evidenceSteps.Add($"{scenario.Name}-readhost-prompt-observed");

                    await service.WriteRawInputAsync("\u0003").WaitAsync(TimeSpan.FromSeconds(10));
                    evidenceSteps.Add($"{scenario.Name}-ctrlc-written");
                    var result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    Assert.True(result.Outcome is LiveConsoleCommandOutcome.Interrupted or LiveConsoleCommandOutcome.PromptObserved,
                        $"Direct {scenario.Name} Read-Host did not return to a prompt: {result.Outcome}.");
                    evidenceSteps.Add($"{scenario.Name}-cancelled-{result.Outcome}");
                }
                finally
                {
                    service.InteractiveCommandCompleted -= OnCompleted;
                }
                Assert.DoesNotContain(output, text => text.Contains(scenario.After, StringComparison.Ordinal));
                Assert.False(File.Exists(sentinelPath), $"Statements after direct {scenario.Name} Read-Host continued.");
                Assert.True(service.IsSessionRunning && service.ProcessId == processId && service.CurrentSessionGeneration == terminalGeneration,
                    $"The authoritative PSES session changed during direct {scenario.Name} Read-Host cancellation.");
                evidenceSteps.Add($"{scenario.Name}-session-preserved");

                var followupMarker = "PS7SD_DIRECT_FOLLOWUP_" + Guid.NewGuid().ToString("N");
                var followupId = Guid.NewGuid();
                var followupCompletion = new TaskCompletionSource<LiveConsoleCommandCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnFollowupCompleted(LiveConsoleCommandCompletion value)
                {
                    if (value.RequestId == followupId) followupCompletion.TrySetResult(value);
                }
                service.InteractiveCommandCompleted += OnFollowupCompleted;
                try
                {
                    var followup = await service.ExecuteConsoleCommandAsync($"Write-Output '{followupMarker}'", record => output.Enqueue(record.Text), followupId)
                        .WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.Equal(LiveConsoleCommandOutcome.Submitted, followup.Outcome);
                    var followupResult = await followupCompletion.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    Assert.Equal(LiveConsoleCommandOutcome.PromptObserved, followupResult.Outcome);
                }
                finally
                {
                    service.InteractiveCommandCompleted -= OnFollowupCompleted;
                }
                await WaitForAsync(output, followupMarker, TimeSpan.FromSeconds(10));
                Assert.True(service.IsSessionRunning && service.ProcessId == processId && service.CurrentSessionGeneration == terminalGeneration);
                evidenceSteps.Add($"{scenario.Name}-followup-preserved");
            }

            foreach (var scenario in cases)
            {
                var promptMarker = "PS7SD_EMPTY_" + scenario.Name.ToUpperInvariant() + "_PROMPT";
                var resultMarker = "PS7SD_EMPTY_" + scenario.Name.ToUpperInvariant() + "_LENGTH";
                var promptPrefix = promptMarker[..^4];
                var promptSuffix = promptMarker[^4..];
                var resultPrefix = resultMarker[..^6];
                var resultSuffix = resultMarker[^6..];
                var readHost = scenario.Secure
                    ? $"Read-Host -AsSecureString ('{promptPrefix}' + '{promptSuffix}')"
                    : $"Read-Host ('{promptPrefix}' + '{promptSuffix}')";
                var resultExpression = $"'{resultPrefix}' + '{resultSuffix}=' + $answer.Length";
                var requestId = Guid.NewGuid();
                var completion = new TaskCompletionSource<LiveConsoleCommandCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnCompleted(LiveConsoleCommandCompletion value)
                {
                    if (value.RequestId == requestId) completion.TrySetResult(value);
                }
                service.InteractiveCommandCompleted += OnCompleted;
                try
                {
                    var submission = await service.ExecuteConsoleCommandAsync(
                        $"$answer = {readHost}; Write-Output ({resultExpression})",
                        record => output.Enqueue(record.Text), requestId).WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.Equal(LiveConsoleCommandOutcome.Submitted, submission.Outcome);
                    await WaitForAsync(output, promptMarker, TimeSpan.FromSeconds(10));

                    await service.WriteRawInputAsync("\r").WaitAsync(TimeSpan.FromSeconds(10));
                    var result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    Assert.Equal(LiveConsoleCommandOutcome.PromptObserved, result.Outcome);
                    evidenceSteps.Add($"empty-{scenario.Name}-accepted");
                }
                finally
                {
                    service.InteractiveCommandCompleted -= OnCompleted;
                }
                await WaitForAsync(output, resultMarker + "=0", TimeSpan.FromSeconds(10));
                Assert.True(service.IsSessionRunning && service.ProcessId == processId && service.CurrentSessionGeneration == terminalGeneration,
                    $"Intentional empty {scenario.Name} input changed the authoritative PSES session.");
                evidenceSteps.Add($"empty-{scenario.Name}-session-preserved");
            }
        }
        catch (Exception ex)
        {
            primaryFailure = ex;
            throw;
        }
        finally
        {
            Exception? shutdownFailure = null;
            try { await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
            catch (Exception ex) { shutdownFailure = ex; }

            string? tracePath = null;
            string[] traceLines = [];
            var traceDirectory = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_R8_SHUTDOWN_TRACE_DIRECTORY");
            var traceId = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_R8_SHUTDOWN_TRACE_ID");
            if (!string.IsNullOrWhiteSpace(traceDirectory) && Guid.TryParse(traceId, out var parsedTraceId))
            {
                tracePath = Path.Combine(traceDirectory, $"R8ShutdownTrace_{parsedTraceId:N}_{processId}.log");
                if (File.Exists(tracePath))
                    traceLines = File.ReadAllLines(tracePath);
            }

            var evidencePath = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_EVIDENCE_PATH");
            if (!string.IsNullOrWhiteSpace(evidencePath))
                File.WriteAllText(evidencePath, System.Text.Json.JsonSerializer.Serialize(new
                {
                    test = nameof(ProductionPsesDirectPromptCancellationStopsOrdinaryAndSecureReadHost),
                    processId,
                    terminalGeneration,
                    sessionRunningAfterShutdown = service.IsSessionRunning,
                    evidenceSteps,
                    output = output.ToArray(),
                    tracePath,
                    traceLines,
                    primaryFailure = primaryFailure?.ToString(),
                    shutdownFailure = shutdownFailure?.ToString()
                }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));

            if (shutdownFailure is not null)
            {
                if (primaryFailure is not null)
                    throw new AggregateException("The direct prompt test and its PSES shutdown both failed.", primaryFailure, shutdownFailure);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(shutdownFailure).Throw();
            }
        }
    }

    [Fact]
    public Task ActiveRunFileInterruptFlushesNativeEtxToCapturedTransport() => AssertActiveRequestFlushesEtxAsync();

    [Fact]
    public Task ActiveRunSelectionInterruptFlushesNativeEtxToCapturedTransport() => AssertActiveRequestFlushesEtxAsync();

    [Fact]
    public async Task BrokerCancellationCallbackPrecedesNativeEtxWriteAndFlushCompletesBeforeReturn()
    {
        using var fixture = new InterruptFixture();
        var callbackObserved = false;

        var sent = await fixture.Service.InterruptStructuredExecutionAsync(
            fixture.RequestId, fixture.RuntimeSessionId, fixture.RuntimeGeneration,
            fixture.TerminalGeneration, fixture.ProcessId,
            () =>
            {
                Assert.Equal(0, fixture.Input.Length);
                callbackObserved = true;
            });

        Assert.True(sent);
        Assert.True(callbackObserved);
        Assert.Equal(new byte[] { 3 }, await fixture.ReadInputAsync());
    }

    [Fact]
    public async Task KeyboardCtrlCFlushesCapturedBridgeCancellationBeforeNativeEtx()
    {
        using var fixture = new InterruptFixture();
        var pipeName = "ps7sd-interrupt-test-" + Guid.NewGuid().ToString("N");
        const string secret = "task-local-test-secret";
        const string bridgeGeneration = "interrupt-test-generation";
        var hostInstanceId = Guid.NewGuid();
        var runspaceInstanceId = Guid.NewGuid();
        await using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var accept = server.WaitForConnectionAsync();
        var connect = PsesEditorExecutionBridgeClient.ConnectAsync(
            pipeName, secret, fixture.ProcessId, bridgeGeneration, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        await accept.WaitAsync(TimeSpan.FromSeconds(5));

        using var reader = new StreamReader(server, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        using var writer = new StreamWriter(server, new UTF8Encoding(false), 4096, leaveOpen: true)
        { AutoFlush = true, NewLine = "\n" };
        using (var authentication = JsonDocument.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!))
            Assert.Equal(secret, authentication.RootElement.GetProperty("Token").GetString());
        await writer.WriteLineAsync(JsonSerializer.Serialize(new
        {
            Operation = "ready",
            Status = "Authenticated",
            ProtocolVersion = 2,
            ProcessId = fixture.ProcessId,
            Generation = bridgeGeneration,
            HostInstanceId = hostInstanceId,
            RunspaceInstanceId = runspaceInstanceId,
            ExecutionTargetRunspaceInstanceId = runspaceInstanceId,
            ExecutionTargetGeneration = 0L,
            IsRemoteRunspace = false,
            ComputerName = "localhost"
        }));

        await using var bridge = await connect;
        var execution = bridge.ExecuteAsync(fixture.RequestId, fixture.TerminalGeneration,
            "Write-Output 'pending'", scriptScope: true, CancellationToken.None);
        using (var executeRequest = JsonDocument.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!))
            Assert.Equal(fixture.RequestId.ToString("N"), executeRequest.RootElement.GetProperty("RequestId").GetString());
        fixture.SetBridgeClient(bridge);

        var inputGate = (SemaphoreSlim)fixture.GetField("_terminalInputGate")!;
        await inputGate.WaitAsync();
        try
        {
            var nativeInterrupt = fixture.WriteNativeCtrlCAsync();
            using var cancellation = JsonDocument.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!);
            var cancellationRoot = cancellation.RootElement;
            Assert.Equal("cancel", cancellationRoot.GetProperty("Operation").GetString());
            Assert.Equal(fixture.RequestId.ToString("N"), cancellationRoot.GetProperty("RequestId").GetString());
            Assert.Empty(await fixture.ReadInputAsync());

            inputGate.Release();
            await nativeInterrupt.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new byte[] { 3 }, await fixture.ReadInputAsync());
        }
        finally
        {
            if (inputGate.CurrentCount == 0) inputGate.Release();
        }

        await writer.WriteLineAsync(JsonSerializer.Serialize(new
        {
            Operation = "cancelAcknowledged",
            RequestId = fixture.RequestId.ToString("N"),
            ProcessId = fixture.ProcessId,
            Generation = bridgeGeneration,
            HostInstanceId = hostInstanceId,
            RunspaceInstanceId = runspaceInstanceId,
            ExecutionTargetRunspaceInstanceId = runspaceInstanceId,
            ExecutionTargetGeneration = 0L,
            AdmittedTargetRunspaceInstanceId = runspaceInstanceId,
            AdmittedTargetGeneration = 0L,
            IsRemoteRunspace = false,
            ComputerName = "localhost",
            SessionGeneration = (long)fixture.TerminalGeneration,
            ProtocolVersion = 2,
            Status = "CancellationRequested"
        }));
        await writer.WriteLineAsync(JsonSerializer.Serialize(new
        {
            Operation = "complete",
            RequestId = fixture.RequestId.ToString("N"),
            ProcessId = fixture.ProcessId,
            Generation = bridgeGeneration,
            HostInstanceId = hostInstanceId,
            RunspaceInstanceId = runspaceInstanceId,
            ExecutionTargetRunspaceInstanceId = runspaceInstanceId,
            ExecutionTargetGeneration = 0L,
            AdmittedTargetRunspaceInstanceId = runspaceInstanceId,
            AdmittedTargetGeneration = 0L,
            IsRemoteRunspace = false,
            ComputerName = "localhost",
            SessionGeneration = (long)fixture.TerminalGeneration,
            ProtocolVersion = 2,
            Status = "Cancelled"
        }));
        Assert.Equal(BridgeExecutionStatus.Cancelled, (await execution.WaitAsync(TimeSpan.FromSeconds(5))).Status);
    }

    [Fact]
    public async Task CallerCancellationWithoutTerminalBridgeResponseReportsBoundedSettlementFailure()
    {
        using var fixture = new InterruptFixture();
        var pipeName = "ps7sd-settlement-test-" + Guid.NewGuid().ToString("N");
        const string secret = "task-local-test-secret";
        const string bridgeGeneration = "settlement-test-generation";
        var hostInstanceId = Guid.NewGuid();
        var runspaceInstanceId = Guid.NewGuid();
        await using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var accept = server.WaitForConnectionAsync();
        var connect = PsesEditorExecutionBridgeClient.ConnectAsync(
            pipeName, secret, fixture.ProcessId, bridgeGeneration, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        await accept.WaitAsync(TimeSpan.FromSeconds(5));

        using var reader = new StreamReader(server, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        using var writer = new StreamWriter(server, new UTF8Encoding(false), 4096, leaveOpen: true)
        { AutoFlush = true, NewLine = "\n" };
        using (var authentication = JsonDocument.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!))
            Assert.Equal(secret, authentication.RootElement.GetProperty("Token").GetString());
        await writer.WriteLineAsync(JsonSerializer.Serialize(new
        {
            Operation = "ready",
            Status = "Authenticated",
            ProtocolVersion = 2,
            ProcessId = fixture.ProcessId,
            Generation = bridgeGeneration,
            HostInstanceId = hostInstanceId,
            RunspaceInstanceId = runspaceInstanceId,
            ExecutionTargetRunspaceInstanceId = runspaceInstanceId,
            ExecutionTargetGeneration = 0L,
            IsRemoteRunspace = false,
            ComputerName = "localhost"
        }));

        await using var bridge = await connect;
        using var cancellation = new CancellationTokenSource();
        var execution = bridge.ExecuteAsync(fixture.RequestId, fixture.TerminalGeneration,
            "Write-Output 'pending'", scriptScope: true, cancellation.Token);
        using (var execute = JsonDocument.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!))
            Assert.Equal("execute", execute.RootElement.GetProperty("Operation").GetString());

        cancellation.Cancel();
        using (var cancel = JsonDocument.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!))
            Assert.Equal("cancel", cancel.RootElement.GetProperty("Operation").GetString());
        await writer.WriteLineAsync(JsonSerializer.Serialize(new
        {
            Operation = "cancelAcknowledged",
            RequestId = fixture.RequestId.ToString("N"),
            ProcessId = fixture.ProcessId,
            Generation = bridgeGeneration,
            HostInstanceId = hostInstanceId,
            RunspaceInstanceId = runspaceInstanceId,
            ExecutionTargetRunspaceInstanceId = runspaceInstanceId,
            ExecutionTargetGeneration = 0L,
            AdmittedTargetRunspaceInstanceId = runspaceInstanceId,
            AdmittedTargetGeneration = 0L,
            IsRemoteRunspace = false,
            ComputerName = "localhost",
            SessionGeneration = (long)fixture.TerminalGeneration,
            ProtocolVersion = 2,
            Status = "CancellationRequested"
        }));

        var failure = await Assert.ThrowsAsync<EditorBridgeSettlementException>(
            () => execution.WaitAsync(TimeSpan.FromSeconds(8)));
        Assert.Contains("bounded cancellation window", failure.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => bridge.GetExecutionReadinessAsync(
            fixture.TerminalGeneration, CancellationToken.None));
    }

    private static async Task AssertActiveRequestFlushesEtxAsync()
    {
        using var fixture = new InterruptFixture();

        var sent = await fixture.Service.InterruptStructuredExecutionAsync(
            fixture.RequestId, fixture.RuntimeSessionId, fixture.RuntimeGeneration,
            fixture.TerminalGeneration, fixture.ProcessId);

        Assert.True(sent);
        Assert.Equal(new byte[] { 3 }, await fixture.ReadInputAsync());
    }

    [Fact]
    public async Task CompletionObservedBeforeWriteAdmissionPreventsStaleEtx()
    {
        using var fixture = new InterruptFixture();
        fixture.SetField("_activeStructuredRequestCompletionObserved", true);

        var sent = await fixture.Service.InterruptStructuredExecutionAsync(
            fixture.RequestId, fixture.RuntimeSessionId, fixture.RuntimeGeneration,
            fixture.TerminalGeneration, fixture.ProcessId);

        Assert.False(sent);
        Assert.Empty(await fixture.ReadInputAsync());
    }

    [Fact]
    public async Task CancelledInputGateAcquisitionReleasesInterruptReservationExactlyOnce()
    {
        using var fixture = new InterruptFixture();
        var inputGate = (SemaphoreSlim)fixture.GetField("_terminalInputGate")!;
        await inputGate.WaitAsync();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => fixture.WriteNativeCtrlCAsync(cancellation.Token));

            Assert.Null(fixture.GetField("_structuredInterruptReservationRequestId"));
            Assert.Equal(0, inputGate.CurrentCount);
        }
        finally
        {
            if (inputGate.CurrentCount == 0)
                inputGate.Release();
        }

        await fixture.WriteNativeCtrlCAsync();

        Assert.Equal(new byte[] { 3 }, await fixture.ReadInputAsync());
        Assert.Null(fixture.GetField("_structuredInterruptReservationRequestId"));
        Assert.Equal(1, inputGate.CurrentCount);
    }

    [Fact]
    public async Task RequestReplacementWhileWaitingForInputGateRejectsReservedInterrupt()
    {
        using var fixture = new InterruptFixture();
        var inputGate = (SemaphoreSlim)fixture.GetField("_terminalInputGate")!;
        await inputGate.WaitAsync();
        try
        {
            var pending = fixture.Service.InterruptStructuredExecutionAsync(
                fixture.RequestId, fixture.RuntimeSessionId, fixture.RuntimeGeneration,
                fixture.TerminalGeneration, fixture.ProcessId);
            await WaitUntilAsync(() => Equals(fixture.GetField("_structuredInterruptReservationRequestId"), fixture.RequestId));
            fixture.SetField("_activeStructuredRequestId", Guid.NewGuid());
            inputGate.Release();

            Assert.False(await pending);
            Assert.Empty(await fixture.ReadInputAsync());
        }
        finally
        {
            if (inputGate.CurrentCount == 0) inputGate.Release();
        }
    }

    [Fact]
    public async Task DuplicateInterruptReservationIsRejectedAndOnlyOneEtxIsWritten()
    {
        using var fixture = new InterruptFixture();
        var inputGate = (SemaphoreSlim)fixture.GetField("_terminalInputGate")!;
        await inputGate.WaitAsync();
        try
        {
            var first = fixture.Service.InterruptStructuredExecutionAsync(
                fixture.RequestId, fixture.RuntimeSessionId, fixture.RuntimeGeneration,
                fixture.TerminalGeneration, fixture.ProcessId);
            await WaitUntilAsync(() => Equals(fixture.GetField("_structuredInterruptReservationRequestId"), fixture.RequestId));
            var duplicate = await fixture.Service.InterruptStructuredExecutionAsync(
                fixture.RequestId, fixture.RuntimeSessionId, fixture.RuntimeGeneration,
                fixture.TerminalGeneration, fixture.ProcessId);

            Assert.False(duplicate);
            inputGate.Release();
            Assert.True(await first);
            Assert.Equal(new byte[] { 3 }, await fixture.ReadInputAsync());
        }
        finally
        {
            if (inputGate.CurrentCount == 0) inputGate.Release();
        }
    }

    [Fact]
    public async Task NativeCtrlCAndToolbarInterruptShareOneRequestReservation()
    {
        using var fixture = new InterruptFixture();
        var inputGate = (SemaphoreSlim)fixture.GetField("_terminalInputGate")!;
        await inputGate.WaitAsync();
        try
        {
            var nativeInterrupt = fixture.WriteNativeCtrlCAsync();
            await WaitUntilAsync(() => Equals(fixture.GetField("_structuredInterruptReservationRequestId"), fixture.RequestId));
            var toolbarInterrupt = await fixture.Service.InterruptStructuredExecutionAsync(
                fixture.RequestId, fixture.RuntimeSessionId, fixture.RuntimeGeneration,
                fixture.TerminalGeneration, fixture.ProcessId);

            Assert.False(toolbarInterrupt);
            inputGate.Release();
            await nativeInterrupt;
            Assert.Equal(new byte[] { 3 }, await fixture.ReadInputAsync());
        }
        finally
        {
            if (inputGate.CurrentCount == 0) inputGate.Release();
        }
    }

    [Theory]
    [InlineData("runtime session")]
    [InlineData("runtime generation")]
    [InlineData("terminal generation")]
    [InlineData("process")]
    public async Task StaleIdentityCannotWriteNativeEtx(string identity)
    {
        using var fixture = new InterruptFixture();
        var sent = await fixture.Service.InterruptStructuredExecutionAsync(
            fixture.RequestId,
            identity == "runtime session" ? Guid.NewGuid() : fixture.RuntimeSessionId,
            identity == "runtime generation" ? fixture.RuntimeGeneration + 1 : fixture.RuntimeGeneration,
            identity == "terminal generation" ? fixture.TerminalGeneration + 1 : fixture.TerminalGeneration,
            identity == "process" ? fixture.ProcessId + 1 : fixture.ProcessId);

        Assert.False(sent);
        Assert.Empty(await fixture.ReadInputAsync());
    }

    [Fact]
    public async Task RejectedTransportDoesNotReportNativeSignalDelivery()
    {
        using var fixture = new InterruptFixture();
        fixture.Input.Dispose();

        var sent = await fixture.Service.InterruptStructuredExecutionAsync(
            fixture.RequestId, fixture.RuntimeSessionId, fixture.RuntimeGeneration,
            fixture.TerminalGeneration, fixture.ProcessId);

        Assert.False(sent);
    }

    [Fact]
    public async Task PausedDebuggerOwnershipBlocksStructuredToolbarEtx()
    {
        using var fixture = new InterruptFixture();
        fixture.SetField("_debuggerOwnership", new DebuggerOwnershipSnapshot(
            fixture.RuntimeSessionId, fixture.RuntimeGeneration, fixture.TerminalGeneration,
            fixture.ProcessId, Guid.NewGuid(), DebuggerLifecycleObservation.Suspended, true));

        var sent = await fixture.Service.InterruptStructuredExecutionAsync(
            fixture.RequestId, fixture.RuntimeSessionId, fixture.RuntimeGeneration,
            fixture.TerminalGeneration, fixture.ProcessId);

        Assert.False(sent);
        Assert.Empty(await fixture.ReadInputAsync());
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var stopAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 3;
        while (!predicate())
        {
            if (Stopwatch.GetTimestamp() >= stopAt)
                throw new TimeoutException("The structured interrupt did not reach the expected deterministic test barrier.");
            await Task.Yield();
        }
    }

    private static async Task WaitForAsync(ConcurrentQueue<string> output, string marker, TimeSpan timeout)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < deadline)
        {
            if (output.Any(text => text.Contains(marker, StringComparison.Ordinal))) return;
            await Task.Delay(40);
        }
        Assert.Contains(output, text => text.Contains(marker, StringComparison.Ordinal));
    }

    private static PowerShellRuntimeInfo? FindRuntime()
    {
        var configured = Environment.GetEnvironmentVariable("PS7SCRIPT_DESK_TEST_PWSH");
        var candidates = new[] { configured, Environment.GetEnvironmentVariable("PS7SCRIPTDESK_POWERSHELL"), @"C:\Program Files\PowerShell\7\pwsh.exe", "pwsh" }
            .Where(path => !string.IsNullOrWhiteSpace(path));
        foreach (var candidate in candidates)
        {
            var path = candidate!;
            if (!Path.IsPathRooted(path))
            {
                try
                {
                    using var probe = Process.Start(new ProcessStartInfo("where.exe", path)
                    { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
                    path = probe?.StandardOutput.ReadToEnd().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? path;
                    probe?.WaitForExit(3000);
                }
                catch { }
            }
            if (File.Exists(path))
                return new PowerShellRuntimeInfo("Live PowerShell", "Core", "7.x", new Version(7, 0), "x64", path, "StructuredInterrupt", true, false, true, true);
        }
        return null;
    }

    private static string CreateTaskLocalPsesDataRoot()
    {
        var taskRoot = Path.GetFullPath(TestRepositoryPaths.GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work"));
        var configuredRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_TEST_APPLICATION_DATA_ROOT")
            ?? throw new InvalidOperationException("Task-local PSES application-data root must be configured.");
        var root = Path.GetFullPath(configuredRoot);
        if (!root.StartsWith(taskRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("PSES application-data root must remain beneath Codex_Work.");
        var sessionRoot = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sessionRoot);
        return sessionRoot;
    }

    private sealed class InterruptFixture : IDisposable
    {
        private readonly string _inputPath = Path.Combine(Path.GetTempPath(), "ps7sd-interrupt-" + Guid.NewGuid().ToString("N") + ".bin");
        private readonly string _outputPath = Path.Combine(Path.GetTempPath(), "ps7sd-interrupt-output-" + Guid.NewGuid().ToString("N") + ".bin");
        private readonly FileStream _output;
        private readonly object _conPty;
        public PsesOwnedInteractiveSessionService Service { get; } = new();
        public FileStream Input { get; }
        public Guid RequestId { get; } = Guid.NewGuid();
        public Guid RuntimeSessionId { get; } = Guid.NewGuid();
        public long RuntimeGeneration { get; } = 73;
        public int TerminalGeneration { get; } = 19;
        public int ProcessId { get; }

        public InterruptFixture()
        {
            var process = Process.GetCurrentProcess();
            ProcessId = process.Id;
            Input = new FileStream(_inputPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
            _output = new FileStream(_outputPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
            var assembly = typeof(PsesOwnedInteractiveSessionService).Assembly;
            var identityType = assembly.GetType("PS7ScriptDesk.PowerShell.Services.ConPtyProcess+ProcessIdentity", throwOnError: true)!;
            var identity = Activator.CreateInstance(identityType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null, args: [process, ProcessId], culture: null)!;
            var conPtyType = assembly.GetType("PS7ScriptDesk.PowerShell.Services.ConPtyProcess", throwOnError: true)!;
            _conPty = Activator.CreateInstance(conPtyType, BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null, args: [identity, Input, _output, new SafeFileHandle(IntPtr.Zero, ownsHandle: false),
                    new SafeFileHandle(IntPtr.Zero, ownsHandle: false), IntPtr.Zero], culture: null)!;

            SetField("_conPty", _conPty);
            SetField("_generation", TerminalGeneration);
            SetField("_runtimeSessionIdentity", RuntimeSessionId);
            SetField("_runtimeGeneration", RuntimeGeneration);
            SetField("_activeStructuredRequestId", RequestId);
            SetField("_activeStructuredRequestDispatched", true);
            SetField("_commandInProgress", true);
        }

        public object? GetField(string name) => typeof(PsesOwnedInteractiveSessionService)
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Service);

        public void SetField(string name, object? value) => typeof(PsesOwnedInteractiveSessionService)
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Service, value);

        public void SetBridgeClient(PsesEditorExecutionBridgeClient bridgeClient) => SetField("_editorBridgeClient", bridgeClient);

        public async Task<byte[]> ReadInputAsync()
        {
            await Input.FlushAsync();
            using var reader = new FileStream(_inputPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bytes = new byte[reader.Length];
            await reader.ReadExactlyAsync(bytes);
            return bytes;
        }

        public Task WriteNativeCtrlCAsync(CancellationToken cancellationToken = default)
        {
            var write = typeof(PsesOwnedInteractiveSessionService).GetMethod("WriteInputCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            return (Task)write.Invoke(Service, ["\u0003", cancellationToken, _conPty, TerminalGeneration, null, null, null, false, false])!;
        }

        public void Dispose()
        {
            Input.Dispose();
            _output.Dispose();
            try { File.Delete(_inputPath); } catch { }
            try { File.Delete(_outputPath); } catch { }
        }
    }
}

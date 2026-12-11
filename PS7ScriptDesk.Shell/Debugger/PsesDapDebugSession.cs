using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using PS7ScriptDesk.Application.Diagnostics;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.Shell.Debug;

/// <summary>
/// DAP client for the debug endpoint published by the authoritative PSES host.
/// This class owns only the protocol connection; PSES remains the PowerShell host.
/// </summary>
internal sealed class PsesDapDebugSession : IDebugSession
{
    private const int MaximumDapHeaderBytes = 16 * 1024;
    private const int MaximumDapPayloadBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReadinessTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StopCleanupTimeout = TimeSpan.FromSeconds(48);
    private readonly IAuthoritativePsesDebugEndpoint _endpoint;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<DapResponse>> _pending = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly TaskCompletionSource<bool> _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _debuggeeTerminated = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Guid _sessionId = Guid.NewGuid();
    private NamedPipeClientStream? _pipe;
    private Task? _readerTask;
    private int _nextSequence;
    private int _threadId = 1;
    private int _sessionGeneration;
    private long _pauseGeneration;
    private bool _disposed;
    private bool _stopped;
    private int _terminationStarted;
    private int _transportInvalidated;
    private int _stopWaitCallerCancelled;
    private Guid _stopCorrelationId;
    private long? _debugServerGenerationAtConnect;
    private Guid _runtimeSessionId;
    private long? _runtimeGeneration;
    private int _terminalGeneration;
    private int? _processIdAtConnect;
    private DateTimeOffset? _processStartTimeAtConnect;
    private string? _debugPipeNameAtConnect;
    private int _applicationShutdownRequested;
    private const string ScriptDeskCompletionEvent = "ps7scriptdesk/debugExecutionCompleted";
    private bool _debugExecutionOutcomeObserved;
    private string? _debugExecutionOutcome;
    private string? _debugExecutionOutcomeId;
    private DebugExceptionInfo? _debugExecutionException;
    private readonly object _stateSync = new();
    private readonly object _stopSync = new();
    private Task<bool>? _stopTask;
    private string? _launchScriptPath;
    private IReadOnlyList<DebugCallStackFrame> _frames = Array.Empty<DebugCallStackFrame>();

    public PsesDapDebugSession(IAuthoritativePsesDebugEndpoint endpoint)
        => _endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));

    public DebugSessionState CurrentState { get; private set; } = DebugSessionState.Stopped;
    public Guid SessionId => _sessionId;
    public long PauseGeneration => Interlocked.Read(ref _pauseGeneration);
    public DebugTerminationInfo? TerminationInfo { get; private set; }
    public DebuggerPauseReason CurrentPauseReason { get; private set; } = DebuggerPauseReason.Unknown;

    public event Action<DebugSessionState>? StateChanged;
    public event Action<string?, int>? BreakpointHit;
    public event Action? SessionEnded;
    public event Action<DebugTerminationInfo>? Terminated;
    public event Action<string>? OutputReceived;
    public event Action<DebuggerEvent>? TypedEventReceived;

    public async Task StartAsync(PowerShellRuntimeInfo runtime, string launchScriptPath, IReadOnlyList<DebugBreakpointInfo> breakpoints)
    {
        ThrowIfDisposed();
        if (!_endpoint.IsSessionRunning || string.IsNullOrWhiteSpace(_endpoint.DebugServicePipeName))
            throw new InvalidOperationException("The authoritative PSES session has no active debug-service endpoint.");

        var pipeName = _endpoint.DebugServicePipeName.Replace("\\\\.\\pipe\\", string.Empty, StringComparison.OrdinalIgnoreCase);
        _sessionGeneration = _endpoint.SessionGeneration;
        var initialOwnership = _endpoint.GetDebuggerOwnershipSnapshot();
        if (!initialOwnership.IsValid || initialOwnership.RuntimeSessionId == Guid.Empty ||
            initialOwnership.RuntimeGeneration is null or <= 0 || initialOwnership.ProcessId is null or <= 0 ||
            _endpoint.ProcessId != initialOwnership.ProcessId)
            throw new InvalidOperationException("The authoritative PSES debugger endpoint has no valid runtime identity.");
        _runtimeSessionId = initialOwnership.RuntimeSessionId;
        _runtimeGeneration = initialOwnership.RuntimeGeneration;
        _terminalGeneration = initialOwnership.TerminalGeneration;
        _processIdAtConnect = _endpoint.ProcessId;
        _processStartTimeAtConnect = _endpoint.ProcessStartTimeUtc;
        _debugPipeNameAtConnect = _endpoint.DebugServicePipeName;
        _pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            if (_endpoint is IAuthoritativePsesExecutionReadiness readinessProvider)
            {
                var initialReadiness = await readinessProvider.GetEditorExecutionReadinessAsync(connectTimeout.Token).ConfigureAwait(false);
                _debugServerGenerationAtConnect = initialReadiness.DebugServerGeneration;
                Log("Captured the PSES DAP endpoint generation for this debugger connection.", new Dictionary<string, object?>
                {
                    ["debugSessionId"] = _sessionId,
                    ["runtimeSessionId"] = _runtimeSessionId,
                    ["runtimeGeneration"] = _runtimeGeneration,
                    ["terminalGeneration"] = _terminalGeneration,
                    ["processId"] = _processIdAtConnect,
                    ["processStartTimeUtc"] = _processStartTimeAtConnect,
                    ["debugPipeName"] = _debugPipeNameAtConnect,
                    ["debugServerGeneration"] = _debugServerGenerationAtConnect,
                    ["providerReady"] = initialReadiness.IsReady,
                    ["debuggerContextActive"] = initialReadiness.DebuggerContextActive,
                    ["debugExecutionActive"] = initialReadiness.DebugExecutionActive,
                    ["debuggerStopped"] = initialReadiness.DebuggerStopped,
                    ["debugServerActive"] = initialReadiness.DebugServerActive,
                    ["foregroundExecutionActive"] = initialReadiness.ForegroundExecutionActive
                });
            }

            await _pipe.ConnectAsync(connectTimeout.Token).ConfigureAwait(false);
            _readerTask = Task.Run(ReadLoopAsync);
            SetState(DebugSessionState.Starting);

        var initialize = await SendRequestAsync("initialize", new
        {
            adapterID = "PS7ScriptDesk",
            clientID = "PS7ScriptDesk",
            clientName = "PS7 ScriptDesk",
            linesStartAt1 = true,
            columnsStartAt1 = true,
            pathFormat = "path",
            supportsVariablePaging = false,
            supportsRunInTerminalRequest = false
        }, connectTimeout.Token).ConfigureAwait(false);
        EnsureSuccess(initialize, "initialize");

        Log("Submitting PSES debugger launch without a working-directory override.", new Dictionary<string, object?>
        {
            ["sessionId"] = _sessionId,
            ["generation"] = _sessionGeneration,
            ["programPath"] = DeveloperDiagnostics.SanitizePath(launchScriptPath),
            ["workingDirectoryMode"] = "Unspecified",
            ["contentOmitted"] = true
        });
        var launch = await SendRequestAsync("launch", new
        {
            type = "PowerShell",
            request = "launch",
            name = "PS7 ScriptDesk authoritative session",
            program = launchScriptPath,
            script = launchScriptPath,
            args = Array.Empty<string>(),
            stopOnEntry = false,
            terminateDebuggee = false,
            scriptDeskCompletionContract = true,
            scriptDeskSessionId = _sessionId.ToString("N"),
            __sessionId = _sessionId.ToString("N")
        }, connectTimeout.Token).ConfigureAwait(false);
        EnsureSuccess(launch, "launch");
        await _initialized.Task.WaitAsync(connectTimeout.Token).ConfigureAwait(false);

        var grouped = breakpoints.Where(item => string.Equals(Path.GetFullPath(item.ScriptPath), Path.GetFullPath(launchScriptPath), StringComparison.OrdinalIgnoreCase)).ToArray();
        _launchScriptPath = launchScriptPath;
        var setBreakpoints = await SendRequestAsync("setBreakpoints", new
        {
            source = new { name = Path.GetFileName(launchScriptPath), path = launchScriptPath },
            breakpoints = grouped.Select(item => new { line = item.LineNumber }).ToArray(),
            lines = grouped.Select(item => item.LineNumber).ToArray(),
            sourceModified = false
        }, connectTimeout.Token).ConfigureAwait(false);
        EnsureSuccess(setBreakpoints, "setBreakpoints");
        var pauseGenerationBeforeConfigurationDone = PauseGeneration;
        var configured = await SendRequestAsync("configurationDone", new { }, connectTimeout.Token).ConfigureAwait(false);
        EnsureSuccess(configured, "configurationDone");
        TrySetRunningIfPauseUnchanged(pauseGenerationBeforeConfigurationDone);
            Log("Authoritative PSES DAP debugger started.", new Dictionary<string, object?>
            {
                ["sessionId"] = _sessionId,
                ["generation"] = _endpoint.SessionGeneration,
                ["processId"] = _endpoint.ProcessId,
                ["processStartTimeUtc"] = _endpoint.ProcessStartTimeUtc,
                ["debugPipe"] = pipeName,
                ["targetPath"] = launchScriptPath
            });
        }
        catch (Exception ex)
        {
            Log("Authoritative PSES DAP startup failed; closing the transport and settling pending requests.", new Dictionary<string, object?>
            {
                ["sessionId"] = _sessionId,
                ["generation"] = _sessionGeneration,
                ["processId"] = _endpoint.ProcessId,
                ["exceptionType"] = ex.GetType().Name
            });
            FailPending(ex);
            await CloseTransportAsync().ConfigureAwait(false);
            Finish(DebugTerminationReason.StartupFailure, "Authoritative PSES DAP startup failed.", details: ex.GetType().Name);
            ObserveInitializationFailure();
            throw;
        }
    }

    public async Task UpdateLaunchBreakpointsAsync(IReadOnlyList<int> lines, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (_stopped || CurrentState is not (DebugSessionState.Running or DebugSessionState.Paused) ||
            string.IsNullOrWhiteSpace(_launchScriptPath))
            throw new InvalidOperationException("The debugger cannot update breakpoints in its current state.");

        var path = _launchScriptPath;
        var normalizedLines = lines.Distinct().Order().ToArray();
        var response = await SendRequestAsync("setBreakpoints", new
        {
            source = new { name = Path.GetFileName(path), path },
            breakpoints = normalizedLines.Select(line => new { line }).ToArray(),
            lines = normalizedLines,
            sourceModified = false
        }, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response, "setBreakpoints");
        Log("Authoritative PSES DAP breakpoints updated.", new Dictionary<string, object?>
        {
            ["sessionId"] = _sessionId,
            ["generation"] = _sessionGeneration,
            ["sourcePath"] = DeveloperDiagnostics.SanitizePath(path),
            ["breakpointCount"] = normalizedLines.Length
        });
    }

    public Task ContinueAsync() => SendControlAsync("continue", new { threadId = _threadId });
    public Task StepIntoAsync() => SendControlAsync("stepIn", new { threadId = _threadId });
    public Task StepOverAsync() => SendControlAsync("next", new { threadId = _threadId });
    public Task StepOutAsync() => SendControlAsync("stepOut", new { threadId = _threadId });

    public async Task<IReadOnlyList<DebugCallStackFrame>> GetCallStackAsync(CancellationToken cancellationToken = default)
    {
        var requestedPause = PauseGeneration;
        var requestedThread = _threadId;
        var requestedSessionGeneration = _sessionGeneration;
        var response = await SendRequestAsync("stackTrace", new { threadId = requestedThread, levels = 50 }, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response, "stackTrace");
        EnsureInspectionIdentity(requestedPause, requestedThread, requestedSessionGeneration);
        if (!TryGetArray(response.Body, "stackFrames", out var frames)) return Array.Empty<DebugCallStackFrame>();
        var providerFrames = frames.EnumerateArray().ToArray();
        var currentProviderIndex = providerFrames.Length > 1 &&
                                   GetInt(providerFrames[0], "id") == 0 &&
                                   string.Equals(GetString(providerFrames[0], "name"), "<Breakpoint>", StringComparison.Ordinal)
            ? 1
            : 0;
        _frames = providerFrames.Select((frame, index) =>
        {
            var source = GetObject(frame, "source");
            var path = GetString(source, "path") ?? GetString(source, "name") ?? string.Empty;
            var providerId = GetInt(frame, "id")?.ToString() ?? index.ToString();
            return new DebugCallStackFrame(GetString(frame, "name") ?? "<unknown>", path, GetInt(frame, "line") ?? 0)
            {
                SessionId = _sessionId,
                PauseGeneration = requestedPause,
                ThreadId = requestedThread,
                ProviderFrameId = providerId,
                FrameIndex = index,
                IsCurrentFrame = index == currentProviderIndex,
                IsSelectedInspectionFrame = index == currentProviderIndex,
                IsNavigable = !string.IsNullOrWhiteSpace(path) && (GetInt(frame, "line") ?? 0) > 0
            };
        }).ToArray();
        Log("PSES DAP call stack mapped from provider response.", new Dictionary<string, object?>
        {
            ["threadId"] = _threadId,
            ["requestedLevels"] = 50,
            ["providerFrameCount"] = frames.GetArrayLength(),
            ["mappedFrameCount"] = _frames.Count,
            ["pauseGeneration"] = requestedPause,
            ["frameNamePreview"] = DeveloperDiagnostics.SanitizePreview(string.Join(" | ", _frames.Take(8).Select(frame => frame.FunctionName)))
        });
        return _frames;
    }

    public Task<IReadOnlyList<DebugVariableInfo>> GetVariablesAsync()
        => GetVariablesForFrameAsync(_frames.FirstOrDefault()?.ProviderFrameId, _threadId, PauseGeneration, _sessionGeneration, CancellationToken.None);

    public Task<IReadOnlyList<DebugVariableInfo>> GetVariablesAsync(DebuggerFrameInspectionIdentity frameIdentity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frameIdentity);
        if (frameIdentity.SessionId != _sessionId || frameIdentity.PauseGeneration != PauseGeneration)
            throw new InvalidOperationException("The requested debugger frame belongs to a stale session or pause.");
        var threadId = frameIdentity.ThreadId == 0 ? _threadId : frameIdentity.ThreadId;
        if (threadId != _threadId)
            throw new InvalidOperationException("The requested debugger frame belongs to a stale thread.");
        return GetVariablesForFrameAsync(frameIdentity.ProviderFrameId, threadId, frameIdentity.PauseGeneration, _sessionGeneration, cancellationToken);
    }

    public async Task<DebuggerVariableInspectionResult> GetFrameVariablesAsync(DebuggerFrameInspectionIdentity frameIdentity, CancellationToken cancellationToken = default)
    {
        try
        {
            var variables = await GetVariablesAsync(frameIdentity, cancellationToken).ConfigureAwait(false);
            EnsureInspectionIdentity(frameIdentity.PauseGeneration, frameIdentity.ThreadId == 0 ? _threadId : frameIdentity.ThreadId, _sessionGeneration);
            return new(DebuggerVariableAvailability.Available, DebuggerVariableScopeKind.CurrentFrameScopes, variables, frameIdentity);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException or JsonException)
        {
            if (IsStaleFrameIdentity(frameIdentity))
            {
                return new(
                    DebuggerVariableAvailability.Stale,
                    DebuggerVariableScopeKind.CurrentFrameScopes,
                    Array.Empty<DebugVariableInfo>(),
                    frameIdentity,
                    ex.Message);
            }
            return DebuggerVariableInspectionResult.UnavailableFor(frameIdentity, ex.Message);
        }
    }

    private bool IsStaleFrameIdentity(DebuggerFrameInspectionIdentity frameIdentity)
        => frameIdentity.SessionId != _sessionId ||
           frameIdentity.PauseGeneration != PauseGeneration ||
           (frameIdentity.ThreadId != 0 && frameIdentity.ThreadId != _threadId) ||
           !_endpoint.IsSessionRunning ||
           _endpoint.SessionGeneration != _sessionGeneration;

    public Task<bool> StopAsync(CancellationToken cancellationToken = default)
    {
        Task<bool> stopTask;
        lock (_stopSync)
            stopTask = _stopTask ??= StopCoreAsync();
        return cancellationToken.CanBeCanceled ? WaitForStopAsync(stopTask, cancellationToken) : stopTask;
    }

    private async Task<bool> WaitForStopAsync(Task<bool> stopTask, CancellationToken cancellationToken)
    {
        try
        {
            return await stopTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Interlocked.Exchange(ref _stopWaitCallerCancelled, 1);
            Log("Debugger stop caller cancelled its wait; shared debugger cleanup continues.", new Dictionary<string, object?>
            {
                ["correlationId"] = _stopCorrelationId == Guid.Empty ? null : _stopCorrelationId,
                ["debugSessionId"] = _sessionId,
                ["runtimeSessionId"] = _runtimeSessionId,
                ["runtimeGeneration"] = _runtimeGeneration,
                ["processId"] = _processIdAtConnect,
                ["cleanupContinues"] = !stopTask.IsCompleted
            });
            throw;
        }
    }

    public Task<bool> StopForApplicationShutdownAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Exchange(ref _applicationShutdownRequested, 1);
        return StopAsync(cancellationToken);
    }

    private async Task<bool> StopCoreAsync()
    {
        using var cleanupDeadline = new CancellationTokenSource(StopCleanupTimeout);
        var cancellationToken = cleanupDeadline.Token;
        _stopped = true;
        _endpoint.ReportDebuggerLifecycle(_sessionId, DebuggerLifecycleObservation.Stopping);
        var disconnectAcknowledged = false;
        var disconnectTransmitted = false;
        var disconnectRejected = false;
        var disconnectOutcome = "not-requested";
        var terminationObserved = _debuggeeTerminated.Task.IsCompletedSuccessfully;
        var readinessConfirmed = false;
        var transportClosed = false;
        var readinessProvider = _endpoint as IAuthoritativePsesExecutionReadiness;
        var priorDebugServerGeneration = _debugServerGenerationAtConnect ?? 0;
        AuthoritativePsesExecutionReadinessSnapshot? finalReadiness = null;
        var readinessOutcome = "not-attempted";
        var readinessAttempted = false;
        var correlationId = Guid.NewGuid();
        _stopCorrelationId = correlationId;
        try
        {
            if (readinessProvider is not null && _debugServerGenerationAtConnect is null)
            {
                readinessAttempted = true;
                readinessOutcome = "capturing-original-endpoint-generation";
                var beforeStop = await readinessProvider.GetEditorExecutionReadinessAsync(cancellationToken).ConfigureAwait(false);
                finalReadiness = beforeStop;
                priorDebugServerGeneration = beforeStop.DebugServerGeneration;
            }

            if (_pipe is { IsConnected: true })
            {
                disconnectOutcome = "transmission-indeterminate";
                Log("DAP disconnect request transmission started.", new Dictionary<string, object?>
                {
                    ["correlationId"] = correlationId,
                    ["debugSessionId"] = _sessionId,
                    ["runtimeSessionId"] = _runtimeSessionId,
                    ["runtimeGeneration"] = _runtimeGeneration,
                    ["terminalGeneration"] = _terminalGeneration,
                    ["processId"] = _processIdAtConnect,
                    ["processStartTimeUtc"] = _processStartTimeAtConnect,
                    ["originalEndpointGeneration"] = priorDebugServerGeneration
                });
                try
                {
                    var response = await SendRequestAsync(
                        "disconnect",
                        new { terminateDebuggee = false, restart = false },
                        cancellationToken,
                        () => disconnectTransmitted = true).ConfigureAwait(false);
                    if (response.Success)
                    {
                        disconnectAcknowledged = true;
                        disconnectOutcome = "acknowledged";
                    }
                    else
                    {
                        disconnectRejected = true;
                        disconnectOutcome = "provider-rejected";
                    }
                    Log("DAP disconnect response received.", new Dictionary<string, object?>
                    {
                        ["correlationId"] = correlationId,
                        ["debugSessionId"] = _sessionId,
                        ["disconnectOutcome"] = disconnectOutcome,
                        ["responseSuccess"] = response.Success,
                        ["responseMessageLength"] = response.Message?.Length ?? 0,
                        ["processId"] = _processIdAtConnect,
                        ["originalEndpointGeneration"] = priorDebugServerGeneration
                    });
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
                {
                    disconnectOutcome = disconnectTransmitted ? "transmitted-no-acknowledgement" : "transmission-outcome-indeterminate";
                    Log("DAP disconnect acknowledgement was unavailable; authenticated provider readiness will determine whether cleanup settled.", new Dictionary<string, object?>
                    {
                        ["correlationId"] = correlationId,
                        ["debugSessionId"] = _sessionId,
                        ["disconnectOutcome"] = disconnectOutcome,
                        ["disconnectFrameTransmitted"] = disconnectTransmitted,
                        ["transportInvalidated"] = Volatile.Read(ref _transportInvalidated) != 0,
                        ["transportClosed"] = _pipe?.IsConnected != true,
                        ["exceptionType"] = ex.GetType().Name,
                        ["processId"] = _processIdAtConnect,
                        ["originalEndpointGeneration"] = priorDebugServerGeneration
                    });
                }
            }
            else if (!_endpoint.IsSessionRunning || _endpoint.SessionGeneration != _sessionGeneration)
            {
                disconnectOutcome = "authoritative-session-ended";
            }
            else
                disconnectOutcome = "transport-unavailable-before-request";

            if (Volatile.Read(ref _applicationShutdownRequested) != 0)
            {
                Log("Skipping reusable-endpoint readiness because application shutdown will terminate the authoritative runtime.", new Dictionary<string, object?>
                {
                    ["correlationId"] = correlationId,
                    ["debugSessionId"] = _sessionId,
                    ["runtimeSessionId"] = _runtimeSessionId,
                    ["runtimeGeneration"] = _runtimeGeneration,
                    ["processId"] = _processIdAtConnect,
                    ["originalDebugServerGeneration"] = priorDebugServerGeneration,
                    ["debuggeeTerminationObserved"] = terminationObserved
                });
            }
            else if (readinessProvider is not null)
            {
                readinessAttempted = true;
                readinessOutcome = "waiting-for-authenticated-provider-readiness";
                using var readinessTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                readinessTimeout.CancelAfter(ReadinessTimeout);
                while (Volatile.Read(ref _applicationShutdownRequested) == 0)
                {
                    try
                    {
                        var readiness = await readinessProvider.GetEditorExecutionReadinessAsync(readinessTimeout.Token).ConfigureAwait(false);
                        finalReadiness = readiness;
                        if (!HasCurrentRuntimeIdentity(out var identityFailure))
                        {
                            readinessOutcome = "invalid-runtime-identity:" + identityFailure;
                            break;
                        }
                        if (readiness.IsReady && !readiness.DebuggerContextActive && !readiness.DebugExecutionActive &&
                            !readiness.DebuggerStopped && !readiness.ForegroundExecutionActive && readiness.DebugServerActive &&
                            readiness.DebugServerGeneration > priorDebugServerGeneration &&
                            OwnershipStillBelongsToThisSession())
                        {
                            readinessConfirmed = !disconnectRejected;
                            readinessOutcome = disconnectRejected
                                ? "provider-rejected-disconnect-despite-ready-snapshot"
                                : "authenticated-recovery-confirmed";
                            break;
                        }
                        readinessOutcome = readiness.DebugServerGeneration <= priorDebugServerGeneration
                            ? "stale-endpoint-generation"
                            : "provider-not-ready";
                        await Task.Delay(TimeSpan.FromMilliseconds(100), readinessTimeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (readinessTimeout.IsCancellationRequested)
                    {
                        readinessOutcome = cancellationToken.IsCancellationRequested ? "cleanup-cancelled" : "readiness-timeout";
                        break;
                    }
                    catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
                    {
                        readinessOutcome = ex is IOException or ObjectDisposedException
                            ? "transport-closed-during-readiness"
                            : "readiness-response-unavailable";
                        Log("Authenticated PSES readiness request failed.", new Dictionary<string, object?>
                        {
                            ["correlationId"] = correlationId,
                            ["debugSessionId"] = _sessionId,
                            ["runtimeSessionId"] = _runtimeSessionId,
                            ["runtimeGeneration"] = _runtimeGeneration,
                            ["processId"] = _processIdAtConnect,
                            ["readinessOutcome"] = readinessOutcome,
                            ["exceptionType"] = ex.GetType().Name,
                            ["lastSnapshotReceived"] = finalReadiness is not null
                        });
                        break;
                    }
                }
                if (!readinessConfirmed && Volatile.Read(ref _applicationShutdownRequested) != 0)
                    readinessOutcome = "application-shutdown";
            }
            else if (disconnectRejected)
                readinessOutcome = "provider-rejected-disconnect";
            else if (readinessProvider is null && disconnectAcknowledged)
            {
                await _debuggeeTerminated.Task.WaitAsync(ReadinessTimeout, cancellationToken).ConfigureAwait(false);
                terminationObserved = true;
                readinessConfirmed = true;
                readinessOutcome = "termination-event-confirmed";
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or TimeoutException or InvalidOperationException)
        {
            readinessOutcome = ex is OperationCanceledException ? "cleanup-cancelled" : "readiness-response-unavailable";
            Log("Authoritative PSES debugger handoff was not confirmed; transport will still be closed.", new Dictionary<string, object?>
            {
                ["correlationId"] = correlationId,
                ["debugSessionId"] = _sessionId,
                ["runtimeSessionId"] = _runtimeSessionId,
                ["runtimeGeneration"] = _runtimeGeneration,
                ["processId"] = _processIdAtConnect,
                ["endpointGenerationAtConnect"] = _debugServerGenerationAtConnect,
                ["terminationReason"] = TerminationInfo?.Reason.ToString(),
                ["exceptionType"] = ex.GetType().Name,
                ["disconnectOutcome"] = disconnectOutcome,
                ["debuggeeTerminationObserved"] = terminationObserved
            });
        }
        finally
        {
            if (readinessAttempted)
                LogReadinessResult(finalReadiness, priorDebugServerGeneration, readinessConfirmed, readinessOutcome, correlationId);
            transportClosed = await CloseTransportAsync().ConfigureAwait(false);
            terminationObserved |= _debuggeeTerminated.Task.IsCompletedSuccessfully;
            if (readinessConfirmed && transportClosed)
                Finish(DebugTerminationReason.UserStop, "Authenticated PSES readiness confirmed debugger release, execution settlement, and DAP endpoint availability.", wasUserRequested: true);
            else if (Volatile.Read(ref _applicationShutdownRequested) != 0 && disconnectAcknowledged && transportClosed)
                Finish(DebugTerminationReason.UserStop, "Debugger transport closed for authoritative runtime shutdown; reusable endpoint readiness was not required.", wasUserRequested: true);
            else
                Finish(DebugTerminationReason.TransportFailure, "Authoritative PSES debugger handoff or transport shutdown could not be verified.", wasUserRequested: true,
                    details: "DisconnectOutcome=" + disconnectOutcome + "; DebuggeeTerminated=" + terminationObserved + "; Readiness=" + readinessConfirmed + "; PriorEndpointGeneration=" + priorDebugServerGeneration + "; TransportClosed=" + transportClosed);
        }
        var readerSettled = _readerTask?.IsCompleted != false;
        var cleanupSucceeded = transportClosed && readerSettled && Volatile.Read(ref _transportInvalidated) == 0;
        var finalOwnershipState = cleanupSucceeded &&
            (readinessConfirmed && !disconnectRejected || Volatile.Read(ref _applicationShutdownRequested) != 0 && disconnectAcknowledged)
            ? DebuggerLifecycleObservation.Terminated
            : DebuggerLifecycleObservation.Unknown;
        var ownershipTransitionAccepted = _endpoint.ReportDebuggerLifecycle(_sessionId, finalOwnershipState);
        Log("Debugger stop cleanup completed.", new Dictionary<string, object?>
        {
            ["correlationId"] = correlationId,
            ["debugSessionId"] = _sessionId,
            ["runtimeSessionId"] = _runtimeSessionId,
            ["runtimeGeneration"] = _runtimeGeneration,
            ["terminalGeneration"] = _terminalGeneration,
            ["processId"] = _processIdAtConnect,
            ["processStartTimeUtc"] = _processStartTimeAtConnect,
            ["terminationReason"] = TerminationInfo?.Reason.ToString(),
            ["disconnectRequested"] = _pipe is not null,
            ["disconnectOutcome"] = disconnectOutcome,
            ["disconnectAcknowledged"] = disconnectAcknowledged,
            ["disconnectRejected"] = disconnectRejected,
            ["disconnectFrameTransmitted"] = disconnectTransmitted,
            ["debuggeeTerminationObserved"] = terminationObserved,
            ["originalDebugServerGeneration"] = priorDebugServerGeneration,
            ["replacementDebugServerGeneration"] = finalReadiness?.DebugServerGeneration,
            ["reusableReadinessConfirmed"] = readinessConfirmed,
            ["readinessOutcome"] = readinessOutcome,
            ["lastReadinessSnapshotReceived"] = finalReadiness is not null,
            ["readerSettled"] = readerSettled,
            ["transportClosed"] = transportClosed,
            ["cleanupSucceeded"] = cleanupSucceeded,
            ["finalOwnershipState"] = finalOwnershipState.ToString(),
            ["ownershipTransitionAccepted"] = ownershipTransitionAccepted,
            ["applicationShutdown"] = Volatile.Read(ref _applicationShutdownRequested) != 0
        });
        return (readinessConfirmed && !disconnectRejected ||
                (Volatile.Read(ref _applicationShutdownRequested) != 0 && disconnectAcknowledged)) &&
               cleanupSucceeded && ownershipTransitionAccepted;
    }

    private bool HasCurrentRuntimeIdentity(out string failure)
    {
        var ownership = _endpoint.GetDebuggerOwnershipSnapshot();
        if (!_endpoint.IsSessionRunning || _endpoint.SessionGeneration != _sessionGeneration)
            failure = "AuthoritativeProcessSessionChanged";
        else if (_endpoint.ProcessId != _processIdAtConnect || _endpoint.ProcessStartTimeUtc != _processStartTimeAtConnect)
            failure = "AuthoritativeProcessIdentityChanged";
        else if (ownership.RuntimeSessionId != _runtimeSessionId || ownership.RuntimeGeneration != _runtimeGeneration ||
                 ownership.TerminalGeneration != _terminalGeneration || ownership.ProcessId != _processIdAtConnect)
            failure = "RuntimeSessionOrGenerationChanged";
        else if (string.IsNullOrWhiteSpace(_debugPipeNameAtConnect) || string.IsNullOrWhiteSpace(_endpoint.DebugServicePipeName))
            failure = "OriginalOrReplacementEndpointRouteUnavailable";
        else
        {
            failure = string.Empty;
            return true;
        }
        return false;
    }

    private bool OwnershipStillBelongsToThisSession()
    {
        var ownership = _endpoint.GetDebuggerOwnershipSnapshot();
        return ownership.DebuggerSessionId == _sessionId && ownership.State is
            DebuggerLifecycleObservation.Stopping or DebuggerLifecycleObservation.Unknown;
    }

    private void LogReadinessResult(
        AuthoritativePsesExecutionReadinessSnapshot? readiness,
        long originalGeneration,
        bool confirmed,
        string outcome,
        Guid correlationId)
    {
        var rejectedConditions = new List<string>();
        if (readiness is null) rejectedConditions.Add("NoAuthenticatedReadinessSnapshot");
        else
        {
            if (readiness.DebuggerStopped) rejectedConditions.Add("DebuggerStoppedAtBreakpoint");
            if (readiness.DebuggerContextActive) rejectedConditions.Add("DebuggerContextActive");
            if (readiness.DebugExecutionActive) rejectedConditions.Add("DebugExecutionActive");
            if (readiness.ForegroundExecutionActive) rejectedConditions.Add("ForegroundExecutionActive");
            if (!readiness.DebugServerActive) rejectedConditions.Add("DebugServerInactive");
            if (readiness.DebugServerGeneration <= originalGeneration) rejectedConditions.Add("ReplacementGenerationNotAdvanced");
            if (!readiness.IsReady) rejectedConditions.Add("ProviderReportedNotReady");
        }
        if (!HasCurrentRuntimeIdentity(out var identityFailure)) rejectedConditions.Add(identityFailure);
        if (!OwnershipStillBelongsToThisSession()) rejectedConditions.Add("DebuggerOwnershipSessionMismatchOrUnexpectedState");
        Log("Authenticated PSES debugger readiness evaluation completed.", new Dictionary<string, object?>
        {
            ["correlationId"] = correlationId,
            ["debugSessionId"] = _sessionId,
            ["runtimeSessionId"] = _runtimeSessionId,
            ["runtimeGeneration"] = _runtimeGeneration,
            ["terminalGeneration"] = _terminalGeneration,
            ["processId"] = _processIdAtConnect,
            ["processStartTimeUtc"] = _processStartTimeAtConnect,
            ["originalPipeName"] = _debugPipeNameAtConnect,
            ["currentPipeName"] = _endpoint.DebugServicePipeName,
            ["originalDebugServerGeneration"] = originalGeneration,
            ["replacementDebugServerGeneration"] = readiness?.DebugServerGeneration,
            ["providerReady"] = readiness?.IsReady,
            ["debuggerContextActive"] = readiness?.DebuggerContextActive,
            ["debugExecutionActive"] = readiness?.DebugExecutionActive,
            ["debuggerStopped"] = readiness?.DebuggerStopped,
            ["debugServerActive"] = readiness?.DebugServerActive,
            ["foregroundExecutionActive"] = readiness?.ForegroundExecutionActive,
            ["confirmed"] = confirmed,
            ["outcome"] = outcome,
            ["authenticatedSnapshotReceived"] = readiness is not null,
            ["callerWaitCancelled"] = Volatile.Read(ref _stopWaitCallerCancelled) != 0,
            ["rejectedConditions"] = rejectedConditions
        });
    }

    private void ObserveInitializationFailure()
    {
        if (_initialized.Task.IsFaulted)
            _ = _initialized.Task.Exception;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (TerminationInfo is null)
            _endpoint.ReportDebuggerLifecycle(_sessionId, DebuggerLifecycleObservation.Unknown);
        _lifetime.Cancel();
        _pipe?.Dispose();
        FailPending(new ObjectDisposedException(nameof(PsesDapDebugSession)));
        // A writer or reader may still be unwinding. Keep these synchronization
        // objects alive until those continuations have completed; disposing
        // them here races their finally paths.
    }

    private async Task<IReadOnlyList<DebugVariableInfo>> GetVariablesForFrameAsync(string? providerFrameId, long threadId, long expectedPauseGeneration, int expectedSessionGeneration, CancellationToken cancellationToken)
    {
        EnsureInspectionIdentity(expectedPauseGeneration, threadId, expectedSessionGeneration);
        if (!int.TryParse(providerFrameId, out var frameId)) return Array.Empty<DebugVariableInfo>();
        var currentProviderFrameId = _frames.FirstOrDefault(frame => frame.IsCurrentFrame)?.ProviderFrameId;
        var selectedFrameIsCurrent = string.Equals(providerFrameId, currentProviderFrameId, StringComparison.Ordinal);
        var scopesResponse = await SendRequestAsync("scopes", new { frameId }, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(scopesResponse, "scopes");
        EnsureInspectionIdentity(expectedPauseGeneration, threadId, expectedSessionGeneration);
        if (!TryGetArray(scopesResponse.Body, "scopes", out var scopes)) return Array.Empty<DebugVariableInfo>();
        var result = new List<DebugVariableInfo>();
        var seenVariables = new HashSet<string>(StringComparer.Ordinal);
        var commandVariableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scopeSummaries = new List<object>();
        var commandVariableCount = 0;
        var callerEvaluationFallbackUsed = false;
        var rawVariableCount = 0;
        foreach (var scope in scopes.EnumerateArray())
        {
            var scopeName = GetString(scope, "name") ?? "Current";
            // PSES exposes its Local container as the live top-frame locals even
            // when scopes is requested for an older caller frame. Caller frames
            // have their own Command scope; including Local here leaks callee state.
            if (!selectedFrameIsCurrent && string.Equals(scopeName, "Local", StringComparison.OrdinalIgnoreCase))
            {
                scopeSummaries.Add(new { name = scopeName, variablesReferencePresent = (GetInt(scope, "variablesReference") ?? 0) != 0, returnedCount = 0, skippedSharedTopFrameScope = true });
                continue;
            }
            var reference = GetInt(scope, "variablesReference") ?? 0;
            if (reference == 0)
            {
                scopeSummaries.Add(new { name = scopeName, variablesReferencePresent = false, returnedCount = 0, skippedSharedTopFrameScope = false });
                continue;
            }
            var variablesResponse = await SendRequestAsync("variables", new { variablesReference = reference }, cancellationToken).ConfigureAwait(false);
            EnsureSuccess(variablesResponse, "variables");
            EnsureInspectionIdentity(expectedPauseGeneration, threadId, expectedSessionGeneration);
            if (!TryGetArray(variablesResponse.Body, "variables", out var variables))
            {
                scopeSummaries.Add(new { name = scopeName, variablesReferencePresent = true, returnedCount = 0, skippedSharedTopFrameScope = false });
                continue;
            }
            var scopeVariableCount = 0;
            foreach (var variable in variables.EnumerateArray())
            {
                rawVariableCount++;
                scopeVariableCount++;
                var name = GetString(variable, "name") ?? string.Empty;
                var type = GetString(variable, "type") ?? string.Empty;
                var value = await FormatVariableDisplayValueAsync(variable, type, cancellationToken).ConfigureAwait(false);
                if (string.Equals(scopeName, "Command", StringComparison.OrdinalIgnoreCase))
                {
                    commandVariableCount++;
                    commandVariableNames.Add(name.TrimStart('$'));
                }
                var deduplicationKey = $"{scopeName}\u001f{name}\u001f{type}\u001f{value}";
                if (!seenVariables.Add(deduplicationKey))
                {
                    continue;
                }

                result.Add(new DebugVariableInfo(name, type, value)
                {
                    SessionId = _sessionId,
                    PauseGeneration = expectedPauseGeneration,
                    ThreadId = threadId,
                    ProviderFrameId = providerFrameId ?? string.Empty,
                    Scope = scopeName,
                    FrameId = DebugFrameIdentity.BuildFrameId(_sessionId, expectedPauseGeneration, threadId, providerFrameId ?? string.Empty),
                    IsExpandable = (GetInt(variable, "variablesReference") ?? 0) != 0,
                    HasChildren = (GetInt(variable, "variablesReference") ?? 0) != 0
                });
            }
            scopeSummaries.Add(new { name = scopeName, variablesReferencePresent = true, returnedCount = scopeVariableCount, skippedSharedTopFrameScope = false });
        }
        var evaluatedVariableCount = 0;
        if (!selectedFrameIsCurrent)
        {
            callerEvaluationFallbackUsed = true;
            IReadOnlyList<DebugVariableInfo> evaluatedVariables;
            try
            {
                evaluatedVariables = await GetCallerFrameVariablesFromEvaluationAsync(frameId, expectedPauseGeneration, threadId, expectedSessionGeneration, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException or JsonException or FormatException)
            {
                Log("PSES caller-frame evaluation fallback failed without exposing expression or variable content.", new Dictionary<string, object?>
                {
                    ["providerFrameId"] = frameId,
                    ["scopeDepth"] = Math.Max(0, frameId - 1),
                    ["pauseGeneration"] = expectedPauseGeneration,
                    ["exceptionType"] = ex.GetType().Name
                });
                throw;
            }
            foreach (var variable in evaluatedVariables)
            {
                if (commandVariableNames.Contains(variable.Name.TrimStart('$'))) continue;
                var key = $"Command\u001f{variable.Name}\u001f{variable.Type}\u001f{variable.Value}";
                if (seenVariables.Add(key)) result.Add(variable);
            }
            evaluatedVariableCount = evaluatedVariables.Count;
        }
        Log("PSES DAP variables aggregated for the selected frame.", new Dictionary<string, object?>
        {
            ["providerFrameId"] = providerFrameId,
            ["scopeCount"] = scopes.GetArrayLength(),
            ["selectedFrameIsCurrent"] = selectedFrameIsCurrent,
            ["scopeSummaries"] = scopeSummaries,
            ["callerEvaluationFallbackUsed"] = callerEvaluationFallbackUsed,
            ["callerEvaluationVariableCount"] = evaluatedVariableCount,
            ["rawVariableCount"] = rawVariableCount,
            ["deduplicatedVariableCount"] = result.Count,
            ["duplicateCount"] = rawVariableCount - result.Count,
            ["pauseGeneration"] = expectedPauseGeneration
        });
        return result;
    }

    private async Task<string> FormatVariableDisplayValueAsync(JsonElement variable, string type, CancellationToken cancellationToken)
    {
        var value = GetString(variable, "value") ?? string.Empty;
        if (string.Equals(type, "[System.String]", StringComparison.OrdinalIgnoreCase))
            return UnwrapPsesStringDisplay(value);
        var reference = GetInt(variable, "variablesReference") ?? 0;
        if (!type.EndsWith("[]]", StringComparison.Ordinal) || reference == 0) return value;

        var response = await SendRequestAsync("variables", new { variablesReference = reference }, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response, "variables(array preview)");
        if (!TryGetArray(response.Body, "variables", out var children)) return value;
        var preview = children.EnumerateArray().Take(32).Select(child =>
        {
            var childType = GetString(child, "type") ?? string.Empty;
            var childValue = GetString(child, "value") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(GetString(child, "name")) && string.IsNullOrWhiteSpace(childValue)) return null;
            if (string.Equals(childType, "[System.String]", StringComparison.OrdinalIgnoreCase) && childValue.Length == 0) return "''";
            return string.Equals(childType, "[System.String]", StringComparison.OrdinalIgnoreCase)
                ? UnwrapPsesStringDisplay(childValue)
                : childValue;
        }).Where(item => item is not null).ToArray();
        if (preview.Length == 0) return value;
        var joined = string.Join(", ", preview).TrimEnd(',', ' ');
        return joined + (children.GetArrayLength() > 32 ? ", …" : string.Empty);
    }

    private async Task<IReadOnlyList<DebugVariableInfo>> GetCallerFrameVariablesFromEvaluationAsync(int frameId, long expectedPauseGeneration, long threadId, int expectedSessionGeneration, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var scopeDepth = Math.Max(0, frameId - 1);
        var expression = $"[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject @(Get-Variable -Scope {scopeDepth} | Select-Object -First 200 | ForEach-Object {{ $variable = $_; $value = $variable.Value; [pscustomobject]@{{ Name = $variable.Name; Type = if ($null -eq $value) {{ '[null]' }} else {{ '[' + $value.GetType().FullName + ']' }}; Value = if ($null -eq $value) {{ '<null>' }} elseif ($value -is [string]) {{ $value }} elseif ($value -is [array]) {{ (@($value | Select-Object -First 32 | ForEach-Object {{ if ($null -eq $_) {{ '<null>' }} elseif ($_ -is [string] -and $_.Length -eq 0) {{ \"''\" }} else {{ [string]$_ }} }}) -join ', ') }} else {{ [string]$value }} }} }}) -Depth 2 -Compress)))";
        var response = await SendRequestAsync("evaluate", new { expression, frameId, context = "watch" }, timeout.Token).ConfigureAwait(false);
        EnsureSuccess(response, "evaluate(caller frame variables)");
        EnsureInspectionIdentity(expectedPauseGeneration, threadId, expectedSessionGeneration);
        var encoded = UnwrapPsesStringDisplay(GetString(response.Body, "result") ?? string.Empty);
        if (string.IsNullOrWhiteSpace(encoded)) return Array.Empty<DebugVariableInfo>();
        var serialized = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        using var document = JsonDocument.Parse(serialized);
        var items = document.RootElement.ValueKind == JsonValueKind.Array
            ? document.RootElement.EnumerateArray().ToArray()
            : new[] { document.RootElement };
        return items.Select(item =>
        {
            var name = GetString(item, "Name") ?? string.Empty;
            var type = GetString(item, "Type") ?? string.Empty;
            var value = GetString(item, "Value") ?? string.Empty;
            return new DebugVariableInfo(name, type, value)
            {
                SessionId = _sessionId,
                PauseGeneration = expectedPauseGeneration,
                ThreadId = threadId,
                ProviderFrameId = frameId.ToString(),
                Scope = "Command",
                FrameId = DebugFrameIdentity.BuildFrameId(_sessionId, expectedPauseGeneration, threadId, frameId.ToString())
            };
        }).ToArray();
    }

    private static string UnwrapPsesStringDisplay(string value)
        => value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;

    private async Task SendControlAsync(string command, object arguments)
    {
        var pauseGenerationBeforeRequest = PauseGeneration;
        _endpoint.ReportDebuggerLifecycle(_sessionId, DebuggerLifecycleObservation.Resuming);
        try
        {
            var response = await SendRequestAsync(command, arguments, CancellationToken.None).ConfigureAwait(false);
            EnsureSuccess(response, command);
        }
        catch
        {
            _endpoint.ReportDebuggerLifecycle(_sessionId, DebuggerLifecycleObservation.Unknown);
            throw;
        }
        // PSES may publish the stopped event before or after the control response.
        // Only suppress the response-side Running transition when a newer pause
        // was already observed; otherwise the successful response must advance the
        // state machine so a later continued/terminated event can complete it.
        TrySetRunningIfPauseUnchanged(pauseGenerationBeforeRequest);
    }

    private async Task<DapResponse> SendRequestAsync(
        string command,
        object arguments,
        CancellationToken cancellationToken,
        Action? onTransmitted = null)
    {
        ThrowIfDisposed();
        if (Volatile.Read(ref _transportInvalidated) != 0)
            throw new IOException("The authoritative PSES DAP transport is no longer usable.");
        if (!_endpoint.IsSessionRunning || _endpoint.SessionGeneration != _sessionGeneration)
            throw new InvalidOperationException("The authoritative PSES session generation is no longer current.");
        var pipe = _pipe ?? throw new InvalidOperationException("The PSES DAP pipe is not connected.");
        using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        requestLifetime.CancelAfter(RequestTimeout);
        var requestToken = requestLifetime.Token;
        var sequence = Interlocked.Increment(ref _nextSequence);
        var completion = new TaskCompletionSource<DapResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(sequence, completion)) throw new InvalidOperationException("Duplicate DAP sequence.");
        var transmissionStarted = false;
        var frameSent = false;
        try
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(new { seq = sequence, type = "request", command, arguments });
            if (payload.Length > MaximumDapPayloadBytes)
                throw new InvalidDataException("The DAP request exceeded the maximum payload size.");
            var header = Encoding.ASCII.GetBytes($"Content-Length: {payload.Length}\r\n\r\n");
            await _writeGate.WaitAsync(requestToken).ConfigureAwait(false);
            try
            {
                transmissionStarted = true;
                await pipe.WriteAsync(header, requestToken).ConfigureAwait(false);
                await pipe.WriteAsync(payload, requestToken).ConfigureAwait(false);
                await pipe.FlushAsync(requestToken).ConfigureAwait(false);
                frameSent = true;
                onTransmitted?.Invoke();
            }
            finally { _writeGate.Release(); }
            var response = await completion.Task.WaitAsync(requestToken).ConfigureAwait(false);
            if (!_endpoint.IsSessionRunning || _endpoint.SessionGeneration != _sessionGeneration)
                throw new InvalidOperationException("The authoritative PSES session generation changed while the DAP request was pending.");
            return response;
        }
        catch (OperationCanceledException) when (requestToken.IsCancellationRequested)
        {
            if (transmissionStarted && !frameSent)
                await InvalidateTransportAsync("DAP request transmission or response timed out or was canceled.").ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (transmissionStarted && !frameSent && (ex is IOException or ObjectDisposedException))
        {
            await InvalidateTransportAsync("DAP request transmission failed after frame writing began.").ConfigureAwait(false);
            throw;
        }
        finally { _pending.TryRemove(sequence, out _); }
    }

    private async Task ReadLoopAsync()
    {
        var buffer = new byte[8192];
        var pendingBytes = new List<byte>();
        try
        {
            while (!_lifetime.IsCancellationRequested && _pipe is { IsConnected: true } pipe)
            {
                var read = await pipe.ReadAsync(buffer, _lifetime.Token).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("The PSES DAP pipe closed.");
                pendingBytes.AddRange(buffer.AsSpan(0, read).ToArray());
                if (FindDelimiter(pendingBytes) is var headerDelimiter &&
                    (headerDelimiter < 0 ? pendingBytes.Count > MaximumDapHeaderBytes : headerDelimiter > MaximumDapHeaderBytes))
                    throw new InvalidDataException("The DAP protocol header exceeded its maximum size.");
                while (TryReadFrame(pendingBytes, out var message))
                {
                    if (message is null) continue;
                    if (string.Equals(GetString(message.Value, "type"), "response", StringComparison.OrdinalIgnoreCase))
                    {
                        var requestSequence = GetInt(message.Value, "request_seq");
                        if (requestSequence is int sequence && _pending.TryGetValue(sequence, out var completion)) completion.TrySetResult(ParseResponse(message.Value));
                    }
                    else if (string.Equals(GetString(message.Value, "type"), "event", StringComparison.OrdinalIgnoreCase))
                    {
                        HandleEvent(message.Value);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log("DAP reader observed transport closure or protocol failure.", new Dictionary<string, object?>
            {
                ["correlationId"] = _stopCorrelationId == Guid.Empty ? null : _stopCorrelationId,
                ["debugSessionId"] = _sessionId,
                ["runtimeSessionId"] = _runtimeSessionId,
                ["runtimeGeneration"] = _runtimeGeneration,
                ["terminalGeneration"] = _terminalGeneration,
                ["processId"] = _processIdAtConnect,
                ["endpointGenerationAtConnect"] = _debugServerGenerationAtConnect,
                ["exceptionType"] = ex.GetType().Name,
                ["transportInvalidated"] = Volatile.Read(ref _transportInvalidated) != 0
            });
            try { if (_pipe is not null) await _pipe.DisposeAsync().ConfigureAwait(false); } catch { }
            FailPending(ex);
            _initialized.TrySetException(new InvalidOperationException("The authoritative PSES DAP session ended before initialization completed.", ex));
            if (!_stopped) Finish(DebugTerminationReason.TransportFailure, "The authoritative PSES DAP transport failed.", details: ex.GetType().Name);
        }
    }

    private void HandleEvent(JsonElement message)
    {
        if (!_endpoint.IsSessionRunning || _endpoint.SessionGeneration != _sessionGeneration)
        {
            Log("Ignored DAP event from a stale authoritative session generation.", new Dictionary<string, object?>
            {
                ["sessionGeneration"] = _sessionGeneration,
                ["currentGeneration"] = _endpoint.SessionGeneration,
                ["event"] = GetString(message, "event")
            });
            return;
        }
        var name = GetString(message, "event") ?? string.Empty;
        var body = GetObject(message, "body");
        switch (name)
        {
            case "initialized": _initialized.TrySetResult(true); break;
            case "stopped":
                _threadId = GetInt(body, "threadId") ?? _threadId;
                var pauseGeneration = Interlocked.Increment(ref _pauseGeneration);
                CurrentPauseReason = (GetString(body, "reason") ?? string.Empty).Equals("breakpoint", StringComparison.OrdinalIgnoreCase) ? DebuggerPauseReason.Breakpoint : DebuggerPauseReason.Step;
                SetState(DebugSessionState.Paused);
                _ = PublishPauseAsync(pauseGeneration, CurrentPauseReason);
                break;
            case "continued": SetState(DebugSessionState.Running); break;
            case "output":
                var text = GetString(body, "output");
                if (!string.IsNullOrEmpty(text)) { SafeInvoke(OutputReceived, text); PublishEvent(DebuggerEventCategory.ScriptOutput, text); }
                break;
            case ScriptDeskCompletionEvent:
                HandleScriptDeskExecutionCompletion(body);
                break;
            case "terminated":
            case "exited":
                _debuggeeTerminated.TrySetResult(true);
                if (!_stopped)
                {
                    if (!_debugExecutionOutcomeObserved)
                    {
                        Finish(DebugTerminationReason.ProtocolFailure,
                            "PSES ended debugger execution without publishing its authoritative completion outcome.");
                    }
                    else if (_debugExecutionOutcome == "completed")
                    {
                        Finish(DebugTerminationReason.NormalCompletion, "The authoritative PSES debugger reported normal completion.", details: _debugExecutionOutcomeId);
                    }
                    else if (_debugExecutionOutcome == "terminatingException")
                    {
                        Finish(DebugTerminationReason.TerminatingException,
                            _debugExecutionException?.Message ?? "The PowerShell debugger script terminated with an exception.",
                            details: _debugExecutionOutcomeId, exception: _debugExecutionException);
                    }
                    else if (_debugExecutionOutcome == "cancelled")
                    {
                        Finish(DebugTerminationReason.Cancellation, "The authoritative PSES debugger execution was cancelled.", details: _debugExecutionOutcomeId);
                    }
                    else
                    {
                        Finish(DebugTerminationReason.ProtocolFailure,
                            "The authoritative PSES debugger execution did not complete successfully.", details: _debugExecutionOutcomeId);
                    }
                }
                break;
        }
    }

    private void HandleScriptDeskExecutionCompletion(JsonElement body)
    {
        var sessionId = GetString(body, "sessionId");
        var executionId = GetString(body, "executionId");
        var outcome = GetString(body, "outcome");
        if (!string.Equals(sessionId, _sessionId.ToString("N"), StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(executionId, "N", out _) ||
            outcome is not ("completed" or "terminatingException" or "cancelled" or "providerFailure") ||
            _debugExecutionOutcomeObserved)
        {
            Finish(DebugTerminationReason.ProtocolFailure,
                "PSES published an invalid or duplicate debugger execution outcome.");
            return;
        }

        _debugExecutionOutcomeObserved = true;
        _debugExecutionOutcomeId = executionId;
        _debugExecutionOutcome = outcome;
        Log("Authoritative ScriptDesk debugger execution outcome received.", new Dictionary<string, object?>
        {
            ["debugSessionId"] = _sessionId,
            ["runtimeSessionId"] = _runtimeSessionId,
            ["runtimeGeneration"] = _runtimeGeneration,
            ["terminalGeneration"] = _terminalGeneration,
            ["processId"] = _processIdAtConnect,
            ["debugServerGeneration"] = _debugServerGenerationAtConnect,
            ["executionId"] = executionId,
            ["outcome"] = outcome
        });
        if (outcome != "terminatingException") return;

        var exception = GetObject(body, "exception");
        _debugExecutionException = new DebugExceptionInfo(
            GetString(exception, "exceptionType") ?? "System.Management.Automation.RuntimeException",
            GetString(exception, "message") ?? "PowerShell debugger execution terminated with an exception.",
            GetString(exception, "fullyQualifiedErrorId"),
            GetString(exception, "category"),
            isTerminating: true,
            isHandled: false,
            scriptPath: GetString(exception, "scriptPath"),
            lineNumber: GetInt(exception, "lineNumber"),
            columnNumber: GetInt(exception, "columnNumber"),
            invocationName: GetString(exception, "invocationName"));
        var display = _debugExecutionException.Message;
        var details = _debugExecutionException.FullyQualifiedErrorId;
        SafeInvoke(TypedEventReceived, new DebuggerEvent(
            _sessionId, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.Ticks,
            DebuggerEventCategory.Exception, DebuggerEventSeverity.Error, "PSES-DAP",
            display, _debugExecutionException.ScriptPath, _debugExecutionException.LineNumber,
            details, isNavigable: _debugExecutionException.ScriptPath is not null && _debugExecutionException.LineNumber is > 0,
            isExpandable: details is not null, terminationReason: DebuggerTerminationReason.TerminatingException,
            processId: _endpoint.ProcessId));
    }

    private async Task PublishPauseAsync(long pauseGeneration, DebuggerPauseReason pauseReason)
    {
        try
        {
            var frames = await GetCallStackAsync(CancellationToken.None).ConfigureAwait(false);
            if (CurrentState != DebugSessionState.Paused || PauseGeneration != pauseGeneration)
            {
                Log("Ignored stale PSES DAP pause inspection result.", new Dictionary<string, object?>
                {
                    ["inspectionPauseGeneration"] = pauseGeneration,
                    ["currentPauseGeneration"] = PauseGeneration,
                    ["currentState"] = CurrentState.ToString(),
                    ["pauseReason"] = pauseReason.ToString()
                });
                return;
            }
            var frame = frames.FirstOrDefault();
            var scriptPath = frame?.ScriptName;
            var lineNumber = frame?.LineNumber ?? 0;
            SafeInvoke(BreakpointHit, scriptPath, lineNumber);
            PublishEvent(
                pauseReason == DebuggerPauseReason.Breakpoint ? DebuggerEventCategory.Breakpoint : DebuggerEventCategory.Step,
                pauseReason == DebuggerPauseReason.Breakpoint ? "PSES debugger paused at breakpoint." : "PSES debugger paused after a step.",
                scriptPath,
                lineNumber,
                pauseReason);
        }
        catch (Exception ex) { Log("PSES DAP stopped-event inspection failed.", new Dictionary<string, object?> { ["exceptionType"] = ex.GetType().Name, ["pauseGeneration"] = pauseGeneration, ["pauseReason"] = pauseReason.ToString() }); }
    }

    private async Task<bool> CloseTransportAsync()
    {
        var closed = true;
        var writerSettled = false;
        _lifetime.Cancel();
        try
        {
            writerSettled = await _writeGate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            if (writerSettled) _writeGate.Release();
        }
        catch (Exception ex)
        {
            Log("DAP writer did not settle within the bounded close interval.", new Dictionary<string, object?> { ["exceptionType"] = ex.GetType().Name });
        }
        if (!writerSettled) closed = false;
        try { if (_readerTask is not null) await _readerTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (Exception ex)
        {
            closed = false;
            Log("DAP reader did not complete within the bounded close interval.", new Dictionary<string, object?> { ["exceptionType"] = ex.GetType().Name });
        }
        try { if (_pipe is not null) await _pipe.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex)
        {
            closed = false;
            Log("DAP pipe disposal failed.", new Dictionary<string, object?> { ["exceptionType"] = ex.GetType().Name });
        }
        FailPending(new EndOfStreamException("The PSES DAP transport was closed."));
        Log("DAP reader, writer and transport close completed.", new Dictionary<string, object?>
        {
            ["debugSessionId"] = _sessionId,
            ["runtimeGeneration"] = _sessionGeneration,
            ["processId"] = _endpoint.ProcessId,
            ["readerTaskPresent"] = _readerTask is not null,
            ["readerSettled"] = _readerTask is null || _readerTask.IsCompleted,
            ["writerSettled"] = writerSettled,
            ["transportInvalidated"] = Volatile.Read(ref _transportInvalidated) != 0,
            ["transportCloseSucceeded"] = closed
        });
        return closed;
    }

    private async Task InvalidateTransportAsync(string reason)
    {
        if (Interlocked.Exchange(ref _transportInvalidated, 1) != 0)
            return;

        Log(reason, new Dictionary<string, object?> { ["sessionGeneration"] = _sessionGeneration });
        _lifetime.Cancel();
        try { if (_pipe is not null) await _pipe.DisposeAsync().ConfigureAwait(false); } catch { }
        FailPending(new IOException("The DAP frame stream was invalidated after an incomplete transmission."));
        Finish(DebugTerminationReason.TransportFailure, reason);
    }

    private void FailPending(Exception exception)
    {
        foreach (var completion in _pending.Values)
            completion.TrySetException(exception);
        _pending.Clear();
    }

    private void Finish(DebugTerminationReason reason, string message, bool wasUserRequested = false, string? details = null, DebugExceptionInfo? exception = null)
    {
        if (Interlocked.Exchange(ref _terminationStarted, 1) != 0) return;
        _initialized.TrySetException(new InvalidOperationException(message));
        _endpoint.ReportDebuggerLifecycle(_sessionId, DebuggerLifecycleObservation.Stopping);
        TerminationInfo = new DebugTerminationInfo(_sessionId, DateTimeOffset.UtcNow, reason, message, exitCode: null, processId: _endpoint.ProcessId, wasUserRequested: wasUserRequested, wasExpected: reason == DebugTerminationReason.NormalCompletion, details: details, exception: exception);
        SetState(DebugSessionState.Stopped);
        SafeInvoke(Terminated, TerminationInfo);
        SafeInvoke(SessionEnded);
    }

    private void SetState(DebugSessionState state)
    {
        lock (_stateSync)
        {
            if (TerminationInfo is not null && state != DebugSessionState.Stopped)
                return;
            CurrentState = state;
        }
        PublishState(state);
    }

    private void PublishState(DebugSessionState state)
    {
        _endpoint.ReportDebuggerLifecycle(_sessionId, state switch
        {
            DebugSessionState.Starting => DebuggerLifecycleObservation.Starting,
            DebugSessionState.Running => DebuggerLifecycleObservation.Running,
            DebugSessionState.Paused => DebuggerLifecycleObservation.Suspended,
            DebugSessionState.Stopped => DebuggerLifecycleObservation.Stopping,
            _ => DebuggerLifecycleObservation.Unknown
        });
        SafeInvoke(StateChanged, state);
    }

    private void TrySetRunningIfPauseUnchanged(long expectedPauseGeneration)
    {
        var changed = false;
        lock (_stateSync)
        {
            if (TerminationInfo is null && PauseGeneration == expectedPauseGeneration &&
                CurrentState is not (DebugSessionState.Running or DebugSessionState.Stopped))
            {
                CurrentState = DebugSessionState.Running;
                changed = true;
            }
        }

        if (changed) PublishState(DebugSessionState.Running);
    }

    private void EnsureInspectionIdentity(long expectedPauseGeneration, long expectedThreadId, int expectedSessionGeneration)
    {
        if (PauseGeneration != expectedPauseGeneration || _threadId != expectedThreadId ||
            _sessionGeneration != expectedSessionGeneration || !_endpoint.IsSessionRunning ||
            _endpoint.SessionGeneration != expectedSessionGeneration || CurrentState != DebugSessionState.Paused)
            throw new InvalidOperationException("The debugger pause, thread, or runtime session changed during inspection.");
    }

    private void PublishEvent(DebuggerEventCategory category, string text, string? path = null, int? line = null, DebuggerPauseReason? pause = null)
        => SafeInvoke(TypedEventReceived, new DebuggerEvent(_sessionId, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.Ticks, category, DebuggerEventSeverity.Information, "PSES-DAP", text, path, line, isNavigable: path is not null && line is > 0, pauseReason: pause, processId: _endpoint.ProcessId));

    private static void EnsureSuccess(DapResponse response, string command)
    { if (!response.Success) throw new InvalidOperationException($"PSES DAP '{command}' failed: {response.Message ?? "unspecified error"}"); }

    private static DapResponse ParseResponse(JsonElement message)
        => new(GetString(message, "command") ?? string.Empty, message.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True, GetString(message, "message"), GetObject(message, "body"));

    private static bool TryReadFrame(List<byte> bytes, out JsonElement? message)
    {
        message = null;
        var delimiter = FindDelimiter(bytes);
        if (delimiter < 0) return false;
        var header = Encoding.ASCII.GetString(bytes.Take(delimiter).ToArray());
        var line = header.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).SingleOrDefault(item => item.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
        if (delimiter > MaximumDapHeaderBytes || line is null || !int.TryParse(line["Content-Length:".Length..].Trim(), out var length) || length < 0 || length > MaximumDapPayloadBytes) throw new InvalidDataException("Invalid DAP Content-Length.");
        var bodyStart = delimiter + 4;
        if (bytes.Count - bodyStart < length) return false;
        var body = bytes.Skip(bodyStart).Take(length).ToArray();
        bytes.RemoveRange(0, bodyStart + length);
        using var document = JsonDocument.Parse(body);
        message = document.RootElement.Clone();
        return true;
    }

    private static int FindDelimiter(List<byte> bytes)
    { for (var i = 0; i <= bytes.Count - 4; i++) if (bytes[i] == 13 && bytes[i + 1] == 10 && bytes[i + 2] == 13 && bytes[i + 3] == 10) return i; return -1; }
    private static JsonElement GetObject(JsonElement value, string name) => value.TryGetProperty(name, out var result) && result.ValueKind == JsonValueKind.Object ? result : default;
    private static bool TryGetArray(JsonElement value, string name, out JsonElement result) { result = value.TryGetProperty(name, out var found) && found.ValueKind == JsonValueKind.Array ? found : default; return result.ValueKind == JsonValueKind.Array; }
    private static string? GetString(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var result) && result.ValueKind == JsonValueKind.String ? result.GetString() : null;
    private static int? GetInt(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var result) && result.TryGetInt32(out var number) ? number : null;
    private void SafeInvoke<T>(Action<T>? handler, T value)
    {
        if (handler is null) return;
        foreach (Action<T> subscriber in handler.GetInvocationList())
        {
            try { subscriber(value); }
            catch (Exception ex) { Log("A debugger event subscriber failed; remaining subscribers will still be notified.", new Dictionary<string, object?> { ["exceptionType"] = ex.GetType().Name }); }
        }
    }

    private void SafeInvoke<T1, T2>(Action<T1, T2>? handler, T1 first, T2 second)
    {
        if (handler is null) return;
        foreach (Action<T1, T2> subscriber in handler.GetInvocationList())
        {
            try { subscriber(first, second); }
            catch (Exception ex) { Log("A debugger event subscriber failed; remaining subscribers will still be notified.", new Dictionary<string, object?> { ["exceptionType"] = ex.GetType().Name }); }
        }
    }

    private void SafeInvoke(Action? handler)
    {
        if (handler is null) return;
        foreach (Action subscriber in handler.GetInvocationList())
        {
            try { subscriber(); }
            catch (Exception ex) { Log("A debugger event subscriber failed; remaining subscribers will still be notified.", new Dictionary<string, object?> { ["exceptionType"] = ex.GetType().Name }); }
        }
    }
    private static void Log(string message, Dictionary<string, object?> metadata) => DeveloperDiagnostics.LogInfo("Debugger", message, metadata);
    private void ThrowIfDisposed() { if (_disposed) throw new ObjectDisposedException(nameof(PsesDapDebugSession)); }
    private sealed record DapResponse(string Command, bool Success, string? Message, JsonElement Body);
}

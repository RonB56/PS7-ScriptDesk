using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PS7ScriptDesk.Application.Diagnostics;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.PowerShell.Services;

public enum PsesShutdownDisposition
{
    None,
    AlreadyExited,
    Graceful,
    ForcedCleanup,
    Failed
}

/// <summary>
/// Owns the PSES process lifecycle and exposes its console REPL through the
/// native terminal transport.
/// </summary>
public sealed partial class PsesOwnedInteractiveSessionService : INativeConsoleClear, ILiveConsoleService, IPowerShellProfileSessionControl, IAwaitableTerminalOutputSource, IRuntimeSessionIdentityAware, IStructuredPromptReadinessSource, IAuthoritativeSessionStructuredExecution, IAuthoritativePsesDebugEndpoint, IAuthoritativePsesExecutionReadiness, IAuthoritativeLiveCompletionProvider, IAuthoritativePsesExecutionTargetSource, IAuthoritativePsesExecutionTargetRefresh, IWorkspaceFilesystem
{
    private const string FallbackPsesHostVersion = "2025.4.0";
    private const int StartupOutputCaptureLimit = 32 * 1024;
    private static readonly TimeSpan PromptRecoveryTimeout = TimeSpan.FromSeconds(5);
    private static readonly Regex AnsiSequenceRegex = new("\\x1B\\[[0-?]*[ -/]*[@-~]", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CursorColumnOneRegex = new("\\x1B\\[[0-9]+;1[Hf]", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex NativeLauncherCursorMoveRegex = new("\\x1B\\[[0-9]+;[0-9]+[Hf]", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    // PSES can emit its startup banner and first prompt in one decoded read:
    // "...PowerShell Editor Services <=====PS C:\\...>". Treat the banner's
    // repeated '=' boundary as a valid prompt boundary, while requiring a
    // rooted filesystem/provider path so ordinary script output containing
    // "PS ..." is not promoted to readiness.
    private static readonly Regex PromptBoundaryRegex = new("(?:^|\\r?\\n|={2,})[ \\t]*PS[ \\t]+(?:\\r?\\n[ \\t]*)?(?:[A-Za-z]:[\\\\/]|/)[^\\r\\n>]{0,240}>[ \\t]*(?:\\r?\\n|$)|(?:^|\\r?\\n)[ \\t]*>>[ \\t]*(?:\\r?\\n|$)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex PromptCandidateRegex = new("PS[ \\t]+(?:[A-Za-z]:[\\\\/]|/)[^\\r\\n>]{0,240}>[ \\t]*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private readonly object _syncRoot = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _structuredExecutionGate = new(1, 1);
    private readonly SemaphoreSlim _terminalInputGate = new(1, 1);
    // Read once when the shared PSES session is created. A request cannot switch
    // bridge midway through execution if the process environment is changed.
    private readonly ExperimentalRunFileBridgeFeatureGate _experimentalRunFileBridge;
    private readonly ExperimentalRunSelectionBridgeFeatureGate _experimentalRunSelectionBridge;
    private readonly PS7ScriptDesk.Application.Services.PsesEditorBridgeFeatureGate _editorBridgeFeatureGate;
    private readonly Func<string> _externalProcessDataRootResolver;
    private int _loadProfilesAtStartup;
    private long _sessionStartRequestSequence;
    private long _suppressProfilesForStartRequestSequence;
    private CancellationTokenSource? _sessionStartupCancellation;
    private PsesEditorExecutionBridgeClient? _editorBridgeClient;
    private PsesExecutionTargetInfo _currentExecutionTarget = PsesExecutionTargetInfo.Local;
    private long _executionTargetPublication;
    private string? _editorBridgeGeneration;
    private string? _editorBridgeSecret;
    private ConPtyProcess? _conPty;
    private Task? _outputTask;
    private PsesLanguageServiceClient? _languageServiceClient;
    private Action<Exception>? _languageServiceFaultHandler;
    private Action? _languageServicePromptReadyHandler;
    private EventHandler? _processExitedHandler;
    private Action<ExecutionOutputRecord>? _onOutput;
    private long _nextPerformanceReadId;
    private int? _visibleOutputPublishingFailedGeneration;
    private Func<int, ExecutionOutputStreamKind, string, ValueTask>? _visibleOutputPublishingAsync;
    private PowerShellRuntimeInfo? _activeRuntime;
    private string? _workingDirectory;
    private string? _sessionDetailsPath;
    private string? _languageServicePipeName;
    private string? _debugServicePipeName;
    private int _generation;
    private bool _disposed;
    private int _disposeStarted;
    private bool _shutdownRequested;
    private bool _sessionFaulted;
    private bool _activeSessionLoadsProfiles;
    private bool _commandInProgress;
    private InputOutputProbe? _pendingInputOutputProbe;
    private StructuredEchoFilter? _activeStructuredEchoFilter;
    private Guid? _activeStructuredRequestId;
    private Guid? _structuredInterruptReservationRequestId;
    private TaskCompletionSource? _structuredInterruptReservationSettled;
    private bool _activeStructuredRequestDispatched;
    private bool _activeStructuredRequestCompletionObserved;
    private Guid _runtimeSessionIdentity;
    private long? _runtimeGeneration;
    private DebuggerOwnershipSnapshot _debuggerOwnership = new(
        Guid.Empty, null, 0, null, null, DebuggerLifecycleObservation.Unknown, false);
    private StructuredExecutionState? _activeStructuredExecutionState;
    private long _promptReadyObservation;
    private readonly PromptRecoveryFrameDiagnostics _promptFrameDiagnostics = new();
    private int _promptRecoveryGeneration;
    private TaskCompletionSource<long>? _promptRecoveryWaiter;
    private string _promptRecognitionBuffer = string.Empty;
    private string _promptAnsiCarry = string.Empty;
    private string _cursorVisibilitySequenceTail = string.Empty;
    private bool _interactiveReadinessUnverified;
    private volatile bool _providerPromptSignalAvailable;
    private PendingInteractiveCommand? _pendingInteractiveCommand;
    private bool _cursorVisible;
    private event Action<int, bool>? CursorVisibilityChanged;
    private FileStream? _rawConPtyCapture;
    private StreamWriter? _rawConPtyMetadata;
    private long _rawConPtyOffset;
    private Guid _rawConPtyCorrelationId;
    private long _resizeDiagnosticSequence;
    private int _lastDiagnosticColumns;
    private int _lastDiagnosticRows;
    private int _lastResizeDiagnosticGeneration = -1;

    public PsesOwnedInteractiveSessionService(
        ExperimentalRunFileBridgeFeatureGate? experimentalRunFileBridge = null,
        ExperimentalRunSelectionBridgeFeatureGate? experimentalRunSelectionBridge = null,
        PS7ScriptDesk.Application.Services.PsesEditorBridgeFeatureGate? editorBridgeFeatureGate = null,
        bool loadProfilesAtStartup = false)
        : this(experimentalRunFileBridge, experimentalRunSelectionBridge, editorBridgeFeatureGate,
            loadProfilesAtStartup, PsesPackageRuntimeStager.ResolveExternalProcessDataRoot)
    {
    }

    internal PsesOwnedInteractiveSessionService(
        ExperimentalRunFileBridgeFeatureGate? experimentalRunFileBridge,
        ExperimentalRunSelectionBridgeFeatureGate? experimentalRunSelectionBridge,
        PS7ScriptDesk.Application.Services.PsesEditorBridgeFeatureGate? editorBridgeFeatureGate,
        bool loadProfilesAtStartup,
        Func<string> externalProcessDataRootResolver)
    {
        _experimentalRunFileBridge = experimentalRunFileBridge ?? ExperimentalRunFileBridgeFeatureGate.FromEnvironment();
        _experimentalRunSelectionBridge = experimentalRunSelectionBridge ?? ExperimentalRunSelectionBridgeFeatureGate.FromEnvironment();
        _editorBridgeFeatureGate = editorBridgeFeatureGate ?? PS7ScriptDesk.Application.Services.PsesEditorBridgeFeatureGate.FromEnvironment();
        _externalProcessDataRootResolver = externalProcessDataRootResolver ?? throw new ArgumentNullException(nameof(externalProcessDataRootResolver));
        _loadProfilesAtStartup = loadProfilesAtStartup ? 1 : 0;
    }

    public bool IsSessionRunning => _conPty is { HasExited: false } && !_sessionFaulted;
    public PsesShutdownDisposition LastShutdownDisposition { get; private set; }
    public bool IsInputWritable => IsSessionRunning && !_shutdownRequested && !_interactiveReadinessUnverified &&
        (!_editorBridgeFeatureGate.IsEnabled || _editorBridgeClient is not null);
    public bool IsCommandInProgress
    {
        get
        {
            lock (_syncRoot)
            {
                return _commandInProgress && IsSessionRunning;
            }
        }
    }
    public bool IsHostAttached => IsSessionRunning;
    public PowerShellRuntimeInfo? ActiveRuntime => _activeRuntime;
    public int? ProcessId => _conPty is { HasExited: false } p ? p.ProcessId : null;
    public int CurrentSessionGeneration => SessionGeneration;
    public void SetRuntimeSessionIdentity(Guid sessionId, long generation)
    {
        if (sessionId == Guid.Empty) throw new ArgumentException("A nonempty runtime session identity is required.", nameof(sessionId));
        if (generation <= 0) throw new ArgumentOutOfRangeException(nameof(generation));
        lock (_syncRoot)
        {
            var identityChanged = _runtimeSessionIdentity != sessionId || _runtimeGeneration != generation;
            _runtimeSessionIdentity = sessionId;
            _runtimeGeneration = generation;
            if (identityChanged)
            {
                _debuggerOwnership = new(sessionId, generation, _generation, ProcessId, null,
                    DebuggerLifecycleObservation.Unknown, false);
            }
            else if (_debuggerOwnership.TerminalGeneration != _generation &&
                     _debuggerOwnership.State is DebuggerLifecycleObservation.Unknown or DebuggerLifecycleObservation.Stale or DebuggerLifecycleObservation.None or DebuggerLifecycleObservation.Terminated)
            {
                _debuggerOwnership = new(sessionId, generation, _generation, ProcessId, null,
                    DebuggerLifecycleObservation.None, true);
            }
            _languageServiceClient?.SetRuntimeSessionIdentity(sessionId, generation);
        }
    }
    public DateTimeOffset? ProcessStartTimeUtc => _conPty is { HasExited: false } p ? p.ProcessStartTimeUtc : null;
    public int SessionGeneration => _generation;
    public string? CurrentWorkingDirectory => _workingDirectory;
    public string? SessionDetailsPath => _sessionDetailsPath;

    /// <summary>Filters only the prompt-prefixed invocation used to launch one debugger snapshot.</summary>
    public IAsyncDisposable RegisterDebuggerLaunchEcho(Guid debugSessionId, string snapshotPath)
    {
        if (debugSessionId == Guid.Empty) throw new ArgumentException("A debugger session ID is required.", nameof(debugSessionId));
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotPath);
        var generation = CurrentSessionGeneration;
        var invocation = ". " + QuotePowerShellSingleQuotedString(snapshotPath);
        var filter = new StructuredEchoFilter(debugSessionId, preservePromptPrefix: true, BuildInvocationEchoForms(invocation, executeInCurrentScope: true));
        filter.MarkDebuggerLaunchEcho();
        lock (_syncRoot)
        {
            if (_activeStructuredEchoFilter is not null)
                throw new InvalidOperationException("A terminal echo filter is already active.");
            _activeStructuredEchoFilter = filter;
        }
        DeveloperDiagnostics.LogInfo("Debugger", "Registered exact prompt-anchored debugger launch echo filter.", new Dictionary<string, object?>
        {
            ["debugSessionId"] = debugSessionId,
            ["expectedCommandIdentity"] = debugSessionId,
            ["terminalGeneration"] = generation,
            ["snapshotPathLength"] = snapshotPath.Length,
            ["echoFormCount"] = BuildInvocationEchoForms(invocation, executeInCurrentScope: true).Length,
            ["contentOmitted"] = true
        });
        return new DebuggerLaunchEchoRegistration(this, filter, generation);
    }

    private async ValueTask ReleaseDebuggerLaunchEchoFilterAsync(StructuredEchoFilter filter, int generation)
    {
        string remainder = string.Empty;
        var wasActive = false;
        lock (_syncRoot)
        {
            if (ReferenceEquals(_activeStructuredEchoFilter, filter))
            {
                wasActive = true;
                remainder = filter.Flush();
                _activeStructuredEchoFilter = null;
            }
        }
        DeveloperDiagnostics.LogInfo("Debugger", "Debugger launch echo filter disposed.", new Dictionary<string, object?>
        {
            ["debugSessionId"] = filter.RequestId,
            ["terminalGeneration"] = generation,
            ["filterWasActive"] = wasActive,
            ["matchedEchoCount"] = filter.MatchedEchoCount,
            ["candidateEchoObserved"] = filter.CandidateEchoObserved,
            ["candidateMatchOutcome"] = filter.CandidateEchoObserved
                ? filter.MatchedEchoCount > 0 ? "Match" : "UnmatchedAtDispose"
                : "NoCandidate",
            ["unmatchedRemainderLength"] = remainder.Length,
            ["unmatchedRemainderPublished"] = !string.IsNullOrEmpty(remainder),
            ["contentOmitted"] = true
        });
        if (!string.IsNullOrEmpty(remainder))
            await PublishVisibleOutputAsync(ExecutionOutputStreamKind.StandardOutput, generation, remainder).ConfigureAwait(false);
    }

    private sealed class DebuggerLaunchEchoRegistration : IAsyncDisposable
    {
        private PsesOwnedInteractiveSessionService? _owner;
        private readonly StructuredEchoFilter _filter;
        private readonly int _generation;
        public DebuggerLaunchEchoRegistration(PsesOwnedInteractiveSessionService owner, StructuredEchoFilter filter, int generation)
        { _owner = owner; _filter = filter; _generation = generation; }
        public ValueTask DisposeAsync()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            return owner is null ? ValueTask.CompletedTask : owner.ReleaseDebuggerLaunchEchoFilterAsync(_filter, _generation);
        }
    }
    public string? LanguageServicePipeName => _languageServicePipeName;
    public string? DebugServicePipeName => _debugServicePipeName;
    public DebuggerOwnershipSnapshot GetDebuggerOwnershipSnapshot()
    {
        lock (_syncRoot)
        {
            var snapshot = _debuggerOwnership;
            var matchesCurrent = snapshot.TerminalGeneration == _generation &&
                snapshot.RuntimeSessionId == _runtimeSessionIdentity && snapshot.RuntimeGeneration == _runtimeGeneration &&
                snapshot.ProcessId == ProcessId;
            return matchesCurrent ? snapshot : snapshot with { State = DebuggerLifecycleObservation.Stale, IsValid = false };
        }
    }

    public async Task<AuthoritativePsesExecutionReadinessSnapshot> GetEditorExecutionReadinessAsync(CancellationToken cancellationToken)
    {
        PsesEditorExecutionBridgeClient? bridgeClient;
        long bridgeGeneration;
        lock (_syncRoot)
        {
            bridgeClient = _editorBridgeClient;
            bridgeGeneration = _runtimeGeneration ?? SessionGeneration;
        }

        if (bridgeClient is null || bridgeGeneration <= 0)
            throw new InvalidOperationException("The authenticated PSES editor bridge is unavailable for readiness verification.");

        var readiness = await bridgeClient.GetExecutionReadinessAsync(bridgeGeneration, cancellationToken).ConfigureAwait(false);
        return new AuthoritativePsesExecutionReadinessSnapshot(
            readiness.IsReady,
            readiness.DebugServerGeneration,
            readiness.DebuggerContextActive,
            readiness.DebugExecutionActive,
            readiness.DebuggerStopped,
            readiness.DebugServerActive,
            readiness.ForegroundExecutionActive);
    }

    public bool ReportDebuggerLifecycle(Guid debuggerSessionId, DebuggerLifecycleObservation state)
    {
        if (debuggerSessionId == Guid.Empty) return false;
        lock (_syncRoot)
        {
            var current = _debuggerOwnership;
            if (!IsSessionRunning || _runtimeGeneration is not > 0 ||
                !DebuggerOwnershipTransitionPolicy.TryApplyObservation(current, _runtimeSessionIdentity,
                    _runtimeGeneration.Value, _generation, ProcessId, debuggerSessionId, state, out var next))
            {
                DeveloperDiagnostics.LogDecision("Debugger", "DebuggerOwnershipObservation",
                    "Lifecycle observation was rejected because its identity was stale or another debugger still owned the current session.", "Rejected",
                    new Dictionary<string, object?>
                    {
                        ["incomingDebuggerSessionId"] = debuggerSessionId,
                        ["incomingState"] = state.ToString(),
                        ["currentDebuggerSessionId"] = current.DebuggerSessionId,
                        ["currentState"] = current.State.ToString(),
                        ["currentSnapshotValid"] = current.IsValid,
                        ["terminalGeneration"] = _generation,
                        ["runtimeGeneration"] = _runtimeGeneration,
                        ["processId"] = ProcessId
                    });
                return false;
            }
            _debuggerOwnership = next;
        }

        if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
        {
            var snapshot = GetDebuggerOwnershipSnapshot();
            ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("DebuggerOwnershipObserved",
                DebuggerSessionId: debuggerSessionId, RuntimeSessionId: snapshot.RuntimeSessionId,
                RuntimeGeneration: snapshot.RuntimeGeneration, TerminalGeneration: snapshot.TerminalGeneration,
                ProcessId: snapshot.ProcessId, Outcome: snapshot.State.ToString(), DebuggerState: snapshot.State.ToString(),
                DebuggerMayOwnSession: snapshot.MayOwnSession, IdentityValid: snapshot.IsValid,
                EventSource: "DAP", EventType: "DebuggerLifecycleObservation",
                CorrelationConfidence: snapshot.IsValid ? "GenerationBound" : "Stale"));
        }
        return true;
    }
    public async Task<bool> RequestNativeClearAsync(Guid requestId, int generation, CancellationToken cancellationToken)
    {
        var client = _languageServiceClient;
        if (requestId == Guid.Empty) throw new InvalidOperationException("Native clear requires a request identifier.");
        if (generation != SessionGeneration) throw new InvalidOperationException("Native clear session changed.");
        if (!IsInputWritable || client is null) throw new InvalidOperationException("Native clear transport unavailable.");
        if (IsCommandInProgress) throw new InvalidOperationException("Native clear session is executing.");

        bool cleared = await client.RequestNativeClearAsync(requestId, cancellationToken).ConfigureAwait(false);
        return cleared && generation == SessionGeneration && ReferenceEquals(client, _languageServiceClient);
    }

    public bool IsLiveCompletionAvailable => _languageServiceClient is { IsInitialized: true } && IsSessionRunning;

    public async Task<AuthoritativeCompletionResult?> GetLiveCompletionsAsync(
        string documentUri,
        string documentText,
        int cursorOffset,
        CancellationToken cancellationToken = default)
    {
        var client = _languageServiceClient;
        var generation = SessionGeneration;
        if (client is null || !IsLiveCompletionAvailable)
        {
            return null;
        }

        var result = await client.GetLiveCompletionsAsync(documentUri, documentText, cursorOffset, cancellationToken)
            .ConfigureAwait(false);
        if (generation != SessionGeneration || !ReferenceEquals(client, _languageServiceClient) || !IsSessionRunning)
        {
            DeveloperDiagnostics.LogInfo("EditorCompletion", "Discarded completion from a replaced PSES session.",
                new Dictionary<string, object?>
                {
                    ["requestGeneration"] = generation,
                    ["currentGeneration"] = SessionGeneration
                });
            return null;
        }

        return result;
    }

    public Task CloseDocumentAsync(string documentUri, CancellationToken cancellationToken = default)
    {
        var client = _languageServiceClient;
        return client is { IsInitialized: true }
            ? client.CloseDocumentAsync(documentUri, cancellationToken)
            : Task.CompletedTask;
    }

    public event Action? ScriptExecutionCompleted;
    public event Action<int>? CommandExecutionCompleted;
    public event Action<LiveConsoleCommandCompletion>? InteractiveCommandCompleted;
    public event Action? SessionTerminated;
    public event Action<int>? TerminalSessionStarted;
    public event Func<int, string, bool, Task<bool>>? EditorOpenRequested;
    public event Action<int, string>? ProfileStartupStatusChanged;
    public event Action<PsesExecutionTargetInfo>? ExecutionTargetChanged;
    public PsesExecutionTargetInfo CurrentExecutionTarget => Volatile.Read(ref _currentExecutionTarget);

    public bool LoadProfilesAtStartup
    {
        get => Volatile.Read(ref _loadProfilesAtStartup) != 0;
        set => Volatile.Write(ref _loadProfilesAtStartup, value ? 1 : 0);
    }

    public bool IsSessionStartupInProgress
    {
        get { lock (_syncRoot) return _sessionStartupCancellation is not null; }
    }

    public bool IsProfileStartupInputAvailable
    {
        get
        {
            lock (_syncRoot)
                return IsProfileStartupInputAvailableLocked();
        }
    }

    private bool IsProfileStartupInputAvailableLocked()
        => _sessionStartupCancellation is not null && _activeSessionLoadsProfiles && !_shutdownRequested &&
           !_sessionFaulted && _conPty is { HasExited: false };

    public bool CancelStartupAndSuppressProfilesForNextSession()
    {
        var intendedStartRequest = Volatile.Read(ref _sessionStartRequestSequence) + 1;
        Interlocked.Exchange(ref _suppressProfilesForStartRequestSequence, intendedStartRequest);
        CancellationTokenSource? startup;
        lock (_syncRoot) startup = _sessionStartupCancellation;
        if (startup is null) return false;
        try { startup.Cancel(); }
        catch (ObjectDisposedException) { }
        return true;
    }

    public async Task<string> GetCurrentUserCurrentHostProfilePathAsync(CancellationToken cancellationToken = default)
    {
        PsesLanguageServiceClient? client;
        int generation;
        lock (_syncRoot)
        {
            client = _languageServiceClient;
            generation = _generation;
        }
        if (!IsSessionRunning || client is null || !client.IsInitialized)
            throw new InvalidOperationException("The PowerShell console session is not ready to resolve its native profile path.");
        var path = await client.GetCurrentUserCurrentHostProfilePathAsync(cancellationToken).ConfigureAwait(false);
        lock (_syncRoot)
            if (generation != _generation || !ReferenceEquals(client, _languageServiceClient))
                throw new InvalidOperationException("The PowerShell console session changed while resolving the native profile path.");
        return path;
    }
    public event Action<int>? TerminalSessionStopping;
    public event Action<int, string>? PromptReadyObserved;
    public event Action<StructuredPromptReadyObservation>? StructuredPromptReadyObserved;
    public event Action<int, string>? RawOutputReceived;
    /// <summary>
    /// The single transport owner for visible ConPTY output. Multiple transport owners are
    /// rejected because each callback owns admission of the same ordered VT stream.
    /// </summary>
    public event Func<int, ExecutionOutputStreamKind, string, ValueTask>? VisibleOutputPublishingAsync
    {
        add
        {
            ArgumentNullException.ThrowIfNull(value);
            lock (_syncRoot)
            {
                if (_visibleOutputPublishingAsync is not null && _visibleOutputPublishingAsync != value)
                    throw new InvalidOperationException("Only one authoritative visible-output transport owner may be registered.");
                _visibleOutputPublishingAsync = value;
            }
        }
        remove
        {
            lock (_syncRoot)
            {
                if (_visibleOutputPublishingAsync == value)
                    _visibleOutputPublishingAsync = null;
            }
        }
    }
    /// <summary>Reports a generation-local presentation transport failure without faulting PSES.</summary>
    public event Action<int, Exception>? VisibleOutputPublishingFailed;
    internal event Action<int, string>? OutputObservedBeforeDisplayFiltering;

    public void AttachHost(IntPtr hostHandle, int width, int height) { }
    public void ResizeHost(int width, int height) { }
    public void ResizeConsole(int cols, int rows)
    {
        var resizeSequence = Interlocked.Increment(ref _resizeDiagnosticSequence);
        var generation = SessionGeneration;
        var processId = ProcessId;
        var resizeOwner = _conPty;
        var startedAt = Stopwatch.GetTimestamp();
        if (DeveloperDiagnostics.IsEnabled)
        {
            DeveloperDiagnostics.LogCriticalForensic("PSES", "NativeConPtyResize.Begin", "Authoritative native resize entered.", new Dictionary<string, object?>
            {
                ["resizeSequence"] = resizeSequence,
                ["sessionGeneration"] = generation,
                ["processId"] = processId,
                ["requestedColumns"] = cols,
                ["requestedRows"] = rows,
                ["nativeResizeAttempted"] = resizeOwner is not null,
                ["contentOmitted"] = true
            });
        }
        try
        {
            resizeOwner?.Resize(cols, rows);
            if (DeveloperDiagnostics.IsEnabled)
            {
                DeveloperDiagnostics.LogCriticalForensic("PSES", "NativeConPtyResize.End", "Authoritative native resize returned.", new Dictionary<string, object?>
                {
                    ["resizeSequence"] = resizeSequence,
                    ["sessionGeneration"] = generation,
                    ["processId"] = processId,
                    ["elapsedMilliseconds"] = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds,
                    ["nativeResizeAttempted"] = resizeOwner is not null,
                    ["nativeResizeSucceeded"] = resizeOwner is not null,
                    ["contentOmitted"] = true
                });
            }
            if (DeveloperDiagnostics.IsEnabled)
            {
                DeveloperDiagnostics.LogInfo("PSES", "NativeConPtyResizeResult", new Dictionary<string, object?>
                {
                    ["resizeSequence"] = resizeSequence,
                    ["sessionGeneration"] = generation,
                    ["requestedColumns"] = cols,
                    ["requestedRows"] = rows,
                    ["previousColumns"] = _lastResizeDiagnosticGeneration == generation ? _lastDiagnosticColumns : null,
                    ["previousRows"] = _lastResizeDiagnosticGeneration == generation ? _lastDiagnosticRows : null,
                    ["nativeResizeAttempted"] = resizeOwner is not null,
                    ["nativeResizeSucceeded"] = resizeOwner is not null,
                    ["processId"] = processId,
                    ["errorType"] = null,
                    ["errorCode"] = null,
                    ["contentOmitted"] = true
                });
            }
            if (resizeOwner is not null)
            {
                _lastDiagnosticColumns = cols;
                _lastDiagnosticRows = rows;
                _lastResizeDiagnosticGeneration = generation;
            }
            DeveloperDiagnostics.LogInfo("PSES", "Resized authoritative PSES ConPTY.", new Dictionary<string, object?>
            {
                ["columns"] = cols, ["rows"] = rows, ["processId"] = ProcessId
            });
        }
        catch (Exception ex)
        {
            if (DeveloperDiagnostics.IsEnabled)
            {
                DeveloperDiagnostics.LogCriticalForensic("PSES", "NativeConPtyResize.End", "Authoritative native resize failed.", new Dictionary<string, object?>
                {
                    ["resizeSequence"] = resizeSequence,
                    ["sessionGeneration"] = generation,
                    ["processId"] = processId,
                    ["elapsedMilliseconds"] = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds,
                    ["nativeResizeAttempted"] = resizeOwner is not null,
                    ["nativeResizeSucceeded"] = false,
                    ["errorType"] = ex.GetType().FullName,
                    ["errorCode"] = ex.HResult,
                    ["contentOmitted"] = true
                });
            }
            if (DeveloperDiagnostics.IsEnabled)
            {
                DeveloperDiagnostics.LogInfo("PSES", "NativeConPtyResizeResult", new Dictionary<string, object?>
                {
                    ["resizeSequence"] = resizeSequence,
                    ["sessionGeneration"] = generation,
                    ["requestedColumns"] = cols,
                    ["requestedRows"] = rows,
                    ["previousColumns"] = _lastResizeDiagnosticGeneration == generation ? _lastDiagnosticColumns : null,
                    ["previousRows"] = _lastResizeDiagnosticGeneration == generation ? _lastDiagnosticRows : null,
                    ["nativeResizeAttempted"] = resizeOwner is not null,
                    ["nativeResizeSucceeded"] = false,
                    ["processId"] = processId,
                    ["errorType"] = ex.GetType().FullName,
                    ["errorCode"] = ex.HResult,
                    ["contentOmitted"] = true
                });
            }
            DeveloperDiagnostics.LogException("PSES", ex, "Authoritative PSES ConPTY resize failed.", new Dictionary<string, object?>
            {
                ["columns"] = cols, ["rows"] = rows, ["processId"] = ProcessId
            });
        }
    }
    public void FocusConsole() { }

    public async Task StartSessionAsync(
        PowerShellRuntimeInfo runtime,
        Action<ExecutionOutputRecord> onOutput,
        string? startupWorkingDirectory = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var startRequestSequence = Interlocked.Increment(ref _sessionStartRequestSequence);
        var suppressProfilesForThisStart = Interlocked.CompareExchange(
            ref _suppressProfilesForStartRequestSequence, 0, startRequestSequence) == startRequestSequence;
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var startupCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_syncRoot) _sessionStartupCancellation = startupCancellation;
        var startupToken = startupCancellation.Token;
        try
        {
        await ShutdownCoreAsync(startupToken).ConfigureAwait(false);

        var root = await Task.Run(ResolvePsesRoot, startupToken).ConfigureAwait(false);
        ValidateEditorBridgeRuntime(root);
        var startScript = Path.Combine(root, "PowerShellEditorServices", "Start-EditorServices.ps1");
        if (!File.Exists(startScript))
            throw new FileNotFoundException("PSES Start-EditorServices.ps1 was not found.", startScript);

        var sessionRoot = Path.Combine(
            _externalProcessDataRootResolver(),
            "PS7ScriptDesk", "PSES", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sessionRoot);
        var sessionDetailsPath = Path.Combine(sessionRoot, "session.json");
        var logDirectory = Path.Combine(sessionRoot, "Logs");
        Directory.CreateDirectory(logDirectory);
        var hostVersion = ResolvePsesHostVersion();
        var workingDirectory = Path.GetFullPath(startupWorkingDirectory ?? Environment.CurrentDirectory);
        var arguments = BuildArguments(root, startScript, sessionDetailsPath, logDirectory, hostVersion);
        var startedAtUtc = DateTimeOffset.UtcNow;
        var launchId = Guid.NewGuid();
        var requestedGeneration = _generation + 1;
        // Consume the one-shot request for this exact start attempt even when
        // persistent profile loading is disabled. Binding it to the request
        // sequence prevents a failed/cancelled replacement from suppressing a
        // later unrelated generation.
        var loadProfiles = Volatile.Read(ref _loadProfilesAtStartup) != 0 && !suppressProfilesForThisStart;
        if (DeveloperDiagnostics.IsEnabled)
            DeveloperDiagnostics.LogCriticalForensic("PSESPolicy", "PsesLaunchRequested",
                "PSES process launch contract captured before CreateProcess.", new Dictionary<string, object?>
                {
                    ["launchId"] = launchId,
                    ["requestedGeneration"] = requestedGeneration,
                    ["timestampUtc"] = startedAtUtc,
                    ["runtimeExecutable"] = DeveloperDiagnostics.SanitizePath(runtime.LaunchExecutablePath),
                    ["argumentNames"] = PsesExecutionPolicyDiagnostics.DescribeArguments(arguments),
                    ["expectedExecutionPolicy"] = "Native policy resolution",
                    ["parentProcessPolicyOverridePresent"] = Environment.GetEnvironmentVariable("PSExecutionPolicyPreference") is not null,
                    ["packaged"] = PsesPackageRuntimeStager.TryGetCurrentPackageFullName() is not null,
                    ["runtimeSource"] = PsesExecutionPolicyDiagnostics.ClassifyRuntimeSource(root),
                    ["workingDirectory"] = DeveloperDiagnostics.SanitizePath(workingDirectory)
                });
        var stdoutCapture = new BoundedStartupCapture(StartupOutputCaptureLimit);
        var stderrCapture = new BoundedStartupCapture(StartupOutputCaptureLimit);
        DeveloperDiagnostics.LogInfo("PSES", "Preparing PSES-owned interactive session launch.", new Dictionary<string, object?>
        {
            ["executable"] = DeveloperDiagnostics.SanitizePath(runtime.LaunchExecutablePath),
            ["arguments"] = arguments.Select(DeveloperDiagnostics.SanitizePreview).ToArray(),
            ["resolvedPsesRoot"] = DeveloperDiagnostics.SanitizePath(root),
            ["resolvedStartScript"] = DeveloperDiagnostics.SanitizePath(startScript),
            ["workingDirectory"] = DeveloperDiagnostics.SanitizePath(workingDirectory),
            ["sessionDetailsPath"] = DeveloperDiagnostics.SanitizePath(sessionDetailsPath),
            ["logDirectory"] = DeveloperDiagnostics.SanitizePath(logDirectory),
            ["hostVersion"] = hostVersion,
            ["startedAtUtc"] = startedAtUtc
        });

        Dictionary<string, string>? bridgeEnvironment = null;
        string? bridgePipeName = null;
        if (_editorBridgeFeatureGate.IsEnabled)
        {
            bridgePipeName = "PS7SD_Editor_" + Guid.NewGuid().ToString("N");
            _editorBridgeGeneration = Guid.NewGuid().ToString("N");
            _editorBridgeSecret = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            bridgeEnvironment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["PS7SD_EDITOR_BRIDGE_PIPE"] = bridgePipeName,
                ["PS7SD_EDITOR_BRIDGE_GENERATION"] = _editorBridgeGeneration,
                ["PS7SD_EDITOR_BRIDGE_AUTH"] = _editorBridgeSecret,
                ["PS7SD_EDITOR_BRIDGE_CLIENT_PID"] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture)
            };
        }
        bridgeEnvironment ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bridgeEnvironment["PS7SD_PSES_NATIVE_PROCESS_POLICY"] = Environment.GetEnvironmentVariable("PSExecutionPolicyPreference") ?? "Undefined";
        var conPty = ConPtyProcess.Start(runtime.LaunchExecutablePath, arguments, workingDirectory,
            environmentOverrides: bridgeEnvironment);
        var process = conPty.Identity.Process;
        lock (_syncRoot)
        {
            _conPty = conPty;
            _onOutput = onOutput;
            _activeRuntime = runtime;
            _workingDirectory = workingDirectory;
            _sessionDetailsPath = sessionDetailsPath;
            _generation++;
            _visibleOutputPublishingFailedGeneration = null;
            _pendingInteractiveCommand = null;
            _commandInProgress = false;
            _shutdownRequested = false;
            _sessionFaulted = false;
            _activeSessionLoadsProfiles = loadProfiles;
            _providerPromptSignalAvailable = true;
            _debuggerOwnership = _runtimeSessionIdentity != Guid.Empty && _runtimeGeneration is > 0
                ? new(_runtimeSessionIdentity, _runtimeGeneration, _generation, process.Id, null,
                    DebuggerLifecycleObservation.None, true)
                : new(_runtimeSessionIdentity, _runtimeGeneration, _generation, process.Id, null,
                    DebuggerLifecycleObservation.Unknown, false);
            _promptReadyObservation = 0;
            _promptRecoveryGeneration = _generation;
            _promptRecoveryWaiter = null;
            _promptRecognitionBuffer = string.Empty;
            _promptAnsiCarry = string.Empty;
            _cursorVisibilitySequenceTail = string.Empty;
            _interactiveReadinessUnverified = false;
            _cursorVisible = false;
            _pendingInputOutputProbe = null;
        }

        var generation = _generation;
        TerminalOutputCorrelationTrace.ResetForSession(generation);
        if (DeveloperDiagnostics.IsEnabled)
            DeveloperDiagnostics.LogCriticalForensic("PSESPolicy", "PsesProcessCreated",
                "ConPTY created the requested PSES process.", new Dictionary<string, object?>
                {
                    ["launchId"] = launchId, ["requestedGeneration"] = requestedGeneration,
                    ["sessionGeneration"] = generation, ["processId"] = process.Id,
                    ["expectedExecutionPolicy"] = "Native policy resolution"
                });
        StartRawConPtyCapture(generation, process.Id);
        EventHandler processExitedHandler = (_, _) => OnProcessExited(conPty, generation);
        process.EnableRaisingEvents = true;
        process.Exited += processExitedHandler;
        lock (_syncRoot) _processExitedHandler = processExitedHandler;
        ResizeForensicsTrace.SetAuthoritativeProcessId(process.Id);
        var stdoutTask = ReadStreamAsync(conPty, conPty.Output, ExecutionOutputStreamKind.StandardOutput, generation, stdoutCapture);
        _outputTask = stdoutTask;
        PsesLanguageServiceClient? languageServiceClient = null;
        Action? languageServicePromptReadyHandler = null;
        try
        {
            await LoadSessionDetailsAsync(sessionDetailsPath, process, startupToken).ConfigureAwait(false);
            var languageServicePipeName = _languageServicePipeName;
            if (string.IsNullOrWhiteSpace(languageServicePipeName))
                throw new InvalidOperationException("PSES did not publish a language-service pipe for the console session.");

            languageServiceClient = new PsesLanguageServiceClient();
            languageServiceClient.SetVerifiedPsesRuntimeContract(root);
            languageServiceClient.SetEditorOpenHandler(async (requestGeneration, path, preview) =>
            {
                if (requestGeneration != generation || requestGeneration != SessionGeneration) return false;
                var handlers = EditorOpenRequested;
                if (handlers is null) return false;
                foreach (Func<int, string, bool, Task<bool>> handler in handlers.GetInvocationList())
                    if (await handler(requestGeneration, path, preview).ConfigureAwait(false)) return true;
                return false;
            });
            languageServicePromptReadyHandler = () => ObserveProviderPromptReady(generation);
            languageServiceClient.ConsolePromptReadyObserved += languageServicePromptReadyHandler;
            var languageServiceFaultHandler = new Action<Exception>(exception =>
            {
                if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                    ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("PsesSessionFaulted",
                        TerminalGeneration: generation, ProcessId: process.Id, EventSource: "PSES/LSP",
                        EventType: "SessionFault", EventOutcome: "Faulted", CorrelationConfidence: "GlobalObservation",
                        Reason: exception.GetType().Name));
                OnLanguageServiceFaulted(languageServiceClient!, generation, exception);
            });
            languageServiceClient.SessionFaulted += languageServiceFaultHandler;
            if (loadProfiles) ProfileStartupStatusChanged?.Invoke(generation, "Loading PowerShell profiles…");
            await languageServiceClient.InitializeAsync(languageServicePipeName, process.Id, generation,
                (data, token) => SendSyntheticTerminalInputAsync(generation, data, token), startupToken, loadProfiles, workingDirectory).ConfigureAwait(false);
            if (_editorBridgeFeatureGate.IsEnabled)
            {
                if (string.IsNullOrWhiteSpace(bridgePipeName) || string.IsNullOrWhiteSpace(_editorBridgeGeneration) || string.IsNullOrWhiteSpace(_editorBridgeSecret))
                    throw new InvalidOperationException("The requested PSES editor bridge was not configured for this session.");
                _editorBridgeClient = await PsesEditorExecutionBridgeClient.ConnectAsync(bridgePipeName, _editorBridgeSecret,
                    process.Id, _editorBridgeGeneration, startupToken).ConfigureAwait(false);
            }
            lock (_syncRoot)
            {
                if (_runtimeSessionIdentity != Guid.Empty && _runtimeGeneration is { } runtimeGeneration)
                    languageServiceClient.SetRuntimeSessionIdentity(_runtimeSessionIdentity, runtimeGeneration);
                _languageServiceClient = languageServiceClient;
                _languageServiceFaultHandler = languageServiceFaultHandler;
                _languageServicePromptReadyHandler = languageServicePromptReadyHandler;
            }
            DeveloperDiagnostics.LogInfo("PSES", "PSES language-service LSP handshake completed; console REPL activation requested.", new Dictionary<string, object?>
            {
                ["processId"] = process.Id,
                ["generation"] = generation,
                ["languageServicePipeName"] = _languageServicePipeName,
                ["consoleReplActivation"] = true
            });
            if (DeveloperDiagnostics.IsEnabled)
                DeveloperDiagnostics.LogCriticalForensic("PSESPolicy", "PsesStartupPolicyObservation",
                    "PSES identity verified; effective policy requires an owner console observation.",
                    new Dictionary<string, object?>
                    {
                        ["launchId"] = launchId, ["sessionGeneration"] = generation,
                        ["processId"] = process.Id, ["expectedExecutionPolicy"] = "Native policy resolution",
                        ["effectivePolicyObserved"] = false,
                        ["scopeListObserved"] = false,
                        ["processPolicyEnvironmentObserved"] = false,
                        ["reason"] = "Existing PSES evaluation is foreground and can interfere with prompt, Read-Host, or debugging."
                    });
        }
        catch (Exception ex)
        {
            var startupOutcome = startupToken.IsCancellationRequested
                ? "was cancelled"
                : "failed";
            ProfileStartupStatusChanged?.Invoke(generation, loadProfiles
                ? $"PowerShell profile startup {startupOutcome}."
                : $"PowerShell console startup {startupOutcome}; profile loading was disabled.");
            PreservePipeForensicsArtifacts(sessionDetailsPath, logDirectory);
            if (languageServiceClient is not null)
            {
                if (languageServicePromptReadyHandler is not null)
                    languageServiceClient.ConsolePromptReadyObserved -= languageServicePromptReadyHandler;
                lock (_syncRoot)
                {
                    if (_languageServiceFaultHandler is not null)
                        languageServiceClient.SessionFaulted -= _languageServiceFaultHandler;
                    _languageServiceFaultHandler = null;
                }
                try { await languageServiceClient.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            process.Exited -= processExitedHandler;
            lock (_syncRoot)
            {
                if (ReferenceEquals(_processExitedHandler, processExitedHandler)) _processExitedHandler = null;
            }
            await DrainStartupStreamsAsync(stdoutTask).ConfigureAwait(false);
            try { await conPty.DisposeAsync().ConfigureAwait(false); } catch { }
            lock (_syncRoot)
            {
                if (ReferenceEquals(_conPty, conPty))
                {
                    _conPty = null;
                    _outputTask = null;
                    _languageServiceClient = null;
                    if (_editorBridgeClient is not null) _ = _editorBridgeClient.DisposeAsync();
                    _editorBridgeClient = null;
                    _editorBridgeGeneration = null;
                    _editorBridgeSecret = null;
                    _languageServiceFaultHandler = null;
                    _languageServicePromptReadyHandler = null;
                    _providerPromptSignalAvailable = false;
                    _activeRuntime = null;
                    _workingDirectory = null;
                    _sessionDetailsPath = null;
                    _languageServicePipeName = null;
                    _debugServicePipeName = null;
                    StopRawConPtyCapture();
                    _sessionFaulted = false;
                }
            }
            LogStartupFailure(process, startedAtUtc, sessionDetailsPath, logDirectory, arguments, stdoutCapture, stderrCapture, ex);
            throw;
        }
        var psesLogPath = ResolvePsesLogPath(logDirectory);
        DeveloperDiagnostics.LogInfo("PSES", "PSES session details published.", new Dictionary<string, object?>
        {
            ["processId"] = process.Id,
            ["sessionDetailsPath"] = DeveloperDiagnostics.SanitizePath(sessionDetailsPath),
            ["logDirectory"] = DeveloperDiagnostics.SanitizePath(logDirectory),
            ["psesLogPath"] = DeveloperDiagnostics.SanitizePath(psesLogPath),
            ["sessionDetailsAppeared"] = true,
            ["stdoutPreview"] = stdoutCapture.GetPreview(),
            ["stderrPreview"] = stderrCapture.GetPreview()
        });
        DeveloperDiagnostics.LogInfo("PSES", "PSES-owned interactive session became available.", new Dictionary<string, object?>
        {
            ["processId"] = process.Id,
            ["generation"] = generation,
            ["sessionDetailsPath"] = sessionDetailsPath,
            ["languageServicePipeName"] = _languageServicePipeName,
            ["debugServicePipeName"] = _debugServicePipeName,
            ["consoleRepl"] = true,
            ["transport"] = "ConPTY + PSES host console REPL + named LSP/DAP session details"
        });
        if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
        {
            Guid runtimeSessionIdentity; long? runtimeGeneration;
            lock (_syncRoot) { runtimeSessionIdentity = _runtimeSessionIdentity; runtimeGeneration = _runtimeGeneration; }
            ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("TerminalGenerationCreated",
                RuntimeSessionId: runtimeSessionIdentity == Guid.Empty ? null : runtimeSessionIdentity,
                RuntimeGeneration: runtimeGeneration, TerminalGeneration: generation, ProcessId: process.Id,
                ProcessStartUtcTicks: ProcessStartTimeUtc?.UtcTicks, EventSource: "ConPTY/PSES",
                EventType: "TerminalGenerationCreated", CorrelationConfidence: "GenerationBound"));
        }
        PublishExecutionTarget(PsesExecutionTargetInfo.Local, generation);
        TerminalSessionStarted?.Invoke(generation);
        // The ConPTY reader starts before the LSP handshake. The first prompt can
        // therefore be observed before the session-start lifecycle event reaches
        // the ViewModel. Replay the sticky observation after PSES is fully ready
        // so WPF command enablement cannot remain in Starting indefinitely.
        long promptObservation;
        lock (_syncRoot) promptObservation = _promptReadyObservation;
        if (promptObservation > 0)
        {
            TerminalStartupTrace.Write("PSES_PROMPT_READY_REPLAY", $"generation={generation}; promptObservation={promptObservation}; processId={process.Id}");
            DeveloperDiagnostics.LogInfo("PSES", "Replayed prompt readiness after PSES/LSP startup because the ConPTY reader may have observed the prompt earlier.", new Dictionary<string, object?>
            {
                ["generation"] = generation,
                ["promptObservation"] = promptObservation,
                ["processId"] = process.Id,
                ["replayedAfterSessionStarted"] = true
            });
            NotifyPromptReadyObserved(generation, _workingDirectory ?? string.Empty);
        }
        }
        finally
        {
            lock (_syncRoot)
                if (ReferenceEquals(_sessionStartupCancellation, startupCancellation)) _sessionStartupCancellation = null;
            startupCancellation.Dispose();
            _lifecycleGate.Release();
        }
    }

    public Task WriteRawInputAsync(string data, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ConPtyProcess owner;
        int generation;
        lock (_syncRoot)
        {
            owner = _conPty ?? throw new InvalidOperationException("The PSES console-repl input is not writable.");
            var profileStartupInputAvailable = IsProfileStartupInputAvailableLocked();
            if ((!IsInputWritable && !profileStartupInputAvailable) || owner.HasExited || _sessionFaulted || _shutdownRequested)
                throw new InvalidOperationException("The PSES console-repl input is not writable.");
            generation = _generation;
        }
        return WriteInputCoreAsync(data, cancellationToken, owner, generation);
    }

    private Task SendSyntheticTerminalInputAsync(int generation, string data, CancellationToken cancellationToken)
    {
        ConPtyProcess? owner;
        bool shutdownKeyPress;
        lock (_syncRoot)
        {
            owner = _conPty;
            shutdownKeyPress = _shutdownRequested && data == "p" && owner is { HasExited: false };
            if (_sessionFaulted || generation != _generation || owner is not { HasExited: false } ||
                (_shutdownRequested && !shutdownKeyPress))
            {
                DeveloperDiagnostics.LogWarning("PSES", "Rejected stale or unavailable synthetic terminal input.", new Dictionary<string, object?>
                {
                    ["inputGeneration"] = generation,
                    ["activeGeneration"] = _generation,
                    ["shutdownRequested"] = _shutdownRequested,
                    ["sessionFaulted"] = _sessionFaulted
                });
                return Task.CompletedTask;
            }
        }
        if (shutdownKeyPress)
        {
            DeveloperDiagnostics.LogInfo("PSES", "Admitting the generation-bound synthetic keypress required to release PSES ReadKey during graceful shutdown.", new Dictionary<string, object?>
            {
                ["sessionGeneration"] = generation,
                ["processId"] = owner!.ProcessId,
                ["syntheticInput"] = "p"
            });
        }
        DeveloperDiagnostics.LogInfo("PSES", "Serializing VS Code-compatible synthetic terminal input.", new Dictionary<string, object?>
        {
            ["syntheticInput"] = "p",
            ["inputLength"] = data.Length,
            ["sessionGeneration"] = generation,
            ["processId"] = owner!.ProcessId
        });
        return WriteInputCoreAsync(data, cancellationToken, owner, generation, shutdownKeyPress: shutdownKeyPress);
    }

    public Task<LiveConsoleCommandResult> ExecuteConsoleCommandAsync(string commandText, Action<ExecutionOutputRecord> onOutput, CancellationToken cancellationToken = default) =>
        ExecuteConsoleCommandAsync(commandText, onOutput, Guid.NewGuid(), cancellationToken);

    public Task<LiveConsoleCommandResult> ExecuteConsoleCommandAsync(string commandText, Action<ExecutionOutputRecord> onOutput, Guid requestId, CancellationToken cancellationToken = default)
    {
        // Direct terminal commands are intentionally interactive ConPTY input.
        // Only editor-owned Run File/Run Selection requests use structured LSP
        // evaluation; routing console commands through that path would change
        // PSReadLine, Read-Host, and terminal-input semantics.
        DeveloperDiagnostics.LogInfo("PSES", "Direct console command routed through interactive ConPTY input.", new Dictionary<string, object?>
        {
            ["commandLength"] = commandText.Length,
            ["sessionGeneration"] = SessionGeneration,
            ["processId"] = ProcessId,
            ["structuredEvaluation"] = false,
            ["contentOmitted"] = true
        });
        return ExecuteTextAsync(commandText, onOutput, requestId, cancellationToken);
    }

    public Task<LiveConsoleCommandResult> ExecuteScriptAsync(string documentDisplayName, string scriptContent, Action<ExecutionOutputRecord> onOutput, bool executeInCurrentScope = false, CancellationToken cancellationToken = default)
        => ExecuteScriptForRequestAsync(Guid.NewGuid(), documentDisplayName, scriptContent, onOutput, executeInCurrentScope, cancellationToken);

    private async Task<LiveConsoleCommandResult> ExecuteScriptForRequestAsync(Guid requestId, string documentDisplayName, string scriptContent, Action<ExecutionOutputRecord> onOutput, bool executeInCurrentScope, CancellationToken cancellationToken)
    {
        if (requestId == Guid.Empty) throw new ArgumentException("A nonempty execution request ID is required.", nameof(requestId));
        ArgumentException.ThrowIfNullOrWhiteSpace(documentDisplayName);
        ArgumentNullException.ThrowIfNull(scriptContent);
        ArgumentNullException.ThrowIfNull(onOutput);
        if (!IsSessionRunning || _languageServiceClient is null)
            throw new InvalidOperationException("The authoritative PSES session is not ready for editor execution.");

        var generation = SessionGeneration;
        var startedAt = DateTime.Now;
        var mode = executeInCurrentScope ? EditorExecutionMode.RunSelection : EditorExecutionMode.ScriptCall;
        var result = await ExecuteStructuredScriptAsync(
            requestId,
            generation,
            documentDisplayName,
            scriptContent,
            executeInCurrentScope,
            onOutput,
            cancellationToken,
            mode: mode).ConfigureAwait(false);

        var outcome = result.Status switch
        {
            EditorExecutionStatus.Completed => LiveConsoleCommandOutcome.Completed,
            EditorExecutionStatus.Cancelled => LiveConsoleCommandOutcome.Interrupted,
            EditorExecutionStatus.Failed => LiveConsoleCommandOutcome.ExecutionFailed,
            EditorExecutionStatus.Rejected => LiveConsoleCommandOutcome.WriteFailed,
            _ => LiveConsoleCommandOutcome.RecoveryUnverified
        };
        if (result.CompletionObserved || result.Status is EditorExecutionStatus.Rejected or EditorExecutionStatus.Cancelled)
        {
            ScriptExecutionCompleted?.Invoke();
            CommandExecutionCompleted?.Invoke(generation);
        }

        return new LiveConsoleCommandResult(
            documentDisplayName,
            result.Status == EditorExecutionStatus.Cancelled,
            result.CurrentWorkingDirectory,
            startedAt,
            DateTime.Now,
            requestId,
            generation,
            ProcessId,
            outcome);
    }
    public async Task<AuthoritativeStructuredExecutionResult> ExecuteStructuredScriptAsync(
        Guid requestId,
        int sessionGeneration,
        string documentDisplayName,
        string scriptContent,
        bool executeInCurrentScope,
        Action<ExecutionOutputRecord> onOutput,
        CancellationToken cancellationToken = default,
        EditorExecutionSourceInfo? sourceInfo = null,
        EditorExecutionMode mode = EditorExecutionMode.ScriptCall,
        bool directRunSelectionApproved = false,
        string? savedScriptPath = null,
        bool directReadHostSelectionApproved = false,
        EditorExecutionTarget? expectedTarget = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentDisplayName);
        ArgumentNullException.ThrowIfNull(scriptContent);
        ArgumentNullException.ThrowIfNull(onOutput);

        var correlation = ExecutionCorrelationTelemetry.Shared;
        if (correlation.IsEnabled)
            correlation.Record(new ExecutionCorrelationEvent("ServiceAdmissionRequested", RequestId: requestId,
                RequestCorrelation: "authoritative", TerminalGeneration: sessionGeneration,
                ProcessId: ProcessId, ProcessStartUtcTicks: ProcessStartTimeUtc?.UtcTicks));

        if (!IsSessionRunning || sessionGeneration != SessionGeneration)
        {
            if (correlation.IsEnabled)
                correlation.Record(new ExecutionCorrelationEvent("ServiceAdmissionDenied", RequestId: requestId,
                    TerminalGeneration: sessionGeneration, ProcessId: ProcessId, Reason: "session-unavailable-or-stale"));
            return new AuthoritativeStructuredExecutionResult(
                EditorExecutionStatus.Rejected,
                CurrentWorkingDirectory,
                "The authoritative PSES session is unavailable or belongs to a different generation.",
                CompletionObserved: false);
        }

        if (mode == EditorExecutionMode.RunSelection && executeInCurrentScope)
        {
            if (!_editorBridgeFeatureGate.IsEnabled || _editorBridgeClient is null)
                return new(EditorExecutionStatus.Rejected, CurrentWorkingDirectory,
                    "Run Selection requires the authenticated PSES execution bridge; no fallback launcher is permitted.", false);
            return await ExecuteBridgeRunSelectionAsync(requestId, sessionGeneration, scriptContent, onOutput, cancellationToken, expectedTarget)
                .ConfigureAwait(false);
        }

        if (mode == EditorExecutionMode.ScriptCall && !executeInCurrentScope)
        {
            if (!_editorBridgeFeatureGate.IsEnabled || _editorBridgeClient is null)
                return new(EditorExecutionStatus.Rejected, CurrentWorkingDirectory,
                    "Run File requires the authenticated PSES execution bridge; no fallback launcher is permitted.", false);
            return await ExecuteBridgeRunFileAsync(requestId, sessionGeneration, documentDisplayName,
                scriptContent, savedScriptPath, onOutput, cancellationToken, expectedTarget).ConfigureAwait(false);
        }

        var startedAt = DateTimeOffset.UtcNow;
        PsesStructuredEvaluationResult? protocolResult = null;
        var scriptOutcomeVerified = false;
        var foregroundRequested = false;
        var foregroundCompletionVerified = false;
        var foregroundHandoffStarted = false;
        var foregroundTerminationVerified = false;
        var foregroundEvaluationSubmitted = false;
        var stagedLauncherMayExist = false;
        var stagingOperationSettled = false;
        var phase = new StructuredExecutionPhaseTracker();
        var executionGateAcquired = false;
        string? snapshotPath = null;
        var snapshotCreated = false;
        FileStream? savedScriptReadLock = null;
        StructuredEchoFilter? requestEchoFilter = null;
        StructuredExecutionState? requestState = null;
        var statusMarkerId = requestId.ToString("N", CultureInfo.InvariantCulture);
        var statusVariable = "__ps7sd_status_" + statusMarkerId;
        var stagedScriptVariable = "__ps7sd_editor_" + statusMarkerId;
        var statusPath = Path.Combine(PsesPackageRuntimeStager.ResolveExternalProcessTempRoot(), "PS7ScriptDesk-" + statusMarkerId + ".status");
        var quotedStatusPath = QuotePowerShellSingleQuotedString(statusPath);

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(statusPath)!);
            try
            {
                await _structuredExecutionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                executionGateAcquired = true;
                phase.AdvanceTo(StructuredExecutionPhase.DapStaging);
                if (correlation.IsEnabled)
                    correlation.Record(new ExecutionCorrelationEvent("ServiceGateAcquired", RequestId: requestId,
                        TerminalGeneration: sessionGeneration, ProcessId: ProcessId));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                DeveloperDiagnostics.LogInfo("PSES", "Structured execution canceled before admission; no remote operation was active.", new Dictionary<string, object?>
                {
                    ["requestId"] = requestId,
                    ["sessionGeneration"] = sessionGeneration,
                    ["processId"] = ProcessId,
                    ["cancellationBeforeAdmission"] = true
                });
                return new AuthoritativeStructuredExecutionResult(EditorExecutionStatus.Cancelled, CurrentWorkingDirectory,
                    "Execution canceled before admission to the authoritative session.", false);
            }
            lock (_syncRoot)
            {
                if (_shutdownRequested || _sessionFaulted)
                    return new AuthoritativeStructuredExecutionResult(EditorExecutionStatus.Rejected, CurrentWorkingDirectory, "The authoritative PSES session is stopping or faulted.", false);
                if (sessionGeneration != _generation || _languageServiceClient is null)
                    return new AuthoritativeStructuredExecutionResult(EditorExecutionStatus.Rejected, CurrentWorkingDirectory, "The authoritative PSES session generation changed before execution admission.", false);
                _activeStructuredRequestId = requestId;
            }
            cancellationToken.ThrowIfCancellationRequested();
            var savedFilePath = mode == EditorExecutionMode.ScriptCall && !executeInCurrentScope
                ? TryOpenMatchingSavedScript(savedScriptPath, scriptContent, out savedScriptReadLock)
                : null;
            if (savedFilePath is not null)
            {
                snapshotPath = savedFilePath;
                DeveloperDiagnostics.LogInfo("PSES", "Clean saved Run File selected its verified source path for execution.", new Dictionary<string, object?>
                {
                    ["requestId"] = requestId,
                    ["sessionGeneration"] = sessionGeneration,
                    ["sourcePath"] = DeveloperDiagnostics.SanitizePath(savedFilePath),
                    ["sourceLength"] = scriptContent.Length,
                    ["sourceMatchesRequest"] = true,
                    ["writeLockHeld"] = true,
                    ["contentOmitted"] = true
                });
            }
            else
            {
                // The user text is an intact file-level PowerShell execution unit. In
                // particular, #Requires and advanced-script headers stay at the top.
                var snapshotDirectory = Path.Combine(PsesPackageRuntimeStager.ResolveExternalProcessTempRoot(), "PS7ScriptDesk", "EditorExecution");
                Directory.CreateDirectory(snapshotDirectory);
                snapshotPath = Path.Combine(snapshotDirectory, "editor-" + statusMarkerId + ".ps1");
                await using (var snapshotStream = new FileStream(snapshotPath, FileMode.CreateNew, FileAccess.Write,
                    FileShare.Read, 4096, FileOptions.Asynchronous))
                {
                    snapshotCreated = true;
                    await using var writer = new StreamWriter(snapshotStream, new UTF8Encoding(false));
                    await writer.WriteAsync(scriptContent.AsMemory(), cancellationToken).ConfigureAwait(false);
                }
                DeveloperDiagnostics.LogInfo("PSES", "Request-owned editor snapshot created for foreground execution.", new Dictionary<string, object?>
                {
                    ["requestId"] = requestId,
                    ["sessionGeneration"] = sessionGeneration,
                    ["snapshotPath"] = DeveloperDiagnostics.SanitizePath(snapshotPath),
                    ["scriptLength"] = scriptContent.Length,
                    ["executeInCurrentScope"] = executeInCurrentScope,
                    ["savedPathCandidateProvided"] = !string.IsNullOrWhiteSpace(savedScriptPath),
                    ["contentOmitted"] = true
                });
            }
            var quotedSnapshotPath = QuotePowerShellSingleQuotedString(snapshotPath);
            DeveloperDiagnostics.LogInfo("PSES", "Editor operation admitted for private DAP staging and foreground execution.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["sessionGeneration"] = sessionGeneration,
                ["scriptLength"] = scriptContent.Length,
                ["contentOmitted"] = true
            });
            DeveloperDiagnostics.LogInfo("PSES", "STRUCTURED_DAP_STAGE_REQUEST_CREATED.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["backendId"] = "authoritative-pses-session",
                ["processId"] = ProcessId,
                ["sessionGeneration"] = sessionGeneration,
                ["scriptLength"] = scriptContent.Length,
                ["executeInCurrentScope"] = executeInCurrentScope,
                ["contentOmitted"] = true
            });
            DeveloperDiagnostics.LogInfo("PSES", "Request-scoped editor history exclusion was included in the private DAP stage before foreground submission.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["sessionGeneration"] = sessionGeneration,
                ["historyOwner"] = "PSReadLine",
                ["historyHandlerChained"] = true,
                ["matchScope"] = "exact-generated-editor-invocation",
                ["contentOmitted"] = true
            });
            // The coordinator-approved Read-Host subset uses the PSES DAP staging
            // plus foreground LSP path. That path owns interactive input and avoids
            // the snapshot/status wrapper emitted by the experimental direct bridge.
            // Keep the bridge available for its other explicitly enabled callers.
            var useExperimentalDirectRunSelection = !directReadHostSelectionApproved &&
                _experimentalRunSelectionBridge.ShouldUseDirectBridge(mode, executeInCurrentScope, directRunSelectionApproved);
            var useExperimentalDirectRunFile = !useExperimentalDirectRunSelection &&
                mode != EditorExecutionMode.RunSelection &&
                _experimentalRunFileBridge.ShouldUseDirectBridge(executeInCurrentScope);
            var useExperimentalDirectBridge = useExperimentalDirectRunFile || useExperimentalDirectRunSelection;
            string? stagedExpression = null;
            if (!useExperimentalDirectBridge)
            {
                // DAP REPL evaluation runs inside PSES's PSReadLine idle handler.
                // It only stages this launcher; foreground LSP execution owns user IO.
                var innerInvocation = (executeInCurrentScope ? ". " : "& ") + quotedSnapshotPath;
                stagedExpression = PsesInteractiveHistoryExclusion.BuildRegistrationScript() +
                    "$global:" + stagedScriptVariable + " = {\n" +
                    $"${statusVariable} = $true\ntry {{\n" +
                    $"if (-not [System.IO.File]::Exists({quotedSnapshotPath})) {{ throw 'The staged editor snapshot is missing.' }}\n" +
                    innerInvocation + "\n" +
                    $"${statusVariable} = $?\n}} catch {{\n${statusVariable} = $false\nthrow\n}} finally {{\n" +
                    "try {\n" +
                    $"if (${statusVariable}) {{ [System.IO.File]::WriteAllText({quotedStatusPath}, 'OK') }} else {{ [System.IO.File]::WriteAllText({quotedStatusPath}, 'ERROR') }}\n" +
                    "} finally {\n" +
                    $"Remove-Variable -Name '{statusVariable}' -ErrorAction SilentlyContinue\n" +
                    $"Remove-Variable -Name '{stagedScriptVariable}' -Scope Global -ErrorAction SilentlyContinue\n" +
                    "}\n}\n}";
                if (sourceInfo is not null && RunSelectionEvidenceCapture.IsEnabled)
                {
                    RunSelectionEvidenceCapture.TryQueue(
                        requestId, sessionGeneration, documentDisplayName, scriptContent,
                        scriptContent, snapshotPath, sourceInfo, stagedExpression);
                }
            }
            if (useExperimentalDirectBridge)
            {
                protocolResult = new PsesStructuredEvaluationResult(EditorExecutionStatus.Completed,
                    ResponseReceived: true, ExecutionBusyObserved: false, ProtocolError: null, ErrorMessage: null);
                DeveloperDiagnostics.LogInfo("PSES", "Direct editor bridge selected at request admission.", new Dictionary<string, object?>
                {
                    ["requestId"] = requestId, ["sessionGeneration"] = sessionGeneration,
                    ["processId"] = ProcessId, ["bridge"] = useExperimentalDirectRunSelection ? "direct-lsp-run-selection" : "direct-lsp-run-file",
                    ["snapshotLength"] = scriptContent.Length,
                    ["documentId"] = sourceInfo?.DocumentId,
                    ["documentRevision"] = sourceInfo?.DocumentRevision,
                    ["selectionStart"] = sourceInfo?.SelectionStart,
                    ["selectionLength"] = sourceInfo?.SelectionLength,
                    ["executeInCurrentScope"] = executeInCurrentScope,
                    ["directRunSelectionApproved"] = directRunSelectionApproved,
                    ["contentOmitted"] = true
                });
            }
            else
            {
                var debugPipe = _debugServicePipeName ?? throw new InvalidOperationException("The PSES debug-service endpoint is unavailable for private editor execution.");
                protocolResult = await PsesDapEvaluationClient.EvaluateAsync(debugPipe, requestId, sessionGeneration, stagedExpression!, cancellationToken,
                () => stagedLauncherMayExist = true,
                evaluated =>
                {
                    stagingOperationSettled = true;
                    phase.AdvanceTo(StructuredExecutionPhase.DapStageSettled);
                    if (evaluated) phase.AdvanceTo(StructuredExecutionPhase.DapStaged);
                }).ConfigureAwait(false);
            }
            if (!useExperimentalDirectBridge && correlation.IsEnabled)
                correlation.Record(new ExecutionCorrelationEvent("DapStageResponse", RequestId: requestId,
                    TerminalGeneration: sessionGeneration, ProcessId: ProcessId,
                    Outcome: protocolResult.Status.ToString(), Reason: protocolResult.ResponseReceived ? null : "no-response"));
            if (!useExperimentalDirectBridge)
                DeveloperDiagnostics.LogInfo("PSES", "Private DAP script staging returned before foreground host execution.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["sessionGeneration"] = sessionGeneration,
                ["stageStatus"] = protocolResult.Status.ToString(),
                ["stageResponseReceived"] = protocolResult.ResponseReceived,
                    ["stagedExpressionLength"] = stagedExpression!.Length,
                ["contentOmitted"] = true
            });
            // A canceled stage may return its terminal response after the user
            // cancellation. Record that settled outcome, then route through cleanup
            // before foreground admission.
            cancellationToken.ThrowIfCancellationRequested();
            var status = protocolResult.Status;
            var errorMessage = protocolResult.ErrorMessage ?? protocolResult.ProtocolError;
            if (protocolResult.ResponseReceived)
            {
                lock (_syncRoot)
                {
                    if (_shutdownRequested || _sessionFaulted || sessionGeneration != _generation)
                    {
                        status = EditorExecutionStatus.Unknown;
                        errorMessage = "The authoritative PSES session changed before script outcome verification; the script outcome is unknown.";
                    }
                }
                // DAP staging must be acknowledged before requesting foreground
                // evaluation. The private status file is produced by executing
                // the staged script and cannot be an admission prerequisite.
                if (status == EditorExecutionStatus.Completed && protocolResult.ResponseReceived)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var invocation = useExperimentalDirectBridge
                        ? BuildExperimentalDirectInvocation(quotedSnapshotPath, quotedStatusPath, statusVariable, executeInCurrentScope)
                        : (executeInCurrentScope ? ". " : "& ") + "$global:" + stagedScriptVariable;
                    DeveloperDiagnostics.LogInfo("PSES", "Foreground PSES editor invocation requested after DAP staging.", new Dictionary<string, object?>
                    {
                        ["requestId"] = requestId,
                        ["sessionGeneration"] = sessionGeneration,
                        ["executeInCurrentScope"] = executeInCurrentScope,
                        ["invocationLength"] = invocation.Length,
                        ["contentOmitted"] = true
                    });
                    foregroundRequested = true;
                    if (correlation.IsEnabled)
                        correlation.Record(new ExecutionCorrelationEvent("ForegroundCommandSubmitted", RequestId: requestId,
                            TerminalGeneration: sessionGeneration, ProcessId: ProcessId));
                    var invocationEchoForms = BuildInvocationEchoForms(invocation, executeInCurrentScope);
                    requestEchoFilter = new StructuredEchoFilter(requestId, preservePromptPrefix: true, invocationEchoForms);
                    var echoFilterInstalled = false;
                    lock (_syncRoot)
                    {
                        if (_shutdownRequested || _sessionFaulted || sessionGeneration != _generation)
                        {
                            requestEchoFilter = null;
                            status = EditorExecutionStatus.Unknown;
                            errorMessage = "The authoritative PSES session changed before foreground execution; the script outcome is unknown.";
                        }
                        else
                        {
                            _activeStructuredEchoFilter = requestEchoFilter;
                            echoFilterInstalled = true;
                        }
                    }
                    DeveloperDiagnostics.LogInfo("PSES", "Request-scoped generated invocation echo filter registration evaluated before foreground evaluation.", new Dictionary<string, object?>
                    {
                        ["requestId"] = requestId,
                        ["sessionGeneration"] = sessionGeneration,
                        ["processId"] = ProcessId,
                        ["executeInCurrentScope"] = executeInCurrentScope,
                        ["echoFormCount"] = invocationEchoForms.Length,
                        ["installed"] = echoFilterInstalled,
                        ["invocationLength"] = invocation.Length,
                        ["contentOmitted"] = true
                    });
                    var foregroundCompleted = false;
                    if (requestEchoFilter is not null)
                    {
                        foregroundCompleted = await RestoreInteractivePromptAsync(requestId, sessionGeneration, invocation, statusPath, cancellationToken,
                            () =>
                            {
                                foregroundHandoffStarted = true;
                                foregroundEvaluationSubmitted = true;
                                phase.AdvanceTo(StructuredExecutionPhase.ForegroundSubmitted);
                            }, () => phase.AdvanceTo(StructuredExecutionPhase.EvaluationResponded),
                            experimentalDirectRunFile: useExperimentalDirectBridge).ConfigureAwait(false);
                    }
                    foregroundCompletionVerified = foregroundCompleted;
                    if (foregroundCompleted) phase.AdvanceTo(StructuredExecutionPhase.PromptReconciled);
                    if (foregroundCompleted && directReadHostSelectionApproved && !useExperimentalDirectBridge)
                    {
                        // The foreground PSReadLine entry is added to runspace history
                        // after the submitted command finishes, so it cannot remove
                        // itself from inside the staged scriptblock. Once PSES reports
                        // idle, use its same-session DAP endpoint to remove exactly the
                        // generated launcher line and verify the private acknowledgment.
                        var historyStatusPath = statusPath + ".history";
                        var quotedHistoryStatusPath = QuotePowerShellSingleQuotedString(historyStatusPath);
                        var quotedInvocation = QuotePowerShellSingleQuotedString(invocation);
                        var historyCleanupExpression = "$__ps7sdHistoryEntries = @(Get-History -Count 256 | Where-Object { $_.CommandLine.Trim() -ceq " + quotedInvocation + " }); " +
                            "if ($__ps7sdHistoryEntries.Count -eq 1) { Clear-History -Id $__ps7sdHistoryEntries[0].Id -ErrorAction Stop; [System.IO.File]::WriteAllText(" + quotedHistoryStatusPath + ", 'REMOVED') } " +
                            "else { [System.IO.File]::WriteAllText(" + quotedHistoryStatusPath + ", 'COUNT=' + $__ps7sdHistoryEntries.Count) }; Remove-Variable -Name __ps7sdHistoryEntries -ErrorAction SilentlyContinue";
                        var debugPipe = _debugServicePipeName;
                        var historyCleanup = debugPipe is null
                            ? new PsesStructuredEvaluationResult(EditorExecutionStatus.Unknown, false, false, "DAP endpoint unavailable", "PSES history cleanup endpoint is unavailable.")
                            : await PsesDapEvaluationClient.EvaluateAsync(debugPipe, requestId, sessionGeneration,
                                historyCleanupExpression, cancellationToken).ConfigureAwait(false);
                        var historyCleanupVerified = historyCleanup.Status == EditorExecutionStatus.Completed &&
                            historyCleanup.ResponseReceived && File.Exists(historyStatusPath) &&
                            (await File.ReadAllTextAsync(historyStatusPath, cancellationToken).ConfigureAwait(false)).Trim() == "REMOVED";
                        TryDeleteFile(historyStatusPath);
                        DeveloperDiagnostics.LogInfo("PSES", "Coordinator-approved Read-Host generated history entry cleanup settled.", new Dictionary<string, object?>
                        {
                            ["requestId"] = requestId,
                            ["sessionGeneration"] = sessionGeneration,
                            ["processId"] = ProcessId,
                            ["cleanupVerified"] = historyCleanupVerified,
                            ["contentOmitted"] = true
                        });
                        if (!historyCleanupVerified)
                        {
                            status = EditorExecutionStatus.Unknown;
                            errorMessage = "The editor invocation completed, but its generated PowerShell history entry could not be isolated.";
                        }
                    }
                    if (!foregroundCompleted)
                    {
                        DeveloperDiagnostics.LogWarning("PSES", "Foreground editor execution did not satisfy request-specific prompt restoration predicates.", new Dictionary<string, object?>
                        {
                            ["requestId"] = requestId,
                            ["sessionGeneration"] = sessionGeneration,
                            ["statusFileExists"] = File.Exists(statusPath)
                        });
                        status = EditorExecutionStatus.Unknown;
                        errorMessage = "PSES request-specific prompt restoration was not verified; inspect correlated prompt predicate diagnostics.";
                        // A missing request-specific prompt is not proof that the session
                        // can never recover. Keep readiness conservative, but only latch
                        // it when the request/session was actually invalidated; the prompt
                        // waiter remains active until its correlated event arrives.
                        lock (_syncRoot) _interactiveReadinessUnverified = true;
                        DeveloperDiagnostics.LogWarning("PSES", "Interactive readiness remains unverified after request-correlated prompt verification failed; preserving the live session and blocking input/editor admission.", new Dictionary<string, object?>
                        {
                            ["requestId"] = requestId,
                            ["sessionGeneration"] = sessionGeneration,
                            ["processId"] = ProcessId,
                            ["statusFileExists"] = File.Exists(statusPath),
                            ["shutdownDecision"] = "preserve-session",
                            ["sessionRunning"] = IsSessionRunning,
                            ["inputWritable"] = IsInputWritable,
                            ["readinessState"] = "unverified"
                        });
                    }
                }
                // Read the correlated outcome only after foreground execution
                // was requested and its status boundary appeared. This is
                // independent of prompt restoration: the marker establishes
                // script outcome, never interactive input readiness.
                if (foregroundRequested && File.Exists(statusPath))
                {
                    DeveloperDiagnostics.LogInfo("PSES", "Structured in-operation outcome verification reading private status file.", new Dictionary<string, object?>
                    {
                        ["requestId"] = requestId,
                        ["sessionGeneration"] = sessionGeneration,
                        ["processId"] = ProcessId,
                        ["scriptLength"] = scriptContent.Length,
                        ["contentOmitted"] = true
                    });
                    var statusFile = new FileInfo(statusPath);
                    var outcome = statusFile.Exists && statusFile.Length <= 16
                        ? (await File.ReadAllTextAsync(statusPath, cancellationToken).ConfigureAwait(false)).Trim()
                        : string.Empty;
                    DeveloperDiagnostics.LogInfo("PSES", "Structured in-operation PowerShell outcome verified from private status file.", new Dictionary<string, object?>
                    {
                        ["requestId"] = requestId,
                        ["sessionGeneration"] = sessionGeneration,
                        ["processId"] = ProcessId,
                        ["outcome"] = outcome,
                        ["contentOmitted"] = true
                    });
                    if (outcome.Equals("ERROR", StringComparison.Ordinal))
                    {
                        scriptOutcomeVerified = true;
                        if (foregroundCompletionVerified)
                        {
                            status = EditorExecutionStatus.Failed;
                            errorMessage = "PowerShell reported a final error status during structured execution.";
                        }
                    }
                    else if (outcome.Equals("OK", StringComparison.Ordinal))
                    {
                        scriptOutcomeVerified = true;
                    }
                    else
                    {
                        status = EditorExecutionStatus.Unknown;
                        errorMessage ??= "PSES did not write a verifiable private execution status.";
                    }
                    if (correlation.IsEnabled)
                        correlation.Record(new ExecutionCorrelationEvent(scriptOutcomeVerified ? "StatusValidated" : "StatusValidationFailed",
                            RequestId: requestId, TerminalGeneration: sessionGeneration, ProcessId: ProcessId,
                            Outcome: scriptOutcomeVerified ? outcome : "UNKNOWN", StatusValidated: scriptOutcomeVerified,
                            Reason: scriptOutcomeVerified ? null : "invalid-or-incomplete-status"));
                }
                protocolResult = protocolResult with { Status = status, ErrorMessage = errorMessage };
            }
            DeveloperDiagnostics.LogInfo("Phase2CProof", "STRUCTURED_RESULT_CREATED.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["processId"] = ProcessId,
                ["sessionGeneration"] = sessionGeneration,
                ["status"] = status.ToString(),
                ["dapStageResponseReceived"] = protocolResult.ResponseReceived,
                ["protocolError"] = protocolResult.ProtocolError,
                ["scriptOutcomeVerified"] = scriptOutcomeVerified,
                ["foregroundRequested"] = foregroundRequested,
                ["foregroundCompletionVerified"] = foregroundCompletionVerified,
                ["durationMs"] = (DateTimeOffset.UtcNow - startedAt).TotalMilliseconds
            });
            return new AuthoritativeStructuredExecutionResult(status, CurrentWorkingDirectory, errorMessage,
                foregroundCompletionVerified, RecoveryRequired: useExperimentalDirectBridge && status == EditorExecutionStatus.Unknown);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            phase.RequestCancellation();
            if (correlation.IsEnabled)
                correlation.Record(new ExecutionCorrelationEvent("CancellationRequested", RequestId: requestId,
                    TerminalGeneration: sessionGeneration, ProcessId: ProcessId));
            var promptRecovered = false;
            var requestStatusObserved = false;
            var sessionTerminated = false;
            var preSubmissionCleanupConfirmed = true;
            if (foregroundCompletionVerified)
            {
                // Cancellation can race with post-prompt outcome parsing. The
                // request-specific status and prompt predicates already proved
                // that this invocation settled, so no second Ctrl+C is needed.
                promptRecovered = true;
                requestStatusObserved = File.Exists(statusPath) && sessionGeneration == SessionGeneration;
                foregroundTerminationVerified = requestStatusObserved;
            }
            else if (phase.RequiresForegroundInterruption)
            {
                promptRecovered = (await StopConsoleForGenerationAsync(sessionGeneration).ConfigureAwait(false)).Outcome == LiveConsoleInterruptOutcome.RecoveredAtPrompt;
                requestStatusObserved = File.Exists(statusPath) && sessionGeneration == SessionGeneration;
                if (!promptRecovered || !requestStatusObserved)
                {
                    // Ctrl+C and a visible prompt alone do not prove this request's
                    // pipeline stopped. Preserve the existing controlled failure
                    // path when the request status and prompt cannot both be verified.
                    await ShutdownAsync().ConfigureAwait(false);
                    sessionTerminated = !IsSessionRunning;
                }
                foregroundTerminationVerified = (promptRecovered && requestStatusObserved) || sessionTerminated;
            }
            else if (stagedLauncherMayExist)
            {
                if (stagingOperationSettled)
                {
                    var cleanupOwned = phase.TryBeginStagedLauncherCleanup();
                    var debugPipe = _debugServicePipeName;
                    preSubmissionCleanupConfirmed = cleanupOwned && debugPipe is not null && await PsesDapEvaluationClient.RemoveStagedScriptAsync(
                        debugPipe, requestId, sessionGeneration, stagedScriptVariable).ConfigureAwait(false);
                    if (preSubmissionCleanupConfirmed)
                        phase.ConfirmStagedLauncherCleanup();
                    if (correlation.IsEnabled)
                        correlation.Record(new ExecutionCorrelationEvent("StagedLauncherCleanupSettled", RequestId: requestId,
                            TerminalGeneration: sessionGeneration, ProcessId: ProcessId,
                            Outcome: preSubmissionCleanupConfirmed ? "Acknowledged" : "Unknown",
                            Reason: preSubmissionCleanupConfirmed ? "request-correlated-launcher-absence" : "cleanup-acknowledgment-missing"));
                }
                else
                {
                    preSubmissionCleanupConfirmed = false;
                    DeveloperDiagnostics.LogWarning("PSES", "Staged launcher cleanup was withheld because the DAP stage has no terminal response; cleanup could race a late stage completion.", new Dictionary<string, object?>
                    {
                        ["requestId"] = requestId,
                        ["sessionGeneration"] = sessionGeneration,
                        ["cleanupDispatched"] = false,
                        ["stagingSettled"] = false
                    });
                }
                if (!preSubmissionCleanupConfirmed)
                {
                    lock (_syncRoot) _interactiveReadinessUnverified = true;
                }
            }
            if (correlation.IsEnabled)
                correlation.Record(new ExecutionCorrelationEvent("CancellationRecoverySettled", RequestId: requestId,
                    TerminalGeneration: sessionGeneration, ProcessId: ProcessId,
                    Outcome: (foregroundEvaluationSubmitted ? foregroundTerminationVerified : preSubmissionCleanupConfirmed) ? "CANCELLED" : "UNKNOWN",
                    Reason: foregroundEvaluationSubmitted ? foregroundTerminationVerified ? null : "recovery-unverified"
                        : preSubmissionCleanupConfirmed ? "pre-foreground-canceled" : stagingOperationSettled ? "staged-launcher-cleanup-unverified" : "dap-stage-settlement-unverified"));
            DeveloperDiagnostics.LogInfo("PSES", "Structured cancellation recovery settled before execution ownership was released.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["sessionGeneration"] = sessionGeneration,
                ["phase"] = phase.Current.ToString(),
                ["foregroundEvaluationSubmitted"] = foregroundEvaluationSubmitted,
                ["promptRecovered"] = promptRecovered,
                ["requestStatusObserved"] = requestStatusObserved,
                ["sessionTerminated"] = sessionTerminated,
                ["pipelineInterruptionProven"] = foregroundTerminationVerified,
                ["stagingOperationSettled"] = stagingOperationSettled,
                ["preSubmissionCleanupConfirmed"] = preSubmissionCleanupConfirmed
            });
            var cancellationVerified = foregroundEvaluationSubmitted ? foregroundTerminationVerified : preSubmissionCleanupConfirmed;
            return new AuthoritativeStructuredExecutionResult(cancellationVerified ? EditorExecutionStatus.Cancelled : EditorExecutionStatus.Unknown, CurrentWorkingDirectory,
                !foregroundEvaluationSubmitted ? preSubmissionCleanupConfirmed ? "Execution canceled before foreground submission; the staged launcher was removed." : "Execution cancellation was not verified because the staged launcher cleanup could not be confirmed."
                    : promptRecovered && requestStatusObserved ? "Execution canceled; request completion and interactive prompt were observed." : sessionTerminated ? "Execution canceled; the owned session was terminated because request completion or prompt recovery was unverified." : "Execution cancellation could not be verified.",
                false, RecoveryRequired: !foregroundEvaluationSubmitted && !preSubmissionCleanupConfirmed);
        }
        catch (Exception ex)
        {
            if (foregroundRequested && !foregroundCompletionVerified)
            {
                try
                {
                    await ShutdownAsync().ConfigureAwait(false);
                    foregroundTerminationVerified = !IsSessionRunning;
                }
                catch (Exception shutdownException)
                {
                    DeveloperDiagnostics.LogException("PSES", shutdownException, "Owned session termination after an unverified foreground failure failed.", new Dictionary<string, object?>
                    {
                        ["requestId"] = requestId,
                        ["sessionGeneration"] = sessionGeneration
                    });
                }
            }
            DeveloperDiagnostics.LogException("Phase2CProof", ex, "Authoritative structured execution failed.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["processId"] = ProcessId,
                ["sessionGeneration"] = sessionGeneration
            });
            return new AuthoritativeStructuredExecutionResult(EditorExecutionStatus.Unknown, CurrentWorkingDirectory,
                "Structured execution could not verify the script outcome: " + ex.Message, false,
                RecoveryRequired: (_experimentalRunFileBridge.IsEnabled && !executeInCurrentScope) ||
                    (_experimentalRunSelectionBridge.IsEnabled && mode == EditorExecutionMode.RunSelection && executeInCurrentScope));
        }
        finally
        {
            var settledPhase = phase.Current;
            phase.AdvanceTo(StructuredExecutionPhase.Terminal);
            if (correlation.IsEnabled)
                correlation.Record(new ExecutionCorrelationEvent("RequestTerminalCleanup", RequestId: requestId,
                    TerminalGeneration: sessionGeneration, ProcessId: ProcessId,
                    Outcome: phase.CancellationRequested ? "canceled" : protocolResult?.Status.ToString(),
                    Reason: $"phase={settledPhase};foregroundSubmitted={foregroundEvaluationSubmitted}"));
            var foregroundSettled = !foregroundHandoffStarted || foregroundCompletionVerified || foregroundTerminationVerified;
            if (foregroundSettled)
            {
                TryDeleteFile(statusPath);
                TryDeleteFile(statusPath + ".history");
            }
            else
                DeveloperDiagnostics.LogWarning("PSES", "Private status file retained because foreground termination was not verified.", new Dictionary<string, object?>
                {
                    ["requestId"] = requestId,
                    ["sessionGeneration"] = sessionGeneration,
                    ["statusPath"] = DeveloperDiagnostics.SanitizePath(statusPath)
                });
            if (snapshotCreated && snapshotPath is not null)
            {
                if (foregroundSettled)
                {
                    try
                    {
                        File.Delete(snapshotPath);
                        DeveloperDiagnostics.LogInfo("PSES", "Request-owned editor snapshot cleanup completed.", new Dictionary<string, object?>
                        {
                            ["requestId"] = requestId,
                            ["sessionGeneration"] = sessionGeneration,
                            ["snapshotPath"] = DeveloperDiagnostics.SanitizePath(snapshotPath),
                            ["snapshotExistsAfterCleanup"] = File.Exists(snapshotPath)
                        });
                    }
                    catch (Exception cleanupException)
                    {
                        DeveloperDiagnostics.LogException("PSES", cleanupException, "Request-owned editor snapshot cleanup failed.", new Dictionary<string, object?>
                        {
                            ["requestId"] = requestId,
                            ["sessionGeneration"] = sessionGeneration,
                            ["snapshotPath"] = DeveloperDiagnostics.SanitizePath(snapshotPath)
                        });
                    }
                }
                else
                {
                    DeveloperDiagnostics.LogWarning("PSES", "Request-owned editor snapshot retained because foreground termination was not verified.", new Dictionary<string, object?>
                    {
                        ["requestId"] = requestId,
                        ["sessionGeneration"] = sessionGeneration,
                        ["snapshotPath"] = DeveloperDiagnostics.SanitizePath(snapshotPath)
                    });
                }
            }
            string filteredEchoRemainder;
            lock (_syncRoot)
            {
                if (_activeStructuredRequestId == requestId)
                    _activeStructuredRequestId = null;
                var discardEcho = cancellationToken.IsCancellationRequested || protocolResult?.Status == EditorExecutionStatus.Cancelled;
                var filteredRemainder = string.Empty;
                if (requestEchoFilter is not null && ReferenceEquals(_activeStructuredEchoFilter, requestEchoFilter))
                {
                    filteredRemainder = discardEcho ? string.Empty : requestEchoFilter.Flush();
                    _activeStructuredEchoFilter = null;
                }
                var stateRemainder = string.Empty;
                if (requestState is not null && ReferenceEquals(_activeStructuredExecutionState, requestState))
                {
                    if (!discardEcho && filteredRemainder.Length > 0)
                        stateRemainder = string.Concat(requestState.Process(filteredRemainder));
                    if (!discardEcho) stateRemainder += requestState.Flush();
                    _activeStructuredExecutionState = null;
                }
                filteredEchoRemainder = stateRemainder.Length > 0 ? stateRemainder : filteredRemainder;
            }
            if (!string.IsNullOrEmpty(filteredEchoRemainder))
            {
                await PublishVisibleOutputAsync(ExecutionOutputStreamKind.StandardOutput, sessionGeneration, filteredEchoRemainder).ConfigureAwait(false);
            }
            if (requestEchoFilter is not null)
            {
                if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                    ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("EchoFilterSettled",
                        RequestId: requestId, TerminalGeneration: sessionGeneration, ProcessId: ProcessId,
                        Outcome: cancellationToken.IsCancellationRequested ? "Canceled" : protocolResult?.Status.ToString(),
                        Reason: $"candidate={requestEchoFilter.CandidateEchoObserved};matches={requestEchoFilter.MatchedEchoCount};remainderLength={filteredEchoRemainder.Length}",
                        EventSource: "TerminalEchoFilter", EventType: "EchoFilterSettlement",
                        CorrelationConfidence: "RequestIdentity"));
                DeveloperDiagnostics.LogInfo("PSES", "Request-generated invocation echo coordination settled.", new Dictionary<string, object?>
                {
                    ["requestId"] = requestId,
                    ["sessionGeneration"] = sessionGeneration,
                    ["terminalGeneration"] = sessionGeneration,
                    ["candidateEchoObserved"] = requestEchoFilter.CandidateEchoObserved,
                    ["matchedEchoCount"] = requestEchoFilter.MatchedEchoCount,
                    ["candidateWithoutMatch"] = requestEchoFilter.CandidateEchoObserved && requestEchoFilter.MatchedEchoCount == 0,
                    ["filteredRemainderLength"] = filteredEchoRemainder.Length,
                    ["foregroundCompletionVerified"] = foregroundCompletionVerified,
                    ["promptRestorationVerified"] = foregroundCompletionVerified,
                    ["foregroundTerminationVerified"] = foregroundTerminationVerified,
                    ["cancellationRequested"] = cancellationToken.IsCancellationRequested,
                    ["contentOmitted"] = true
                });
            }
            savedScriptReadLock?.Dispose();
            if (executionGateAcquired) _structuredExecutionGate.Release();
            if (correlation.IsEnabled)
                correlation.Record(new ExecutionCorrelationEvent("ServiceGateReleased", RequestId: requestId,
                    TerminalGeneration: sessionGeneration, ProcessId: ProcessId,
                    Reason: foregroundSettled ? null : "foreground-unverified"));
            DeveloperDiagnostics.LogInfo("Phase2CProof", "STRUCTURED_GATE_RELEASED.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["processId"] = ProcessId,
                ["sessionGeneration"] = sessionGeneration
            });
        }
    }

    private async Task<AuthoritativeStructuredExecutionResult> ExecuteBridgeRunSelectionAsync(
        Guid requestId, int sessionGeneration, string script, Action<ExecutionOutputRecord> onOutput,
        CancellationToken cancellationToken, EditorExecutionTarget? expectedTarget)
    {
        var client = _editorBridgeClient;
        if (client is null || !IsSessionRunning || sessionGeneration != SessionGeneration || !IsInputWritable)
            return new(EditorExecutionStatus.Rejected, CurrentWorkingDirectory,
                "The authenticated PSES editor bridge is not ready for this session.", false);

        if (!await _structuredExecutionGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return new(EditorExecutionStatus.Rejected, CurrentWorkingDirectory,
                "Another editor operation owns the PSES execution admission gate.", false);

        // Debugger ownership is authoritative only inside PSES's serialized task
        // boundary. The application snapshot may be Unknown before DAP has reported
        // lifecycle state, so it cannot veto a bridge request here.
        if (_commandInProgress || _shutdownRequested || _sessionFaulted ||
            !ReferenceEquals(client, _editorBridgeClient) || sessionGeneration != SessionGeneration)
        {
            _structuredExecutionGate.Release();
            return new(EditorExecutionStatus.Rejected, CurrentWorkingDirectory,
                "The PSES bridge rejected admission because session or debugger ownership is not idle.", false);
        }

        lock (_syncRoot)
        {
            _activeStructuredRequestId = requestId;
            _activeStructuredRequestDispatched = false;
            _activeStructuredRequestCompletionObserved = false;
            _commandInProgress = true;
        }

        var policyDiagnosticPid = ProcessId;
        BridgeExecutionResult? policyDiagnosticResult = null;
        if (DeveloperDiagnostics.IsEnabled)
            DeveloperDiagnostics.LogCriticalForensic("PSESPolicy", "EditorExecutionBefore",
                "Run Selection admitted to the PSES bridge.", new Dictionary<string, object?>
                {
                    ["requestId"] = requestId, ["sessionGeneration"] = sessionGeneration,
                    ["processId"] = policyDiagnosticPid, ["requestType"] = "RunSelection",
                    ["bridgeScope"] = "Current", ["executedPathKind"] = "None",
                    ["effectivePolicyObserved"] = false
                });
        try
        {
            var bridgeGeneration = _runtimeGeneration ?? sessionGeneration;
            var readiness = await client.GetExecutionReadinessAsync(bridgeGeneration, cancellationToken).ConfigureAwait(false);
            PublishExecutionTarget(client.CurrentExecutionTarget, sessionGeneration, client);
            if (!readiness.IsReady || (expectedTarget is not null &&
                (client.CurrentExecutionTarget.RunspaceInstanceId != expectedTarget.RunspaceInstanceId ||
                 client.CurrentExecutionTarget.Generation != expectedTarget.Generation)))
                return new(EditorExecutionStatus.Rejected, CurrentWorkingDirectory,
                    "The original PSES execution target is not ready.", false);
            lock (_syncRoot)
            {
                if (_activeStructuredRequestId == requestId)
                    _activeStructuredRequestDispatched = true;
            }
            var result = await client.ExecuteAsync(requestId, bridgeGeneration, script, scriptScope: false, cancellationToken, expectedTarget)
                .ConfigureAwait(false);
            PublishExecutionTarget(client.CurrentExecutionTarget, sessionGeneration, client);
            policyDiagnosticResult = result;
            DeveloperDiagnostics.LogInfo("PSESBridge", "PSES cancellation acknowledgement was evaluated at authoritative execution completion.",
                new Dictionary<string, object?>
                {
                    ["requestId"] = requestId,
                    ["sessionGeneration"] = sessionGeneration,
                    ["processId"] = ProcessId,
                    ["cancellationAcknowledged"] = result.CancellationAcknowledged,
                    ["contentOmitted"] = true
                });
            NotifyVerifiedBridgeCompletionReadiness(requestId, sessionGeneration, result.Status);
            return result.Status switch
            {
                BridgeExecutionStatus.Completed => new(EditorExecutionStatus.Completed, CurrentWorkingDirectory, null, true),
                BridgeExecutionStatus.Cancelled => new(EditorExecutionStatus.Cancelled, CurrentWorkingDirectory, null, true),
                BridgeExecutionStatus.Rejected => new(EditorExecutionStatus.Rejected, CurrentWorkingDirectory, result.Error, true),
                _ => new(EditorExecutionStatus.Failed, CurrentWorkingDirectory, result.Error ?? "PSES bridge execution failed.", true)
            };
        }
        catch (Exception ex)
        {
            lock (_syncRoot) _interactiveReadinessUnverified = true;
            DeveloperDiagnostics.LogException("PSESBridge", ex, "Bridge completion was not confirmed; session readiness was closed.",
                new Dictionary<string, object?> { ["requestId"] = requestId, ["sessionGeneration"] = sessionGeneration, ["processId"] = ProcessId });
            return new(EditorExecutionStatus.Unknown, CurrentWorkingDirectory,
                "PSES bridge completion was not confirmed; the session requires recovery.", false, RecoveryRequired: true);
        }
        finally
        {
            if (DeveloperDiagnostics.IsEnabled)
                DeveloperDiagnostics.LogCriticalForensic("PSESPolicy", "EditorExecutionAfter",
                    "Run Selection bridge request settled.", new Dictionary<string, object?>
                    {
                        ["requestId"] = requestId, ["requestType"] = "RunSelection",
                        ["sessionGeneration"] = sessionGeneration, ["processIdBefore"] = policyDiagnosticPid,
                        ["sessionGenerationAfter"] = SessionGeneration, ["processIdAfter"] = ProcessId,
                        ["identityChanged"] = sessionGeneration != SessionGeneration || policyDiagnosticPid != ProcessId,
                        ["outcome"] = policyDiagnosticResult?.Status.ToString() ?? (cancellationToken.IsCancellationRequested ? "CancelledOrUnconfirmed" : "Unknown"),
                        ["policyExceptionClassification"] = PsesExecutionPolicyDiagnostics.ClassifyError(policyDiagnosticResult?.Error),
                        ["policyComparisonAvailable"] = false
                    });
            await SettleStructuredRequestOwnershipAsync(requestId).ConfigureAwait(false);
            _structuredExecutionGate.Release();
        }
    }

    private async Task<AuthoritativeStructuredExecutionResult> ExecuteBridgeRunFileAsync(
        Guid requestId, int sessionGeneration, string documentDisplayName, string scriptContent,
        string? savedScriptPath, Action<ExecutionOutputRecord> onOutput, CancellationToken cancellationToken, EditorExecutionTarget? expectedTarget)
    {
        var client = _editorBridgeClient;
        if (client is null || !IsSessionRunning || sessionGeneration != SessionGeneration || !IsInputWritable)
            return new(EditorExecutionStatus.Rejected, CurrentWorkingDirectory,
                "The authenticated PSES editor bridge is not ready for this session.", false);

        if (!await _structuredExecutionGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return new(EditorExecutionStatus.Rejected, CurrentWorkingDirectory,
                "Another editor operation owns the PSES execution admission gate.", false);

        string? snapshotPath = null;
        FileStream? savedScriptReadLock = null;
        var snapshotCreated = false;
        var bridgeInvocationStarted = false;
        var bridgeCompletionObserved = false;
        var policyDiagnosticPid = ProcessId;
        BridgeExecutionResult? policyDiagnosticResult = null;
        string? policyDiagnosticPathKind = null;
        ZoneObservation? policyDiagnosticZone = null;
        try
        {
            bool commandInProgress;
            bool shutdownRequested;
            bool sessionFaulted;
            bool bridgeClientIsCurrent;
            int currentGeneration;
            lock (_syncRoot)
            {
                commandInProgress = _commandInProgress;
                shutdownRequested = _shutdownRequested;
                sessionFaulted = _sessionFaulted;
                bridgeClientIsCurrent = ReferenceEquals(client, _editorBridgeClient);
                currentGeneration = _generation;
            }

            var bridgeGeneration = _runtimeGeneration ?? sessionGeneration;
            var readiness = await client.GetExecutionReadinessAsync(bridgeGeneration, cancellationToken).ConfigureAwait(false);
            PublishExecutionTarget(client.CurrentExecutionTarget, sessionGeneration, client);
            if (!readiness.IsReady || (expectedTarget is not null &&
                (client.CurrentExecutionTarget.RunspaceInstanceId != expectedTarget.RunspaceInstanceId ||
                 client.CurrentExecutionTarget.Generation != expectedTarget.Generation)) ||
                (readiness.IsRemoteRunspace && expectedTarget is null))
                return new(EditorExecutionStatus.Rejected, CurrentWorkingDirectory,
                    "The original PSES run file target is not ready.", false);

            if (readiness.IsRemoteRunspace && !IsPotentialRemoteAbsoluteScriptPath(savedScriptPath))
            {
                DeveloperDiagnostics.LogDecision("PSESBridge", "RemoteRunFilePathRejected",
                    "Run File was rejected because the active target is remote and the document has no supported remote script path.",
                    "UnsupportedRemoteSourcePath", new Dictionary<string, object?>
                    {
                        ["requestId"] = requestId,
                        ["sessionGeneration"] = sessionGeneration,
                        ["savedPathProvided"] = !string.IsNullOrWhiteSpace(savedScriptPath),
                        ["contentOmitted"] = true
                    });
                return new(EditorExecutionStatus.Rejected, CurrentWorkingDirectory,
                    "Run File requires a saved script path on the active remote machine. Save or open the script on that machine first.", false);
            }
            if (commandInProgress || shutdownRequested || sessionFaulted ||
                !bridgeClientIsCurrent || sessionGeneration != currentGeneration)
            {
                DeveloperDiagnostics.LogDecision("PSESBridge", "RunFileAdmissionRejected",
                    "Run File admission was rejected because the authoritative session was not idle and current.",
                    "Rejected", new Dictionary<string, object?>
                    {
                        ["requestId"] = requestId,
                        ["commandInProgress"] = commandInProgress,
                        ["shutdownRequested"] = shutdownRequested,
                        ["sessionFaulted"] = sessionFaulted,
                        ["bridgeClientIsCurrent"] = bridgeClientIsCurrent,
                        ["requestGeneration"] = sessionGeneration,
                        ["currentGeneration"] = currentGeneration,
                        ["contentOmitted"] = true
                    });
                return new(EditorExecutionStatus.Rejected, CurrentWorkingDirectory,
                    "The PSES bridge rejected Run File because session or debugger ownership is not idle.", false);
            }

            lock (_syncRoot)
            {
                _activeStructuredRequestId = requestId;
                _activeStructuredRequestDispatched = false;
                _activeStructuredRequestCompletionObserved = false;
                _commandInProgress = true;
            }

            var remoteScriptPath = readiness.IsRemoteRunspace ? savedScriptPath : null;
            if (remoteScriptPath is null)
            {
                snapshotPath = TryOpenMatchingSavedScript(savedScriptPath, scriptContent, out savedScriptReadLock);
                if (snapshotPath is null)
                {
                    // Keep dirty saved-file snapshots beside their document. PowerShell
                    // derives $PSScriptRoot from the physical invocation path, so placing
                    // the snapshot under %TEMP% breaks normal sibling-file/module lookup.
                    // Unsaved documents have no authoritative $PSScriptRoot; stage those
                    // under the application-owned private temp directory without changing $PWD.
                    var hasSavedScriptPath = !string.IsNullOrWhiteSpace(savedScriptPath);
                    var snapshotDirectory = GetRunFileSnapshotDirectory(savedScriptPath, CurrentWorkingDirectory);
                    snapshotPath = await CreateRunFileSnapshotAsync(snapshotDirectory, !hasSavedScriptPath,
                        requestId, scriptContent, cancellationToken).ConfigureAwait(false);
                    snapshotCreated = true;
                }
            }
            else
            {
                snapshotPath = remoteScriptPath;
            }

            policyDiagnosticPathKind = remoteScriptPath is not null ? "RemoteScriptPath" :
                savedScriptReadLock is not null ? "OriginalSavedFile" :
                string.IsNullOrWhiteSpace(savedScriptPath) ? "PrivateTemp" : "AdjacentSavedDirectory";
            DeveloperDiagnostics.LogUserAction("PSESBridge", "RunFileSnapshotPrepared", "Run File snapshot was prepared for file-scope bridge execution.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["sessionGeneration"] = sessionGeneration,
                ["pathClassification"] = remoteScriptPath is not null ? "VerifiedRemoteScriptPath" : policyDiagnosticPathKind,
                ["savedSourcePathUsed"] = savedScriptReadLock is not null,
                ["snapshotCreated"] = snapshotCreated,
                ["scriptLength"] = scriptContent.Length,
                ["contentOmitted"] = true
            });

            if (DeveloperDiagnostics.IsEnabled && remoteScriptPath is null)
            {
                policyDiagnosticZone = await PsesExecutionPolicyDiagnostics.ObserveZoneAsync(snapshotPath).ConfigureAwait(false);
                DeveloperDiagnostics.LogCriticalForensic("PSESPolicy", "EditorExecutionBefore",
                    "Run File path metadata captured before bridge submission.", new Dictionary<string, object?>
                    {
                        ["requestId"] = requestId, ["sessionGeneration"] = sessionGeneration,
                        ["processId"] = policyDiagnosticPid, ["requestType"] = "RunFile",
                        ["bridgeScope"] = "File", ["executedPathKind"] = policyDiagnosticPathKind,
                        ["pathExists"] = policyDiagnosticZone.PathExists,
                        ["hasZoneIdentifier"] = policyDiagnosticZone.HasZoneIdentifier,
                        ["zoneId"] = policyDiagnosticZone.ZoneId,
                        ["zoneObservationStatus"] = policyDiagnosticZone.Status,
                        ["effectivePolicyObserved"] = false
                    });
            }

            bridgeInvocationStarted = true;
            lock (_syncRoot)
            {
                if (_activeStructuredRequestId == requestId)
                    _activeStructuredRequestDispatched = true;
            }
            DeveloperDiagnostics.LogUserAction("PSESBridge", "RunFileBridgeSubmissionStarted", "Run File submission started through the authenticated PSES bridge.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["sessionGeneration"] = sessionGeneration,
                ["pathClassification"] = remoteScriptPath is not null ? "VerifiedRemoteScriptPath" : policyDiagnosticPathKind,
                ["contentOmitted"] = true
            });
            var expectedRemoteContentHash = remoteScriptPath is null ? null :
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(scriptContent)));
            var result = await client.ExecuteFileAsync(requestId, bridgeGeneration, snapshotPath, cancellationToken, expectedRemoteContentHash, expectedTarget)
                .ConfigureAwait(false);
            PublishExecutionTarget(client.CurrentExecutionTarget, sessionGeneration, client);
            policyDiagnosticResult = result;
            DeveloperDiagnostics.LogInfo("PSESBridge", "PSES Run File cancellation acknowledgement was evaluated at authoritative execution completion.",
                new Dictionary<string, object?>
                {
                    ["requestId"] = requestId,
                    ["sessionGeneration"] = sessionGeneration,
                    ["processId"] = ProcessId,
                    ["cancellationAcknowledged"] = result.CancellationAcknowledged,
                    ["contentOmitted"] = true
                });
            bridgeCompletionObserved = true;
            DeveloperDiagnostics.LogUserAction("PSESBridge", "RunFileBridgeCompletionConfirmed", "PSES bridge returned a confirmed Run File completion.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["sessionGeneration"] = sessionGeneration,
                ["bridgeStatus"] = result.Status.ToString(),
                ["contentOmitted"] = true
            });
            NotifyVerifiedBridgeCompletionReadiness(requestId, sessionGeneration, result.Status);
            return result.Status switch
            {
                BridgeExecutionStatus.Completed => new(EditorExecutionStatus.Completed, CurrentWorkingDirectory, null, true),
                BridgeExecutionStatus.Cancelled => new(EditorExecutionStatus.Cancelled, CurrentWorkingDirectory, null, true),
                BridgeExecutionStatus.Rejected => new(EditorExecutionStatus.Rejected, CurrentWorkingDirectory, result.Error, true),
                _ => new(EditorExecutionStatus.Failed, CurrentWorkingDirectory, result.Error ?? "PSES bridge Run File failed.", true)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (bridgeInvocationStarted && !bridgeCompletionObserved)
            {
                lock (_syncRoot) _interactiveReadinessUnverified = true;
                LogUnconfirmedRunFileBridge(requestId, sessionGeneration, policyDiagnosticPathKind, "Cancelled");
                return new(EditorExecutionStatus.Unknown, CurrentWorkingDirectory,
                    "Run File cancellation was not confirmed by the PSES bridge; the session requires recovery.",
                    CompletionObserved: false, RecoveryRequired: true);
            }

            return new(EditorExecutionStatus.Cancelled, CurrentWorkingDirectory,
                "Run File was canceled before bridge submission.", CompletionObserved: false);
        }
        catch (Exception ex)
        {
            if (!bridgeInvocationStarted)
            {
                DeveloperDiagnostics.LogDecision("PSESBridge", "RunFileSnapshotPreparationFailed",
                    "Run File snapshot preparation failed before PSES bridge submission.", "Rejected",
                    new Dictionary<string, object?>
                    {
                        ["requestId"] = requestId,
                        ["sessionGeneration"] = sessionGeneration,
                        ["pathClassification"] = string.IsNullOrWhiteSpace(savedScriptPath) ? "PrivateTemp" : "AdjacentSavedDirectory",
                        ["errorType"] = ex.GetType().Name,
                        ["contentOmitted"] = true
                    });
                return new(EditorExecutionStatus.Rejected, CurrentWorkingDirectory,
                    GetRunFileSnapshotPreparationError(ex), CompletionObserved: false, RecoveryRequired: false);
            }

            lock (_syncRoot) _interactiveReadinessUnverified = true;
            LogUnconfirmedRunFileBridge(requestId, sessionGeneration, policyDiagnosticPathKind, ex.GetType().Name);
            return new(EditorExecutionStatus.Unknown, CurrentWorkingDirectory,
                "PSES bridge Run File completion was not confirmed; the session requires recovery.", false, RecoveryRequired: true);
        }
        finally
        {
            if (DeveloperDiagnostics.IsEnabled)
                DeveloperDiagnostics.LogCriticalForensic("PSESPolicy", "EditorExecutionAfter",
                    "Run File bridge request settled.", new Dictionary<string, object?>
                    {
                        ["requestId"] = requestId, ["requestType"] = "RunFile",
                        ["sessionGeneration"] = sessionGeneration, ["processIdBefore"] = policyDiagnosticPid,
                        ["sessionGenerationAfter"] = SessionGeneration, ["processIdAfter"] = ProcessId,
                        ["identityChanged"] = sessionGeneration != SessionGeneration || policyDiagnosticPid != ProcessId,
                        ["executedPathKind"] = policyDiagnosticPathKind,
                        ["zoneId"] = policyDiagnosticZone?.ZoneId,
                        ["outcome"] = policyDiagnosticResult?.Status.ToString() ?? (cancellationToken.IsCancellationRequested ? "CancelledOrUnconfirmed" : "Unknown"),
                        ["policyExceptionClassification"] = PsesExecutionPolicyDiagnostics.ClassifyError(policyDiagnosticResult?.Error),
                        ["policyComparisonAvailable"] = false
                    });
            savedScriptReadLock?.Dispose();
            if (snapshotCreated && snapshotPath is not null)
            {
                if (!bridgeInvocationStarted || bridgeCompletionObserved)
                    TryDeleteFile(snapshotPath);
                else
                    DeveloperDiagnostics.LogWarning("PSESBridge", "Run File snapshot retained because bridge completion was not confirmed.", new Dictionary<string, object?>
                    {
                        ["requestId"] = requestId,
                        ["sessionGeneration"] = sessionGeneration,
                        ["executionPath"] = DeveloperDiagnostics.SanitizePath(snapshotPath)
                    });
            }
            await SettleStructuredRequestOwnershipAsync(requestId).ConfigureAwait(false);
            _structuredExecutionGate.Release();
        }
    }

    private void NotifyVerifiedBridgeCompletionReadiness(
        Guid requestId,
        int sessionGeneration,
        BridgeExecutionStatus status)
    {
        lock (_syncRoot)
        {
            if (_activeStructuredRequestId == requestId)
                _activeStructuredRequestCompletionObserved = true;
        }
        if (status is not (BridgeExecutionStatus.Completed or BridgeExecutionStatus.Cancelled or BridgeExecutionStatus.Failed))
        {
            return;
        }

        int processId;
        string workingDirectory;
        lock (_syncRoot)
        {
            if (_shutdownRequested || _sessionFaulted || sessionGeneration != _generation ||
                _activeStructuredRequestId != requestId ||
                _conPty is not { HasExited: false } process)
            {
                DeveloperDiagnostics.LogDecision(
                    "PSESBridge",
                    "BridgeCompletionReadinessRejected",
                    "A bridge completion did not match the current PSES request, generation, or process identity.",
                    "IdentityMismatch",
                    new Dictionary<string, object?>
                    {
                        ["requestId"] = requestId,
                        ["sessionGeneration"] = sessionGeneration,
                        ["currentSessionGeneration"] = _generation,
                        ["activeStructuredRequestId"] = _activeStructuredRequestId,
                        ["processId"] = ProcessId,
                        ["contentOmitted"] = true
                    });
                return;
            }

            processId = process.ProcessId;
            workingDirectory = _workingDirectory ?? string.Empty;
        }

        // The bridge response is the authoritative completion boundary for its
        // request. The ViewModel retains this request-owned observation until the
        // coordinator and runtime execution lease have both settled before it
        // promotes the shared terminal to idle.
        NotifyStructuredPromptReadyObserved(new StructuredPromptReadyObservation(
            requestId,
            sessionGeneration,
            processId,
            workingDirectory));
        DeveloperDiagnostics.LogInfo(
            "PSESBridge",
            "Verified bridge completion published for post-lease terminal reconciliation.",
            new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["sessionGeneration"] = sessionGeneration,
                ["processId"] = processId,
                ["status"] = status.ToString(),
                ["contentOmitted"] = true
            });
    }

    public async Task<bool> InterruptStructuredExecutionAsync(
        Guid requestId,
        Guid runtimeSessionId,
        long? runtimeGeneration,
        int terminalGeneration,
        int processId,
        Action? brokerCancellation = null)
    {
        ConPtyProcess? expectedConPty;
        TaskCompletionSource reservationSettled;
        lock (_syncRoot)
        {
            expectedConPty = _conPty;
            if (requestId == Guid.Empty || expectedConPty is null ||
                _activeStructuredRequestId != requestId || !_commandInProgress ||
                !_activeStructuredRequestDispatched || _activeStructuredRequestCompletionObserved ||
                HasActiveDebuggerOwnershipLocked() ||
                _structuredInterruptReservationRequestId.HasValue ||
                _runtimeSessionIdentity != runtimeSessionId || _runtimeGeneration != runtimeGeneration ||
                _generation != terminalGeneration || expectedConPty.ProcessId != processId ||
                expectedConPty.HasExited || _shutdownRequested || _sessionFaulted)
            {
                return false;
            }

            _structuredInterruptReservationRequestId = requestId;
            reservationSettled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _structuredInterruptReservationSettled = reservationSettled;
        }

        try
        {
            PsesEditorExecutionBridgeClient? bridgeClient;
            lock (_syncRoot) bridgeClient = _editorBridgeClient;
            try { brokerCancellation?.Invoke(); }
            catch (Exception cancellationException)
            {
                DeveloperDiagnostics.LogException("PSESBridge", cancellationException,
                    "Request-correlated broker cancellation callback failed before native ETX dispatch.",
                    new Dictionary<string, object?> { ["requestId"] = requestId, ["contentOmitted"] = true });
            }
            if (bridgeClient is not null)
            {
                var cancellationDispatched = await bridgeClient.FlushCancellationDispatchAsync(requestId).ConfigureAwait(false);
                DeveloperDiagnostics.LogInfo("PSESBridge", "Request-correlated broker cancellation dispatch completed before native ETX.",
                    new Dictionary<string, object?>
                    {
                        ["requestId"] = requestId,
                        ["runtimeSessionId"] = runtimeSessionId,
                        ["runtimeGeneration"] = runtimeGeneration,
                        ["terminalGeneration"] = terminalGeneration,
                        ["processId"] = processId,
                        ["brokerCancellationFlushed"] = cancellationDispatched,
                        ["contentOmitted"] = true
                    });
            }

            await WriteInputCoreAsync("\u0003", CancellationToken.None, expectedConPty,
                terminalGeneration, requestId, runtimeSessionId, runtimeGeneration).ConfigureAwait(false);
            DeveloperDiagnostics.LogInfo("PSESBridge", "Request-correlated structured ETX was flushed to the captured ConPTY process.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["runtimeSessionId"] = runtimeSessionId,
                ["runtimeGeneration"] = runtimeGeneration,
                ["terminalGeneration"] = terminalGeneration,
                ["processId"] = processId,
                ["nativeSignalFlushed"] = true,
                ["contentOmitted"] = true
            });
            return true;
        }
        catch (Exception ex)
        {
            DeveloperDiagnostics.LogException("PSESBridge", ex, "Request-correlated structured native interrupt transport failed.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["runtimeSessionId"] = runtimeSessionId,
                ["runtimeGeneration"] = runtimeGeneration,
                ["terminalGeneration"] = terminalGeneration,
                ["processId"] = processId,
                ["nativeSignalFlushed"] = false,
                ["contentOmitted"] = true
            });
            return false;
        }
        finally
        {
            lock (_syncRoot)
            {
                if (_structuredInterruptReservationRequestId == requestId)
                {
                    _structuredInterruptReservationRequestId = null;
                    _structuredInterruptReservationSettled = null;
                }
            }
            reservationSettled.TrySetResult();
        }
    }

    private async Task SettleStructuredRequestOwnershipAsync(Guid requestId)
    {
        while (true)
        {
            Task? interruptSettlement = null;
            lock (_syncRoot)
            {
                if (_activeStructuredRequestId != requestId)
                    return;

                if (_structuredInterruptReservationRequestId == requestId)
                    interruptSettlement = _structuredInterruptReservationSettled?.Task;
                else
                {
                    _activeStructuredRequestId = null;
                    _activeStructuredRequestDispatched = false;
                    _activeStructuredRequestCompletionObserved = false;
                    if (IsInputWritable && !_sessionFaulted) _commandInProgress = false;
                    return;
                }
            }

            if (interruptSettlement is null)
                return;
            await interruptSettlement.ConfigureAwait(false);
        }
    }

    private bool HasActiveDebuggerOwnershipLocked() =>
        _debuggerOwnership.IsValid &&
        _debuggerOwnership.TerminalGeneration == _generation &&
        _debuggerOwnership.State is not (DebuggerLifecycleObservation.None or DebuggerLifecycleObservation.Terminated);

    public async Task<bool> StopConsoleAsync(Action<ExecutionOutputRecord>? onOutput = null)
    {
        if (!IsInputWritable) return false;
        int generation;
        lock (_syncRoot) generation = _generation;
        return (await StopConsoleForGenerationAsync(generation).ConfigureAwait(false)).Outcome == LiveConsoleInterruptOutcome.RecoveredAtPrompt;
    }

    private async Task<InterruptRecoveryResult> StopConsoleForGenerationAsync(int expectedGeneration)
    {
        ConPtyProcess? expectedConPty;
        TaskCompletionSource<long> promptRecoveryWaiter;
        long promptObservationBeforeInterrupt;
        lock (_syncRoot)
        {
            expectedConPty = _conPty;
            if (expectedGeneration != _generation)
                return new InterruptRecoveryResult(LiveConsoleInterruptOutcome.SessionReplaced, false);
            if (expectedConPty is null || expectedConPty.HasExited)
                return new InterruptRecoveryResult(LiveConsoleInterruptOutcome.SessionTerminated, false);
            if (_shutdownRequested || _sessionFaulted)
                return new InterruptRecoveryResult(LiveConsoleInterruptOutcome.Failed, false);

            promptObservationBeforeInterrupt = _promptReadyObservation;
            _promptAnsiCarry = string.Empty;
            if (_pendingInteractiveCommand is { } pending && pending.Generation == expectedGeneration)
            {
                pending.InterruptRequested = true;
            }
            _promptRecognitionBuffer = string.Empty;
            promptRecoveryWaiter = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            _promptRecoveryGeneration = expectedGeneration;
            _promptRecoveryWaiter = promptRecoveryWaiter;
        }
        var signalDelivered = false;
        try
        {
            await WriteInputCoreAsync("\u0003", CancellationToken.None, expectedConPty, expectedGeneration).ConfigureAwait(false);
            signalDelivered = true;
            try
            {
                var observed = await promptRecoveryWaiter.Task.WaitAsync(PromptRecoveryTimeout).ConfigureAwait(false);
                DeveloperDiagnostics.LogInfo("PSES", "PSES console-repl interrupt reached a post-interrupt prompt boundary.", new Dictionary<string, object?>
                {
                    ["sessionGeneration"] = expectedGeneration,
                    ["promptObservationBeforeInterrupt"] = promptObservationBeforeInterrupt,
                    ["promptObservationAfterInterrupt"] = observed,
                    ["promptRecoveryObserved"] = true
                });
                return new InterruptRecoveryResult(LiveConsoleInterruptOutcome.RecoveredAtPrompt, signalDelivered);
            }
            catch (TimeoutException)
            {
                var timeoutOutcome = LiveConsoleInterruptOutcome.TimedOutUnverified;
                lock (_syncRoot)
                {
                    if (!ReferenceEquals(_conPty, expectedConPty) || _generation != expectedGeneration)
                    {
                        timeoutOutcome = LiveConsoleInterruptOutcome.SessionReplaced;
                    }
                    else if (expectedConPty.HasExited)
                    {
                        timeoutOutcome = LiveConsoleInterruptOutcome.SessionTerminated;
                    }
                    else
                    {
                        _interactiveReadinessUnverified = true;
                    }
                }
                DeveloperDiagnostics.LogWarning("PSES", "PSES console-repl interrupt was sent but no post-interrupt prompt boundary was observed within the bounded recovery interval.", new Dictionary<string, object?>
                {
                    ["sessionGeneration"] = expectedGeneration,
                    ["promptObservationBeforeInterrupt"] = promptObservationBeforeInterrupt,
                    ["promptRecoveryObserved"] = false,
                    ["outcome"] = timeoutOutcome.ToString(),
                    ["recoveryTimeoutMilliseconds"] = (int)PromptRecoveryTimeout.TotalMilliseconds
                });
                return new InterruptRecoveryResult(timeoutOutcome, signalDelivered);
            }
        }
        catch (Exception ex)
        {
            if (!signalDelivered)
            {
                lock (_syncRoot)
                {
                    if (_pendingInteractiveCommand is { } pending && pending.Generation == expectedGeneration)
                        pending.InterruptRequested = false;
                }
            }
            DeveloperDiagnostics.LogException("PSES", ex, "PSES console-repl interrupt failed.");
            return new InterruptRecoveryResult(LiveConsoleInterruptOutcome.Failed, signalDelivered);
        }
        finally
        {
            lock (_syncRoot)
            {
                if (ReferenceEquals(_promptRecoveryWaiter, promptRecoveryWaiter))
                {
                    _promptRecoveryWaiter = null;
                    _promptRecoveryGeneration = 0;
                }
            }
        }
    }

    private sealed record InterruptRecoveryResult(LiveConsoleInterruptOutcome Outcome, bool SignalDelivered);

    private async Task<bool> RestoreInteractivePromptAsync(Guid requestId, int expectedGeneration, string invocation, string statusPath, CancellationToken cancellationToken, Action onForegroundEvaluationSubmitted, Action onEvaluationResponse, bool experimentalDirectRunFile = false)
    {
        PsesLanguageServiceClient? client;
        int? expectedProcessId = null;
        var verificationStarted = System.Diagnostics.Stopwatch.StartNew();
        var invocationObserved = false;
        var invocationTail = string.Empty;
        // For direct Run File, the request-unique status file is written only by
        // the generated invocation after the snapshot returns. Requiring PSES to
        // echo its entire multiline request is unreliable (PSReadLine can format
        // or split that echo) and adds no completion proof beyond the status file,
        // the post-status native prompt, and the runtime identity checks below.
        var promptSignal = new PromptRestorationSignal(expectedGeneration, requireInvocationEcho: !experimentalDirectRunFile);
        ExecutionShadowReadiness? shadow = null;
        var statusMarkerRecorded = 0;
        var pendingStatusLogged = 0;
        var foregroundResponseReceived = 0;
        var eventOrder = 0L;
        var frameSequenceAtRegistration = 0L;
        Action<int, string> rawHandler = (generation, text) =>
        {
            if (generation != expectedGeneration) return;
            lock (_syncRoot)
            {
                if (invocationObserved) return;
                var scan = invocationTail + text;
                invocationObserved = scan.Contains(invocation, StringComparison.Ordinal);
                invocationTail = scan.Length >= invocation.Length ? scan[^(invocation.Length - 1)..] : scan;
            }
            if (invocationObserved)
            {
                if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                    ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("InvocationEchoObserved",
                        RequestId: requestId, TerminalGeneration: expectedGeneration, ProcessId: ProcessId,
                        EchoObserved: true));
                DeveloperDiagnostics.LogInfo("PSES", "Request-generated invocation observed before display filtering.", new Dictionary<string, object?>
                {
                    ["requestId"] = requestId,
                    ["sessionGeneration"] = expectedGeneration,
                    ["processId"] = ProcessId,
                    ["eventOrder"] = Interlocked.Increment(ref eventOrder),
                    ["invocationLength"] = invocation.Length,
                    ["observedChunkLength"] = text.Length,
                    ["contentOmitted"] = true
                });
            }
        };
        Action<int, string> promptHandler = (generation, promptText) =>
        {
            var eventNumber = Interlocked.Increment(ref eventOrder);
            DeveloperDiagnostics.LogInfo("PSES", "Request prompt-handler callback entered.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["sessionGeneration"] = expectedGeneration,
                ["eventGeneration"] = generation,
                ["processId"] = ProcessId,
                ["eventOrder"] = eventNumber,
                ["promptPatternObserved"] = true,
                ["promptChunkLength"] = promptText.Length,
                ["contentOmitted"] = true
            });
            // The foreground invocation itself is printed after a prompt. A
            // chunk ending there can look like a ready prompt, so only accept
            // one after the script's private completion file has been written.
            bool cursorVisible;
            bool statusFileExists = File.Exists(statusPath);
            if (statusFileExists && ExecutionCorrelationTelemetry.Shared.IsEnabled &&
                Interlocked.Exchange(ref statusMarkerRecorded, 1) == 0)
                ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("StatusMarkerObserved",
                    RequestId: requestId, TerminalGeneration: expectedGeneration, ProcessId: ProcessId));
            bool invocationEchoRemoved;
            bool newPromptCandidate;
            PromptRestorationSnapshot before;
            PromptRestorationSnapshot snapshot;
            lock (_syncRoot)
            {
                cursorVisible = _cursorVisible;
                invocationEchoRemoved = invocationObserved;
                before = promptSignal.Snapshot();
                newPromptCandidate = promptSignal.ObservePrompt(generation, statusFileExists, invocationEchoRemoved, cursorVisible);
                snapshot = promptSignal.Snapshot();
            }
            if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("PromptCandidate",
                    RequestId: requestId, TerminalGeneration: expectedGeneration, ProcessId: ProcessId,
                    Reason: generation != expectedGeneration ? "stale-generation" : !invocationEchoRemoved ? "echo-missing"
                        : before.Completed ? "duplicate-after-acceptance" : !snapshot.StatusFileObserved ? "status-not-visible"
                        : !snapshot.PostScriptPromptObserved ? "post-status-prompt-missing" : !snapshot.Completed ? "cursor-hidden" : "accepted",
                    EchoObserved: invocationEchoRemoved, PostStatusPrompt: snapshot.PostScriptPromptObserved,
                    CursorReady: cursorVisible, ActualReady: snapshot.Completed));
            shadow?.ObservePrompt(generation, cursorVisible, snapshot.Completed, invocationEchoRemoved, ShadowIdentityValid());
            DeveloperDiagnostics.LogInfo("PSES", "Request-specific prompt pattern recognized and predicate evaluated.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["sessionGeneration"] = expectedGeneration,
                ["eventGeneration"] = generation,
                ["processId"] = ProcessId,
                ["eventOrder"] = eventNumber,
                ["statusFileExists"] = statusFileExists,
                ["invocationObservedBeforeFiltering"] = invocationEchoRemoved,
                ["cursorVisible"] = cursorVisible,
                ["promptPatternObserved"] = true,
                ["postScriptPromptObserved"] = snapshot.PostScriptPromptObserved,
                ["accepted"] = snapshot.Completed,
                ["rejectionReason"] = generation != expectedGeneration ? "stale-generation" : !invocationEchoRemoved ? "request-invocation-not-observed" : !statusFileExists ? "status-file-not-yet-visible" : !cursorVisible ? "cursor-hidden" : null
            });
            DeveloperDiagnostics.LogInfo("PSES", "Request prompt-handler callback completed.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["sessionGeneration"] = expectedGeneration,
                ["eventGeneration"] = generation,
                ["processId"] = ProcessId,
                ["eventOrder"] = eventNumber,
                ["handlerCompletionObserved"] = true,
                ["statusFileExists"] = statusFileExists,
                ["invocationObservedBeforeFiltering"] = invocationEchoRemoved,
                ["cursorVisible"] = cursorVisible,
                ["signalCompleted"] = snapshot.Completed
            });
            if (newPromptCandidate && generation == expectedGeneration && invocationEchoRemoved && !statusFileExists)
            {
                DeveloperDiagnostics.LogInfo("PSES", "Prompt-like boundary before the request status file was ignored for visual restoration.", new Dictionary<string, object?>
                {
                    ["sessionGeneration"] = expectedGeneration,
                    ["processId"] = ProcessId,
                    ["cursorVisibleAtPrompt"] = cursorVisible,
                    ["promptObservation"] = Interlocked.Read(ref _promptReadyObservation),
                    ["contentOmitted"] = true
                });
            }
        };
        Action<int, bool> cursorHandler = (generation, visible) =>
        {
            var eventNumber = Interlocked.Increment(ref eventOrder);
            if (DeveloperDiagnostics.IsEnabled && Volatile.Read(ref foregroundResponseReceived) == 0 &&
                generation == expectedGeneration && visible &&
                Volatile.Read(ref pendingStatusLogged) == 0 && File.Exists(statusPath) &&
                Interlocked.Exchange(ref pendingStatusLogged, 1) == 0)
                DeveloperDiagnostics.LogInfo("PSES", "Request status marker observed while foreground evaluate response was pending.", new Dictionary<string, object?>
                {
                    ["requestId"] = requestId,
                    ["sessionGeneration"] = expectedGeneration,
                    ["processId"] = ProcessId,
                    ["eventOrder"] = eventNumber,
                    ["invocationObservedBeforeFiltering"] = invocationObserved,
                    ["contentOmitted"] = true
                });
            PromptRestorationSnapshot before;
            PromptRestorationSnapshot after;
            lock (_syncRoot)
            {
                before = promptSignal.Snapshot();
                promptSignal.ObserveCursor(generation, visible);
                after = promptSignal.Snapshot();
            }
            if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("CursorPredicateEvaluated",
                    RequestId: requestId, TerminalGeneration: expectedGeneration, ProcessId: ProcessId,
                    Reason: generation != expectedGeneration ? "stale-generation" : !visible ? "cursor-hidden"
                        : before.Completed ? "duplicate-after-acceptance" : !after.PostScriptPromptObserved ? "post-status-prompt-missing" : "accepted",
                    PostStatusPrompt: after.PostScriptPromptObserved, CursorReady: visible, ActualReady: after.Completed));
            shadow?.ObserveCursor(generation, visible, after.Completed,
                invocationObserved, ShadowIdentityValid());
            DeveloperDiagnostics.LogInfo("PSES", "Prompt verification cursor visibility transition observed.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["sessionGeneration"] = expectedGeneration,
                ["eventGeneration"] = generation,
                ["processId"] = ProcessId,
                ["eventOrder"] = eventNumber,
                ["cursorVisible"] = visible,
                ["signalCompleted"] = promptSignal.Snapshot().Completed
            });
        };
        long observationBeforeHandoff;
        lock (_syncRoot)
        {
            client = _languageServiceClient;
            expectedProcessId = _conPty is { HasExited: false } owner ? owner.ProcessId : null;
            if (_shutdownRequested || _sessionFaulted || expectedGeneration != _generation || client is null || !client.IsInitialized)
                return false;

            observationBeforeHandoff = _promptReadyObservation;
            _promptRecognitionBuffer = string.Empty;
            _promptAnsiCarry = string.Empty;
        }

        bool ShadowIdentityValid()
        {
            lock (_syncRoot)
                return !_shutdownRequested && !_sessionFaulted && expectedGeneration == _generation &&
                    expectedProcessId is > 0 && _conPty is { HasExited: false } owner &&
                    owner.ProcessId == expectedProcessId.Value && _activeStructuredRequestId == requestId;
        }

        if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
        {
            shadow = new ExecutionShadowReadiness(ExecutionCorrelationTelemetry.Shared, requestId,
                expectedGeneration, expectedProcessId, ProcessStartTimeUtc?.UtcTicks);
        }

        PromptReadyObserved += promptHandler;
        OutputObservedBeforeDisplayFiltering += rawHandler;
        CursorVisibilityChanged += cursorHandler;
        frameSequenceAtRegistration = _promptFrameDiagnostics.Snapshot().TotalRecorded;
        bool cursorVisibleAtEntry;
        lock (_syncRoot) cursorVisibleAtEntry = _cursorVisible;
        DeveloperDiagnostics.LogInfo("PSES", "Request-specific prompt verification entered.", new Dictionary<string, object?>
        {
            ["requestId"] = requestId,
            ["sessionGeneration"] = expectedGeneration,
            ["processId"] = ProcessId,
            ["statusFileExistsAtEntry"] = File.Exists(statusPath),
            ["cursorVisibleAtEntry"] = cursorVisibleAtEntry,
            ["waiterRegisteredUtc"] = DateTimeOffset.UtcNow,
            ["frameSequenceAtRegistration"] = frameSequenceAtRegistration
        });
        try
        {
            // PSES owns the foreground transition and writes the invocation before
            // user output. Its REPL then writes the next prompt at the new cursor.
            var handoffTask = client.EvaluateAsync(requestId, invocation, cancellationToken, onForegroundEvaluationSubmitted);
            PsesStructuredEvaluationResult handoff;
            var terminalWon = false;
            if (experimentalDirectRunFile)
            {
                var winner = await Task.WhenAny(handoffTask, promptSignal.Completion).ConfigureAwait(false);
                terminalWon = winner == promptSignal.Completion;
                if (terminalWon)
                {
                    // The client retains the JSON-RPC pending entry and evaluation
                    // gate until the correlated response or transport failure. The
                    // continuation only observes that late outcome; it cannot
                    // change this request's already verified terminal result.
                    _ = ObserveLateExperimentalEvaluationAsync(handoffTask, requestId, expectedGeneration);
                    handoff = new PsesStructuredEvaluationResult(EditorExecutionStatus.Completed,
                        ResponseReceived: false, ExecutionBusyObserved: true, ProtocolError: null,
                        ErrorMessage: null);
                }
                else
                {
                    handoff = await handoffTask.ConfigureAwait(false);
                    Volatile.Write(ref foregroundResponseReceived, 1);
                    onEvaluationResponse();
                }
            }
            else
            {
                handoff = await handoffTask.ConfigureAwait(false);
                Volatile.Write(ref foregroundResponseReceived, 1);
                onEvaluationResponse();
            }
            var processStartTicks = ProcessStartTimeUtc?.UtcTicks;
            var runtimeGeneration = client.RuntimeGeneration;
            bool requestOwnsForeground;
            bool identityStillCurrent;
            lock (_syncRoot)
            {
                requestOwnsForeground = _activeStructuredRequestId == requestId;
                identityStillCurrent = !_shutdownRequested && !_sessionFaulted && expectedGeneration == _generation &&
                    expectedProcessId is > 0 && _conPty is { HasExited: false } currentProcess &&
                    currentProcess.ProcessId == expectedProcessId.Value && processStartTicks is > 0 &&
                    processStartTicks == client.ProcessStartUtcTicks &&
                    client.RuntimeIdentityVerified && _runtimeSessionIdentity == client.RuntimeSessionIdentity &&
                    _runtimeGeneration == client.RuntimeGeneration;
            }
            var candidate = HostForegroundTaskEndedCandidate.Classify(new HostForegroundTaskEndedCandidateFacts(
                requestId, handoff.ProtocolRequestId, handoff.ResponseSequence, handoff.IdleSequence,
                client.RuntimeIdentityVerified ? client.RuntimeSessionIdentity : null, runtimeGeneration, expectedGeneration, expectedProcessId,
                processStartTicks, handoff.ProtocolError is null, requestOwnsForeground, identityStillCurrent,
                DebuggerOwnsSession: GetDebuggerOwnershipSnapshot().MayOwnSession,
                Canceled: cancellationToken.IsCancellationRequested, Faulted: !client.IsInitialized,
                Superseded: expectedGeneration != SessionGeneration,
                PsesVersionVerified: client.PsesLifecycleContractVerified,
                RuntimeGenerationMatches: runtimeGeneration is > 0 && _runtimeGeneration == runtimeGeneration,
                IdleObservationCount: handoff.IdleObservationCount ?? 0));
            if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
            {
                var debuggerOwnership = GetDebuggerOwnershipSnapshot();
                var responseConfidence = !handoff.ResponseReceived ? "Incomplete" :
                    !identityStillCurrent ? "Stale" : debuggerOwnership.MayOwnSession ? "Rejected" :
                    handoff.ProtocolRequestId.HasValue && handoff.ResponseSequence.HasValue ? "Correlated" : "Partial";
                ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("LspEvaluationResponse",
                    RequestId: requestId, ProtocolRequestId: handoff.ProtocolRequestId,
                    RuntimeSessionId: client.RuntimeIdentityVerified ? client.RuntimeSessionIdentity : null,
                    RuntimeGeneration: runtimeGeneration, TerminalGeneration: expectedGeneration, ProcessId: expectedProcessId,
                    ProcessStartUtcTicks: processStartTicks, PsesVersion: client.PsesLifecycleVersion,
                    ResponseSequence: handoff.ResponseSequence, IdleSequence: handoff.IdleSequence,
                    Outcome: handoff.Status.ToString(), Reason: handoff.ResponseReceived ? null : "no-response",
                    EventSource: "PSES/LSP", EventType: "EvaluateResponse",
                    EventOutcome: handoff.ResponseReceived ? handoff.Status.ToString() : "Incomplete",
                    CorrelationConfidence: responseConfidence,
                    RejectionReason: responseConfidence is "Stale" or "Rejected" ? responseConfidence : null,
                    DebuggerSessionId: debuggerOwnership.DebuggerSessionId,
                    DebuggerState: debuggerOwnership.State.ToString(), DebuggerMayOwnSession: debuggerOwnership.MayOwnSession));
            }
            if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("HostForegroundTaskEndedCandidate",
                    RequestId: requestId, ProtocolRequestId: handoff.ProtocolRequestId,
                    RuntimeSessionId: client.RuntimeIdentityVerified ? client.RuntimeSessionIdentity : null,
                    RuntimeGeneration: runtimeGeneration, TerminalGeneration: expectedGeneration, ProcessId: expectedProcessId,
                    ProcessStartUtcTicks: processStartTicks, PsesVersion: client.PsesLifecycleVersion,
                    ResponseSequence: handoff.ResponseSequence, IdleSequence: handoff.IdleSequence,
                    Outcome: candidate.Classification, Reason: candidate.Reason,
                    IdentityValid: identityStillCurrent, ActualReady: false));
            if (!terminalWon && !File.Exists(statusPath))
            {
                DeveloperDiagnostics.LogWarning("PSES", "Foreground evaluate response arrived before the script status boundary; execution ownership remains active.", new Dictionary<string, object?>
                {
                    ["sessionGeneration"] = expectedGeneration,
                    ["processId"] = ProcessId,
                    ["handoffStatus"] = handoff.Status.ToString(),
                    ["handoffResponseReceived"] = handoff.ResponseReceived,
                    ["executionBusyObserved"] = handoff.ExecutionBusyObserved,
                    ["protocolErrorLength"] = handoff.ProtocolError?.Length,
                    ["errorMessageLength"] = handoff.ErrorMessage?.Length,
                    ["contentOmitted"] = true
                });
            }
            // PSES can respond after its own long request interval while the
            // foreground PowerShell command continues. Its response is not the
            // script completion boundary; the private status file is written
            // only after the user script exits. Cancellation or session failure
            // ends this wait without inventing another execution deadline.
            var statusObserved = File.Exists(statusPath);
            DeveloperDiagnostics.LogInfo("PSES", "Prompt-verification status-file state sampled after foreground handoff.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["sessionGeneration"] = expectedGeneration,
                ["processId"] = ProcessId,
                ["statusFileExists"] = statusObserved,
                ["eventOrder"] = Interlocked.Increment(ref eventOrder)
            });
            while (!statusObserved)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsSessionRunning || expectedGeneration != SessionGeneration) return false;
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                statusObserved = File.Exists(statusPath);
            }
            DeveloperDiagnostics.LogInfo("PSES", "Prompt-verification status file became visible.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["sessionGeneration"] = expectedGeneration,
                ["processId"] = ProcessId,
                ["statusFileExists"] = true,
                ["eventOrder"] = Interlocked.Increment(ref eventOrder)
            });
            if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
            {
                if (Interlocked.Exchange(ref statusMarkerRecorded, 1) == 0)
                    ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("StatusMarkerObserved",
                        RequestId: requestId, TerminalGeneration: expectedGeneration, ProcessId: expectedProcessId));
                // The diagnostic read runs independently; it cannot delay the production waiter.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var shadowOutcome = await ReadShadowStatusAsync(statusPath).ConfigureAwait(false);
                        var validated = shadowOutcome is "OK" or "ERROR";
                        ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent(
                            validated ? "ShadowStatusValidated" : "ShadowStatusValidationFailed",
                            RequestId: requestId, TerminalGeneration: expectedGeneration, ProcessId: expectedProcessId,
                            Outcome: validated ? shadowOutcome : "UNKNOWN", StatusValidated: validated,
                            Reason: validated ? null : "invalid-or-incomplete-status"));
                        shadow?.ObserveStatus(validated, promptSignal.Snapshot().Completed,
                            invocationObserved, ShadowIdentityValid());
                    }
                    catch { /* Diagnostic work has no execution authority. */ }
                });
            }
            if (promptSignal.ObserveStatusFileVisible())
            {
                bool cursorVisibleAtStatus;
                lock (_syncRoot) cursorVisibleAtStatus = _cursorVisible;
                DeveloperDiagnostics.LogInfo("PSES", "Foreground status file appeared after an earlier prompt candidate; a post-status prompt is still required.", new Dictionary<string, object?>
                {
                    ["sessionGeneration"] = expectedGeneration,
                    ["requestId"] = requestId,
                    ["processId"] = ProcessId,
                    ["cursorVisibleAtStatus"] = cursorVisibleAtStatus,
                    ["contentOmitted"] = true
                });
            }
            try
            {
                await promptSignal.Completion.WaitAsync(PromptRecoveryTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                {
                    var pending = promptSignal.Snapshot();
                    ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("PromptObservationThreshold",
                        RequestId: requestId, TerminalGeneration: expectedGeneration, ProcessId: expectedProcessId,
                        Reason: !invocationObserved ? "echo-missing" : !pending.StatusFileObserved ? "status-not-visible"
                            : pending.PromptBoundaryObserved && !pending.PostScriptPromptObserved ? "prompt-before-status-only"
                            : !pending.PostScriptPromptObserved ? "no-post-status-prompt-candidate" : !pending.CursorVisible ? "cursor-hidden" : "signal-incomplete",
                        EchoObserved: invocationObserved, PostStatusPrompt: pending.PostScriptPromptObserved,
                        CursorReady: pending.CursorVisible, ActualReady: pending.Completed,
                        OutputFramesSinceRegistration: _promptFrameDiagnostics.Snapshot().TotalRecorded - frameSequenceAtRegistration));
                }
                // This is an observation threshold for diagnostics, not an execution
                // deadline. Keep the request handlers attached and await the matching
                // post-status prompt so a slow but healthy PSES session can recover.
                DeveloperDiagnostics.LogWarning("PSES", "Structured execution exceeded the prompt observation threshold; retaining request-correlated late recovery.", new Dictionary<string, object?>
                {
                    ["requestId"] = requestId,
                    ["sessionGeneration"] = expectedGeneration,
                    ["processId"] = ProcessId,
                    ["observationThresholdMilliseconds"] = (int)PromptRecoveryTimeout.TotalMilliseconds,
                    ["statusFileExists"] = File.Exists(statusPath),
                    ["signal"] = promptSignal.Snapshot(),
                    ["recoveryWaitContinues"] = true,
                    ["contentOmitted"] = true
                });
                await promptSignal.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            lock (_syncRoot)
            {
                if (_shutdownRequested || _sessionFaulted || expectedGeneration != _generation ||
                    expectedProcessId is null || _conPty is not { HasExited: false } owner || owner.ProcessId != expectedProcessId.Value)
                {
                    if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                        ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("ReadinessIdentityRejected",
                            RequestId: requestId, TerminalGeneration: expectedGeneration, ProcessId: expectedProcessId,
                            Reason: _shutdownRequested ? "shutdown-requested" : _sessionFaulted ? "session-faulted"
                                : expectedGeneration != _generation ? "stale-generation" : expectedProcessId is null ? "process-missing"
                                : _conPty is not { HasExited: false } ? "process-exited" : "process-identity-mismatch", IdentityValid: false));
                    return false;
                }
                if (_activeStructuredRequestId == requestId && File.Exists(statusPath))
                    _interactiveReadinessUnverified = false;
            }
            if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("ServicePromptObservationEmitted",
                    RequestId: requestId, TerminalGeneration: expectedGeneration, ProcessId: expectedProcessId,
                    IdentityValid: true, ActualReady: true));
            NotifyStructuredPromptReadyObserved(new StructuredPromptReadyObservation(
                requestId,
                expectedGeneration,
                ProcessId ?? 0,
                CurrentWorkingDirectory ?? string.Empty));
            if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("ServiceReadinessAccepted",
                    RequestId: requestId, TerminalGeneration: expectedGeneration, ProcessId: expectedProcessId,
                    IdentityValid: true, ActualReady: true));
            DeveloperDiagnostics.LogInfo("PSES", "Request-specific prompt restoration predicate accepted.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["sessionGeneration"] = expectedGeneration,
                ["processId"] = ProcessId,
                ["eventOrder"] = Interlocked.Increment(ref eventOrder),
                ["elapsedMilliseconds"] = verificationStarted.Elapsed.TotalMilliseconds,
                ["signal"] = promptSignal.Snapshot()
            });
            long observationAfterHandoff;
            lock (_syncRoot) observationAfterHandoff = _promptReadyObservation;
            DeveloperDiagnostics.LogInfo("PSES", "Request status and prompt predicates observed; interactive keyboard consumption remains unverified.", new Dictionary<string, object?>
            {
                ["sessionGeneration"] = expectedGeneration,
                ["processId"] = ProcessId,
                ["promptObservationBeforeHandoff"] = observationBeforeHandoff,
                ["promptObservationAfterHandoff"] = observationAfterHandoff,
                ["handoffResponseReceived"] = handoff.ResponseReceived,
                ["handoffStatus"] = handoff.Status.ToString(),
                ["promptObservedAfterScriptStatus"] = true,
                ["foregroundInvocationObserved"] = invocationObserved,
                ["cursorVisibleAtCompletion"] = true,
                ["inputPipeWritable"] = IsInputWritable,
                ["inputConsumptionVerified"] = false,
                ["foregroundInvocationLength"] = invocation.Length,
                ["contentOmitted"] = true
            });
            return true;
        }
        catch (TimeoutException)
        {
            var frameSnapshot = _promptFrameDiagnostics.Snapshot();
            DeveloperDiagnostics.LogWarning("PSES", "Request-specific prompt verification ended without a verified ready prompt.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["sessionGeneration"] = expectedGeneration,
                ["processId"] = ProcessId,
                ["promptObservationBeforeHandoff"] = observationBeforeHandoff,
                ["elapsedMilliseconds"] = verificationStarted.Elapsed.TotalMilliseconds,
                ["statusFileExistsAtTimeout"] = File.Exists(statusPath),
                ["invocationObservedBeforeFiltering"] = invocationObserved,
                ["signal"] = promptSignal.Snapshot(),
                ["sessionShutdownRequestedAfterTimeout"] = false,
                ["sessionPreservedAfterTimeout"] = IsSessionRunning,
                ["inputAdmissionBlockedAfterTimeout"] = true,
                ["contentOmitted"] = true,
                ["diagnosticHistoryEvictedFrameCount"] = frameSnapshot.Evicted,
                ["diagnosticHistoryCapacity"] = frameSnapshot.Capacity,
                ["diagnosticHistoryRetainedFrameCount"] = frameSnapshot.Frames.Length,
                ["diagnosticHistoryTotalRecordedFrameCount"] = frameSnapshot.TotalRecorded,
                ["recentConPtyFrames"] = frameSnapshot.Frames.TakeLast(64)
                    .Select(ToFrameDiagnosticProperties)
                    .ToArray()
            });
            return false;
        }
        finally
        {
            PromptReadyObserved -= promptHandler;
            OutputObservedBeforeDisplayFiltering -= rawHandler;
            CursorVisibilityChanged -= cursorHandler;
        }
    }

    private static async Task ObserveLateExperimentalEvaluationAsync(Task<PsesStructuredEvaluationResult> evaluation, Guid requestId, int generation)
    {
        try
        {
            var result = await evaluation.ConfigureAwait(false);
            DeveloperDiagnostics.LogInfo("PSES", "Late experimental evaluate response observed after request-correlated terminal completion.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["sessionGeneration"] = generation,
                ["responseReceived"] = result.ResponseReceived,
                ["status"] = result.Status.ToString(),
                ["contentOmitted"] = true
            });
        }
        catch (Exception ex)
        {
            DeveloperDiagnostics.LogWarning("PSES", "Late experimental evaluate response failed after request-correlated terminal completion; pending ownership settled by the language-service client.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["sessionGeneration"] = generation,
                ["exceptionType"] = ex.GetType().Name,
                ["contentOmitted"] = true
            });
        }
    }

    private static async Task<string?> ReadShadowStatusAsync(string statusPath)
    {
        try
        {
            await using var stream = new FileStream(statusPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite, 4096, FileOptions.Asynchronous);
            var buffer = new byte[17];
            var count = await stream.ReadAsync(buffer).ConfigureAwait(false);
            if (count > 16) return null;
            var value = Encoding.UTF8.GetString(buffer, 0, count).Trim();
            return value is "OK" or "ERROR" ? value : null;
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyDictionary<string, object?> ToFrameDiagnosticProperties(PromptFrameDiagnostic frame)
        => new Dictionary<string, object?>
        {
            ["sequence"] = frame.Sequence,
            ["utc"] = frame.Utc,
            ["monotonicTimestamp"] = frame.MonotonicTimestamp,
            ["generation"] = frame.Generation,
            ["requestId"] = frame.RequestId,
            ["byteCount"] = frame.ByteCount,
            ["csiStarted"] = frame.CsiStarted,
            ["csiEnded"] = frame.CsiEnded,
            ["csiSpannedFrames"] = frame.CsiSpannedFrames,
            ["pendingControlSequence"] = frame.PendingControlSequence,
            ["sequenceTypes"] = frame.SequenceTypes,
            ["controlHex"] = frame.ControlHex,
            ["promptCandidate"] = frame.PromptCandidate,
            ["promptAccepted"] = frame.PromptAccepted,
            ["rejectionReason"] = frame.RejectionReason,
            ["cursorVisible"] = frame.CursorVisible,
            ["authoritative"] = frame.Authoritative
        };

    public async Task<bool> ShutdownAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? startupCancellation;
        lock (_syncRoot) startupCancellation = _sessionStartupCancellation;
        if (startupCancellation is not null)
        {
            DeveloperDiagnostics.LogInfo("PSES", "Shutdown requested while an owned PSES session was still starting; cancelling startup before acquiring the lifecycle gate.", new Dictionary<string, object?>
            {
                ["startupInProgress"] = true,
                ["profileLoading"] = _activeSessionLoadsProfiles,
                ["sessionGeneration"] = SessionGeneration
            });
            try { startupCancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await ShutdownCoreAsync(cancellationToken).ConfigureAwait(false); }
        finally { _lifecycleGate.Release(); }
    }

    private async Task<bool> ShutdownCoreAsync(CancellationToken cancellationToken)
    {
        ConPtyProcess? conPty;
        int generation;
        EventHandler? processExitedHandler;
        lock (_syncRoot)
        {
            conPty = _conPty;
            generation = _generation;
            processExitedHandler = _processExitedHandler;
            _processExitedHandler = null;
            if (conPty is not null)
            {
                _shutdownRequested = true;
                _pendingInputOutputProbe = null;
            }
        }
        if (conPty is null)
        {
            LastShutdownDisposition = PsesShutdownDisposition.None;
            return true;
        }
        LastShutdownDisposition = conPty.HasExited
            ? PsesShutdownDisposition.AlreadyExited
            : PsesShutdownDisposition.None;
        var processId = conPty.ProcessId;
        var outputTask = _outputTask;
        var executionGateHeld = false;
        var executionDrained = false;
        var cleanupSucceeded = true;
        DeveloperDiagnostics.LogInfo("PSES", "SHUTDOWN_BEGIN.", new Dictionary<string, object?>
        {
            ["ownedProcessId"] = processId,
            ["sessionGeneration"] = generation,
            ["shutdownRequested"] = true
        });
        if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
        {
            Guid runtimeSessionIdentity; long? runtimeGeneration;
            lock (_syncRoot) { runtimeSessionIdentity = _runtimeSessionIdentity; runtimeGeneration = _runtimeGeneration; }
            ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("TerminalGenerationStopping",
                RuntimeSessionId: runtimeSessionIdentity == Guid.Empty ? null : runtimeSessionIdentity,
                RuntimeGeneration: runtimeGeneration, TerminalGeneration: generation, ProcessId: processId,
                EventSource: "ConPTY/PSES", EventType: "TerminalGenerationStopping",
                CorrelationConfidence: "GenerationBound"));
        }
        var stoppingHandlers = TerminalSessionStopping;
        if (stoppingHandlers is not null)
        {
            foreach (Action<int> handler in stoppingHandlers.GetInvocationList())
            {
                try { handler(generation); }
                catch (Exception ex)
                {
                    DeveloperDiagnostics.LogException("PSES", ex, "Terminal stopping subscriber failed; shutdown cleanup will continue.", new Dictionary<string, object?>
                    {
                        ["sessionGeneration"] = generation,
                        ["processId"] = processId
                    });
                }
            }
        }
        try
        {
            PsesEditorExecutionBridgeClient? activeBridgeClient;
            lock (_syncRoot) activeBridgeClient = _editorBridgeClient;
            var bridgeCancellationRequested = activeBridgeClient is not null &&
                await activeBridgeClient.RequestActiveCancellationAsync().ConfigureAwait(false);

            try
            {
                var executionDrainTimeout = bridgeCancellationRequested ? TimeSpan.FromSeconds(8) : TimeSpan.FromSeconds(2);
                executionGateHeld = await _structuredExecutionGate.WaitAsync(executionDrainTimeout, cancellationToken).ConfigureAwait(false);
                if (executionGateHeld)
                {
                    _structuredExecutionGate.Release();
                    executionDrained = true;
                }
                executionGateHeld = false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            if (!executionDrained)
            {
                DeveloperDiagnostics.LogWarning("PSES", "Structured execution did not drain within the bounded shutdown interval; transport disposal will fault remaining requests.", new Dictionary<string, object?>
                {
                    ["ownedProcessId"] = processId,
                    ["sessionGeneration"] = generation
                });
            }
            PsesEditorExecutionBridgeClient? editorBridgeClient;
            lock (_syncRoot)
            {
                editorBridgeClient = _editorBridgeClient;
                _editorBridgeClient = null;
                _editorBridgeSecret = null;
                _editorBridgeGeneration = null;
            }
            if (editorBridgeClient is not null)
                await editorBridgeClient.DisposeAsync().ConfigureAwait(false);
            bool canRequestGracefulExit;
            PsesLanguageServiceClient? gracefulLanguageClient;
            lock (_syncRoot)
            {
                canRequestGracefulExit = executionDrained && ReferenceEquals(_conPty, conPty) &&
                    _generation == generation && !HasActiveDebuggerOwnershipLocked() &&
                    _languageServiceClient is { IsInitialized: true };
                gracefulLanguageClient = canRequestGracefulExit ? _languageServiceClient : null;
            }
            if (!conPty.HasExited && canRequestGracefulExit)
            {
                DeveloperDiagnostics.LogInfo("PSES", "Authoritative LSP shutdown initiated for the current owned session.", new Dictionary<string, object?>
                {
                    ["ownedProcessId"] = processId,
                    ["sessionGeneration"] = generation,
                    ["consoleExitCommandSent"] = false,
                    ["reason"] = "The LSP shutdown and exit sequence owns PSES process termination; writing exit to the interactive REPL first can close the language-service transport before its shutdown response."
                });
                await gracefulLanguageClient!.RequestGracefulShutdownAsync(cancellationToken).ConfigureAwait(false);
                DeveloperDiagnostics.LogInfo("PSES", "Authoritative LSP shutdown and exit messages were flushed.", new Dictionary<string, object?>
                {
                    ["ownedProcessId"] = processId,
                    ["sessionGeneration"] = generation
                });
                await WriteInputCoreAsync("exit\r", cancellationToken, conPty, generation,
                    finalProcessExitCommand: true).ConfigureAwait(false);
                DeveloperDiagnostics.LogInfo("PSES", "Generation-bound outer PowerShell exit command was flushed after LSP shutdown.", new Dictionary<string, object?>
                {
                    ["ownedProcessId"] = processId,
                    ["sessionGeneration"] = generation
                });
                await conPty.Identity.Process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                LastShutdownDisposition = PsesShutdownDisposition.Graceful;
                DeveloperDiagnostics.LogInfo("PSES", "Graceful owned-process wait completed.", new Dictionary<string, object?>
                {
                    ["ownedProcessId"] = processId,
                    ["processHasExited"] = conPty.HasExited
                });
            }
            else if (!conPty.HasExited)
            {
                DeveloperDiagnostics.LogWarning("PSES", "Graceful exit was unsafe; bounded owned-process fallback will run.", new Dictionary<string, object?>
                {
                    ["ownedProcessId"] = processId,
                    ["sessionGeneration"] = generation,
                    ["executionDrained"] = executionDrained
                });
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (TimeoutException ex)
        {
            DeveloperDiagnostics.LogException("PSES", ex, "Graceful owned-process wait timed out; bounded owned-process fallback will run.", new Dictionary<string, object?>
            {
                ["ownedProcessId"] = processId,
                ["processHasExited"] = conPty.HasExited
            });
        }
        catch (Exception ex)
        {
            DeveloperDiagnostics.LogException("PSES", ex, "Graceful PSES shutdown request failed; bounded owned-process fallback will run.", new Dictionary<string, object?>
            {
                ["ownedProcessId"] = processId,
                ["processHasExited"] = conPty.HasExited
            });
        }
        finally
        {
            PsesLanguageServiceClient? languageServiceClient;
            PsesEditorExecutionBridgeClient? editorBridgeClient;
            Action<Exception>? languageServiceFaultHandler;
            Action? languageServicePromptReadyHandler;
            lock (_syncRoot)
            {
                editorBridgeClient = _editorBridgeClient;
                _editorBridgeClient = null;
                _editorBridgeSecret = null;
                _editorBridgeGeneration = null;
                languageServiceClient = _languageServiceClient;
                languageServiceFaultHandler = _languageServiceFaultHandler;
                languageServicePromptReadyHandler = _languageServicePromptReadyHandler;
                _languageServiceClient = null;
                _languageServiceFaultHandler = null;
                _languageServicePromptReadyHandler = null;
                _providerPromptSignalAvailable = false;
            }
            if (editorBridgeClient is not null)
            {
                try { await editorBridgeClient.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            if (languageServiceClient is not null)
            {
                if (languageServiceFaultHandler is not null)
                    languageServiceClient.SessionFaulted -= languageServiceFaultHandler;
                if (languageServicePromptReadyHandler is not null)
                    languageServiceClient.ConsolePromptReadyObserved -= languageServicePromptReadyHandler;
                try { await languageServiceClient.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            if (processExitedHandler is not null)
                conPty.Identity.Process.Exited -= processExitedHandler;
            if (!conPty.HasExited && LastShutdownDisposition != PsesShutdownDisposition.Graceful)
            {
                LastShutdownDisposition = PsesShutdownDisposition.ForcedCleanup;
            }
            try { await conPty.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex)
            {
                cleanupSucceeded = false;
                DeveloperDiagnostics.LogException("PSES", ex, "PSES ConPTY disposal failed during shutdown.", new Dictionary<string, object?>
                {
                    ["ownedProcessId"] = processId,
                    ["sessionGeneration"] = generation
                });
            }
            cleanupSucceeded &= conPty.HasExited;
            if (!conPty.HasExited)
            {
                LastShutdownDisposition = PsesShutdownDisposition.Failed;
            }
            else if (LastShutdownDisposition == PsesShutdownDisposition.None)
            {
                LastShutdownDisposition = PsesShutdownDisposition.Failed;
            }
            if (outputTask is not null)
            {
                try
                {
                    await outputTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    DeveloperDiagnostics.LogInfo("PSES", "PSES output reader task completed during shutdown.", new Dictionary<string, object?>
                    {
                        ["ownedProcessId"] = processId,
                        ["sessionGeneration"] = generation
                    });
                }
                catch (Exception ex)
                {
                    cleanupSucceeded = false;
                    DeveloperDiagnostics.LogException("PSES", ex, "PSES output reader task did not complete within the bounded shutdown interval.", new Dictionary<string, object?>
                    {
                        ["ownedProcessId"] = processId,
                        ["sessionGeneration"] = generation
                    });
                }
            }
            if (cleanupSucceeded && executionDrained)
            {
                lock (_syncRoot)
                {
                    if (ReferenceEquals(_conPty, conPty))
                    {
                        _conPty = null;
                        _outputTask = null;
                        _activeRuntime = null;
                        _workingDirectory = null;
                        _sessionDetailsPath = null;
                        _languageServicePipeName = null;
                        _debugServicePipeName = null;
                        StopRawConPtyCapture();
                        _shutdownRequested = false;
                        _sessionFaulted = false;
                        _pendingInputOutputProbe = null;
                    }
                }
            }
            DeveloperDiagnostics.LogInfo("PSES", "SHUTDOWN_END.", new Dictionary<string, object?>
            {
                ["ownedProcessId"] = processId,
                ["sessionGeneration"] = generation,
                ["processHasExited"] = conPty.HasExited,
                ["cleanupSucceeded"] = cleanupSucceeded,
                ["shutdownDisposition"] = LastShutdownDisposition.ToString(),
                ["replacementAllowed"] = false
            });
        }
        return executionDrained && cleanupSucceeded;
    }

    public Task SendInterruptAsync() => StopConsoleAsync();

    public async Task<LiveConsoleInterruptResult> InterruptOrRestartAsync(Action<ExecutionOutputRecord>? onOutput = null, CancellationToken cancellationToken = default)
    {
        var processId = ProcessId;
        var attempted = IsInputWritable;
        if (!attempted)
        {
            return new LiveConsoleInterruptResult(
                false, false, false, false, false, processId, PromptRecoveryTimeout,
                LiveConsoleInterruptOutcome.NotAttempted, signalDelivered: false);
        }
        var recovery = await StopConsoleForGenerationAsync(CurrentSessionGeneration).ConfigureAwait(false);
        var outcome = recovery.Outcome;
        return new LiveConsoleInterruptResult(
            attempted,
            outcome == LiveConsoleInterruptOutcome.RecoveredAtPrompt,
            escalationRequired: false,
            processTerminationSucceeded: false,
            sessionRestarted: false,
            processId,
            PromptRecoveryTimeout,
            outcome,
            recovery.SignalDelivered);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0) return;
        var shutdownSucceeded = false;
        try
        {
            shutdownSucceeded = ShutdownAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            DeveloperDiagnostics.LogException("PSES", ex, "Synchronous PSES disposal could not verify shutdown; synchronization resources remain owned for a later retry.");
        }

        if (!shutdownSucceeded)
        {
            Interlocked.Exchange(ref _disposeStarted, 0);
            return;
        }

        _disposed = true;
        _terminalInputGate.Dispose();
        _structuredExecutionGate.Dispose();
        _lifecycleGate.Dispose();
    }

    private async Task<LiveConsoleCommandResult> ExecuteTextAsync(string text, Action<ExecutionOutputRecord> onOutput, Guid requestId, CancellationToken cancellationToken)
    {
        var started = DateTime.UtcNow;
        var generation = SessionGeneration;
        var processId = ProcessId ?? throw new InvalidOperationException("PSES host is not running.");
        var command = text.TrimEnd('\r', '\n') + "\r";
        PendingInteractiveCommand pending;
        lock (_syncRoot)
        {
            if (_shutdownRequested || _sessionFaulted || generation != _generation || _conPty is not { HasExited: false } owner || owner.ProcessId != processId)
                throw new InvalidOperationException("The authoritative PSES session changed before command admission.");
            if (_interactiveReadinessUnverified)
                throw new InvalidOperationException("Interactive readiness is unverified. Use Reset Console before submitting another command.");
            if (_pendingInteractiveCommand is not null || _commandInProgress)
                throw new InvalidOperationException("Another PSES interactive or editor operation already owns terminal admission.");
            pending = new PendingInteractiveCommand(requestId, generation, processId, _promptReadyObservation, started);
            _pendingInteractiveCommand = pending;
            _commandInProgress = true;
        }
        DeveloperDiagnostics.LogInfo(
            "Phase2CProof",
            "PSES-owned ExecuteTextAsync prepared terminal command.",
            new Dictionary<string, object?>
            {
                ["textLength"] = text?.Length ?? 0,
                ["commandLength"] = command.Length,
                ["carriageReturnAppended"] = command.EndsWith('\r'),
                ["sessionGeneration"] = _generation,
                ["requestId"] = requestId,
                ["processId"] = ProcessId,
                ["inputWritable"] = IsInputWritable,
                ["contentOmitted"] = true
            });
        try
        {
            await WriteInputCoreAsync(command, cancellationToken, expectedGeneration: generation).ConfigureAwait(false);
            var settled = false;
            lock (_syncRoot)
            {
                if (ReferenceEquals(_pendingInteractiveCommand, pending) &&
                    _conPty is { HasExited: false } currentOwner && currentOwner.ProcessId == processId && _generation == generation)
                {
                    pending.Submitted = true;
                    settled = pending.ObservedPromptSequence > pending.PromptSequenceAtAdmission;
                }
            }
            if (settled) CompleteInteractiveCommand(pending, pending.InterruptRequested ? LiveConsoleCommandOutcome.Interrupted : LiveConsoleCommandOutcome.PromptObserved, pending.ObservedPromptSequence);
            DeveloperDiagnostics.LogInfo("PSES", "Direct console command input was submitted; execution outcome remains pending prompt observation.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["sessionGeneration"] = generation,
                ["processId"] = processId,
                ["commandLength"] = command.Length,
                ["elapsedMilliseconds"] = (DateTime.UtcNow - started).TotalMilliseconds,
                ["outcome"] = "Submitted",
                ["contentOmitted"] = true
            });
            return new LiveConsoleCommandResult("PSES console-repl command", false, CurrentWorkingDirectory, started, DateTime.UtcNow, requestId, generation, processId, LiveConsoleCommandOutcome.Submitted);
        }
        catch
        {
            lock (_syncRoot)
            {
                if (ReferenceEquals(_pendingInteractiveCommand, pending))
                {
                    _pendingInteractiveCommand = null;
                    _commandInProgress = false;
                    _interactiveReadinessUnverified = true;
                }
            }
            throw;
        }
    }

    private void CompleteInteractiveCommand(PendingInteractiveCommand pending, LiveConsoleCommandOutcome outcome, long promptSequence)
    {
        LiveConsoleCommandCompletion? completion = null;
        lock (_syncRoot)
        {
            var freshPromptObserved = pending.ObservedPromptSequence > pending.PromptSequenceAtAdmission;
            if (!pending.Submitted || !freshPromptObserved || !ReferenceEquals(_pendingInteractiveCommand, pending) ||
                pending.Generation != _generation || _interactiveReadinessUnverified ||
                _conPty is not { HasExited: false } owner || owner.ProcessId != pending.ProcessId)
            {
                return;
            }
            _pendingInteractiveCommand = null;
            _commandInProgress = false;
            var completionOutcome = pending.InterruptRequested ? LiveConsoleCommandOutcome.Interrupted : outcome;
            completion = new LiveConsoleCommandCompletion(
                pending.RequestId,
                pending.Generation,
                pending.ProcessId,
                completionOutcome,
                promptSequence,
                DateTimeOffset.UtcNow);
        }

        if (completion is null) return;
        DeveloperDiagnostics.LogInfo("PSES", "Direct console command reached a same-generation prompt observation.", new Dictionary<string, object?>
        {
            ["requestId"] = completion.RequestId,
            ["sessionGeneration"] = completion.SessionGeneration,
            ["processId"] = completion.ProcessId,
            ["promptObservationSequence"] = completion.PromptObservationSequence,
            ["outcome"] = completion.Outcome.ToString(),
            ["elapsedMilliseconds"] = (completion.ObservedAt - pending.StartedAt).TotalMilliseconds,
            ["promptIsHeuristic"] = true,
            ["contentOmitted"] = true
        });
        var handlers = InteractiveCommandCompleted;
        if (handlers is null) return;
        foreach (Action<LiveConsoleCommandCompletion> handler in handlers.GetInvocationList())
        {
            try { handler(completion); }
            catch (Exception ex)
            {
                DeveloperDiagnostics.LogException("PSES", ex, "Direct command completion subscriber failed.", new Dictionary<string, object?>
                {
                    ["requestId"] = completion.RequestId,
                    ["sessionGeneration"] = completion.SessionGeneration,
                    ["processId"] = completion.ProcessId,
                    ["contentOmitted"] = true
                });
            }
        }
    }

    private sealed class PendingInteractiveCommand(Guid requestId, int generation, int processId, long promptSequenceAtAdmission, DateTime startedAt)
    {
        public Guid RequestId { get; } = requestId;
        public int Generation { get; } = generation;
        public int ProcessId { get; } = processId;
        public long PromptSequenceAtAdmission { get; } = promptSequenceAtAdmission;
        public DateTime StartedAt { get; } = startedAt;
        public long ObservedPromptSequence { get; set; }
        public bool Submitted { get; set; }
        public bool InterruptRequested { get; set; }
    }

    private async Task WriteInputCoreAsync(string data, CancellationToken cancellationToken, ConPtyProcess? expectedConPty = null, int? expectedGeneration = null,
        Guid? expectedStructuredRequestId = null, Guid? expectedRuntimeSessionId = null, long? expectedRuntimeGeneration = null,
        bool shutdownKeyPress = false, bool finalProcessExitCommand = false)
    {
        // Capture the transport boundary for an actual ETX write. This is diagnostic
        // only; neither admission nor the ConPTY write waits on the trace channel.
        var isInterruptSignal = data.Length == 1 && data[0] == '\u0003';
        var traceInterrupt = DeveloperDiagnostics.IsEnabled && isInterruptSignal;
        var interruptAdmittedAt = traceInterrupt ? Stopwatch.GetTimestamp() : 0;
        var interruptAdmittedUtc = traceInterrupt ? DateTimeOffset.UtcNow : default;
        var interruptTransportId = traceInterrupt ? Guid.NewGuid() : Guid.Empty;
        var interruptOperationId = traceInterrupt ? DeveloperDiagnostics.CurrentOperationId : null;
        ConPtyProcess conPty;
        int generation;
        Guid runtimeSessionIdentity;
        long? runtimeGeneration;
        Guid? correlatedInterruptRequestId = null;
        TaskCompletionSource? correlatedInterruptSettled = null;
        var duplicateStructuredInterrupt = false;
        PsesLanguageServiceClient? languageServiceClient = null;
        var mayCancelActiveConsoleCommand = false;
        lock (_syncRoot)
        {
            conPty = expectedConPty ?? _conPty ?? throw new InvalidOperationException("PSES host is not running.");
            generation = expectedGeneration ?? _generation;
            if (!ReferenceEquals(_conPty, conPty) || generation != _generation ||
                (_shutdownRequested && !shutdownKeyPress && !finalProcessExitCommand) || _sessionFaulted || conPty.HasExited ||
                (shutdownKeyPress && (!_shutdownRequested || !ReferenceEquals(expectedConPty, conPty) ||
                    expectedGeneration != generation || data != "p" || HasActiveDebuggerOwnershipLocked())) ||
                (finalProcessExitCommand && (!_shutdownRequested || !ReferenceEquals(expectedConPty, conPty) ||
                    expectedGeneration != generation || data != "exit\r" || HasActiveDebuggerOwnershipLocked())))
                throw new InvalidOperationException("The authoritative PSES session changed before the input write was admitted.");
            runtimeSessionIdentity = _runtimeSessionIdentity;
            runtimeGeneration = _runtimeGeneration;
            if (expectedStructuredRequestId is { } expectedRequestId &&
                (_activeStructuredRequestId != expectedRequestId ||
                 _structuredInterruptReservationRequestId != expectedRequestId ||
                 !_activeStructuredRequestDispatched || _activeStructuredRequestCompletionObserved ||
                 _runtimeSessionIdentity != expectedRuntimeSessionId || _runtimeGeneration != expectedRuntimeGeneration ||
                 _generation != expectedGeneration ||
                 HasActiveDebuggerOwnershipLocked()))
                throw new InvalidOperationException("The request-correlated structured interrupt no longer owns this ConPTY input write.");
            if (isInterruptSignal && _activeStructuredRequestId is { } activeRequestId &&
                expectedStructuredRequestId is null &&
                _activeStructuredRequestDispatched && !_activeStructuredRequestCompletionObserved &&
                !HasActiveDebuggerOwnershipLocked())
            {
                if (_structuredInterruptReservationRequestId == activeRequestId)
                {
                    duplicateStructuredInterrupt = true;
                }
                else if (!_structuredInterruptReservationRequestId.HasValue)
                {
                    correlatedInterruptRequestId = activeRequestId;
                    correlatedInterruptSettled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _structuredInterruptReservationRequestId = activeRequestId;
                    _structuredInterruptReservationSettled = correlatedInterruptSettled;
                }
            }
            mayCancelActiveConsoleCommand = isInterruptSignal && expectedStructuredRequestId is null &&
                correlatedInterruptRequestId is null && _activeStructuredRequestId is null &&
                !_shutdownRequested && !HasActiveDebuggerOwnershipLocked();
            if (mayCancelActiveConsoleCommand)
            {
                languageServiceClient = _languageServiceClient;
            }
        }
        if (duplicateStructuredInterrupt)
        {
            DeveloperDiagnostics.LogInfo("PSESBridge", "Duplicate native Ctrl+C was coalesced with the request's reserved structured interrupt.", new Dictionary<string, object?>
            {
                ["requestId"] = _activeStructuredRequestId,
                ["terminalGeneration"] = generation,
                ["processId"] = conPty.ProcessId,
                ["nativeSignalWritten"] = false,
                ["contentOmitted"] = true
            });
            return;
        }

        var terminalInputGateAcquired = false;
        InputOutputProbe? inputProbe = null;
        byte[] bytes = Array.Empty<byte>();
        try
        {
            if (correlatedInterruptRequestId is { } capturedRequestId)
            {
                PsesEditorExecutionBridgeClient? bridgeClient;
                lock (_syncRoot)
                    bridgeClient = _editorBridgeClient;

                var cancellationDispatched = bridgeClient is not null &&
                    await bridgeClient.FlushCancellationDispatchAsync(capturedRequestId).ConfigureAwait(false);
                DeveloperDiagnostics.LogInfo("PSESBridge", "Keyboard Ctrl+C cancellation dispatch was flushed for its captured structured request before native ETX.",
                    new Dictionary<string, object?>
                    {
                        ["requestId"] = capturedRequestId,
                        ["runtimeSessionId"] = runtimeSessionIdentity,
                        ["runtimeGeneration"] = runtimeGeneration,
                        ["terminalGeneration"] = generation,
                        ["processId"] = conPty.ProcessId,
                        ["brokerCancellationFlushed"] = cancellationDispatched,
                        ["contentOmitted"] = true
                    });
            }

            bytes = Encoding.UTF8.GetBytes(data);
            await _terminalInputGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            terminalInputGateAcquired = true;
            var interruptGateAcquiredAt = traceInterrupt ? Stopwatch.GetTimestamp() : 0;
            lock (_syncRoot)
            {
                if (!ReferenceEquals(_conPty, conPty) || generation != _generation ||
                    (_shutdownRequested && !shutdownKeyPress && !finalProcessExitCommand) || _sessionFaulted || conPty.HasExited ||
                    (shutdownKeyPress && (!_shutdownRequested || !ReferenceEquals(expectedConPty, conPty) ||
                        expectedGeneration != generation || data != "p" || HasActiveDebuggerOwnershipLocked())) ||
                    (finalProcessExitCommand && (!_shutdownRequested || !ReferenceEquals(expectedConPty, conPty) ||
                        expectedGeneration != generation || data != "exit\r" || HasActiveDebuggerOwnershipLocked())))
                    throw new InvalidOperationException("The authoritative PSES session changed while the input write was waiting for admission.");
                if (correlatedInterruptRequestId is { } requestId &&
                    (_activeStructuredRequestId != requestId ||
                     _structuredInterruptReservationRequestId != requestId ||
                     !_activeStructuredRequestDispatched ||
                     _activeStructuredRequestCompletionObserved || _runtimeSessionIdentity != runtimeSessionIdentity ||
                     _runtimeGeneration != runtimeGeneration || _generation != generation ||
                     conPty.ProcessId != ProcessId || HasActiveDebuggerOwnershipLocked()))
                    throw new InvalidOperationException("The structured request changed while native Ctrl+C was waiting for input admission.");
                if (expectedStructuredRequestId is { } expectedRequestId &&
                    (_activeStructuredRequestId != expectedRequestId ||
                     _structuredInterruptReservationRequestId != expectedRequestId ||
                     !_activeStructuredRequestDispatched || _activeStructuredRequestCompletionObserved ||
                     _runtimeSessionIdentity != expectedRuntimeSessionId || _runtimeGeneration != expectedRuntimeGeneration ||
                     _generation != generation || conPty.ProcessId != expectedConPty!.ProcessId ||
                     HasActiveDebuggerOwnershipLocked()))
                    throw new InvalidOperationException("The structured request changed while its native interrupt was waiting for input admission.");
                if (isInterruptSignal && correlatedInterruptRequestId is null &&
                    expectedStructuredRequestId is null &&
                    _activeStructuredRequestId is { } activeRequestId &&
                    _structuredInterruptReservationRequestId == activeRequestId)
                {
                    // The toolbar operation already owns the request-correlated ETX.
                    return;
                }
                mayCancelActiveConsoleCommand = mayCancelActiveConsoleCommand &&
                    _activeStructuredRequestId is null && !_shutdownRequested && !HasActiveDebuggerOwnershipLocked();
                if (DeveloperDiagnostics.IsEnabled && (data.Contains('\r') || data.Contains('\n')))
                {
                    inputProbe = new InputOutputProbe(DeveloperDiagnostics.CurrentOperationId, generation, conPty.ProcessId, Stopwatch.GetTimestamp());
                    _pendingInputOutputProbe = inputProbe;
                }
            }
            var activeConsoleCommandCancellationAccepted = mayCancelActiveConsoleCommand && languageServiceClient is not null &&
                await languageServiceClient.TryCancelActiveConsoleCommandAsync(cancellationToken).ConfigureAwait(false);
            if (activeConsoleCommandCancellationAccepted)
            {
                DeveloperDiagnostics.LogInfo("PSESBridge", "Active console pipeline cancellation was accepted by the matching PSES REPL command before native ETX was forwarded to the interactive host.",
                    new Dictionary<string, object?>
                    {
                        ["sessionGeneration"] = generation,
                        ["processId"] = conPty.ProcessId,
                        ["nativeSignalWritten"] = true,
                        ["activeConsoleCommandCancellationAccepted"] = true,
                        ["contentOmitted"] = true
                    });
            }
            DeveloperDiagnostics.LogInfo(
                "Phase2CProof",
                "PSES-owned ConPTY write attempted.",
                new Dictionary<string, object?>
                {
                    ["characterCount"] = data.Length,
                    ["byteCount"] = bytes.Length,
                    ["sessionGeneration"] = _generation,
                    ["processId"] = ProcessId,
                    ["processAlive"] = !conPty.HasExited,
                    ["contentOmitted"] = true
                });
            var interruptWriteStartedAt = traceInterrupt ? Stopwatch.GetTimestamp() : 0;
            await conPty.Input.WriteAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
            await conPty.Input.FlushAsync(cancellationToken).ConfigureAwait(false);
            if (traceInterrupt)
            {
                var interruptFlushedAt = Stopwatch.GetTimestamp();
                DeveloperDiagnostics.LogCriticalForensic("PSES", "ConPtyInterruptSubmitted",
                    "ETX was flushed to the authoritative ConPTY input pipe.",
                    new Dictionary<string, object?>
                    {
                        ["transportId"] = interruptTransportId,
                        ["operationId"] = interruptOperationId,
                        ["admittedUtc"] = interruptAdmittedUtc,
                        ["sessionGeneration"] = generation,
                        ["processId"] = conPty.ProcessId,
                        ["inputGateWaitMilliseconds"] = Stopwatch.GetElapsedTime(interruptAdmittedAt, interruptGateAcquiredAt).TotalMilliseconds,
                        ["preWriteMilliseconds"] = Stopwatch.GetElapsedTime(interruptGateAcquiredAt, interruptWriteStartedAt).TotalMilliseconds,
                        ["writeAndFlushMilliseconds"] = Stopwatch.GetElapsedTime(interruptWriteStartedAt, interruptFlushedAt).TotalMilliseconds,
                        ["admissionToFlushMilliseconds"] = Stopwatch.GetElapsedTime(interruptAdmittedAt, interruptFlushedAt).TotalMilliseconds,
                        ["contentOmitted"] = true
                    });
            }
            DeveloperDiagnostics.LogInfo(
                "Phase2CProof",
                "PSES-owned ConPTY write flushed successfully.",
                new Dictionary<string, object?>
                {
                    ["characterCount"] = data.Length,
                    ["byteCount"] = bytes.Length,
                    ["sessionGeneration"] = _generation,
                    ["processId"] = ProcessId,
                    ["processAliveAfterFlush"] = !conPty.HasExited
                });
        }
        catch (Exception ex)
        {
            lock (_syncRoot)
            {
                if (ReferenceEquals(_pendingInputOutputProbe, inputProbe)) _pendingInputOutputProbe = null;
            }
            DeveloperDiagnostics.LogException(
                "Phase2CProof",
                ex,
                "PSES-owned input dispatch, admission, write or flush failed.",
                new Dictionary<string, object?>
                {
                    ["characterCount"] = data.Length,
                    ["byteCount"] = bytes.Length,
                    ["sessionGeneration"] = _generation,
                    ["processId"] = ProcessId,
                    ["contentOmitted"] = true
                });
            throw;
        }
        finally
        {
            try
            {
                if (terminalInputGateAcquired)
                    _terminalInputGate.Release();
            }
            finally
            {
                if (correlatedInterruptRequestId is { } requestId && correlatedInterruptSettled is not null)
                {
                    lock (_syncRoot)
                    {
                        if (_structuredInterruptReservationRequestId == requestId)
                        {
                            _structuredInterruptReservationRequestId = null;
                            _structuredInterruptReservationSettled = null;
                        }
                    }
                    correlatedInterruptSettled.TrySetResult();
                }
            }
        }
    }

    private async Task ReadStreamAsync(ConPtyProcess owner, Stream stream, ExecutionOutputStreamKind kind, int generation, BoundedStartupCapture capture)
    {
        var buffer = new byte[8192];
        var decoder = new StreamingUtf8Decoder();
        try
        {
            while (true)
            {
                var count = await stream.ReadAsync(buffer).ConfigureAwait(false);
                if (count == 0) break;
                var performanceReadId = PerformanceTrace.IsEnabled
                    ? Interlocked.Increment(ref _nextPerformanceReadId)
                    : 0;
                CaptureRawConPtyBytes(buffer, count, generation, owner.ProcessId, kind);
                var text = decoder.Decode(buffer, count);
                if (text.Length == 0) continue;
                if (performanceReadId != 0)
                    TerminalOutputCorrelationTrace.RecordRawRead(generation, text, performanceReadId);
                var cursorVisibility = ObserveCursorVisibility(text, generation);
                ResizeForensicsTrace.Record(
                    $"PsesReceive.{kind}",
                    generation,
                    text,
                    processId: ProcessId,
                    file: "pses-fingerprints.jsonl");
                capture.Append(text);
                if (cursorVisibility.HasValue)
                {
                    try { CursorVisibilityChanged?.Invoke(generation, cursorVisibility.Value); } catch { }
                }
                var promptBoundaryObserved = ObservePromptBoundaryCore(text, generation, out var promptCandidateObserved);
                Guid? activeRequestId;
                bool cursorVisibleNow;
                lock (_syncRoot)
                {
                    activeRequestId = _activeStructuredEchoFilter?.RequestId;
                    cursorVisibleNow = _cursorVisible;
                }
                var frameDiagnostic = _promptFrameDiagnostics.Record(buffer.AsSpan(0, count), generation,
                    activeRequestId, promptCandidateObserved, promptBoundaryObserved,
                    promptBoundaryObserved ? "accepted-by-existing-predicate" : promptCandidateObserved ? "candidate-rejected-by-boundary-predicate" : "no-prompt-candidate",
                    cursorVisibleNow, promptBoundaryObserved);
                if (promptCandidateObserved || frameDiagnostic.CsiSpannedFrames)
                {
                    DeveloperDiagnostics.LogInfo("PSES", "ConPTY prompt frame/control-sequence observation.", new Dictionary<string, object?>
                    {
                        ["frameSequence"] = frameDiagnostic.Sequence,
                        ["utc"] = frameDiagnostic.Utc,
                        ["sessionGeneration"] = generation,
                        ["requestId"] = activeRequestId,
                        ["byteCount"] = count,
                        ["csiStarted"] = frameDiagnostic.CsiStarted,
                        ["csiEnded"] = frameDiagnostic.CsiEnded,
                        ["csiSpannedFrames"] = frameDiagnostic.CsiSpannedFrames,
                        ["pendingControlSequence"] = frameDiagnostic.PendingControlSequence,
                        ["sequenceTypes"] = frameDiagnostic.SequenceTypes,
                        ["controlHex"] = frameDiagnostic.ControlHex,
                        ["promptCandidate"] = promptCandidateObserved,
                        ["promptAccepted"] = promptBoundaryObserved,
                        ["cursorVisible"] = cursorVisibleNow,
                        ["authoritative"] = false
                    });
                }
                if (promptBoundaryObserved && !_providerPromptSignalAvailable)
                {
                    ObservePromptReady(generation, text);
                }
                // Finish native prompt/parser and request-readiness observation before
                // invoking application presentation subscribers. The visible-output
                // transformation remains source ordered, but renderer backpressure must
                // never delay this decoded read's backend readiness transition.
                await PublishOutputAsync(kind, generation, text, performanceReadId).ConfigureAwait(false);
            }
            var trailingText = decoder.Flush();
            if (trailingText.Length > 0)
            {
                capture.Append(trailingText);
                await PublishOutputAsync(kind, generation, trailingText).ConfigureAwait(false);
            }
        }
        catch (ObjectDisposedException ex)
        {
            if (!IsExpectedTeardown(owner, generation)) OnOutputTransportFault(owner, generation, ex);
        }
        catch (IOException ex)
        {
            OnOutputTransportFault(owner, generation, ex);
        }
    }

    private bool ObservePromptBoundary(string text, int generation)
        => ObservePromptBoundaryCore(text, generation, out _);

    private bool ObservePromptBoundaryCore(string text, int generation, out bool promptCandidateObserved)
    {
        // Write-Progress can move the cursor to column one before PSReadLine
        // prints the next prompt without emitting a newline in the raw stream.
        lock (_syncRoot)
        {
            promptCandidateObserved = false;
            if (generation != _generation || _shutdownRequested || _sessionFaulted)
            {
                return false;
            }

            // Normalize the accumulated raw stream, not each ConPTY read in
            // isolation: ANSI CSI sequences and prompt text can split at any byte.
            _promptAnsiCarry += text;
            if (_promptAnsiCarry.Length > 2048) _promptAnsiCarry = _promptAnsiCarry[^2048..];
            var normalized = AnsiSequenceRegex.Replace(CursorColumnOneRegex.Replace(_promptAnsiCarry, "\n"), string.Empty)
                .Replace('\r', '\n');
            _promptRecognitionBuffer = normalized.Length > 1024 ? normalized[^1024..] : normalized;

            promptCandidateObserved = PromptCandidateRegex.IsMatch(_promptRecognitionBuffer);
            var boundaryObserved = PromptBoundaryRegex.IsMatch(_promptRecognitionBuffer);
            if (boundaryObserved)
            {
                // The next read must not reclassify this accepted prompt as a
                // fresh prompt for an interactive request admitted afterward.
                _promptAnsiCarry = string.Empty;
                _promptRecognitionBuffer = string.Empty;
            }

            return boundaryObserved;
        }
    }

    private bool? ObserveCursorVisibility(string text, int generation)
    {
        lock (_syncRoot)
        {
            if (generation != _generation || _shutdownRequested || _sessionFaulted) return null;
            var scan = _cursorVisibilitySequenceTail + text;
            var show = scan.LastIndexOf("\u001b[?25h", StringComparison.Ordinal);
            var hide = scan.LastIndexOf("\u001b[?25l", StringComparison.Ordinal);
            _cursorVisibilitySequenceTail = scan.Length > 5 ? scan[^5..] : scan;
            if (show < 0 && hide < 0) return null;
            _cursorVisible = show > hide;
            return _cursorVisible;
        }
    }

    private void StartRawConPtyCapture(int generation, int processId)
    {
        var directory = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_RAW_CONPTY_CAPTURE_DIR");
        if (string.IsNullOrWhiteSpace(directory)) return;

        try
        {
            Directory.CreateDirectory(directory);
            _rawConPtyCorrelationId = Guid.NewGuid();
            var stem = $"{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss_fff}_g{generation}_p{processId}_{_rawConPtyCorrelationId:N}";
            _rawConPtyCapture = new FileStream(Path.Combine(directory, $"{stem}_Raw_ConPTY_Output.bin"), FileMode.CreateNew, FileAccess.Write, FileShare.Read, 8192, FileOptions.WriteThrough);
            _rawConPtyMetadata = new StreamWriter(new FileStream(Path.Combine(directory, $"{stem}_Raw_ConPTY_Boundaries.jsonl"), FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough), new UTF8Encoding(false)) { AutoFlush = true };
            _rawConPtyOffset = 0;
            DeveloperDiagnostics.LogInfo("PSES", "Raw ConPTY capture enabled at the pre-decode boundary.", new Dictionary<string, object?>
            {
                ["captureDirectory"] = DeveloperDiagnostics.SanitizePath(directory),
                ["correlationId"] = _rawConPtyCorrelationId,
                ["generation"] = generation,
                ["processId"] = processId,
                ["binaryCaptureBeforeDecode"] = true
            });
        }
        catch (Exception ex)
        {
            StopRawConPtyCapture();
            DeveloperDiagnostics.LogException("PSES", ex, "Raw ConPTY capture could not be enabled; normal transport is unaffected.", new Dictionary<string, object?>
            {
                ["captureDirectory"] = DeveloperDiagnostics.SanitizePath(directory),
                ["generation"] = generation,
                ["processId"] = processId
            });
        }
    }

    private void CaptureRawConPtyBytes(byte[] buffer, int count, int generation, int processId, ExecutionOutputStreamKind kind)
    {
        try
        {
            lock (_syncRoot)
            {
                if (_rawConPtyCapture is null || _rawConPtyMetadata is null) return;
                var offset = _rawConPtyOffset;
                _rawConPtyCapture.Write(buffer, 0, count);
                _rawConPtyCapture.Flush();
                _rawConPtyOffset += count;
                _rawConPtyMetadata.WriteLine(JsonSerializer.Serialize(new
                {
                    correlationId = _rawConPtyCorrelationId,
                    monotonicTimestamp = Stopwatch.GetTimestamp(),
                    utc = DateTimeOffset.UtcNow,
                    generation,
                    processId,
                    stream = kind.ToString(),
                    offset,
                    length = count
                }));
            }
        }
        catch (Exception ex)
        {
            DeveloperDiagnostics.LogException("PSES", ex, "Raw ConPTY capture write failed; normal transport is unaffected.", new Dictionary<string, object?>
            {
                ["correlationId"] = _rawConPtyCorrelationId,
                ["generation"] = generation,
                ["processId"] = processId,
                ["byteCount"] = count
            });
            StopRawConPtyCapture();
        }
    }

    private void StopRawConPtyCapture()
    {
        try { _rawConPtyMetadata?.Dispose(); } catch { }
        try { _rawConPtyCapture?.Dispose(); } catch { }
        _rawConPtyMetadata = null;
        _rawConPtyCapture = null;
        _rawConPtyOffset = 0;
        _rawConPtyCorrelationId = Guid.Empty;
    }

    private async Task LoadSessionDetailsAsync(string path, Process process, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        Exception? lastReadFailure = null;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited) throw new InvalidOperationException($"PSES exited before publishing session details (exit code {process.ExitCode}).");

            if (File.Exists(path))
            {
                try
                {
                    LoadSessionDetails(File.ReadAllText(path));
                    return;
                }
                catch (IOException exception)
                {
                    lastReadFailure = exception;
                }
                catch (JsonException exception)
                {
                    lastReadFailure = exception;
                }
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        if (lastReadFailure is not null)
            throw new TimeoutException("PSES session details did not become readable and complete within 30 seconds.", lastReadFailure);
        throw new TimeoutException("PSES did not publish session details within 30 seconds.");
    }

    private void LoadSessionDetails(string content)
    {
        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;
        _languageServicePipeName = ReadString(root, "languageServicePipeName", "languageServicePipe");
        _debugServicePipeName = ReadString(root, "debugServicePipeName", "debugServicePipe");
        if (string.IsNullOrWhiteSpace(_debugServicePipeName) &&
            string.Equals(ReadString(root, "debugServiceTransport"), "NamedPipe", StringComparison.OrdinalIgnoreCase))
        {
            _debugServicePipeName = ReadString(root, "debugServicePipeName");
        }
    }

    private static string? ReadString(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                return value.GetString();
        }
        return null;
    }

    private static string ResolvePsesRoot()
    {
        var configured = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);
        var packagedRoot = Path.Combine(AppContext.BaseDirectory, "PSES");
        if (File.Exists(Path.Combine(packagedRoot, "PowerShellEditorServices", "Start-EditorServices.ps1")))
        {
            var packageFullName = PsesPackageRuntimeStager.TryGetCurrentPackageFullName();
            if (packageFullName is null &&
                string.Equals(Directory.GetParent(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))?.Name,
                    "WindowsApps", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("PSES is installed in WindowsApps but Windows package identity is unavailable. Check the package installation and restart ScriptDesk.");
            return packageFullName is null
                ? packagedRoot
                : PsesPackageRuntimeStager.Stage(packagedRoot, packageFullName,
                    PsesPackageRuntimeStager.ResolveExternalProcessDataRoot());
        }
        throw new DirectoryNotFoundException("The supported PSES 4.7.0 bundle is missing from the application directory. Repair or reinstall PS7 ScriptDesk.");
    }

    private static void ValidateEditorBridgeRuntime(string root)
    {
        if (!PsesEditorBridgeRuntimeContract.TryValidate(root, out var identity))
            throw new InvalidOperationException("The selected PSES runtime does not match the private PSES bridge runtime contract and assembly hash contract.");
        DeveloperDiagnostics.LogInfo("PSESBridge", "PRIVATE_RUNTIME_IDENTITY_VERIFIED.", new Dictionary<string, object?>
        {
            ["identity"] = identity
        });
    }

    internal static IReadOnlyList<string> BuildArguments(string root, string startScript, string sessionDetailsPath, string logDirectory, string hostVersion)
    {
        var arguments = new List<string>
        {
            // PSES owns an interactive console REPL.  -NonInteractive makes the
            // PowerShell host reject console input even when the child is attached
            // to a valid ConPTY, which surfaces downstream as invalid-handle/readline
            // failures.  Keep the launch contract interactive, as the maintained
            // VS Code PSES host does.
            "-NoLogo", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", startScript,
            "-HostName", "Visual Studio Code Host", "-HostProfileId", "PS7ScriptDesk", "-HostVersion", hostVersion,
            "-BundledModulesPath", root, "-EnableConsoleRepl", "-SessionDetailsPath", sessionDetailsPath,
            "-LogPath", logDirectory, "-LogLevel", DeveloperDiagnostics.IsEnabled ? "Debug" : "Warning"
        };
        return arguments;
    }

    internal static string ResolvePsesHostVersion()
    {
        var configured = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_HOST_VERSION");
        return string.IsNullOrWhiteSpace(configured) ? FallbackPsesHostVersion : configured;
    }

    private static async Task DrainStartupStreamsAsync(Task stdoutTask)
    {
        try { await stdoutTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch { }
    }

    private static void LogStartupFailure(Process process, DateTimeOffset startedAtUtc, string sessionDetailsPath, string logDirectory, IReadOnlyList<string> arguments, BoundedStartupCapture stdout, BoundedStartupCapture stderr, Exception failure)
    {
        DateTimeOffset? exitAtUtc = null;
        int? exitCode = null;
        try
        {
            if (process.HasExited)
            {
                exitAtUtc = DateTimeOffset.UtcNow;
                exitCode = process.ExitCode;
            }
        }
        catch { }

        DeveloperDiagnostics.LogException("PSES", failure, "PSES-owned interactive session startup failed with bounded launch evidence.", new Dictionary<string, object?>
        {
            ["executable"] = DeveloperDiagnostics.SanitizePath(process.StartInfo.FileName),
            ["arguments"] = arguments.Select(DeveloperDiagnostics.SanitizePreview).ToArray(),
            ["workingDirectory"] = DeveloperDiagnostics.SanitizePath(process.StartInfo.WorkingDirectory),
            ["sessionDetailsPath"] = DeveloperDiagnostics.SanitizePath(sessionDetailsPath),
            ["logDirectory"] = DeveloperDiagnostics.SanitizePath(logDirectory),
            ["psesLogPath"] = DeveloperDiagnostics.SanitizePath(ResolvePsesLogPath(logDirectory)),
            ["processId"] = SafeProcessId(process),
            ["startTimestampUtc"] = startedAtUtc,
            ["exitTimestampUtc"] = exitAtUtc,
            ["exitCode"] = exitCode,
            ["sessionDetailsAppeared"] = File.Exists(sessionDetailsPath),
            ["stdoutPreview"] = stdout.GetPreview(),
            ["stderrPreview"] = stderr.GetPreview(),
            ["stdoutLengthCapped"] = stdout.IsCapped,
            ["stderrLengthCapped"] = stderr.IsCapped
        });
    }

    private static int? SafeProcessId(Process process)
    {
        try { return process.Id; } catch { return null; }
    }

    private static string? ResolvePsesLogPath(string logDirectory)
    {
        try
        {
            return Directory.Exists(logDirectory)
                ? Directory.EnumerateFiles(logDirectory, "*", SearchOption.TopDirectoryOnly)
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault()
                : null;
        }
        catch { return null; }
    }

    private static void PreservePipeForensicsArtifacts(string sessionDetailsPath, string logDirectory)
    {
        var destination = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PIPE_FORENSICS_DIR");
        if (string.IsNullOrWhiteSpace(destination)) return;
        try
        {
            Directory.CreateDirectory(destination);
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
            if (File.Exists(sessionDetailsPath))
                File.Copy(sessionDetailsPath, Path.Combine(destination, $"{stamp}_PSES_session.json"), overwrite: true);
            if (Directory.Exists(logDirectory))
            {
                foreach (var file in Directory.EnumerateFiles(logDirectory, "*", SearchOption.TopDirectoryOnly))
                    File.Copy(file, Path.Combine(destination, $"{stamp}_PSES_{Path.GetFileName(file)}"), overwrite: true);
            }
        }
        catch
        {
            // Forensic preservation is opt-in and must never alter startup cleanup.
        }
    }

    private sealed class BoundedStartupCapture
    {
        private readonly int _limit;
        private readonly StringBuilder _buffer = new();
        private readonly object _syncRoot = new();
        public BoundedStartupCapture(int limit) => _limit = limit;
        public bool IsCapped { get; private set; }
        public void Append(string text)
        {
            lock (_syncRoot)
            {
                if (_buffer.Length >= _limit) { IsCapped = true; return; }
                var remaining = _limit - _buffer.Length;
                if (text.Length > remaining) { _buffer.Append(text.AsSpan(0, remaining)); IsCapped = true; }
                else _buffer.Append(text);
            }
        }
        public string GetPreview()
        {
            lock (_syncRoot) return DeveloperDiagnostics.SanitizePreview(_buffer.ToString(), _limit);
        }
    }

    private void OnProcessExited(ConPtyProcess owner, int generation)
    {
        bool expectedShutdown;
        lock (_syncRoot)
        {
            if (!ReferenceEquals(_conPty, owner) || generation != _generation)
            {
                DeveloperDiagnostics.LogInfo("PSES", "Ignored stale PSES process-exit callback.", new Dictionary<string, object?>
                {
                    ["callbackGeneration"] = generation,
                    ["activeGeneration"] = _generation,
                    ["processId"] = owner.ProcessId
                });
                return;
            }
            expectedShutdown = _shutdownRequested;
            if (!expectedShutdown) _sessionFaulted = true;
        }

        DeveloperDiagnostics.LogInfo(
            "PSES",
            expectedShutdown
                ? "PSES-owned process exited during requested shutdown; unexpected-session recovery suppressed."
                : "PSES-owned process exited unexpectedly; session termination notification published.",
            new Dictionary<string, object?>
            {
                ["processId"] = ProcessId,
                ["expectedShutdown"] = expectedShutdown,
                ["sessionGeneration"] = _generation
            });

        if (expectedShutdown)
        {
            return;
        }

        if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
            ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("PsesSessionTerminated",
                TerminalGeneration: generation, ProcessId: owner.ProcessId, EventSource: "PSES/ConPTY",
                EventType: "PowerShellProcessTerminated", EventOutcome: "Terminated",
                CorrelationConfidence: "GlobalObservation"));
        PublishExecutionTarget(CurrentExecutionTarget with { IsVerified = false }, generation);
        try { SessionTerminated?.Invoke(); } catch { }
    }

    private void OnLanguageServiceFaulted(PsesLanguageServiceClient client, int generation, Exception exception)
    {
        bool publish;
        bool expectedGracefulShutdownClosure;
        lock (_syncRoot)
        {
            if (!ReferenceEquals(_languageServiceClient, client) || generation != _generation)
            {
                DeveloperDiagnostics.LogInfo("PSES", "Ignored stale PSES language-service fault callback.", new Dictionary<string, object?>
                {
                    ["callbackGeneration"] = generation,
                    ["activeGeneration"] = _generation,
                    ["clientGeneration"] = client.SessionGeneration
                });
                return;
            }
            expectedGracefulShutdownClosure = _shutdownRequested && client.GracefulExitNotificationInFlight;
            publish = !_shutdownRequested && !_sessionFaulted;
            if (!expectedGracefulShutdownClosure)
                _sessionFaulted = true;
        }

        if (expectedGracefulShutdownClosure)
        {
            DeveloperDiagnostics.LogInfo("PSES", "Language-service transport closed during the generation-bound graceful LSP exit sequence; session fault protection remains active until teardown completes.", new Dictionary<string, object?>
            {
                ["sessionGeneration"] = generation,
                ["processId"] = ProcessId,
                ["gracefulExitNotificationInFlight"] = true
            });
            return;
        }

        DeveloperDiagnostics.LogException("PSES", exception, "PSES language-service transport fault invalidated the authoritative session generation.", new Dictionary<string, object?>
        {
            ["sessionGeneration"] = _generation,
            ["processId"] = ProcessId,
            ["replacementAllowed"] = false
        });
        if (publish)
        {
            if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("PsesSessionTerminated",
                    TerminalGeneration: generation, ProcessId: ProcessId, EventSource: "PSES/LSP",
                    EventType: "LanguageServiceSessionTerminated", EventOutcome: "Faulted",
                    CorrelationConfidence: "GlobalObservation"));
            PublishExecutionTarget(CurrentExecutionTarget with { IsVerified = false }, generation);
            try { SessionTerminated?.Invoke(); } catch { }
            _ = RecoverFromLanguageServiceFaultAsync();
        }
    }

    private async Task RecoverFromLanguageServiceFaultAsync()
    {
        try
        {
            await ShutdownAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DeveloperDiagnostics.LogException("PSES", ex, "Automatic cleanup after a language-service transport fault failed; manual restart may be required.", new Dictionary<string, object?>
            {
                ["sessionGeneration"] = _generation,
                ["processId"] = ProcessId
            });
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PsesOwnedInteractiveSessionService));
    }

    private async ValueTask PublishOutputAsync(ExecutionOutputStreamKind kind, int generation, string text, long performanceReadId = 0)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        Action<ExecutionOutputRecord>? onOutput;
        string visibleText;
        InputOutputProbe? inputProbe;
        try
        {
            var preFilterHandlers = OutputObservedBeforeDisplayFiltering;
            if (preFilterHandlers is not null)
            {
                foreach (Action<int, string> handler in preFilterHandlers.GetInvocationList())
                {
                    try { handler(generation, text); }
                    catch (Exception ex)
                    {
                        DeveloperDiagnostics.LogException("PSES", ex, "Pre-filter output observer failed.", new Dictionary<string, object?>
                        {
                            ["sessionGeneration"] = generation,
                            ["processId"] = ProcessId,
                            ["textLength"] = text.Length,
                            ["contentOmitted"] = true
                        });
                    }
                }
            }
        }
        catch { /* Diagnostics and observers must not disrupt terminal output. */ }
        lock (_syncRoot)
        {
            if (_shutdownRequested || generation != _generation || _sessionFaulted)
            {
                DeveloperDiagnostics.LogInfo("PSES", "Rejected stale authoritative PSES output.", new Dictionary<string, object?>
                {
                    ["outputGeneration"] = generation,
                    ["activeGeneration"] = _generation,
                    ["textLength"] = text.Length
                });
                return;
            }
            onOutput = _onOutput;
            visibleText = _activeStructuredExecutionState is { } executionState
                ? _activeStructuredEchoFilter is { } echoFilter
                    ? FilterAndTraceEcho(echoFilter, generation, string.Concat(executionState.Process(text)))
                    : string.Concat(executionState.Process(text))
                : _activeStructuredEchoFilter is { } directEchoFilter
                    ? FilterAndTraceEcho(directEchoFilter, generation, text)
                    : text;
            inputProbe = _pendingInputOutputProbe is { } pending && pending.Generation == generation
                ? pending
                : null;
            if (inputProbe is not null) _pendingInputOutputProbe = null;
        }
        if (inputProbe is not null)
        {
            DeveloperDiagnostics.LogInfo("PSES", "First ConPTY output observed after an Enter-bearing input write; temporal ordering does not prove command consumption.", new Dictionary<string, object?>
            {
                ["inputOperationId"] = inputProbe.OperationId,
                ["sessionGeneration"] = generation,
                ["processId"] = inputProbe.ProcessId,
                ["elapsedAfterInputAttemptMs"] = Stopwatch.GetElapsedTime(inputProbe.StartedAt).TotalMilliseconds,
                ["rawOutputLength"] = text.Length,
                ["visibleOutputLength"] = visibleText.Length,
                ["contentOmitted"] = true
            });
        }
        if (performanceReadId != 0)
            TerminalOutputCorrelationTrace.Record(
                "PsesPostFilterAcceptance",
                generation,
                visibleText,
                readId: performanceReadId,
                chunkId: performanceReadId);
        await PublishVisibleOutputAsync(kind, generation, visibleText).ConfigureAwait(false);
    }

    private async ValueTask PublishVisibleOutputAsync(ExecutionOutputStreamKind kind, int generation, string visibleText)
    {
        if (string.IsNullOrEmpty(visibleText)) return;
        Func<int, ExecutionOutputStreamKind, string, ValueTask>? transportOwner;
        bool transportAlreadyDegraded;
        lock (_syncRoot)
        {
            if (_shutdownRequested || generation != _generation || _sessionFaulted) return;
            transportOwner = _visibleOutputPublishingAsync;
            transportAlreadyDegraded = _visibleOutputPublishingFailedGeneration == generation;
        }

        if (transportAlreadyDegraded)
        {
            PublishExecutionOutputRecord(kind, generation, visibleText);
            return;
        }
        if (transportOwner is not null)
        {
            try
            {
                await transportOwner(generation, kind, visibleText).ConfigureAwait(false);
                PublishExecutionOutputRecord(kind, generation, visibleText);
                return;
            }
            catch (Exception ex)
            {
                // The callback may have partially admitted or rendered this chunk before it
                // failed. Never replay it through the legacy path; quarantine presentation
                // for this PSES generation while leaving the shared session alive.
                lock (_syncRoot)
                {
                    if (generation == _generation)
                        _visibleOutputPublishingFailedGeneration = generation;
                }
                DeveloperDiagnostics.LogException("PSES", ex,
                    "Awaitable visible-output transport failed; presentation is quarantined for this PSES generation.",
                    new Dictionary<string, object?>
                    {
                        ["sessionGeneration"] = generation,
                        ["processId"] = ProcessId,
                        ["outputLength"] = visibleText.Length,
                        ["contentOmitted"] = true
                    });
                try { VisibleOutputPublishingFailed?.Invoke(generation, ex); }
                catch (Exception observerException)
                {
                    DeveloperDiagnostics.LogException("PSES", observerException,
                        "Visible-output failure observer threw while recording the quarantined presentation state.",
                        new Dictionary<string, object?> { ["sessionGeneration"] = generation });
                }
                PublishExecutionOutputRecord(kind, generation, visibleText);
                return;
            }
        }

        // The legacy callback and raw event are one presentation path. Keep both only
        // when no authoritative awaitable transport owner is registered.
        PublishVisibleOutput(kind, generation, visibleText);
    }

    private static string FilterAndTraceEcho(StructuredEchoFilter filter, int generation, string text)
    {
        if (!filter.IsDebuggerLaunchEcho)
        {
            return filter.Filter(text);
        }

        var candidateWasObserved = filter.CandidateEchoObserved;
        var previousMatchCount = filter.MatchedEchoCount;
        var visible = filter.Filter(text);
        if (!candidateWasObserved && filter.CandidateEchoObserved)
        {
            DeveloperDiagnostics.LogInfo("Debugger", "First candidate debugger launch echo fragment observed.", new Dictionary<string, object?>
            {
                ["debugSessionId"] = filter.RequestId,
                ["terminalGeneration"] = generation,
                ["fragmentLength"] = text.Length,
                ["matchInFirstFragment"] = filter.MatchedEchoCount > previousMatchCount,
                ["contentOmitted"] = true
            });
        }
        if (filter.MatchedEchoCount > previousMatchCount)
        {
            DeveloperDiagnostics.LogInfo("Debugger", "Debugger launch echo matched and was suppressed.", new Dictionary<string, object?>
            {
                ["debugSessionId"] = filter.RequestId,
                ["terminalGeneration"] = generation,
                ["matchedEchoCount"] = filter.MatchedEchoCount,
                ["candidateFragmentLength"] = text.Length,
                ["contentOmitted"] = true
            });
        }
        return visible;
    }

    private void PublishVisibleOutput(ExecutionOutputStreamKind kind, int generation, string visibleText)
    {
        if (string.IsNullOrEmpty(visibleText)) return;
        PublishExecutionOutputRecord(kind, generation, visibleText);
        var rawSubscribers = RawOutputReceived;
        if (rawSubscribers is null) return;
        foreach (Action<int, string> subscriber in rawSubscribers.GetInvocationList())
        {
            try { subscriber(generation, visibleText); }
            catch (Exception ex)
            {
                DeveloperDiagnostics.LogException("PSES", ex, "Raw terminal output subscriber failed; remaining subscribers will still receive the output.", new Dictionary<string, object?>
                {
                    ["sessionGeneration"] = generation,
                    ["processId"] = ProcessId,
                    ["outputLength"] = visibleText.Length,
                    ["contentOmitted"] = true
                });
            }
        }
    }

    private void PublishExecutionOutputRecord(ExecutionOutputStreamKind kind, int generation, string visibleText)
    {
        Action<ExecutionOutputRecord>? onOutput;
        lock (_syncRoot)
        {
            if (_shutdownRequested || generation != _generation || _sessionFaulted) return;
            onOutput = _onOutput;
        }
        var record = new ExecutionOutputRecord(kind, visibleText, DateTime.UtcNow);
        try { onOutput?.Invoke(record); }
        catch (Exception ex)
        {
            DeveloperDiagnostics.LogException("PSES", ex, "Terminal output subscriber failed after ConPTY output was decoded.", new Dictionary<string, object?>
            {
                ["sessionGeneration"] = generation,
                ["processId"] = ProcessId,
                ["outputLength"] = visibleText.Length,
                ["contentOmitted"] = true
            });
        }
    }

    private void ObserveProviderPromptReady(int generation)
    {
        string workingDirectory;
        lock (_syncRoot)
        {
            if (generation != _generation || _shutdownRequested || _sessionFaulted)
                return;
            workingDirectory = _workingDirectory ?? string.Empty;
        }
        bool loadProfiles;
        lock (_syncRoot) loadProfiles = _activeSessionLoadsProfiles && generation == _generation;
        ProfileStartupStatusChanged?.Invoke(generation, loadProfiles
            ? "PowerShell console ready after profile startup."
            : "PowerShell console ready; profile loading is disabled.");
        ObservePromptReady(generation, workingDirectory);
        _ = RefreshExecutionTargetAsync(generation);
    }

    public async Task<PsesExecutionTargetInfo> RefreshExecutionTargetAsync(CancellationToken cancellationToken)
    {
        PsesEditorExecutionBridgeClient client;
        int generation;
        long bridgeGeneration;
        lock (_syncRoot)
        {
            generation = _generation;
            client = _editorBridgeClient ?? throw new InvalidOperationException("The PSES bridge is unavailable.");
            bridgeGeneration = _runtimeGeneration ?? generation;
        }
        var readiness = await client.GetExecutionReadinessAsync(bridgeGeneration, cancellationToken).ConfigureAwait(false);
        var target = client.CurrentExecutionTarget;
        if (target.Generation != readiness.ExecutionTargetGeneration ||
            !PublishExecutionTarget(target, generation, client))
            throw new InvalidOperationException("The PowerShell session changed.");
        return CurrentExecutionTarget;
    }
    private async Task RefreshExecutionTargetAsync(int generation)
    {
        PsesEditorExecutionBridgeClient? client;
        long bridgeGeneration;
        long publication;
        lock (_syncRoot)
        {
            if (generation != _generation || _shutdownRequested || _sessionFaulted)
                return;
            client = _editorBridgeClient;
            bridgeGeneration = _runtimeGeneration ?? generation;
            publication = _executionTargetPublication;
        }
        if (client is null)
            return;

        try
        {
            var readiness = await client.GetExecutionReadinessAsync(bridgeGeneration, CancellationToken.None).ConfigureAwait(false);
            var target = client.CurrentExecutionTarget;
            if (target.Generation != readiness.ExecutionTargetGeneration)
                return;
            PublishExecutionTarget(target, generation, client);
        }
        catch (Exception exception)
        {
            PublishExecutionTarget(CurrentExecutionTarget with { IsVerified = false }, generation, client, publication);
            DeveloperDiagnostics.LogException("PSESBridge", exception,
                "The active PowerShell runspace target could not be refreshed from the authenticated PSES bridge.",
                new Dictionary<string, object?> { ["sessionGeneration"] = generation, ["contentOmitted"] = true });
        }
    }

    private bool PublishExecutionTarget(PsesExecutionTargetInfo next, int generation,
        PsesEditorExecutionBridgeClient? client = null, long? expectedPublication = null)
    {
        lock (_syncRoot)
        {
            if ((expectedPublication.HasValue && expectedPublication != _executionTargetPublication) ||
                generation != _generation || (client is not null &&
                (!ReferenceEquals(client, _editorBridgeClient) || _shutdownRequested || _sessionFaulted)))
                return false;
            var previous = _currentExecutionTarget;
            if (next.RunspaceInstanceId != Guid.Empty && previous.RunspaceInstanceId != Guid.Empty && next.Generation < previous.Generation)
                return false;
            ++_executionTargetPublication;
            if (previous == next) return true;
            Volatile.Write(ref _currentExecutionTarget, next);
        }
        DeveloperDiagnostics.LogInfo("PSESBridge", "Native execution target changed.", new Dictionary<string, object?>
        {
            ["sessionGeneration"] = SessionGeneration,
            ["executionTargetGeneration"] = next.Generation,
            ["isRemoteRunspace"] = next.IsRemote,
            ["runspaceInstanceId"] = next.RunspaceInstanceId,
            ["contentOmitted"] = true
        });
        ExecutionTargetChanged?.Invoke(next);
        return true;
    }

    private bool PublishExecutionTarget(BridgeExecutionTargetSnapshot target, int generation,
        PsesEditorExecutionBridgeClient client) =>
        PublishExecutionTarget(new PsesExecutionTargetInfo(
            target.RunspaceInstanceId,
            target.Generation,
            target.IsRemote,
            target.ComputerName, target.SshHost, target.SshUserName, target.SshPort, target.SshKeyFilePath,
            ConnectionMethod: target.ConnectionMethod switch
            {
                "Ssh" => RemoteConnectionMethod.Ssh,
                "WinRm" => RemoteConnectionMethod.WinRm,
                _ => null
            }, ConnectionHost: target.ConnectionHost, ConnectionPort: target.ConnectionPort,
            UseSsl: target.UseSsl, ConfigurationName: target.ConfigurationName,
            RemotePowerShellVersion: target.RemotePowerShellVersion,
             WinRmAuthentication: target.WinRmAuthentication, HasExplicitCredential: target.HasExplicitCredential,
             SshSubsystem: target.SshSubsystem), generation, client);

    private void ObservePromptReady(int generation, string text)
    {
        TaskCompletionSource<long>? promptRecoveryWaiter;
        PendingInteractiveCommand? pendingInteractiveCommand;
        long promptObservation;
        lock (_syncRoot)
        {
            if (generation != _generation || _shutdownRequested || _sessionFaulted)
                return;
            promptObservation = ++_promptReadyObservation;
            promptRecoveryWaiter = generation == _promptRecoveryGeneration
                ? _promptRecoveryWaiter
                : null;
            pendingInteractiveCommand = _pendingInteractiveCommand;
            if (pendingInteractiveCommand is not null && pendingInteractiveCommand.Generation == generation)
                pendingInteractiveCommand.ObservedPromptSequence = promptObservation;
        }
        promptRecoveryWaiter?.TrySetResult(promptObservation);
        if (pendingInteractiveCommand is not null && pendingInteractiveCommand.Generation == generation)
        {
            DeveloperDiagnostics.LogInfo("PSES", "Interactive request observed an accepted prompt boundary.", new Dictionary<string, object?>
            {
                ["requestId"] = pendingInteractiveCommand.RequestId,
                ["sessionGeneration"] = generation,
                ["promptObservationSequence"] = promptObservation,
                ["promptSequenceAtAdmission"] = pendingInteractiveCommand.PromptSequenceAtAdmission,
                ["submitted"] = pendingInteractiveCommand.Submitted,
                ["contentOmitted"] = true
            });
            CompleteInteractiveCommand(
                pendingInteractiveCommand,
                pendingInteractiveCommand.InterruptRequested ? LiveConsoleCommandOutcome.Interrupted : LiveConsoleCommandOutcome.PromptObserved,
                promptObservation);
        }
        NotifyPromptReadyObserved(generation, text);
    }

    private void NotifyPromptReadyObserved(int generation, string text)
    {
        Guid? activeRequestId;
        lock (_syncRoot) activeRequestId = _activeStructuredEchoFilter?.RequestId;
        if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
            ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("TerminalPromptObserved",
                RequestId: activeRequestId, TerminalGeneration: generation, ProcessId: ProcessId,
                EventSource: "ConPTY/TerminalPresentation", EventType: "PromptPresentationObserved",
                CorrelationConfidence: activeRequestId.HasValue ? "RequestContextAtObservation" : "PresentationOnly",
                Reason: "prompt-text-omitted"));
        var handlers = PromptReadyObserved;
        if (handlers is null) return;
        foreach (Action<int, string> handler in handlers.GetInvocationList())
        {
            try { handler(generation, text); }
            catch (Exception ex)
            {
                DeveloperDiagnostics.LogException("PSES", ex, "Prompt-ready subscriber callback failed; remaining subscribers will still be notified.", new Dictionary<string, object?>
                {
                    ["sessionGeneration"] = generation,
                    ["processId"] = ProcessId,
                    ["requestId"] = activeRequestId,
                    ["subscriberMethod"] = handler.Method.Name,
                    ["promptTextLength"] = text.Length,
                    ["contentOmitted"] = true
                });
            }
        }
    }

    private void NotifyStructuredPromptReadyObserved(StructuredPromptReadyObservation observation)
    {
        var handlers = StructuredPromptReadyObserved;
        if (handlers is null) return;
        foreach (Action<StructuredPromptReadyObservation> handler in handlers.GetInvocationList())
        {
            try { handler(observation); }
            catch (Exception ex)
            {
                if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                    ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("ServicePromptConsumerFailed",
                        RequestId: observation.RequestId, TerminalGeneration: observation.TerminalGeneration,
                        ProcessId: observation.ProcessId, Reason: "subscriber-exception", ActualReady: false));
                DeveloperDiagnostics.LogException("PSES", ex, "Structured prompt-ready subscriber callback failed.", new Dictionary<string, object?>
                {
                    ["requestId"] = observation.RequestId,
                    ["sessionGeneration"] = observation.TerminalGeneration,
                    ["processId"] = observation.ProcessId,
                    ["subscriberMethod"] = handler.Method.Name,
                    ["contentOmitted"] = true
                });
            }
        }
    }

    private bool IsExpectedTeardown(ConPtyProcess owner, int generation)
    {
        lock (_syncRoot) return _shutdownRequested || !ReferenceEquals(_conPty, owner) || generation != _generation;
    }

    private void OnOutputTransportFault(ConPtyProcess owner, int generation, Exception exception)
    {
        bool publish;
        lock (_syncRoot)
        {
            if (!ReferenceEquals(_conPty, owner) || generation != _generation || _shutdownRequested || _sessionFaulted)
                return;
            _sessionFaulted = true;
            publish = true;
        }
        DeveloperDiagnostics.LogException("PSES", exception, "Authoritative PSES ConPTY output transport faulted.", new Dictionary<string, object?>
        {
            ["processId"] = owner.ProcessId,
            ["sessionGeneration"] = generation
        });
        if (publish)
        {
            PublishExecutionTarget(PsesExecutionTargetInfo.Local, generation);
            try { SessionTerminated?.Invoke(); } catch { }
            _ = RecoverFromLanguageServiceFaultAsync();
        }
    }

    private static string BuildStructuredWrapper(string scriptPath, string beginMarker, string endPrefix, bool executeInCurrentScope)
    {
        var target = QuotePowerShellSingleQuotedString(scriptPath);
        var invocation = executeInCurrentScope ? "." : "&";
        var begin = QuotePowerShellSingleQuotedString(beginMarker);
        var end = QuotePowerShellSingleQuotedString(endPrefix);
        return $"Write-Output {begin}\r\n" +
               "$__ps7sd_structured_error = $false\r\n" +
               "try {\r\n" +
               $"    {invocation} {target}\r\n" +
               "    if (-not $?) { $__ps7sd_structured_error = $true }\r\n" +
               "} catch {\r\n" +
               "    $__ps7sd_structured_error = $true\r\n" +
               "    Write-Error -ErrorRecord $_\r\n" +
               "} finally {\r\n" +
               $"    if ($__ps7sd_structured_error) {{ Write-Output ({end} + 'ERROR') }} else {{ Write-Output ({end} + 'OK') }}\r\n" +
               "    Remove-Variable -Name '__ps7sd_structured_error' -ErrorAction SilentlyContinue\r\n" +
               "}\r\n";
    }

    private static string QuotePowerShellSingleQuotedString(string value)
        => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    internal static string? TryOpenMatchingSavedScript(string? candidatePath, string scriptContent, out FileStream? readLock)
    {
        readLock = null;
        if (string.IsNullOrWhiteSpace(candidatePath)) return null;

        try
        {
            var fullPath = Path.GetFullPath(candidatePath);
            if (!string.Equals(Path.GetExtension(fullPath), ".ps1", StringComparison.OrdinalIgnoreCase)) return null;

            var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
            try
            {
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
                var diskContent = reader.ReadToEnd();
                if (!string.Equals(diskContent, scriptContent, StringComparison.Ordinal))
                {
                    stream.Dispose();
                    return null;
                }

                readLock = stream;
                return fullPath;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            DeveloperDiagnostics.LogInfo("PSES", "Saved Run File path could not be validated; the immutable editor snapshot will be used.", new Dictionary<string, object?>
            {
                ["sourcePath"] = DeveloperDiagnostics.SanitizePath(candidatePath),
                ["reason"] = ex.GetType().Name,
                ["contentOmitted"] = true
            });
            return null;
        }
    }

    internal static string GetRunFileSnapshotDirectory(string? savedScriptPath, string? workingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(savedScriptPath))
        {
            var sourceDirectory = Path.GetDirectoryName(Path.GetFullPath(savedScriptPath));
            if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
                throw new DirectoryNotFoundException("The saved script's directory does not exist.");
            return sourceDirectory;
        }

        return Path.Combine(PsesPackageRuntimeStager.ResolveExternalProcessTempRoot(), "PS7ScriptDesk", "EditorExecution");
    }

    private static bool IsPotentialRemoteAbsoluteScriptPath(string? scriptPath) =>
        !string.IsNullOrWhiteSpace(scriptPath) && (scriptPath[0] == '/' ||
            (scriptPath.Length >= 3 && char.IsLetter(scriptPath[0]) && scriptPath[1] == ':' &&
             (scriptPath[2] == '\\' || scriptPath[2] == '/')) || scriptPath.StartsWith(@"\\", StringComparison.Ordinal));

    internal static async Task<string> CreateRunFileSnapshotAsync(
        string snapshotDirectory, bool applicationOwnedDirectory, Guid requestId, string scriptContent,
        CancellationToken cancellationToken = default)
    {
        if (applicationOwnedDirectory) Directory.CreateDirectory(snapshotDirectory);
        var snapshotPath = Path.Combine(snapshotDirectory,
            ".ps7sd-editor-" + requestId.ToString("N", CultureInfo.InvariantCulture) + ".ps1");
        var created = false;
        try
        {
            await using var stream = new FileStream(snapshotPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.Read, 4096, FileOptions.Asynchronous);
            created = true;
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            await writer.WriteAsync(scriptContent.AsMemory(), cancellationToken).ConfigureAwait(false);
            return snapshotPath;
        }
        catch
        {
            if (created) TryDeleteFile(snapshotPath);
            throw;
        }
    }

    private static string GetRunFileSnapshotPreparationError(Exception exception)
        => exception switch
        {
            UnauthorizedAccessException => "The Run File staging directory is not writable.",
            DirectoryNotFoundException => "The saved script's directory no longer exists; Run File could not stage the edited contents.",
            IOException => "Could not create the Run File snapshot in its staging directory.",
            _ => "Could not prepare the Run File snapshot before PSES submission."
        };

    private static void LogUnconfirmedRunFileBridge(Guid requestId, int sessionGeneration, string? pathClassification, string reason)
        => DeveloperDiagnostics.LogDecision("PSESBridge", "RunFileBridgeCompletionUnconfirmed", "Run File bridge completion was not confirmed; session recovery remains required.", "RecoveryRequired", new Dictionary<string, object?>
        {
            ["requestId"] = requestId,
            ["sessionGeneration"] = sessionGeneration,
            ["pathClassification"] = pathClassification,
            ["reason"] = reason,
            ["contentOmitted"] = true
        });

    internal static string BuildExperimentalDirectRunFileInvocation(string quotedSnapshotPath, string quotedStatusPath, string statusVariable)
        => "& { $" + statusVariable + " = $true; try { if (-not [System.IO.File]::Exists(" + quotedSnapshotPath + ")) { throw 'The editor snapshot is missing.' }; & " + quotedSnapshotPath + "; $" + statusVariable + " = $? } catch { $" + statusVariable + " = $false; throw } finally { if ($" + statusVariable + ") { [System.IO.File]::WriteAllText(" + quotedStatusPath + ", 'OK') } else { [System.IO.File]::WriteAllText(" + quotedStatusPath + ", 'ERROR') }; Remove-Variable -Name '" + statusVariable + "' -ErrorAction SilentlyContinue } }";

    internal static string BuildExperimentalDirectRunSelectionInvocation(string quotedSnapshotPath, string quotedStatusPath, string statusVariable)
        => "$" + statusVariable + " = $true; try { if (-not [System.IO.File]::Exists(" + quotedSnapshotPath + ")) { throw 'The editor snapshot is missing.' }; . " + quotedSnapshotPath + "; $" + statusVariable + " = $? } catch { $" + statusVariable + " = $false; throw } finally { if ($" + statusVariable + ") { [System.IO.File]::WriteAllText(" + quotedStatusPath + ", 'OK') } else { [System.IO.File]::WriteAllText(" + quotedStatusPath + ", 'ERROR') }; Remove-Variable -Name '" + statusVariable + "' -ErrorAction SilentlyContinue }";

    private static string BuildExperimentalDirectInvocation(string quotedSnapshotPath, string quotedStatusPath, string statusVariable, bool executeInCurrentScope)
        => executeInCurrentScope
            ? BuildExperimentalDirectRunSelectionInvocation(quotedSnapshotPath, quotedStatusPath, statusVariable)
            : BuildExperimentalDirectRunFileInvocation(quotedSnapshotPath, quotedStatusPath, statusVariable);

    internal static string[] BuildInvocationEchoForms(string invocation, bool executeInCurrentScope)
    {
        ArgumentException.ThrowIfNullOrEmpty(invocation);
        if (!executeInCurrentScope || !invocation.StartsWith(". ", StringComparison.Ordinal))
        {
            return [invocation];
        }

        // PSES can echo the current-scope request as just its generated global
        // variable operand. That request-specific display form is still anchored
        // by StructuredEchoFilter to the interactive prompt and request window.
        return [invocation, invocation[2..]];
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Best effort cleanup; the bounded path is retained for diagnostics if deletion fails.
        }
    }

    private async Task CancelStructuredExecutionAsync(StructuredExecutionState state)
    {
        if (state.Completion.Task.IsCompleted)
        {
            return;
        }

        state.RequestCancellation();

        DeveloperDiagnostics.LogInfo("Phase2CProof", "STRUCTURED_CANCEL_REQUESTED.", new Dictionary<string, object?>
        {
            ["requestId"] = state.RequestId,
            ["processId"] = ProcessId,
            ["sessionGeneration"] = state.SessionGeneration
        });
        try
        {
            await SendInterruptAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DeveloperDiagnostics.LogException("Phase2CProof", ex, "Authoritative structured cancellation interrupt failed.", new Dictionary<string, object?>
            {
                ["requestId"] = state.RequestId,
                ["processId"] = ProcessId,
                ["sessionGeneration"] = state.SessionGeneration
            });
        }
    }

    internal sealed class StructuredExecutionState
    {
        private readonly object _syncRoot = new();
        private readonly StringBuilder _pending = new();
        private bool _begun;
        private bool _completed;
        private bool _suppressBeginLineEnding;

        public StructuredExecutionState(Guid requestId, int sessionGeneration, string beginMarker, string endPrefix, string expectedInvocation)
        {
            RequestId = requestId;
            SessionGeneration = sessionGeneration;
            BeginMarker = beginMarker;
            EndPrefix = endPrefix;
            ExpectedInvocation = expectedInvocation;
            _begun = string.IsNullOrEmpty(beginMarker);
            Completion = new TaskCompletionSource<StructuredMarkerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public Guid RequestId { get; }
        public int SessionGeneration { get; }
        public string BeginMarker { get; }
        public string EndPrefix { get; }
        public string ExpectedInvocation { get; }
        public TaskCompletionSource<StructuredMarkerResult> Completion { get; }

        public bool CancellationRequested { get; private set; }

        public void RequestCancellation()
        {
            lock (_syncRoot)
            {
                CancellationRequested = true;
            }
        }

        public IReadOnlyList<string> Process(string text)
        {
            lock (_syncRoot)
            {
                _pending.Append(text);
                var output = new List<string>();
                while (true)
                {
                    if (_suppressBeginLineEnding)
                    {
                        RemoveFollowingLineBreak();
                        if (_pending.Length == 0) break;
                        _suppressBeginLineEnding = false;
                    }

                    if (_completed)
                    {
                        if (_pending.Length > 0)
                        {
                            output.Add(_pending.ToString());
                            _pending.Clear();
                        }
                        break;
                    }

                    var snapshot = _pending.ToString();
                    if (!_begun)
                    {
                        var beginIndex = snapshot.IndexOf(BeginMarker, StringComparison.Ordinal);
                        if (beginIndex < 0)
                        {
                            break;
                        }

                        var preMarker = snapshot[..beginIndex];
                        var visiblePreMarker = RemoveExpectedInvocation(preMarker);
                        if (visiblePreMarker.Length > 0) output.Add(visiblePreMarker);
                        _pending.Remove(0, beginIndex + BeginMarker.Length);
                        _suppressBeginLineEnding = true;
                        RemoveFollowingLineBreak();
                        _begun = true;
                        continue;
                    }

                    var endIndex = snapshot.IndexOf(EndPrefix, StringComparison.Ordinal);
                    if (endIndex < 0)
                    {
                        EmitSafePrefix(output, EndPrefix.Length + 8);
                        break;
                    }

                    var statusStart = endIndex + EndPrefix.Length;
                    var lineEnd = snapshot.IndexOfAny(['\r', '\n'], statusStart);
                    if (lineEnd < 0)
                    {
                        break;
                    }

                    var status = snapshot[statusStart..lineEnd].Trim();
                    AddAndRemove(output, endIndex, lineEnd - endIndex + 1);
                    if (lineEnd + 1 < snapshot.Length && snapshot[lineEnd] == '\r' && snapshot[lineEnd + 1] == '\n')
                    {
                        _pending.Remove(0, 1);
                    }
                    Completion.TrySetResult(new StructuredMarkerResult(status, null));
                    _completed = true;
                    if (_pending.Length > 0)
                    {
                        output.Add(_pending.ToString());
                        _pending.Clear();
                    }
                    break;
                }

                return output;
            }
        }

        public string Flush()
        {
            lock (_syncRoot)
            {
                var remainder = _pending.ToString();
                _pending.Clear();
                _suppressBeginLineEnding = false;
                return remainder;
            }
        }

        private void EmitSafePrefix(List<string> output, int suffixLength)
        {
            var count = Math.Max(0, _pending.Length - suffixLength);
            if (count == 0) return;
            output.Add(_pending.ToString(0, count));
            _pending.Remove(0, count);
        }

        private void AddAndRemove(List<string> output, int index, int length)
        {
            if (index > 0) output.Add(_pending.ToString(0, index));
            _pending.Remove(0, Math.Min(_pending.Length, index + length));
        }

        private string RemoveExpectedInvocation(string text)
        {
            var removedOccurrenceCount = 0;
            var removedControlSequenceCount = 0;
            while (TryFindExpectedInvocation(text, out var invocationIndex, out var invocationEnd, out var controlSequenceCount))
            {
                text = text.Remove(invocationIndex, invocationEnd - invocationIndex);
                removedOccurrenceCount++;
                removedControlSequenceCount += controlSequenceCount;
            }

            if (removedOccurrenceCount == 0)
            {
                return text;
            }

            DeveloperDiagnostics.LogInfo("Phase2CProof", "STRUCTURED_INVOCATION_ECHO_SUPPRESSED.", new Dictionary<string, object?>
            {
                ["requestId"] = RequestId,
                ["sessionGeneration"] = SessionGeneration,
                ["invocationLength"] = ExpectedInvocation.Length,
                ["suppressedOccurrenceCount"] = removedOccurrenceCount,
                ["interleavedControlSequenceCount"] = removedControlSequenceCount,
                ["contentOmitted"] = true
            });

            // Preserve the Enter-generated line transition. It is terminal semantics,
            // not part of the internal invocation text being hidden.
            return text;
        }

        private bool TryFindExpectedInvocation(string text, out int invocationIndex, out int invocationEnd, out int controlSequenceCount)
        {
            invocationIndex = -1;
            invocationEnd = -1;
            controlSequenceCount = 0;

            if (text.Length < ExpectedInvocation.Length)
            {
                return false;
            }

            for (var candidate = 0; candidate < text.Length; candidate++)
            {
                if (text[candidate] != ExpectedInvocation[0])
                {
                    continue;
                }

                var textIndex = candidate;
                var expectedIndex = 0;
                var skippedControls = 0;
                while (expectedIndex < ExpectedInvocation.Length && textIndex < text.Length)
                {
                    if (text[textIndex] == '\u001b' && TryGetAnsiControlSequenceLength(text, textIndex, out var controlLength))
                    {
                        textIndex += controlLength;
                        skippedControls++;
                        continue;
                    }

                    if (text[textIndex] != ExpectedInvocation[expectedIndex])
                    {
                        break;
                    }

                    textIndex++;
                    expectedIndex++;
                }

                if (expectedIndex == ExpectedInvocation.Length)
                {
                    invocationIndex = candidate;
                    invocationEnd = textIndex;
                    controlSequenceCount = skippedControls;
                    return true;
                }
            }

            return false;
        }

        private static bool TryGetAnsiControlSequenceLength(string text, int start, out int length)
        {
            length = 0;
            if (start + 1 >= text.Length || text[start] != '\u001b' || text[start + 1] != '[')
            {
                return false;
            }

            for (var index = start + 2; index < text.Length; index++)
            {
                var character = text[index];
                if (character >= '@' && character <= '~')
                {
                    length = index - start + 1;
                    return true;
                }
            }

            return false;
        }

        private void RemoveFollowingLineBreak()
        {
            while (_pending.Length > 0 && (_pending[0] == '\r' || _pending[0] == '\n'))
            {
                _pending.Remove(0, 1);
            }
        }
    }

    internal sealed class StructuredEchoFilter
    {
        private readonly Guid _requestId;
        private readonly string[] _expectedForms;
        private readonly string[] _normalizedExpectedForms;
        private readonly int _retainedSuffixLength;
        private readonly bool _preservePromptPrefix;
        private readonly bool _nativeSelectionLauncherEcho;
        private readonly StringBuilder _pending = new();
        private int _suppressedCharacters;
        private int _promptPrefixedSuppressedCharacters;
        private int _matchedEchoCount;
        private bool _candidateEchoObserved;
        private bool _isDebuggerLaunchEcho;
        private bool _consumeEchoLineTerminator;
        private int _echoLineTerminatorIndex;

        public Guid RequestId => _requestId;
        public int MatchedEchoCount => _matchedEchoCount;
        public bool CandidateEchoObserved => _candidateEchoObserved;
        public bool IsDebuggerLaunchEcho => _isDebuggerLaunchEcho;
        public void MarkDebuggerLaunchEcho() => _isDebuggerLaunchEcho = true;

        public StructuredEchoFilter(Guid requestId, params string[] scriptContents)
            : this(requestId, preservePromptPrefix: false, scriptContents)
        {
        }

        public StructuredEchoFilter(Guid requestId, bool preservePromptPrefix, params string[] scriptContents)
        {
            _requestId = requestId;
            _preservePromptPrefix = preservePromptPrefix;
            _nativeSelectionLauncherEcho = scriptContents.Any(static value =>
                value?.Contains(".launcher.ps1", StringComparison.OrdinalIgnoreCase) == true);
            _expectedForms = scriptContents
                .Where(static value => !string.IsNullOrEmpty(value))
                .SelectMany(static value =>
                {
                    var normalized = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
                    return new[] { value, normalized, normalized.Replace("\n", "\r\n", StringComparison.Ordinal) };
                })
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            _normalizedExpectedForms = _expectedForms
                .Select(static value => NormalizeEchoText(value))
                .Where(static value => !string.IsNullOrEmpty(value))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            _retainedSuffixLength = Math.Max(32, _expectedForms.DefaultIfEmpty(string.Empty).Max(static value => value.Length));
        }

        public string Filter(string text)
        {
            _pending.Append(text);
            if (!_candidateEchoObserved && HasPromptAnchoredCandidate(_pending.ToString()))
            {
                _candidateEchoObserved = true;
            }
            SuppressCompleteEchoes();
            ConsumeEchoLineTerminator();
            var pendingText = _pending.ToString();
            if (_consumeEchoLineTerminator ||
                IsAwaitingPromptPrefixedNormalizedEcho(pendingText) ||
                IsAwaitingNativeSelectionLauncherEchoLine(pendingText) ||
                IsAwaitingRequestScopedGeneratedInvocationEcho(pendingText))
            {
                return string.Empty;
            }
            // After the generated invocation has been removed, all subsequent
            // ConPTY output belongs to the running command. In particular,
            // Read-Host's ordinary input echo must reach the renderer before Enter.
            var retainedSuffix = _suppressedCharacters > 0 ? 0 : _retainedSuffixLength;
            var emitLength = Math.Max(0, _pending.Length - retainedSuffix);
            if (emitLength == 0)
            {
                return string.Empty;
            }

            var visible = _pending.ToString(0, emitLength);
            _pending.Remove(0, emitLength);
            return visible;
        }

        public string Flush()
        {
            SuppressCompleteEchoes();
            ConsumeEchoLineTerminator(final: true);
            var visible = _pending.ToString();
            if (_preservePromptPrefix && _candidateEchoObserved && _matchedEchoCount == 0)
            {
                var marker = "__ps7sd_status_" + _requestId.ToString("N", CultureInfo.InvariantCulture);
                var markerIndex = visible.LastIndexOf(marker, StringComparison.Ordinal);
                DeveloperDiagnostics.LogWarning("PSES", "Prompt-anchored generated echo remained unmatched at request cleanup.", new Dictionary<string, object?>
                {
                    ["requestId"] = _requestId,
                    ["pendingLength"] = visible.Length,
                    ["requestMarkerPresent"] = markerIndex >= 0,
                    ["statusWritePresent"] = visible.Contains("[System.IO.File]::WriteAllText(", StringComparison.Ordinal),
                    ["cleanupCommandPresent"] = visible.Contains("Remove-Variable", StringComparison.Ordinal),
                    ["lineFeedAfterMarker"] = markerIndex >= 0 && visible.IndexOf('\n', markerIndex + marker.Length) >= 0,
                    ["contentOmitted"] = true
                });
            }
            _pending.Clear();
            _consumeEchoLineTerminator = false;
            _echoLineTerminatorIndex = 0;
            if (_suppressedCharacters > 0)
            {
                DeveloperDiagnostics.LogInfo("PSES", "Structured editor echo was suppressed from the terminal renderer.", new Dictionary<string, object?>
                {
                    ["requestId"] = _requestId,
                    ["suppressedCharacterCount"] = _suppressedCharacters,
                    ["promptPrefixedSuppressedCharacterCount"] = _promptPrefixedSuppressedCharacters,
                    ["contentOmitted"] = true
                });
            }
            return visible;
        }

        private void SuppressCompleteEchoes()
        {
            // Never remove a script body merely because it matches the submitted
            // editor text. A legitimate script is allowed to print its own source.
            // The only proven non-user payload is the prompt-prefixed PSReadLine
            // redraw emitted by the interactive PSES host.
            while (true)
            {
                var promptPrefixedMatch = _nativeSelectionLauncherEcho
                    ? FindNativeSelectionLauncherEchoLine(_pending.ToString())
                    : FindPromptPrefixedEcho(_pending.ToString());
                var nativeLauncherLineMatch = _nativeSelectionLauncherEcho && promptPrefixedMatch.Length > 0;
                if (promptPrefixedMatch.Length == 0)
                {
                    var pendingText = _pending.ToString();
                    if (!nativeLauncherLineMatch)
                    {
                        // The normalized payload-length fallback can cut a redrawn
                        // launcher in half before its line ends. Wait for the owned
                        // input line rather than releasing its trailing path into output.
                        if (_nativeSelectionLauncherEcho && _candidateEchoObserved) return;
                        var hasRequestMarker = ContainsRequestScopedGeneratedEchoMarker(pendingText);
                        promptPrefixedMatch = FindPromptPrefixedNormalizedEcho(
                            pendingText, allowPayloadBoundaryFallback: !hasRequestMarker);
                        if (promptPrefixedMatch.Length == 0)
                        {
                            promptPrefixedMatch = FindRequestScopedGeneratedEcho(pendingText);
                            if (promptPrefixedMatch.Length == 0)
                            {
                                promptPrefixedMatch = FindRequestScopedGeneratedEchoLine(pendingText);
                                if (promptPrefixedMatch.Length == 0) return;
                            }
                        }
                    }
                }

                // Cursor moves inside a native launcher redraw belong to the
                // removed command. Keep the surrounding prompt and ConPTY line
                // break so the next Read-Host prompt starts on its own row.
                var preservedControls = _preservePromptPrefix && !_nativeSelectionLauncherEcho && !nativeLauncherLineMatch
                    ? ExtractAnsiControlSequences(_pending.ToString(promptPrefixedMatch.Index, promptPrefixedMatch.Length))
                    : string.Empty;
                _pending.Remove(promptPrefixedMatch.Index, promptPrefixedMatch.Length);
                if (preservedControls.Length > 0) _pending.Insert(promptPrefixedMatch.Index, preservedControls);
                _suppressedCharacters += promptPrefixedMatch.Length;
                _promptPrefixedSuppressedCharacters += promptPrefixedMatch.Length;
                _matchedEchoCount++;
                _consumeEchoLineTerminator = !_nativeSelectionLauncherEcho;
                _echoLineTerminatorIndex = promptPrefixedMatch.Index + preservedControls.Length;
                if (_nativeSelectionLauncherEcho)
                {
                    DeveloperDiagnostics.LogInfo("PSES", "Native Run Selection launcher echo removed; ConPTY line terminator retained for terminal cursor continuity.",
                        new Dictionary<string, object?>
                        {
                            ["requestId"] = _requestId,
                            ["echoLength"] = promptPrefixedMatch.Length,
                            ["contentOmitted"] = true
                        });
                }
                else ConsumeEchoLineTerminator();
            }
        }

        private void ConsumeEchoLineTerminator(bool final = false)
        {
            if (!_consumeEchoLineTerminator || _pending.Length <= _echoLineTerminatorIndex) return;
            if (_pending[_echoLineTerminatorIndex] == '\r')
            {
                if (_pending.Length == _echoLineTerminatorIndex + 1 && !final) return;
                var consumed = _pending.Length > _echoLineTerminatorIndex + 1 && _pending[_echoLineTerminatorIndex + 1] == '\n' ? 2 : 1;
                _pending.Remove(_echoLineTerminatorIndex, consumed);
                _suppressedCharacters += consumed;
                _consumeEchoLineTerminator = false;
                return;
            }

            if (_pending[_echoLineTerminatorIndex] == '\n')
            {
                _pending.Remove(_echoLineTerminatorIndex, 1);
                _suppressedCharacters++;
            }
            _consumeEchoLineTerminator = false;
        }

        private bool HasPromptAnchoredCandidate(string pending)
        {
            foreach (var expected in _expectedForms)
            {
                var firstLineLength = expected.IndexOf('\n');
                var firstLine = firstLineLength >= 0 ? expected[..firstLineLength] : expected;
                var tokenLength = Math.Min(5, firstLine.Length);
                if (tokenLength == 0) continue;
                var tokenIndex = pending.IndexOf(firstLine[..tokenLength], StringComparison.Ordinal);
                if (tokenIndex < 0) continue;
                var lineStart = pending.LastIndexOf('\n', Math.Max(0, tokenIndex - 1));
                lineStart = lineStart < 0 ? 0 : lineStart + 1;
                if (pending[lineStart..tokenIndex].Contains('>')) return true;
            }
            return false;
        }

        private (int Index, int Length) FindNativeSelectionLauncherEchoLine(string pending)
        {
            if (!_nativeSelectionLauncherEcho || _requestId == Guid.Empty) return (0, 0);
            var lineEnd = pending.IndexOf('\n');
            if (lineEnd < 0) return (0, 0);
            // The CR in CRLF belongs to terminal cursor movement, not the
            // launcher command. Retain both bytes for the next visible prompt.
            var commandEnd = lineEnd > 0 && pending[lineEnd - 1] == '\r' ? lineEnd - 1 : lineEnd;
            var promptEnd = pending.IndexOf('>');
            if (promptEnd < 0 || promptEnd >= commandEnd) return (0, 0);
            var commandStart = promptEnd + 1;
            while (commandStart < commandEnd && char.IsWhiteSpace(pending[commandStart])) commandStart++;
            var commandLine = NormalizeEchoText(pending[commandStart..commandEnd]);
            if (!commandLine.StartsWith(".'", StringComparison.Ordinal) &&
                !commandLine.StartsWith("'", StringComparison.Ordinal)) return (0, 0);
            var requestToken = _requestId.ToString("N", CultureInfo.InvariantCulture);
            if (
                !commandLine.Contains("selection-", StringComparison.OrdinalIgnoreCase) ||
                !commandLine.Contains(".launcher.ps1", StringComparison.OrdinalIgnoreCase) ||
                (!commandLine.Contains(requestToken[..8], StringComparison.OrdinalIgnoreCase) &&
                 !commandLine.Contains(requestToken[^8..], StringComparison.OrdinalIgnoreCase))) return (0, 0);
            // A PSReadLine redraw can begin with an absolute move and a prompt
            // fragment (even just '>') before the owned launcher command. The
            // move and fragment belong to that hidden redraw, not to user output.
            // Only remove them after the request-specific launcher line matched.
            var lineStart = pending.LastIndexOf('\n', Math.Max(0, promptEnd - 1));
            lineStart = lineStart < 0 ? 0 : lineStart + 1;
            var cursorMove = NativeLauncherCursorMoveRegex.Match(pending, lineStart, promptEnd - lineStart);
            var removalStart = commandStart;
            if (cursorMove.Success)
            {
                removalStart = string.IsNullOrWhiteSpace(AnsiSequenceRegex.Replace(
                    pending[lineStart..cursorMove.Index], string.Empty))
                    ? lineStart : cursorMove.Index;
            }
            DeveloperDiagnostics.LogInfo("PSES", "Native Run Selection PSReadLine launcher redraw removed at the owned input line boundary.",
                new Dictionary<string, object?>
                {
                    ["requestId"] = _requestId,
                    ["echoLineLength"] = commandEnd - commandStart,
                    ["redrawPrefixLength"] = commandStart - removalStart,
                    ["absoluteCursorMoveSuppressed"] = cursorMove.Success,
                    ["contentOmitted"] = true
                });
            return (removalStart, commandEnd - removalStart);
        }

        private bool IsAwaitingNativeSelectionLauncherEchoLine(string pending)
        {
            if (!_nativeSelectionLauncherEcho || !_candidateEchoObserved || _matchedEchoCount > 0 || pending.Length > 4096)
                return false;
            var promptEnd = pending.IndexOf('>');
            if (promptEnd < 0) return false;
            var commandStart = promptEnd + 1;
            while (commandStart < pending.Length && char.IsWhiteSpace(pending[commandStart])) commandStart++;
            if (commandStart >= pending.Length || pending.IndexOf('\n', commandStart) >= 0) return false;
            var normalized = NormalizeEchoText(pending[commandStart..]);
            return normalized.StartsWith(".'", StringComparison.Ordinal) ||
                normalized.StartsWith("'", StringComparison.Ordinal);
        }

        private (int Index, int Length) FindPromptPrefixedEcho(string pending)
        {
            foreach (var expected in _expectedForms)
            {
                var firstLineLength = expected.IndexOf('\n');
                var firstLine = firstLineLength >= 0 ? expected[..firstLineLength] : expected;
                if (firstLine.Length == 0)
                {
                    continue;
                }

                var searchFrom = 0;
                while (searchFrom < pending.Length)
                {
                    var firstLineIndex = pending.IndexOf(firstLine, searchFrom, StringComparison.Ordinal);
                    if (firstLineIndex < 0)
                    {
                        break;
                    }

                    var lineStart = pending.LastIndexOf('\n', Math.Max(0, firstLineIndex - 1));
                    lineStart = lineStart < 0 ? 0 : lineStart + 1;
                    var prefix = pending[lineStart..firstLineIndex];
                    if (prefix.Contains('>') && pending.AsSpan(firstLineIndex).StartsWith(expected.AsSpan(), StringComparison.Ordinal))
                    {
                        var removalStart = _preservePromptPrefix ? firstLineIndex : lineStart;
                        return (removalStart, firstLineIndex + expected.Length - removalStart);
                    }

                    searchFrom = firstLineIndex + firstLine.Length;
                }
            }

            return (0, 0);
        }

        private (int Index, int Length) FindPromptPrefixedNormalizedEcho(
            string pending,
            bool allowPayloadBoundaryFallback)
        {
            foreach (var expected in _normalizedExpectedForms)
            {
                var firstToken = expected[..Math.Min(5, expected.Length)];
                if (firstToken.Length == 0) continue;

                var searchFrom = 0;
                while (searchFrom < pending.Length)
                {
                    var tokenIndex = pending.IndexOf(firstToken, searchFrom, StringComparison.Ordinal);
                    if (tokenIndex < 0) break;
                    var lineStart = pending.LastIndexOf('\n', Math.Max(0, tokenIndex - 1));
                    lineStart = lineStart < 0 ? 0 : lineStart + 1;
                    if (!pending[lineStart..tokenIndex].Contains('>'))
                    {
                        searchFrom = tokenIndex + firstToken.Length;
                        continue;
                    }

                    var normalized = NormalizeEchoText(pending[tokenIndex..]);
                    if (!normalized.StartsWith(expected, StringComparison.Ordinal))
                    {
                        if (!allowPayloadBoundaryFallback)
                        {
                            searchFrom = tokenIndex + firstToken.Length;
                            continue;
                        }

                        // ConPTY/PSReadLine may redraw a submitted line with cursor
                        // movement and wrapped fragments that do not preserve a
                        // byte-for-byte normalized prefix. Once the prompt and the
                        // first script token are proven, the editor payload length
                        // still gives us a safe boundary for removing that echo.
                        var lengthByPayload = CountRawCharactersForNormalizedLength(pending[tokenIndex..], expected.Length);
                        if (lengthByPayload > 0)
                        {
                            var removalStart = _preservePromptPrefix ? tokenIndex : lineStart;
                            return (removalStart, tokenIndex + lengthByPayload - removalStart);
                        }

                        searchFrom = tokenIndex + firstToken.Length;
                        continue;
                    }

                    var rawLength = CountRawCharactersForNormalizedLength(pending[tokenIndex..], expected.Length);
                    if (rawLength > 0)
                    {
                        var removalStart = _preservePromptPrefix ? tokenIndex : lineStart;
                        return (removalStart, tokenIndex + rawLength - removalStart);
                    }
                    searchFrom = tokenIndex + firstToken.Length;
                }
            }

            return (0, 0);
        }

        private bool ContainsRequestScopedGeneratedEchoMarker(string pending)
        {
            if (!_preservePromptPrefix || _requestId == Guid.Empty)
            {
                return false;
            }

            return pending.Contains("__ps7sd_status_" + _requestId.ToString("N", CultureInfo.InvariantCulture), StringComparison.Ordinal) ||
                pending.Contains("__ps7sd_selection_success_" + _requestId.ToString("N", CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }

        private (int Index, int Length) FindRequestScopedGeneratedEcho(string pending)
        {
            if (!_preservePromptPrefix || _requestId == Guid.Empty)
            {
                return (0, 0);
            }

            var requestMarker = "__ps7sd_status_" + _requestId.ToString("N", CultureInfo.InvariantCulture);
            var markerIndex = pending.IndexOf(requestMarker, StringComparison.Ordinal);
            if (markerIndex < 0)
            {
                return (0, 0);
            }

            var promptIndex = pending.LastIndexOf('>', markerIndex - 1);
            if (promptIndex < 0)
            {
                return (0, 0);
            }

            var invocationStart = pending.IndexOf("& {", promptIndex + 1, markerIndex - promptIndex - 1, StringComparison.Ordinal);
            if (invocationStart < 0)
            {
                return (0, 0);
            }

            // The terminal can wrap this long single-line command across rows
            // and PSReadLine can redraw a printable fragment after a cursor
            // move. Use the request-specific cleanup tail as the completion
            // boundary rather than a physical line ending or raw payload size.
            // The status variable occurs several times in the wrapper, with its
            // final occurrence in the cleanup tail. PSReadLine can redraw the
            // cleanup command name as fragments around cursor controls, so use
            // the final request marker and the stable suffix after it.
            var finalMarkerIndex = pending.LastIndexOf(requestMarker, StringComparison.Ordinal);
            if (finalMarkerIndex < invocationStart)
            {
                return (0, 0);
            }

            var errorActionIndex = pending.IndexOf("-ErrorAction SilentlyContinue", finalMarkerIndex + requestMarker.Length, StringComparison.Ordinal);
            if (errorActionIndex < 0)
            {
                return (0, 0);
            }

            var firstClosingBrace = pending.IndexOf('}', errorActionIndex + "-ErrorAction SilentlyContinue".Length);
            var secondClosingBrace = firstClosingBrace < 0 ? -1 : pending.IndexOf('}', firstClosingBrace + 1);
            if (secondClosingBrace < 0)
            {
                return (0, 0);
            }

            var normalizedCleanupSuffix = NormalizeEchoText(pending[finalMarkerIndex..(secondClosingBrace + 1)]);
            var expectedCleanupSuffix = NormalizeEchoText(requestMarker + "' -ErrorAction SilentlyContinue }}");
            if (!string.Equals(normalizedCleanupSuffix, expectedCleanupSuffix, StringComparison.Ordinal))
            {
                return (0, 0);
            }

            var invocationEnd = secondClosingBrace + 1;
            var lineEnd = pending.IndexOfAny(['\r', '\n'], invocationEnd);
            if (lineEnd < 0)
            {
                return (0, 0);
            }
            if (NormalizeEchoText(pending[invocationEnd..lineEnd]).Length > 0)
            {
                return (0, 0);
            }

            return (invocationStart, lineEnd - invocationStart);
        }

        private (int Index, int Length) FindRequestScopedGeneratedEchoLine(string pending)
        {
            if (!_preservePromptPrefix || _requestId == Guid.Empty) return (0, 0);

            var selectionMarker = "__ps7sd_selection_success_" + _requestId.ToString("N", CultureInfo.InvariantCulture);
            var selectionMarkerIndex = pending.IndexOf(selectionMarker, StringComparison.Ordinal);
            if (selectionMarkerIndex > 0)
            {
                var selectionPromptIndex = pending.LastIndexOf('>', selectionMarkerIndex - 1);
                var selectionInvocationStart = selectionMarkerIndex - 1;
                if (selectionPromptIndex >= 0 && pending[selectionInvocationStart] == '$')
                {
                    var selectionLineEnd = pending.IndexOf('\n', selectionMarkerIndex + selectionMarker.Length);
                    if (selectionLineEnd >= 0)
                    {
                        var selectionCandidate = pending[selectionInvocationStart..selectionLineEnd];
                        var normalized = NormalizeEchoText(selectionCandidate);
                        var hasNativeSelectionStructure =
                            normalized.Contains("$" + selectionMarker + "=$true;try{.", StringComparison.Ordinal) &&
                            normalized.Contains(".ps1", StringComparison.OrdinalIgnoreCase) &&
                            normalized.Contains(".completed.tmp", StringComparison.OrdinalIgnoreCase) &&
                            normalized.Contains("[System.IO.File]::WriteAllText(", StringComparison.Ordinal) &&
                            normalized.Contains("[System.IO.File]::Move(", StringComparison.Ordinal) &&
                            normalized.Contains("Remove-Variable-Name'" + selectionMarker + "'-ErrorActionSilentlyContinue", StringComparison.Ordinal);
                        if (hasNativeSelectionStructure)
                        {
                            DeveloperDiagnostics.LogInfo("PSES", "Request-scoped native selection launcher echo recovered at its submitted line boundary.", new Dictionary<string, object?>
                            {
                                ["requestId"] = _requestId,
                                ["candidateLength"] = selectionCandidate.Length,
                                ["contentOmitted"] = true
                            });
                            return (selectionInvocationStart, selectionLineEnd - selectionInvocationStart);
                        }
                    }
                }
            }

            // A PSReadLine redraw can duplicate printable text inside the cleanup
            // tail, defeating both exact and normalized matching. The generated
            // direct Run File command is a single submitted line. Only recover a
            // prompt-anchored line carrying this request's private status marker,
            // status write, and cleanup command; retain everything after its LF.
            var marker = "__ps7sd_status_" + _requestId.ToString("N", CultureInfo.InvariantCulture);
            var markerIndex = pending.LastIndexOf(marker, StringComparison.Ordinal);
            if (markerIndex < 0) return (0, 0);
            var promptIndex = pending.LastIndexOf('>', markerIndex - 1);
            if (promptIndex < 0) return (0, 0);
            var invocationStart = pending.IndexOf("& {", promptIndex + 1, markerIndex - promptIndex - 1, StringComparison.Ordinal);
            if (invocationStart < 0) return (0, 0);
            var lineEnd = pending.IndexOf('\n', markerIndex + marker.Length);
            if (lineEnd < 0) return (0, 0);
            var candidate = pending[invocationStart..lineEnd];
            if (!candidate.Contains("[System.IO.File]::WriteAllText(", StringComparison.Ordinal) ||
                !candidate.Contains("Remove-Variable", StringComparison.Ordinal)) return (0, 0);

            DeveloperDiagnostics.LogInfo("PSES", "Request-scoped generated invocation echo recovered at its submitted line boundary.", new Dictionary<string, object?>
            {
                ["requestId"] = _requestId,
                ["candidateLength"] = candidate.Length,
                ["contentOmitted"] = true
            });
            return (invocationStart, lineEnd - invocationStart);
        }

        private bool IsAwaitingPromptPrefixedNormalizedEcho(string pending)
        {
            foreach (var expected in _normalizedExpectedForms)
            {
                var firstToken = expected[..Math.Min(5, expected.Length)];
                var tokenIndex = pending.IndexOf(firstToken, StringComparison.Ordinal);
                if (tokenIndex < 0) continue;

                var lineStart = pending.LastIndexOf('\n', Math.Max(0, tokenIndex - 1));
                lineStart = lineStart < 0 ? 0 : lineStart + 1;
                if (!pending[lineStart..tokenIndex].Contains('>')) continue;

                var normalized = NormalizeEchoText(pending[tokenIndex..]);
                if (normalized.Length < expected.Length && expected.StartsWith(normalized, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private bool IsAwaitingRequestScopedGeneratedInvocationEcho(string pending)
        {
            if (!_preservePromptPrefix || _requestId == Guid.Empty)
            {
                return false;
            }

            // Generated commands carry their request ID in a private variable.
            // PSReadLine can redraw the submitted line
            // with cursor controls or partial chunks that temporarily break the
            // normalized-prefix check above. Once the prompt and this exact
            // request marker are both present, keep the candidate intact until
            // its line terminator lets the normal exact echo matcher decide.
            var selectionMarker = "__ps7sd_selection_success_" + _requestId.ToString("N", CultureInfo.InvariantCulture);
            var selectionMarkerIndex = pending.IndexOf(selectionMarker, StringComparison.Ordinal);
            if (selectionMarkerIndex > 0 && pending[selectionMarkerIndex - 1] == '$')
            {
                var selectionPromptIndex = pending.LastIndexOf('>', selectionMarkerIndex - 1);
                if (selectionPromptIndex >= 0 && pending.IndexOfAny(['\r', '\n'], selectionMarkerIndex + selectionMarker.Length) < 0)
                {
                    return true;
                }
            }

            var requestMarker = "__ps7sd_status_" + _requestId.ToString("N", CultureInfo.InvariantCulture);
            var markerIndex = pending.IndexOf(requestMarker, StringComparison.Ordinal);
            if (markerIndex < 0)
            {
                return false;
            }

            var promptIndex = pending.LastIndexOf('>', markerIndex - 1);
            if (promptIndex < 0)
            {
                return false;
            }

            return pending.IndexOf("& {", promptIndex + 1, markerIndex - promptIndex - 1, StringComparison.Ordinal) >= 0;
        }

        private static string NormalizeEchoText(string value)
        {
            var builder = new StringBuilder(value.Length);
            for (var index = 0; index < value.Length; index++)
            {
                var character = value[index];
                if (character == '\u001b')
                {
                    index = SkipAnsiControlSequence(value, index) - 1;
                    continue;
                }

                if (!char.IsControl(character) && !char.IsWhiteSpace(character)) builder.Append(character);
            }
            return builder.ToString();
        }

        private static string ExtractAnsiControlSequences(string value)
        {
            var controls = new StringBuilder();
            for (var index = 0; index < value.Length; index++)
            {
                if (value[index] != '\u001b' || index + 1 >= value.Length) continue;
                var start = index;
                if (value[index + 1] == '[')
                {
                    index += 2;
                    while (index < value.Length && value[index] is not (>= '@' and <= '~')) index++;
                    if (index < value.Length) controls.Append(value, start, index - start + 1);
                    else controls.Append(value.AsSpan(start));
                }
                else if (value[index + 1] == ']')
                {
                    index += 2;
                    while (index < value.Length && value[index] != '\a' && !(value[index] == '\u001b' && index + 1 < value.Length && value[index + 1] == '\\')) index++;
                    if (index < value.Length && value[index] == '\u001b') index++;
                    if (index < value.Length) controls.Append(value, start, index - start + 1);
                    else controls.Append(value.AsSpan(start));
                }
                else
                {
                    index++;
                    controls.Append(value, start, index - start + 1);
                }
            }
            return controls.ToString();
        }

        private static int CountRawCharactersForNormalizedLength(string value, int normalizedLength)
        {
            var count = 0;
            var rawIndex = 0;
            while (rawIndex < value.Length && count < normalizedLength)
            {
                var character = value[rawIndex];
                if (character == '\u001b')
                {
                    rawIndex = SkipAnsiControlSequence(value, rawIndex);
                    continue;
                }

                if (!char.IsControl(character) && !char.IsWhiteSpace(character)) count++;
                rawIndex++;
            }
            return count == normalizedLength ? rawIndex : 0;
        }

        private static int SkipAnsiControlSequence(string value, int start)
        {
            if (start + 1 >= value.Length)
            {
                return value.Length;
            }

            if (value[start + 1] == '[')
            {
                var index = start + 2;
                while (index < value.Length && value[index] is not (>= '@' and <= '~')) index++;
                return index < value.Length ? index + 1 : value.Length;
            }

            if (value[start + 1] == ']')
            {
                var index = start + 2;
                while (index < value.Length && value[index] != '\a' &&
                    !(value[index] == '\u001b' && index + 1 < value.Length && value[index + 1] == '\\'))
                {
                    index++;
                }

                if (index < value.Length && value[index] == '\u001b') index++;
                return index < value.Length ? index + 1 : value.Length;
            }

            return start + 2;
        }
    }

    private sealed record InputOutputProbe(string? OperationId, int Generation, int ProcessId, long StartedAt);

    internal sealed record StructuredMarkerResult(string Status, string? ErrorMessage);
}

using System.Collections.Concurrent;
using System.Diagnostics;
using PS7ScriptDesk.Application.Diagnostics;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.Application.Services;

/// <summary>
/// Application-owned authority for editor execution routing and dispatch.
/// </summary>
public sealed class EditorExecutionCoordinator : IEditorExecutionCoordinator
{
    public const string StructuredBackendId = "authoritative-pses-session";

    private static readonly ExecutionBackendCapabilities EmptyCapabilities = new(
        false, false, false, false, false, false, false, false, false, false);
    private readonly IReadOnlyDictionary<string, IEditorExecutionBackend> _backends;
    private readonly EditorExecutionFeatureGate _featureGate;
    private readonly ExecutionBackendAvailability _structuredAvailability;
    private readonly IEditorExecutionRequestClassifier _classifier;
    private readonly ConcurrentDictionary<Guid, byte> _activeRequests = new();
    private readonly ConcurrentDictionary<Guid, ExecutionRoutingDecision> _preparedDecisions = new();
    private ActiveEditorExecutionSnapshot? _activeExecution;
    private int _disposed;

    public EditorExecutionCoordinator(
        IEnumerable<IEditorExecutionBackend> backends,
        EditorExecutionFeatureGate featureGate,
        ExecutionBackendAvailability structuredAvailability = ExecutionBackendAvailability.Available,
        IEditorExecutionRequestClassifier? classifier = null)
    {
        ArgumentNullException.ThrowIfNull(backends);
        _featureGate = featureGate ?? throw new ArgumentNullException(nameof(featureGate));
        _backends = backends.ToDictionary(backend => backend.BackendId, StringComparer.OrdinalIgnoreCase);
        _structuredAvailability = structuredAvailability;
        _classifier = classifier ?? new UnknownExecutionRequestClassifier();
        foreach (var backend in _backends.Values)
        {
            backend.EventPublished += OnBackendEventPublished;
        }
    }

    public ActiveEditorExecutionSnapshot? ActiveExecution => Volatile.Read(ref _activeExecution);

    public event Action<EditorExecutionEvent>? EventPublished;

    public event Action? ActiveExecutionChanged;

    public ExecutionRoutingDecision Route(EditorExecutionRequest request)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);

        var decision = SelectBackend(request);
        _preparedDecisions[request.RequestId] = decision;
        LogRoutingDecision(request, decision, "ExecutionRoutingSelected");
        return decision;
    }

    public async Task<EditorExecutionResult> ExecuteAsync(EditorExecutionRequest request, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        var started = Stopwatch.StartNew();
        var decision = _preparedDecisions.TryRemove(request.RequestId, out var prepared)
            ? prepared
            : SelectBackend(request);

        if (!decision.Accepted || !_backends.TryGetValue(decision.BackendId, out var backend))
        {
            return Rejected(request, decision.SelectionReason ?? decision.Reason ?? "No compatible execution backend is available.", decision.BackendId);
        }

        if (!_activeRequests.TryAdd(request.RequestId, 0))
        {
            return Rejected(request, "A request with the same identifier is already executing.", backend.BackendId);
        }

        var activeExecution = new ActiveEditorExecutionSnapshot(
            request.RequestId,
            request.SessionGeneration,
            backend.BackendId,
            backend.Capabilities,
            DateTimeOffset.UtcNow);
        var competingExecution = Interlocked.CompareExchange(ref _activeExecution, activeExecution, null);
        if (competingExecution is not null)
        {
            _activeRequests.TryRemove(request.RequestId, out _);
            DeveloperDiagnostics.LogDecision(
                "Execution",
                "EditorExecutionAdmissionRejected",
                "Another editor request still owns the shared PowerShell session.",
                "ActiveRequest",
                new Dictionary<string, object?>
                {
                    ["requestId"] = request.RequestId,
                    ["activeRequestId"] = competingExecution.RequestId,
                    ["sessionGeneration"] = request.SessionGeneration,
                    ["activeSessionGeneration"] = competingExecution.SessionGeneration
                });
            return Rejected(request, "Another editor execution is already active.", backend.BackendId);
        }
        DeveloperDiagnostics.LogStateTransition(
            "Execution",
            "ActiveEditorExecution",
            "Idle",
            "Running",
            "Coordinator published an active interruptible editor execution.",
            new Dictionary<string, object?>
            {
                ["requestId"] = request.RequestId,
                ["selectedBackend"] = backend.BackendId,
                ["supportsTerminalInterrupt"] = backend.Capabilities.SupportsTerminalInterrupt,
                ["supportsCancellation"] = backend.Capabilities.SupportsCancellation
            });
        NotifyActiveExecutionChanged();

        try
        {
            DeveloperDiagnostics.LogOperationStart(
                "Execution",
                "CanonicalExecution",
                "Authoritative execution backend dispatch started.",
                request.RequestId.ToString("N"),
                new Dictionary<string, object?>
                {
                    ["requestId"] = request.RequestId,
                    ["gateRequested"] = decision.GateRequested,
                    ["structuredAvailable"] = decision.StructuredAvailability == ExecutionBackendAvailability.Available,
                    ["compatibilityState"] = decision.StructuredCompatibility.ToString(),
                    ["classification"] = decision.Classification.ToString(),
                    ["requiredCapabilities"] = decision.RequiredCapabilities,
                    ["selectedBackend"] = decision.SelectedBackend,
                    ["selectionReason"] = decision.SelectionReason,
                    ["sessionGeneration"] = request.SessionGeneration
                });
            var dispatchRequest = request with
            {
                DirectRunSelectionApproved = request.IsRunSelection
            };
            var result = await backend.ExecuteAsync(dispatchRequest, cancellationToken).ConfigureAwait(false);
            DeveloperDiagnostics.LogOperationStop(
                "Execution",
                "CanonicalExecution",
                "Authoritative execution backend dispatch completed.",
                started.ElapsedMilliseconds,
                new Dictionary<string, object?>
                {
                    ["requestId"] = request.RequestId,
                    ["selectedBackend"] = backend.BackendId,
                    ["result"] = result.Status.ToString(),
                    ["durationMs"] = started.ElapsedMilliseconds
                });
            return result with { BackendId = backend.BackendId, MonotonicDuration = started.Elapsed };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            DeveloperDiagnostics.LogInfo("Execution", "Authoritative execution canceled.", new Dictionary<string, object?> { ["requestId"] = request.RequestId, ["selectedBackend"] = backend.BackendId, ["durationMs"] = started.ElapsedMilliseconds });
            throw;
        }
        catch (Exception ex)
        {
            DeveloperDiagnostics.LogException("Execution", ex, "Authoritative execution backend dispatch failed.", new Dictionary<string, object?> { ["requestId"] = request.RequestId, ["selectedBackend"] = backend.BackendId, ["durationMs"] = started.ElapsedMilliseconds });
            return new EditorExecutionResult(request.RequestId, request.SessionGeneration, EditorExecutionStatus.Failed, Array.Empty<EditorOutputRecord>(), request.WorkingDirectory, null, ex.Message, DateTimeOffset.UtcNow - started.Elapsed, DateTimeOffset.UtcNow, backend.BackendId)
            {
                MonotonicDuration = started.Elapsed
            };
        }
        finally
        {
            _activeRequests.TryRemove(request.RequestId, out _);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _activeExecution, null, activeExecution), activeExecution))
            {
                DeveloperDiagnostics.LogStateTransition(
                    "Execution",
                    "ActiveEditorExecution",
                    "Running",
                    "Idle",
                    "Coordinator cleared the active editor execution after backend completion.",
                    new Dictionary<string, object?>
                    {
                        ["requestId"] = request.RequestId,
                        ["selectedBackend"] = backend.BackendId
                    });
                NotifyActiveExecutionChanged();
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var backend in _backends.Values)
        {
            backend.EventPublished -= OnBackendEventPublished;
        }
        _preparedDecisions.Clear();
        _activeRequests.Clear();
        Interlocked.Exchange(ref _activeExecution, null);
        EventPublished = null;
        ActiveExecutionChanged = null;
    }

    private void NotifyActiveExecutionChanged()
    {
        var handlers = ActiveExecutionChanged;
        if (handlers is null) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try { handler(); }
            catch (Exception ex)
            {
                DeveloperDiagnostics.LogException("Execution", ex,
                    "Editor execution lifecycle observer failed; coordinator ownership was retained.");
            }
        }
    }

    private ExecutionRoutingDecision SelectBackend(EditorExecutionRequest request)
    {
        var isRunFile = request.Mode == EditorExecutionMode.ScriptCall && !request.ExecuteInCurrentScope;
        var isBridgeEditorRequest = request.IsRunSelection || isRunFile;
        var classification = isBridgeEditorRequest
            ? new ExecutionRequestClassificationResult(
                ExecutionRequestClassification.KnownInteractive,
                new ExecutionCapabilityRequirements(
                    RequiresInteractiveInput: true,
                    RequiresSecureInput: true,
                    RequiresCurrentScope: request.IsRunSelection,
                    RequiresScriptCallIsolation: isRunFile,
                    RequiresTerminalInterrupt: true,
                    RequiresWorkingDirectoryContinuity: true),
                "Run Selection and Run File are admitted by PSES scheduler capabilities.")
            : _classifier.Classify(request);
        var requiredCapabilities = MergeRequirements(request.CapabilityRequirements, classification.RequiredCapabilities);
        var compatibility = _structuredAvailability switch
        {
            ExecutionBackendAvailability.Available => ExecutionCompatibilityState.Compatible,
            ExecutionBackendAvailability.RuntimeIncompatible => ExecutionCompatibilityState.RuntimeIncompatible,
            ExecutionBackendAvailability.InitializationFailed => ExecutionCompatibilityState.InitializationFailed,
            _ => ExecutionCompatibilityState.Unknown
        };

        ExecutionRoutingDecision Reject(string selectionReason, string reason, ExecutionBackendCapabilities? capabilities = null)
            => new(request.RequestId, StructuredBackendId, capabilities ?? EmptyCapabilities, false,
                reason, _featureGate.IsStructuredExecutionEnabled, _structuredAvailability, compatibility,
                classification.Classification, requiredCapabilities, selectionReason, DateTimeOffset.UtcNow);

        if (!_featureGate.IsStructuredExecutionEnabled)
            return Reject("BridgeUnavailable", "Structured execution is disabled.");
        if (_structuredAvailability != ExecutionBackendAvailability.Available)
            return Reject("BridgeUnavailable", _structuredAvailability switch
            {
                ExecutionBackendAvailability.RuntimeIncompatible => "The private bridge runtime is incompatible.",
                ExecutionBackendAvailability.InitializationFailed => "The private bridge runtime failed initialization.",
                _ => "The private bridge runtime is unavailable."
            });
        if (!_backends.TryGetValue(StructuredBackendId, out var structured) ||
            structured.Availability != ExecutionBackendAvailability.Available)
            return Reject("BridgeUnavailable", structured?.AvailabilityReason ?? "The authoritative PSES backend is unavailable.");

        var capabilityFailure = GetCapabilityFailure(requiredCapabilities, structured.Capabilities);
        if (capabilityFailure is not null)
            return Reject("CapabilityNotSupported", capabilityFailure, structured.Capabilities);
        if (!isBridgeEditorRequest && classification.Classification == ExecutionRequestClassification.KnownInteractive)
            return Reject("InteractiveCapabilityRequired", classification.Reason ?? "Interactive execution requires the PSES scheduler.", structured.Capabilities);

        return new ExecutionRoutingDecision(
            request.RequestId, StructuredBackendId, structured.Capabilities, true,
            null, true, structured.Availability, compatibility, classification.Classification,
            requiredCapabilities,
            isBridgeEditorRequest ? "PsesSchedulerAdmission"
                : classification.Classification == ExecutionRequestClassification.Unknown ? "StructuredEligibleUnknown" : "StructuredEligible",
            DateTimeOffset.UtcNow);
    }
    private void LogRoutingDecision(EditorExecutionRequest request, ExecutionRoutingDecision decision, string eventName)
    {
        DeveloperDiagnostics.LogDecision(
            "Execution",
            eventName,
            "Editor execution routing decision recorded.",
            decision.SelectedBackend,
            new Dictionary<string, object?>
            {
                ["requestId"] = decision.RequestId,
                ["gateRequested"] = decision.GateRequested,
                ["structuredAvailable"] = decision.StructuredAvailability == ExecutionBackendAvailability.Available,
                ["structuredAvailability"] = decision.StructuredAvailability.ToString(),
                ["compatibilityState"] = decision.StructuredCompatibility.ToString(),
                ["classification"] = decision.Classification.ToString(),
                ["requiredCapabilities"] = decision.RequiredCapabilities,
                ["selectedBackend"] = decision.SelectedBackend,
                ["selectionReason"] = decision.SelectionReason,
                ["directRunSelectionApproved"] = request.IsRunSelection && decision.Accepted,
                ["structuredUnknownDefault"] = string.Equals(decision.SelectionReason, "StructuredEligibleUnknown", StringComparison.Ordinal),
                ["sessionGeneration"] = request.SessionGeneration,
                ["scriptLength"] = request.ScriptText?.Length ?? 0,
                ["contentOmitted"] = true
            });
    }

    private static ExecutionCapabilityRequirements MergeRequirements(ExecutionCapabilityRequirements? request, ExecutionCapabilityRequirements classified)
    {
        request ??= new ExecutionCapabilityRequirements();
        return new ExecutionCapabilityRequirements(
            request.RequiresInteractiveInput || classified.RequiresInteractiveInput,
            request.RequiresSecureInput || classified.RequiresSecureInput,
            request.RequiresCurrentScope || classified.RequiresCurrentScope,
            request.RequiresTerminalInterrupt || classified.RequiresTerminalInterrupt,
            request.RequiresScriptCallIsolation || classified.RequiresScriptCallIsolation,
            request.RequiresWorkingDirectoryContinuity || classified.RequiresWorkingDirectoryContinuity,
            request.RequiresStructuredStreams || classified.RequiresStructuredStreams);
    }

    private static string? GetCapabilityFailure(ExecutionCapabilityRequirements requirements, ExecutionBackendCapabilities capabilities)
    {
        if (requirements.RequiresInteractiveInput && !capabilities.SupportsInteractiveInput) return "Interactive input is not supported by the selected backend.";
        if (requirements.RequiresSecureInput && !capabilities.SupportsSecureInput) return "Secure input is not supported by the selected backend.";
        if (requirements.RequiresCurrentScope && !capabilities.SupportsCurrentScope) return "Current-scope execution is not supported by the selected backend.";
        if (requirements.RequiresTerminalInterrupt && !capabilities.SupportsTerminalInterrupt) return "Terminal interrupt is not supported by the selected backend.";
        if (requirements.RequiresScriptCallIsolation && !capabilities.SupportsScriptCallIsolation) return "Script-call isolation is not supported by the selected backend.";
        if (requirements.RequiresWorkingDirectoryContinuity && !capabilities.SupportsWorkingDirectoryTracking) return "Working-directory continuity is not supported by the selected backend.";
        if (requirements.RequiresStructuredStreams && !capabilities.SupportsStructuredStreams) return "Structured streams are not supported by the selected backend.";
        return null;
    }

    private static EditorExecutionResult Rejected(EditorExecutionRequest request, string reason, string backendId = "none")
    {
        var now = DateTimeOffset.UtcNow;
        return new EditorExecutionResult(request.RequestId, request.SessionGeneration, EditorExecutionStatus.Rejected, Array.Empty<EditorOutputRecord>(), request.WorkingDirectory, null, reason, now, now, backendId, reason);
    }

    private void OnBackendEventPublished(EditorExecutionEvent executionEvent) => EventPublished?.Invoke(executionEvent);

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(EditorExecutionCoordinator));
        }
    }

    private sealed class UnknownExecutionRequestClassifier : IEditorExecutionRequestClassifier
    {
        public ExecutionRequestClassificationResult Classify(EditorExecutionRequest request)
            => new(ExecutionRequestClassification.Unknown, new ExecutionCapabilityRequirements(RequiresWorkingDirectoryContinuity: true), "No request classifier was configured.");
    }
}

using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.Tests;

public sealed class EditorExecutionCoordinatorTests
{
    [Fact]
    public void GateOff_RejectsRunFileWithoutFallback()
    {
        var backend = new FakeBackend(EditorExecutionCoordinator.StructuredBackendId, InteractiveStructuredCapabilities);
        using var coordinator = CreateCoordinator(backend, new EditorExecutionFeatureGate(false));
        var decision = coordinator.Route(CreateRunFileRequest());
        Assert.False(decision.Accepted);
        Assert.Equal("BridgeUnavailable", decision.SelectionReason);
        Assert.Equal(0, backend.ExecutionCount);
    }

    [Theory]
    [InlineData(ExecutionBackendAvailability.RuntimeIncompatible, ExecutionCompatibilityState.RuntimeIncompatible)]
    [InlineData(ExecutionBackendAvailability.InitializationFailed, ExecutionCompatibilityState.InitializationFailed)]
    [InlineData(ExecutionBackendAvailability.Unavailable, ExecutionCompatibilityState.Unknown)]
    public void UnavailableBridge_RejectsRunFile(ExecutionBackendAvailability availability, ExecutionCompatibilityState compatibility)
    {
        var backend = new FakeBackend(EditorExecutionCoordinator.StructuredBackendId, InteractiveStructuredCapabilities);
        using var coordinator = CreateCoordinator(backend, new EditorExecutionFeatureGate(true), availability);
        var decision = coordinator.Route(CreateRunFileRequest());
        Assert.False(decision.Accepted);
        Assert.Equal("BridgeUnavailable", decision.SelectionReason);
        Assert.Equal(compatibility, decision.StructuredCompatibility);
        Assert.Equal(0, backend.ExecutionCount);
    }

    [Fact]
    public void MissingAuthoritativeBackend_RejectsRunSelection()
    {
        using var coordinator = CreateCoordinator(null, new EditorExecutionFeatureGate(true));
        var decision = coordinator.Route(CreateRunSelectionRequest());
        Assert.False(decision.Accepted);
        Assert.Equal(EditorExecutionCoordinator.StructuredBackendId, decision.SelectedBackend);
    }

    [Fact]
    public void RunSelection_UsesPsesSchedulerRegardlessOfClassifier()
    {
        var backend = new FakeBackend(EditorExecutionCoordinator.StructuredBackendId, InteractiveStructuredCapabilities);
        using var coordinator = CreateCoordinator(backend, new EditorExecutionFeatureGate(true),
            classifier: new FakeClassifier(ExecutionRequestClassification.KnownInteractive));
        var decision = coordinator.Route(CreateRunSelectionRequest());
        Assert.True(decision.Accepted);
        Assert.Equal("PsesSchedulerAdmission", decision.SelectionReason);
    }

    [Fact]
    public async Task RunSelection_ApprovesOnlyTheAuthoritativeDispatch()
    {
        var backend = new FakeBackend(EditorExecutionCoordinator.StructuredBackendId, InteractiveStructuredCapabilities);
        using var coordinator = CreateCoordinator(backend, new EditorExecutionFeatureGate(true));
        var result = await coordinator.ExecuteAsync(CreateRunSelectionRequest());
        Assert.Equal(EditorExecutionStatus.Completed, result.Status);
        Assert.True(backend.LastRequest?.DirectRunSelectionApproved);
        Assert.False(backend.LastRequest?.DirectReadHostSelectionApproved);
        Assert.Equal(1, backend.ExecutionCount);
    }

    [Fact]
    public void RunFile_RequiresScriptCallIsolation()
    {
        var backend = new FakeBackend(EditorExecutionCoordinator.StructuredBackendId,
            InteractiveStructuredCapabilities with { SupportsScriptCallIsolation = false });
        using var coordinator = CreateCoordinator(backend, new EditorExecutionFeatureGate(true));
        var decision = coordinator.Route(CreateRunFileRequest());
        Assert.False(decision.Accepted);
        Assert.Equal("CapabilityNotSupported", decision.SelectionReason);
    }

    [Fact]
    public void UnknownRequest_UsesAuthoritativeBackendWhenCapabilitiesPermit()
    {
        var backend = new FakeBackend(EditorExecutionCoordinator.StructuredBackendId, InteractiveStructuredCapabilities);
        using var coordinator = CreateCoordinator(backend, new EditorExecutionFeatureGate(true),
            classifier: new FakeClassifier(ExecutionRequestClassification.Unknown));
        var decision = coordinator.Route(CreateRequest());
        Assert.True(decision.Accepted);
        Assert.Equal("StructuredEligibleUnknown", decision.SelectionReason);
    }

    [Fact]
    public void UnsupportedRequirement_IsRejected()
    {
        var backend = new FakeBackend(EditorExecutionCoordinator.StructuredBackendId, StructuredCapabilities);
        using var coordinator = CreateCoordinator(backend, new EditorExecutionFeatureGate(true));
        var decision = coordinator.Route(CreateRequest(new ExecutionCapabilityRequirements(RequiresInteractiveInput: true)));
        Assert.False(decision.Accepted);
        Assert.Equal("CapabilityNotSupported", decision.SelectionReason);
    }

    [Fact]
    public async Task PreparedRoute_DispatchesExactlyOnce()
    {
        var backend = new FakeBackend(EditorExecutionCoordinator.StructuredBackendId, InteractiveStructuredCapabilities);
        using var coordinator = CreateCoordinator(backend, new EditorExecutionFeatureGate(true));
        var request = CreateRunFileRequest();
        Assert.True(coordinator.Route(request).Accepted);
        var result = await coordinator.ExecuteAsync(request);
        Assert.Equal(EditorExecutionStatus.Completed, result.Status);
        Assert.Equal(1, backend.ExecutionCount);
        Assert.Equal(request.RequestId, result.RequestId);
    }

    [Fact]
    public async Task DuplicateRequestId_IsRejectedWhileFirstExecutionIsActive()
    {
        var backend = new FakeBackend(EditorExecutionCoordinator.StructuredBackendId, InteractiveStructuredCapabilities)
        { Release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var coordinator = CreateCoordinator(backend, new EditorExecutionFeatureGate(true));
        var request = CreateRunFileRequest();
        var first = coordinator.ExecuteAsync(request);
        var second = await coordinator.ExecuteAsync(request);
        Assert.Equal(EditorExecutionStatus.Rejected, second.Status);
        backend.Release.SetResult(true);
        Assert.Equal(EditorExecutionStatus.Completed, (await first).Status);
        Assert.Equal(1, backend.ExecutionCount);
    }

    [Fact]
    public async Task BackendEvent_CannotReleaseSharedSessionOwnership()
    {
        var backend = new FakeBackend(EditorExecutionCoordinator.StructuredBackendId, InteractiveStructuredCapabilities)
        { Release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var coordinator = CreateCoordinator(backend, new EditorExecutionFeatureGate(true));
        var firstRequest = CreateRunFileRequest();
        var secondRequest = CreateRunFileRequest();
        var first = coordinator.ExecuteAsync(firstRequest);
        Assert.Equal(firstRequest.RequestId, coordinator.ActiveExecution?.RequestId);
        backend.PublishCompletion(firstRequest);
        Assert.Equal(EditorExecutionStatus.Rejected, (await coordinator.ExecuteAsync(secondRequest)).Status);
        Assert.Equal(firstRequest.RequestId, coordinator.ActiveExecution?.RequestId);
        backend.Release.SetResult(true);
        Assert.Equal(EditorExecutionStatus.Completed, (await first).Status);
        Assert.Null(coordinator.ActiveExecution);
    }

    [Fact]
    public async Task ActiveSnapshot_TracksAuthoritativeBackendAndMonotonicDuration()
    {
        var backend = new FakeBackend(EditorExecutionCoordinator.StructuredBackendId, InteractiveStructuredCapabilities,
            TimeSpan.FromMilliseconds(80));
        using var coordinator = CreateCoordinator(backend, new EditorExecutionFeatureGate(true));
        var request = CreateRunFileRequest();
        var execution = coordinator.ExecuteAsync(request);
        await WaitUntilAsync(() => coordinator.ActiveExecution is not null);
        Assert.Equal(request.RequestId, coordinator.ActiveExecution?.RequestId);
        Assert.True(coordinator.ActiveExecution?.Capabilities.SupportsCancellation);
        var result = await execution;
        Assert.Null(coordinator.ActiveExecution);
        Assert.NotNull(result.MonotonicDuration);
        Assert.True(result.Duration >= TimeSpan.FromMilliseconds(70));
    }

    private static EditorExecutionCoordinator CreateCoordinator(
        FakeBackend? backend, EditorExecutionFeatureGate gate,
        ExecutionBackendAvailability availability = ExecutionBackendAvailability.Available,
        IEditorExecutionRequestClassifier? classifier = null)
        => new(backend is null ? Array.Empty<IEditorExecutionBackend>() : [backend],
            gate, availability, classifier ?? new FakeClassifier(ExecutionRequestClassification.KnownNonInteractive));

    private static EditorExecutionRequest CreateRequest(ExecutionCapabilityRequirements? requirements = null)
        => new(Guid.NewGuid(), 1, EditorExecutionMode.CurrentScope, "Test.ps1", "Write-Output test",
            CapabilityRequirements: requirements);
    private static EditorExecutionRequest CreateRunFileRequest()
        => new(Guid.NewGuid(), 1, EditorExecutionMode.ScriptCall, "Test.ps1", "Write-Output test",
            ExecuteInCurrentScope: false);
    private static EditorExecutionRequest CreateRunSelectionRequest()
        => new(Guid.NewGuid(), 1, EditorExecutionMode.RunSelection, "Test.ps1", "Write-Output test",
            ExecuteInCurrentScope: true);

    private static readonly ExecutionBackendCapabilities StructuredCapabilities =
        new(false, false, true, false, false, true, true, true, true, true, true);
    private static readonly ExecutionBackendCapabilities InteractiveStructuredCapabilities =
        new(true, true, true, true, true, false, true, true, true, true, true);
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (condition()) return;
            await Task.Delay(5);
        }

        Assert.True(condition(), "Condition did not become true within the test timeout.");
    }

    private sealed class FakeClassifier : IEditorExecutionRequestClassifier
    {
        private readonly ExecutionRequestClassification _classification;
        private readonly ExecutionCapabilityRequirements _requirements;
        private readonly string? _reason;

        public FakeClassifier(ExecutionRequestClassification classification,
            ExecutionCapabilityRequirements? requirements = null, string? reason = null)
        {
            _classification = classification;
            _requirements = requirements ?? new ExecutionCapabilityRequirements();
            _reason = reason;
        }

        public ExecutionRequestClassificationResult Classify(EditorExecutionRequest request)
            => new(_classification, _requirements, _reason ?? "Test classification");
    }

    private sealed class FakeBackend : IEditorExecutionBackend
    {
        private readonly TimeSpan _delay;

        public FakeBackend(string backendId, ExecutionBackendCapabilities capabilities, TimeSpan? delay = null)
        {
            BackendId = backendId;
            Capabilities = capabilities;
            _delay = delay ?? TimeSpan.Zero;
        }

        public string BackendId { get; }
        public ExecutionBackendCapabilities Capabilities { get; }
        public ExecutionBackendAvailability Availability => ExecutionBackendAvailability.Available;
        public string? AvailabilityReason => null;
        public int ExecutionCount { get; private set; }
        public EditorExecutionRequest? LastRequest { get; private set; }
        public TaskCompletionSource<bool>? Release { get; set; }
        public event Action<EditorExecutionEvent>? EventPublished;

        public void PublishCompletion(EditorExecutionRequest request)
            => EventPublished?.Invoke(new EditorExecutionEvent(EditorExecutionEventKind.Completed, request.RequestId, request.SessionGeneration, 1, Timestamp: DateTimeOffset.UtcNow, BackendId: BackendId));

        public async Task<EditorExecutionResult> ExecuteAsync(EditorExecutionRequest request, CancellationToken cancellationToken)
        {
            ExecutionCount++;
            LastRequest = request;
            if (Release is not null) await Release.Task.WaitAsync(cancellationToken);
            if (_delay > TimeSpan.Zero) await Task.Delay(_delay, cancellationToken);
            var now = DateTimeOffset.UtcNow;
            EventPublished?.Invoke(new EditorExecutionEvent(EditorExecutionEventKind.Completed, request.RequestId, request.SessionGeneration, 1, Timestamp: now, BackendId: BackendId));
            return new EditorExecutionResult(request.RequestId, request.SessionGeneration, EditorExecutionStatus.Completed, Array.Empty<EditorOutputRecord>(), request.WorkingDirectory, null, null, now, now, BackendId);
        }
    }
}

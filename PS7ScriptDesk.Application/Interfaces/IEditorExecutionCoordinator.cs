using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.Application.Interfaces;

public interface IEditorExecutionCoordinator : IDisposable
{
    ActiveEditorExecutionSnapshot? ActiveExecution { get; }

    event Action<EditorExecutionEvent>? EventPublished;

    event Action? ActiveExecutionChanged;

    ExecutionRoutingDecision Route(EditorExecutionRequest request);

    Task<EditorExecutionResult> ExecuteAsync(EditorExecutionRequest request, CancellationToken cancellationToken = default);
}

public sealed record ExecutionRoutingDecision(
    Guid RequestId,
    string BackendId,
    ExecutionBackendCapabilities Capabilities,
    bool Accepted,
    string? Reason,
    bool GateRequested = false,
    ExecutionBackendAvailability StructuredAvailability = ExecutionBackendAvailability.Unavailable,
    ExecutionCompatibilityState StructuredCompatibility = ExecutionCompatibilityState.NotRequested,
    ExecutionRequestClassification Classification = ExecutionRequestClassification.Unknown,
    ExecutionCapabilityRequirements? RequiredCapabilities = null,
    string? SelectionReason = null,
    DateTimeOffset? Timestamp = null)
{
    public string SelectedBackend => BackendId;
}

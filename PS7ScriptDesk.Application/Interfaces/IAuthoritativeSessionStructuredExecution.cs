using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.Application.Interfaces;

/// <summary>
/// Structured execution contract over the already-authoritative interactive session.
/// Implementations must not create another PowerShell process or in-process runspace.
/// </summary>
public interface IAuthoritativeSessionStructuredExecution
{
    bool IsSessionRunning { get; }

    int? ProcessId { get; }

    int SessionGeneration { get; }

    string? CurrentWorkingDirectory { get; }

    /// <summary>
    /// Attempts a request-correlated native interrupt against the currently dispatched
    /// structured operation. The implementation validates all captured session and
    /// process identities at native input admission.
    /// </summary>
    Task<bool> InterruptStructuredExecutionAsync(
        Guid requestId,
        Guid runtimeSessionId,
        long? runtimeGeneration,
        int terminalGeneration,
        int processId,
        Action? brokerCancellation = null);

    Task<AuthoritativeStructuredExecutionResult> ExecuteStructuredScriptAsync(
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
        EditorExecutionTarget? expectedTarget = null);
}

public sealed record AuthoritativeStructuredExecutionResult(
    EditorExecutionStatus Status,
    string? CurrentWorkingDirectory,
    string? ErrorMessage,
    bool CompletionObserved,
    bool RecoveryRequired = false);

using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.Application.Services;

namespace PS7ScriptDesk.Application.Interfaces;

public interface IInteractiveTerminalCoordinator
{
    InteractiveTerminalSnapshot Snapshot { get; }

    InteractiveTerminalState State { get; }

    bool CanStartEditorExecution { get; }

    string InstanceId { get; }

    event EventHandler? StateChanged;

    void SetState(InteractiveTerminalState state, string? reason = null);

    bool TryReplaceGeneration(int generation, InteractiveTerminalState state, string? reason = null);

    bool TryCaptureInputOwnershipSnapshots(
        TerminalOutputMultiplexer multiplexer,
        out InteractiveTerminalSnapshot coordinatorSnapshot,
        out InteractiveTerminalSnapshot multiplexerSnapshot);

    bool TryPublishInputOwnership(
        TerminalOutputMultiplexer multiplexer,
        InteractiveTerminalSnapshot expectedCoordinator,
        InteractiveTerminalSnapshot expectedMultiplexer,
        long inputOperationOrder,
        InteractiveTerminalState state,
        string? reason,
        Func<bool>? runtimeIdentityIsCurrent = null);

    void ObserveInputOperation(long inputOperationOrder);
}

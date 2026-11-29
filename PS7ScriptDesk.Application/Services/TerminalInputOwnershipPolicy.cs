using PS7ScriptDesk.Application.Diagnostics;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.Application.Services;

/// <summary>Applies only transport-accepted terminal input to the existing readiness owners.</summary>
public static class TerminalInputOwnershipPolicy
{
    public static bool HasActiveExecutionOwner(
        bool editorExecutionRunning,
        bool stopInProgress,
        bool debuggerActive,
        bool consoleCommandInProgress,
        PowerShellRuntimeSessionSnapshot? runtime) =>
        editorExecutionRunning || stopInProgress || debuggerActive || consoleCommandInProgress ||
        runtime?.State is PowerShellRuntimeSessionState.Executing or PowerShellRuntimeSessionState.Debugging or PowerShellRuntimeSessionState.Stopping ||
        runtime?.LifecyclePhase is not (null or PowerShellRuntimeLifecyclePhase.Stable);

    public static bool TryGetOwnershipState(
        string inputClass,
        string data,
        InteractiveTerminalState currentState,
        out InteractiveTerminalState requestedState)
    {
        if (string.Equals(inputClass, "CtrlC", StringComparison.Ordinal))
        {
            requestedState = InteractiveTerminalState.InteractiveCommandRunning;
            return true;
        }

        if (!TerminalInputClassifier.EstablishesUserEditOwnership(inputClass))
        {
            requestedState = currentState;
            return false;
        }

        requestedState = data.Contains('\r') || data.Contains('\n')
            ? InteractiveTerminalState.InteractiveCommandRunning
            : InteractiveTerminalState.InteractiveInputEditing;
        return true;
    }

    public static bool TryPublishAcceptedInput(
        IInteractiveTerminalCoordinator coordinator,
        TerminalOutputMultiplexer multiplexer,
        InteractiveTerminalSnapshot expectedCoordinator,
        InteractiveTerminalSnapshot expectedMultiplexer,
        long inputOperationOrder,
        string inputClass,
        string data,
        bool executionOwnerActive,
        Func<bool> runtimeContextIsCurrent)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(multiplexer);
        ArgumentNullException.ThrowIfNull(runtimeContextIsCurrent);
        if (executionOwnerActive || !TryGetOwnershipState(inputClass, data, expectedCoordinator.State, out var requestedState))
            return false;

        // This method is called only after transport admission succeeded. Only
        // accepted input that changes ownership may supersede an earlier write;
        // rejected or ownership-neutral operations never reach this point.
        coordinator.ObserveInputOperation(inputOperationOrder);

        var reason = string.Equals(inputClass, "CtrlC", StringComparison.Ordinal)
            ? "Ctrl+C was forwarded; waiting for the backend prompt."
            : "User input was admitted by the interactive terminal.";
        return coordinator.TryPublishInputOwnership(
            multiplexer,
            expectedCoordinator,
            expectedMultiplexer,
            inputOperationOrder,
            requestedState,
            reason,
            runtimeContextIsCurrent);
    }
}

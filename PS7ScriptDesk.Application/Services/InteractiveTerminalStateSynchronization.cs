namespace PS7ScriptDesk.Application.Services;

/// <summary>One in-process synchronization authority for the two interactive-state projections.</summary>
public sealed class InteractiveTerminalStateSynchronization
{
    internal object SyncRoot { get; } = new();

    public static void Bind(
        InteractiveTerminalCoordinator coordinator,
        TerminalOutputMultiplexer multiplexer,
        InteractiveTerminalStateSynchronization synchronization)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(multiplexer);
        ArgumentNullException.ThrowIfNull(synchronization);
        coordinator.BindSynchronization(synchronization);
        multiplexer.BindSynchronization(synchronization);
    }
}

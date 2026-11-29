using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Application.Diagnostics;
using PS7ScriptDesk.Domain.Models;
using System.Diagnostics;

namespace PS7ScriptDesk.Application.Services;

public sealed class InteractiveTerminalCoordinator : IInteractiveTerminalCoordinator
{
    private InteractiveTerminalStateSynchronization _synchronization;
    private object _syncRoot => _synchronization.SyncRoot;
    private long _lastPublishedInputOperation;
    private long _latestObservedInputOperation;
    private InteractiveTerminalSnapshot _snapshot = new(
        0,
        InteractiveTerminalState.Unavailable,
        "Terminal state has not been initialized.",
        DateTimeOffset.UtcNow);
    public string InstanceId { get; } = Guid.NewGuid().ToString("N");

    public InteractiveTerminalCoordinator(InteractiveTerminalStateSynchronization? synchronization = null)
    {
        _synchronization = synchronization ?? new InteractiveTerminalStateSynchronization();
    }

    internal void BindSynchronization(InteractiveTerminalStateSynchronization synchronization)
    {
        _synchronization = synchronization ?? throw new ArgumentNullException(nameof(synchronization));
    }

    public InteractiveTerminalSnapshot Snapshot
    {
        get
        {
            lock (_syncRoot)
            {
                return _snapshot;
            }
        }
    }

    public InteractiveTerminalState State
    {
        get
        {
            lock (_syncRoot)
            {
                return _snapshot.State;
            }
        }
    }

    public bool CanStartEditorExecution => EditorExecutionAdmissionPolicy.CanStart(State);

    public event EventHandler? StateChanged;

    public void SetState(InteractiveTerminalState state, string? reason = null)
    {
        var stateChanged = false;
        var previous = _snapshot;
        var current = _snapshot;
        lock (_syncRoot)
        {
            previous = _snapshot;
            _snapshot = _snapshot with
            {
                State = state,
                Reason = reason,
                Timestamp = DateTimeOffset.UtcNow,
                Revision = _snapshot.Revision + 1
            };
            current = _snapshot;
            stateChanged = previous.State != _snapshot.State || previous.Generation != _snapshot.Generation;
        }

        if (stateChanged)
        {
            LogTransition(previous, current, reason);
            RaiseStateChanged();
        }
    }

    public bool TryReplaceGeneration(int generation, InteractiveTerminalState state, string? reason = null)
    {
        var stateChanged = false;
        var previous = _snapshot;
        var current = _snapshot;
        lock (_syncRoot)
        {
            if (generation < _snapshot.Generation)
            {
                return false;
            }

            // Output readers can observe the first prompt before the owning
            // session-start lifecycle event is published. Do not regress an
            // already-ready generation back to Starting; doing so leaves the
            // editor execution command disabled until another prompt event
            // (historically Ctrl+C) arrives.
            if (generation == _snapshot.Generation &&
                _snapshot.State == InteractiveTerminalState.InteractiveIdleAtPrompt &&
                state == InteractiveTerminalState.Starting)
            {
                DeveloperDiagnostics.LogDecision(
                    "Terminal",
                    "PreservePromptReadyState",
                    "Ignored a late session-start transition that would regress an already prompt-ready generation.",
                    "PromptReadyAlreadyObserved",
                    new Dictionary<string, object?>
                    {
                        ["generation"] = generation,
                        ["currentState"] = _snapshot.State.ToString(),
                        ["requestedState"] = state.ToString()
                    });
                return true;
            }

            previous = _snapshot;
            _snapshot = new InteractiveTerminalSnapshot(
                generation,
                state,
                reason,
                DateTimeOffset.UtcNow,
                _snapshot.Revision + 1);
            current = _snapshot;
            stateChanged = previous.State != _snapshot.State || previous.Generation != _snapshot.Generation;
        }

        if (stateChanged)
        {
            LogTransition(previous, current, reason);
            RaiseStateChanged();
        }

        return true;
    }

    public bool TryPublishInputOwnership(
        TerminalOutputMultiplexer multiplexer,
        InteractiveTerminalSnapshot expectedCoordinator,
        InteractiveTerminalSnapshot expectedMultiplexer,
        long inputOperationOrder,
        InteractiveTerminalState state,
        string? reason,
        Func<bool>? runtimeIdentityIsCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(multiplexer);
        if (!ReferenceEquals(_synchronization, multiplexer.Synchronization))
            return false;
        if (runtimeIdentityIsCurrent is not null && !runtimeIdentityIsCurrent())
            return false;

        InteractiveTerminalSnapshot previous;
        InteractiveTerminalSnapshot current;
        lock (_syncRoot)
        {
            if (_snapshot.Revision != expectedCoordinator.Revision ||
                _snapshot.Generation != expectedCoordinator.Generation ||
                multiplexer.InteractiveSnapshotUnsafe.Revision != expectedMultiplexer.Revision ||
                multiplexer.InteractiveSnapshotUnsafe.Generation != expectedMultiplexer.Generation ||
                _snapshot.Generation != multiplexer.InteractiveSnapshotUnsafe.Generation ||
                _snapshot.State != multiplexer.InteractiveSnapshotUnsafe.State ||
                inputOperationOrder != _latestObservedInputOperation ||
                inputOperationOrder <= _lastPublishedInputOperation ||
                multiplexer.HasExecutionOwnerUnsafe ||
                !IsOwnershipPublishable(_snapshot.State))
                return false;

            previous = _snapshot;
            current = _snapshot with
            {
                State = state,
                Reason = reason,
                Timestamp = DateTimeOffset.UtcNow,
                Revision = _snapshot.Revision + 1
            };
            _snapshot = current;
            multiplexer.SetInputOwnershipUnsafe(state, reason);
            _lastPublishedInputOperation = inputOperationOrder;
        }

        if (previous.State != current.State || previous.Generation != current.Generation)
        {
            LogTransition(previous, current, reason);
            RaiseStateChanged();
        }
        return true;
    }

    public void ObserveInputOperation(long inputOperationOrder)
    {
        if (inputOperationOrder <= 0)
            throw new ArgumentOutOfRangeException(nameof(inputOperationOrder));
        lock (_syncRoot)
        {
            if (inputOperationOrder > _latestObservedInputOperation)
                _latestObservedInputOperation = inputOperationOrder;
        }
    }

    public bool TryCaptureInputOwnershipSnapshots(
        TerminalOutputMultiplexer multiplexer,
        out InteractiveTerminalSnapshot coordinatorSnapshot,
        out InteractiveTerminalSnapshot multiplexerSnapshot)
    {
        ArgumentNullException.ThrowIfNull(multiplexer);
        if (!ReferenceEquals(_synchronization, multiplexer.Synchronization))
        {
            coordinatorSnapshot = Snapshot;
            multiplexerSnapshot = multiplexer.InteractiveSnapshot;
            return false;
        }

        lock (_syncRoot)
        {
            coordinatorSnapshot = _snapshot;
            multiplexerSnapshot = multiplexer.InteractiveSnapshotUnsafe;
            return true;
        }
    }

    private static bool IsOwnershipPublishable(InteractiveTerminalState state) =>
        state is InteractiveTerminalState.InteractiveIdleAtPrompt or
            InteractiveTerminalState.InteractiveInputEditing or
            InteractiveTerminalState.InteractiveCommandRunning;

    private void RaiseStateChanged()
    {
        var handlers = StateChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (EventHandler handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                DeveloperDiagnostics.LogException(
                    "Terminal",
                    ex,
                    "Interactive terminal state notification subscriber failed; coordinator state was retained.");
            }
        }
    }

    private void LogTransition(InteractiveTerminalSnapshot previous, InteractiveTerminalSnapshot current, string? reason)
    {
        DeveloperDiagnostics.LogStateTransition(
            "Terminal",
            "InteractiveTerminalReadiness",
            previous.State.ToString(),
            current.State.ToString(),
            reason ?? "Interactive terminal state changed.",
            new Dictionary<string, object?>
            {
                ["generation"] = current.Generation,
                ["previousGeneration"] = previous.Generation,
                ["previousReason"] = previous.Reason,
                ["nextReason"] = current.Reason,
                ["monotonicTimestamp"] = Stopwatch.GetTimestamp()
            });
    }
}

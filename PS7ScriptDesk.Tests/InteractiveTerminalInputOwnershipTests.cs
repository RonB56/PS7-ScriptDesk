using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.Tests;

public sealed class InteractiveTerminalInputOwnershipTests
{
    [Theory]
    [InlineData("Text", "abc", InteractiveTerminalState.InteractiveInputEditing)]
    [InlineData("Enter", "\r", InteractiveTerminalState.InteractiveCommandRunning)]
    [InlineData("CtrlC", "\u0003", InteractiveTerminalState.InteractiveCommandRunning)]
    [InlineData("FunctionKeyF8", "\u001b[19~", InteractiveTerminalState.InteractiveInputEditing)]
    public void Input_classification_produces_only_conservative_ownership_states(
        string inputClass,
        string data,
        InteractiveTerminalState expected)
    {
        Assert.True(TerminalInputOwnershipPolicy.TryGetOwnershipState(
            inputClass, data, InteractiveTerminalState.InteractiveIdleAtPrompt, out var actual));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Successful_publication_updates_both_state_projections_together()
    {
        var (coordinator, multiplexer) = CreateReadyPair();
        coordinator.ObserveInputOperation(1);
        Assert.True(coordinator.TryCaptureInputOwnershipSnapshots(multiplexer, out var coordinatorBefore, out var muxBefore));

        Assert.True(coordinator.TryPublishInputOwnership(multiplexer, coordinatorBefore, muxBefore, 1,
            InteractiveTerminalState.InteractiveInputEditing, "accepted input", () => true));

        Assert.Equal(InteractiveTerminalState.InteractiveInputEditing, coordinator.State);
        Assert.Equal(coordinator.Snapshot.State, multiplexer.InteractiveState);
        Assert.Equal(coordinator.Snapshot.Revision, multiplexer.InteractiveSnapshot.Revision);
    }

    [Fact]
    public void Newer_prompt_revision_rejects_delayed_input_publication()
    {
        var (coordinator, multiplexer) = CreateReadyPair();
        coordinator.ObserveInputOperation(1);
        Assert.True(coordinator.TryCaptureInputOwnershipSnapshots(multiplexer, out var coordinatorBefore, out var muxBefore));
        coordinator.SetState(InteractiveTerminalState.InteractiveIdleAtPrompt, "new prompt observation");

        Assert.False(coordinator.TryPublishInputOwnership(multiplexer, coordinatorBefore, muxBefore, 1,
            InteractiveTerminalState.InteractiveCommandRunning, "late Enter", () => true));
        Assert.Equal(InteractiveTerminalState.InteractiveIdleAtPrompt, coordinator.State);
        Assert.Equal(InteractiveTerminalState.InteractiveIdleAtPrompt, multiplexer.InteractiveState);
    }

    [Fact]
    public void Newer_input_completion_wins_and_older_completion_cannot_regress_state()
    {
        var (coordinator, multiplexer) = CreateReadyPair();
        coordinator.ObserveInputOperation(1);
        Assert.True(coordinator.TryCaptureInputOwnershipSnapshots(multiplexer, out var coordinatorBefore, out var muxBefore));
        coordinator.ObserveInputOperation(2);

        Assert.True(coordinator.TryPublishInputOwnership(multiplexer, coordinatorBefore, muxBefore, 2,
            InteractiveTerminalState.InteractiveCommandRunning, "newer Enter", () => true));
        Assert.False(coordinator.TryPublishInputOwnership(multiplexer, coordinatorBefore, muxBefore, 1,
            InteractiveTerminalState.InteractiveInputEditing, "older text completion", () => true));
        Assert.Equal(InteractiveTerminalState.InteractiveCommandRunning, coordinator.State);
        Assert.Equal(coordinator.Snapshot.Revision, multiplexer.InteractiveSnapshot.Revision);
    }

    [Fact]
    public void Newer_rejected_input_operation_does_not_erase_accepted_edit()
    {
        var (coordinator, multiplexer) = CreateReadyPair();
        Assert.True(coordinator.TryCaptureInputOwnershipSnapshots(multiplexer, out var coordinatorBefore, out var muxBefore));
        // Input 1 was transport-accepted, but its completion is delayed. A later
        // rejected transport never reaches TryPublishAcceptedInput, so it cannot
        // advance accepted ownership ordering before input 1 publishes.
        Assert.True(TerminalInputOwnershipPolicy.TryPublishAcceptedInput(
            coordinator, multiplexer, coordinatorBefore, muxBefore, 1,
            "PrintableText", "abc", false, () => true));
        Assert.Equal(InteractiveTerminalState.InteractiveInputEditing, coordinator.State);
        Assert.Equal(InteractiveTerminalState.InteractiveInputEditing, multiplexer.InteractiveState);
        Assert.Equal(coordinator.Snapshot.Revision, multiplexer.InteractiveSnapshot.Revision);
    }

    [Fact]
    public void Accepted_ownership_neutral_input_preserves_earlier_accepted_edit()
    {
        var (coordinator, multiplexer) = CreateReadyPair();
        Assert.True(coordinator.TryCaptureInputOwnershipSnapshots(multiplexer, out var coordinatorBefore, out var muxBefore));
        // Input 1 is an accepted edit whose ownership publication is delayed.
        Assert.False(TerminalInputOwnershipPolicy.TryPublishAcceptedInput(
            coordinator, multiplexer, coordinatorBefore, muxBefore, 2,
            "FocusIn", "\u001b[I", false, () => true));
        Assert.True(TerminalInputOwnershipPolicy.TryPublishAcceptedInput(
            coordinator, multiplexer, coordinatorBefore, muxBefore, 1,
            "PrintableText", "abc", false, () => true));

        Assert.Equal(InteractiveTerminalState.InteractiveInputEditing, coordinator.State);
        Assert.Equal(InteractiveTerminalState.InteractiveInputEditing, multiplexer.InteractiveState);
        Assert.Equal(coordinator.Snapshot.Revision, multiplexer.InteractiveSnapshot.Revision);
    }

    [Fact]
    public void Session_or_terminal_generation_replacement_rejects_stale_publication()
    {
        var (coordinator, multiplexer) = CreateReadyPair();
        coordinator.ObserveInputOperation(1);
        Assert.True(coordinator.TryCaptureInputOwnershipSnapshots(multiplexer, out var coordinatorBefore, out var muxBefore));
        coordinator.TryReplaceGeneration(2, InteractiveTerminalState.InteractiveIdleAtPrompt, "replacement");
        multiplexer.TryReplaceInteractiveGeneration(2, InteractiveTerminalState.InteractiveIdleAtPrompt, "replacement");

        Assert.False(coordinator.TryPublishInputOwnership(multiplexer, coordinatorBefore, muxBefore, 1,
            InteractiveTerminalState.InteractiveInputEditing, "old session input", () => false));
        Assert.Equal(2, coordinator.Snapshot.Generation);
        Assert.Equal(2, multiplexer.InteractiveSnapshot.Generation);
        Assert.Equal(InteractiveTerminalState.InteractiveIdleAtPrompt, coordinator.State);
    }

    [Fact]
    public void Editor_owner_acquisition_during_transport_prevents_idle_console_reclassification()
    {
        var (coordinator, multiplexer) = CreateReadyPair();
        coordinator.ObserveInputOperation(1);
        Assert.True(coordinator.TryCaptureInputOwnershipSnapshots(multiplexer, out var coordinatorBefore, out var muxBefore));
        var facts = new EditorExecutionAdmissionFacts(
            InteractiveTerminalState.InteractiveIdleAtPrompt, true, true, true,
            PowerShellRuntimeSessionState.Ready, PowerShellRuntimeLifecyclePhase.Stable);
        Assert.True(multiplexer.TryBeginEditorExecution(Guid.NewGuid(), facts, out _));

        Assert.False(coordinator.TryPublishInputOwnership(multiplexer, coordinatorBefore, muxBefore, 1,
            InteractiveTerminalState.InteractiveInputEditing, "input accepted during editor ownership", () => true));
        Assert.Equal(InteractiveTerminalState.InteractiveIdleAtPrompt, coordinator.State);
        Assert.Equal(InteractiveTerminalState.InteractiveIdleAtPrompt, multiplexer.InteractiveState);
    }

    [Fact]
    public void Stale_runtime_identity_rejects_publication_without_changing_either_projection()
    {
        var (coordinator, multiplexer) = CreateReadyPair();
        coordinator.ObserveInputOperation(1);
        Assert.True(coordinator.TryCaptureInputOwnershipSnapshots(multiplexer, out var coordinatorBefore, out var muxBefore));

        Assert.False(coordinator.TryPublishInputOwnership(multiplexer, coordinatorBefore, muxBefore, 1,
            InteractiveTerminalState.InteractiveInputEditing, "runtime replaced", () => false));
        Assert.Equal(InteractiveTerminalState.InteractiveIdleAtPrompt, coordinator.State);
        Assert.Equal(InteractiveTerminalState.InteractiveIdleAtPrompt, multiplexer.InteractiveState);
    }

    private static (InteractiveTerminalCoordinator Coordinator, TerminalOutputMultiplexer Multiplexer) CreateReadyPair()
    {
        var synchronization = new InteractiveTerminalStateSynchronization();
        var coordinator = new InteractiveTerminalCoordinator(synchronization);
        var multiplexer = new TerminalOutputMultiplexer(synchronization);
        coordinator.TryReplaceGeneration(1, InteractiveTerminalState.InteractiveIdleAtPrompt, "test-ready");
        multiplexer.TryReplaceInteractiveGeneration(1, InteractiveTerminalState.InteractiveIdleAtPrompt, "test-ready");
        return (coordinator, multiplexer);
    }
}

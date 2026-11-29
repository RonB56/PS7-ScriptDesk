using System.Windows.Input;
using PS7ScriptDesk.Shell.Interaction;

namespace PS7ScriptDesk.Tests;

public sealed class InteractionCommandRouterTests
{
    public static IEnumerable<object[]> ReservedGestures => new[]
    {
        new object[] { Key.F1, ModifierKeys.None, "Help" },
        new object[] { Key.F3, ModifierKeys.None, "FindNext" },
        new object[] { Key.F3, ModifierKeys.Shift, "FindPrevious" },
        new object[] { Key.F5, ModifierKeys.None, "StartDebug" },
        new object[] { Key.F5, ModifierKeys.Control, "RunFile" },
        new object[] { Key.F5, ModifierKeys.Shift, "StopDebug" },
        new object[] { Key.F6, ModifierKeys.Control | ModifierKeys.Shift, "LeaveTerminal" },
        new object[] { Key.F8, ModifierKeys.None, "RunSelection" },
        new object[] { Key.F9, ModifierKeys.None, "ToggleBreakpoint" },
        new object[] { Key.F10, ModifierKeys.None, "StepOver" },
        new object[] { Key.F11, ModifierKeys.None, "StepInto" },
        new object[] { Key.F11, ModifierKeys.Shift, "StepOut" }
    };

    [Theory]
    [MemberData(nameof(ReservedGestures))]
    public void Gesture_mapping_requires_exact_modifiers(Key key, ModifierKeys modifiers, string command)
    {
        Assert.True(InteractionCommandRouter.TryResolveCommand(key, modifiers, out var actual));
        Assert.Equal(Enum.Parse<InteractionCommand>(command), actual);
        Assert.False(InteractionCommandRouter.TryResolveCommand(key, modifiers | ModifierKeys.Alt, out _));
    }

    [Theory]
    [InlineData(Key.F5, "Continue")]
    [InlineData(Key.F10, "StepOver")]
    [InlineData(Key.F11, "StepInto")]
    public void Paused_debugger_commands_take_precedence_from_terminal(Key key, string expected)
    {
        var decision = InteractionCommandRouter.Route(
            key, Key.None, ModifierKeys.None,
            new(true, false, false, false, false, false, InteractionDebuggerState.Paused));

        Assert.Equal(new(InteractionRouteOutcome.Execute, Enum.Parse<InteractionCommand>(expected)), decision);
    }

    [Fact]
    public void Idle_terminal_forwards_native_F8_and_F5()
    {
        var context = new InteractionRouteContext(true, false, false, false, false, false, InteractionDebuggerState.Inactive);
        Assert.Equal(InteractionRouteOutcome.ForwardNative,
            InteractionCommandRouter.Route(Key.F8, Key.None, ModifierKeys.None, context).Outcome);
        Assert.Equal(InteractionRouteOutcome.ForwardNative,
            InteractionCommandRouter.Route(Key.F5, Key.None, ModifierKeys.None, context).Outcome);
    }

    [Theory]
    [InlineData(Key.F5)]
    [InlineData(Key.F8)]
    public void Unfinished_editor_input_consumes_conflicting_execution_gestures(Key key)
    {
        var decision = InteractionCommandRouter.Route(
            key, Key.None, ModifierKeys.None,
            new(false, true, false, false, true, false, InteractionDebuggerState.Inactive));
        Assert.Equal(InteractionRouteOutcome.Consume, decision.Outcome);
    }

    [Fact]
    public void Native_input_ownership_forwards_function_keys_even_during_debugger_context()
    {
        var context = new InteractionRouteContext(
            true, false, false, true, true, true, InteractionDebuggerState.Paused);

        Assert.Equal(InteractionRouteOutcome.ForwardNative,
            InteractionCommandRouter.Route(Key.F8, Key.None, ModifierKeys.None, context).Outcome);
        Assert.Equal(InteractionRouteOutcome.Consume,
            InteractionCommandRouter.Route(Key.F8, Key.None, ModifierKeys.None,
                context with { NativeInputOwned = false }).Outcome);
    }

    [Theory]
    [InlineData(Key.F2)]
    [InlineData(Key.F4)]
    [InlineData(Key.F6)]
    [InlineData(Key.F7)]
    [InlineData(Key.F12)]
    public void Unmapped_keys_forward_when_idle_and_are_consumed_while_paused(Key key)
    {
        Assert.Equal(InteractionRouteOutcome.ForwardNative,
            InteractionCommandRouter.Route(key, Key.None, ModifierKeys.None,
                new(true, false, false, false, false, false, InteractionDebuggerState.Inactive)).Outcome);
        Assert.Equal(InteractionRouteOutcome.Consume,
            InteractionCommandRouter.Route(key, Key.None, ModifierKeys.None,
                new(true, false, false, false, false, false, InteractionDebuggerState.Paused)).Outcome);
        Assert.Equal(InteractionRouteOutcome.PreserveExistingHandling,
            InteractionCommandRouter.Route(key, Key.None, ModifierKeys.None,
                new(false, true, false, false, false, false, InteractionDebuggerState.Paused)).Outcome);
    }

    [Theory]
    [InlineData(Key.F5, ModifierKeys.None)]
    [InlineData(Key.F5, ModifierKeys.Control)]
    [InlineData(Key.F8, ModifierKeys.None)]
    [InlineData(Key.F10, ModifierKeys.None)]
    [InlineData(Key.F11, ModifierKeys.None)]
    [InlineData(Key.F11, ModifierKeys.Shift)]
    public void Pending_debugger_gestures_are_consumed_without_dispatch(Key key, ModifierKeys modifiers)
    {
        Assert.Equal(InteractionRouteOutcome.Consume,
            InteractionCommandRouter.Route(key, Key.None, modifiers,
                new(false, true, false, false, false, true, InteractionDebuggerState.ControlPending)).Outcome);
    }

    [Theory]
    [InlineData(Key.F5, ModifierKeys.None)]
    [InlineData(Key.F5, ModifierKeys.Control)]
    [InlineData(Key.F8, ModifierKeys.None)]
    public void Debug_startup_rejects_duplicate_execution_gestures(Key key, ModifierKeys modifiers)
    {
        Assert.Equal(InteractionRouteOutcome.Consume,
            InteractionCommandRouter.Route(key, Key.None, modifiers,
                new(false, true, false, false, false, false, InteractionDebuggerState.Starting)).Outcome);
    }

    [Fact]
    public void System_key_is_resolved_and_modal_handling_is_preserved()
    {
        Assert.Equal(new(InteractionRouteOutcome.Execute, InteractionCommand.StepOut),
            InteractionCommandRouter.Route(Key.System, Key.F11, ModifierKeys.Shift,
                new(false, true, false, false, false, false, InteractionDebuggerState.Paused)));
        Assert.Equal(InteractionRouteOutcome.PreserveExistingHandling,
            InteractionCommandRouter.Route(Key.F5, Key.None, ModifierKeys.None,
                new(false, true, true, false, false, false, InteractionDebuggerState.Inactive)).Outcome);
    }
}

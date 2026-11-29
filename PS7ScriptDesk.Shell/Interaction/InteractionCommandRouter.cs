using System.Windows.Input;

namespace PS7ScriptDesk.Shell.Interaction;

internal enum InteractionCommand
{
    None,
    Help,
    FindNext,
    FindPrevious,
    StartDebug,
    RunFile,
    StopDebug,
    RunSelection,
    ToggleBreakpoint,
    Continue,
    StepOver,
    StepInto,
    StepOut,
    LeaveTerminal
}

internal enum InteractionRouteOutcome
{
    Execute,
    Consume,
    ForwardNative,
    PreserveExistingHandling
}

internal enum InteractionDebuggerState
{
    Inactive,
    Starting,
    Paused,
    ControlPending,
    Running,
    Stopping
}

internal readonly record struct InteractionRouteContext(
    bool TerminalFocused,
    bool EditorFocused,
    bool ModalHandling,
    bool NativeInputOwned,
    bool TerminalInputUnfinished,
    bool ExecutionBusy,
    InteractionDebuggerState DebuggerState);

internal readonly record struct InteractionRouteDecision(
    InteractionRouteOutcome Outcome,
    InteractionCommand Command = InteractionCommand.None);

/// <summary>Separates application gesture ownership from command admission.</summary>
internal static class InteractionCommandRouter
{
    internal static InteractionRouteDecision Route(
        Key key,
        Key systemKey,
        ModifierKeys modifiers,
        InteractionRouteContext context)
    {
        if (context.ModalHandling)
            return new(InteractionRouteOutcome.PreserveExistingHandling);

        key = DebuggerCommandRouting.ResolveKey(key, systemKey);
        var hasCommand = TryResolveCommand(key, modifiers, out var command);
        if (!hasCommand)
            return RouteUnmappedKey(key, modifiers, context);

        if (command == InteractionCommand.LeaveTerminal)
            return new(InteractionRouteOutcome.PreserveExistingHandling);

        var activeDebugger = context.DebuggerState != InteractionDebuggerState.Inactive;
        var stablePausedDebugger = context.DebuggerState == InteractionDebuggerState.Paused;

        if (stablePausedDebugger && command == InteractionCommand.StartDebug)
            command = InteractionCommand.Continue;

        if (context.NativeInputOwned && context.TerminalFocused)
            return new(InteractionRouteOutcome.ForwardNative);

        if (stablePausedDebugger)
            return RoutePausedDebugger(command, key, modifiers, context);

        if (context.TerminalFocused)
            return RouteActiveTerminalKey(command, activeDebugger);

        if (IsExecutionInitiation(command) && (context.TerminalInputUnfinished || context.ExecutionBusy || activeDebugger))
            return new(InteractionRouteOutcome.Consume, command);

        if (IsDebuggerControl(command))
            return activeDebugger
                ? new(InteractionRouteOutcome.Consume, command)
                : new(InteractionRouteOutcome.PreserveExistingHandling);

        return new(InteractionRouteOutcome.Execute, command);
    }

    private static InteractionRouteDecision RouteUnmappedKey(Key key, ModifierKeys modifiers, InteractionRouteContext context)
    {
        if (context.TerminalFocused && context.DebuggerState == InteractionDebuggerState.Paused && IsUnmodifiedFunctionKey(key, modifiers))
            return new(InteractionRouteOutcome.Consume);
        return context.TerminalFocused
            ? new(InteractionRouteOutcome.ForwardNative)
            : new(InteractionRouteOutcome.PreserveExistingHandling);
    }

    private static InteractionRouteDecision RoutePausedDebugger(
        InteractionCommand command,
        Key key,
        ModifierKeys modifiers,
        InteractionRouteContext context)
    {
        if (IsDebuggerControl(command) || command is InteractionCommand.FindNext or InteractionCommand.FindPrevious)
            return new(InteractionRouteOutcome.Execute, command);
        if (command == InteractionCommand.Help && !context.TerminalFocused)
            return new(InteractionRouteOutcome.Execute, command);
        if (command == InteractionCommand.ToggleBreakpoint && context.EditorFocused)
            return new(InteractionRouteOutcome.Execute, command);
        if (IsExecutionGesture(command))
            return new(InteractionRouteOutcome.Consume, command);
        if (context.TerminalFocused && IsUnmodifiedFunctionKey(key, modifiers))
            return new(InteractionRouteOutcome.Consume, command);
        return new(InteractionRouteOutcome.PreserveExistingHandling);
    }

    private static InteractionRouteDecision RouteActiveTerminalKey(InteractionCommand command, bool activeDebugger)
    {
        if (IsExecutionInitiation(command) || IsDebuggerControl(command))
            return activeDebugger
                ? new(InteractionRouteOutcome.Consume, command)
                : new(InteractionRouteOutcome.ForwardNative, command);
        return new(InteractionRouteOutcome.ForwardNative, command);
    }

    private static bool IsExecutionInitiation(InteractionCommand command) =>
        command is InteractionCommand.StartDebug or InteractionCommand.RunFile or InteractionCommand.RunSelection;

    private static bool IsExecutionGesture(InteractionCommand command) =>
        command is InteractionCommand.RunFile or InteractionCommand.RunSelection;

    private static bool IsDebuggerControl(InteractionCommand command) =>
        command is InteractionCommand.Continue or InteractionCommand.StepOver or InteractionCommand.StepInto or
            InteractionCommand.StepOut or InteractionCommand.StopDebug;

    internal static bool TryResolveCommand(Key key, ModifierKeys modifiers, out InteractionCommand command)
    {
        command = (DebuggerCommandRouting.ResolveKey(key, Key.None), modifiers) switch
        {
            (Key.F1, ModifierKeys.None) => InteractionCommand.Help,
            (Key.F3, ModifierKeys.None) => InteractionCommand.FindNext,
            (Key.F3, ModifierKeys.Shift) => InteractionCommand.FindPrevious,
            (Key.F5, ModifierKeys.None) => InteractionCommand.StartDebug,
            (Key.F5, ModifierKeys.Control) => InteractionCommand.RunFile,
            (Key.F5, ModifierKeys.Shift) => InteractionCommand.StopDebug,
            (Key.F6, ModifierKeys.Control | ModifierKeys.Shift) => InteractionCommand.LeaveTerminal,
            (Key.F8, ModifierKeys.None) => InteractionCommand.RunSelection,
            (Key.F9, ModifierKeys.None) => InteractionCommand.ToggleBreakpoint,
            (Key.F10, ModifierKeys.None) => InteractionCommand.StepOver,
            (Key.F11, ModifierKeys.None) => InteractionCommand.StepInto,
            (Key.F11, ModifierKeys.Shift) => InteractionCommand.StepOut,
            _ => InteractionCommand.None
        };
        return command != InteractionCommand.None;
    }

    private static bool IsUnmodifiedFunctionKey(Key key, ModifierKeys modifiers) =>
        modifiers == ModifierKeys.None && key is >= Key.F1 and <= Key.F12;
}

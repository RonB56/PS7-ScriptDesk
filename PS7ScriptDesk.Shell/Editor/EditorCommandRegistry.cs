using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;

namespace PS7ScriptDesk.Shell.Editor;

[Flags]
public enum CommandSurfaces
{
    None = 0,
    CommandPalette = 1,
    EditorContextMenu = 2
}

public sealed record EditorCommandDefinition(
    string Id,
    string DisplayName,
    string Category,
    string ShortcutText,
    IReadOnlyList<string> Keywords,
    Func<bool> CanExecute,
    Action Execute,
    CommandSurfaces Surfaces = CommandSurfaces.CommandPalette,
    KeyGesture? ShortcutGesture = null)
{
    public bool RequiresSelection { get; init; } = true;

    public string? ToolTipText { get; init; }

    public string? ContextGroup { get; init; }

    public string? ContextSubgroup { get; init; }

    public int ContextOrder { get; init; }

    public IReadOnlyList<KeyGesture> ShortcutAliases { get; init; } = Array.Empty<KeyGesture>();
}

public sealed class EditorCommandRegistry
{
    private readonly IReadOnlyList<EditorCommandDefinition> _commands;

    public EditorCommandRegistry(IEnumerable<EditorCommandDefinition> commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        var materialized = commands.ToArray();
        if (materialized.Any(command => string.IsNullOrWhiteSpace(command.Id)))
        {
            throw new ArgumentException("Command IDs must not be empty.", nameof(commands));
        }

        if (materialized.GroupBy(command => command.Id, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
        {
            throw new ArgumentException("Command IDs must be unique.", nameof(commands));
        }

        var gestures = materialized
            .SelectMany(command => (command.ShortcutGesture is { } primary
                    ? new[] { primary }.Concat(command.ShortcutAliases)
                    : command.ShortcutAliases)
                .Select(gesture => (gesture.Key, gesture.Modifiers)))
            .ToArray();
        if (gestures.GroupBy(gesture => gesture).Any(group => group.Count() > 1))
        {
            throw new ArgumentException("A keyboard gesture can be assigned to only one editor command.", nameof(commands));
        }

        _commands = materialized;
    }

    public IReadOnlyList<EditorCommandDefinition> Commands => _commands;

    public EditorCommandDefinition? FindByShortcut(Key key, ModifierKeys modifiers)
    {
        return _commands.SingleOrDefault(command =>
            Matches(command.ShortcutGesture, key, modifiers) ||
            command.ShortcutAliases.Any(gesture => Matches(gesture, key, modifiers)));
    }

    private static bool Matches(KeyGesture? gesture, Key key, ModifierKeys modifiers)
        => gesture is not null && gesture.Key == key && gesture.Modifiers == modifiers;

    public IReadOnlyList<EditorCommandDefinition> Search(string? query)
    {
        var normalized = (query ?? string.Empty).Trim();
        if (normalized.Length == 0)
        {
            return _commands.Where(command => command.CanExecute()).ToArray();
        }

        return _commands
            .Where(command => command.CanExecute())
            .Select(command => (Command: command, Score: GetScore(command, normalized)))
            .Where(item => item.Score >= 0)
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Command.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(item => item.Command)
            .ToArray();
    }

    private static int GetScore(EditorCommandDefinition command, string query)
    {
        var name = command.DisplayName;
        if (name.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return name.Equals(query, StringComparison.OrdinalIgnoreCase) ? 300 : 200;
        }

        if (command.Keywords.Any(keyword => keyword.Contains(query, StringComparison.OrdinalIgnoreCase)))
        {
            return 100;
        }

        return -1;
    }
}

public static class EditorContextCommandProvider
{
    public static IReadOnlyList<EditorCommandDefinition> GetAvailableCommands(
        EditorCommandRegistry registry,
        bool hasNonEmptySelection)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return registry.Commands
            .Where(command => (command.Surfaces & CommandSurfaces.EditorContextMenu) != 0)
            .Where(command => hasNonEmptySelection || !command.RequiresSelection)
            .Where(command => command.CanExecute())
            .ToArray();
    }
}

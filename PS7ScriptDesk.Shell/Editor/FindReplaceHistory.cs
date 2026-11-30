namespace PS7ScriptDesk.Shell.Editor;

/// <summary>Bounded, deduplicated most-recently-used text history for the Find/Replace inputs.</summary>
internal sealed class FindReplaceHistory
{
    internal const int MaximumEntries = 30;
    private readonly List<string> _find = new();
    private readonly List<string> _replacement = new();

    internal FindReplaceHistory(IEnumerable<string>? find = null, IEnumerable<string>? replacement = null)
    {
        Load(_find, find);
        Load(_replacement, replacement);
    }

    internal IReadOnlyList<string> Find => _find;
    internal IReadOnlyList<string> Replacement => _replacement;

    internal void Remember(string? find, string? replacement, bool rememberFind = true)
    {
        if (rememberFind) Add(_find, find);
        Add(_replacement, replacement);
    }

    internal void Clear()
    {
        _find.Clear();
        _replacement.Clear();
    }

    private static void Load(List<string> target, IEnumerable<string>? values)
    {
        if (values is null) return;
        foreach (var value in values.Reverse()) Add(target, value);
    }

    private static void Add(List<string> target, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        target.RemoveAll(item => string.Equals(item, value, StringComparison.Ordinal));
        target.Insert(0, value);
        if (target.Count > MaximumEntries) target.RemoveRange(MaximumEntries, target.Count - MaximumEntries);
    }
}

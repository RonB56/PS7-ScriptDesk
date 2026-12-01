using System.IO;
using System.Text.Json;
using ICSharpCode.AvalonEdit.CodeCompletion;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Snippets;

namespace PS7ScriptDesk.Shell.Editor;

/// <summary>Loads normalized built-in PowerShell snippets for IntelliSense and the selector.</summary>
public sealed class PowerShellSnippetProvider
{
    private readonly IReadOnlyList<SnippetDefinition> _snippets;

    public PowerShellSnippetProvider()
    {
        var snippets = LoadMicrosoftDefinitions().Concat(LoadScriptDeskDefinitions())
            .OrderBy(definition => definition.Source == "Microsoft PowerShell" ? 0 : 1)
            .ThenBy(definition => definition.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _snippets = snippets;
    }

    public IEnumerable<ICompletionData> GetCompletions(string fragment)
    {
        var filter = fragment ?? string.Empty;
        var yieldedPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in _snippets)
        {
            var matchingPrefixes = definition.Prefixes
                .Where(prefix => prefix.StartsWith(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matchingPrefixes.Length > 0)
            {
                foreach (var prefix in matchingPrefixes)
                    if (yieldedPrefixes.Add(prefix)) yield return new SnippetCompletionData(definition, prefix);
            }
            else if (definition.Description.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                     yieldedPrefixes.Add(definition.Prefix))
            {
                yield return new SnippetCompletionData(definition, definition.Prefix);
            }
        }
    }

    public IReadOnlyCollection<SnippetDefinition> GetDefinitions() => _snippets;

    internal static bool IsNativeSnippetInputActive(TextArea textArea) =>
        textArea.StackedInputHandlers.Any(handler => handler.GetType().Name == "SnippetInputHandler");

    internal static bool CanInsertAtCurrentSelection(TextArea textArea)
    {
        if (textArea.Document is null || textArea.MultiCaretCount != 1 ||
            !textArea.ReadOnlySectionProvider.CanInsert(textArea.Caret.Offset)) return false;
        var selection = textArea.Selection.SurroundingSegment;
        return selection is null || textArea.ReadOnlySectionProvider.GetDeletableSegments(selection)
            .Sum(segment => segment.Length) == selection.Length;
    }

    internal static void InsertCompletion(TextArea textArea, ISegment completionSegment, SnippetDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(textArea);
        ArgumentNullException.ThrowIfNull(completionSegment);
        ArgumentNullException.ThrowIfNull(definition);
        var document = textArea.Document;
        if (document is null || !CanInsertAtCurrentSelection(textArea) || completionSegment.Offset < 0 ||
            completionSegment.Length < 0 || completionSegment.EndOffset > document.TextLength ||
            completionSegment.EndOffset != textArea.Caret.Offset ||
            textArea.ReadOnlySectionProvider.GetDeletableSegments(completionSegment)
                .Sum(segment => segment.Length) != completionSegment.Length) return;

        // Construct first so malformed source cannot remove the user's typed completion prefix.
        var snippet = definition.BuildSnippet(textArea);
        document.UndoStack.StartUndoGroup();
        try
        {
            document.Remove(completionSegment.Offset, completionSegment.Length);
            snippet.Insert(textArea);
        }
        finally
        {
            document.UndoStack.EndUndoGroup();
        }
    }

    private static IEnumerable<SnippetDefinition> LoadScriptDeskDefinitions()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Editor", "Snippets", "ScriptDesk.PowerShell.json");
        if (!File.Exists(path)) return Array.Empty<SnippetDefinition>();
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        return document.RootElement.EnumerateArray().Select(item =>
        {
            var prefix = item.GetProperty("prefix").GetString() ?? string.Empty;
            return new SnippetDefinition(
                item.GetProperty("name").GetString() ?? prefix,
                new[] { prefix },
                item.GetProperty("description").GetString() ?? string.Empty,
                item.GetProperty("body").GetString() ?? string.Empty,
                "ScriptDesk",
                item.GetProperty("category").GetString() ?? "Other");
        }).ToArray();
    }

    private static IEnumerable<SnippetDefinition> LoadMicrosoftDefinitions()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Editor", "Snippets", "Microsoft.PowerShell.json");
        if (!File.Exists(path)) return Array.Empty<SnippetDefinition>();
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var definitions = document.RootElement.EnumerateObject().Select(TryLoadMicrosoftDefinition).ToArray();
        var rejectedIndex = Array.FindIndex(definitions, definition => definition is null);
        if (rejectedIndex >= 0)
        {
            var rejectedName = document.RootElement.EnumerateObject().ElementAt(rejectedIndex).Name;
            throw new FormatException($"Microsoft snippet '{rejectedName}' could not be adapted.");
        }
        return definitions.Select(definition => definition!).ToArray();
    }

    private static SnippetDefinition? TryLoadMicrosoftDefinition(JsonProperty property)
    {
        if (!property.Value.TryGetProperty("prefix", out var prefixElement) ||
            !property.Value.TryGetProperty("body", out var bodyElement)) return null;
        var prefixes = ReadPrefixes(prefixElement);
        // Keep the upstream keyword while letting Microsoft's try template win the shared `try` completion.
        if (property.Name.Equals("try-catch-finally", StringComparison.OrdinalIgnoreCase) &&
            !prefixes.Contains("try", StringComparer.OrdinalIgnoreCase))
        {
            prefixes = prefixes.Append("try").ToArray();
        }
        if (prefixes.Length == 0 || prefixes.Any(string.IsNullOrWhiteSpace)) return null;
        var body = ReadBody(bodyElement);
        if (!PowerShellSnippetFormatAdapter.IsSupportedMicrosoftBody(body)) return null;
        return new SnippetDefinition(property.Name, prefixes, ReadDescription(property.Value), body,
            "Microsoft PowerShell", MicrosoftCategory(property.Name), usesMicrosoftDefaults: true);
    }

    private static string[] ReadPrefixes(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => new[] { element.GetString() ?? string.Empty },
        JsonValueKind.Array => element.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString() ?? string.Empty).ToArray(),
        _ => Array.Empty<string>()
    };

    private static string ReadBody(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString() ?? string.Empty,
        JsonValueKind.Array => string.Join("\r\n", element.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString() ?? string.Empty)),
        _ => string.Empty
    };

    private static string ReadDescription(JsonElement definition) =>
        definition.TryGetProperty("description", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty : "Microsoft PowerShell snippet";

    private static string MicrosoftCategory(string name) => name switch
    {
        "ArgumentCompleterAttribute" or "Parameter" or "Parameter_Block" or "Parameter-LiteralPath" or
            "Parameter-Path" or "Parameter-Path-Wildcards" or "Parameter: Suppress PSScriptAnalyzer Rule" => "Parameters",
        "Calculated Property" or "Hashtable" or "PSCustomObject" => "Objects",
        "Class" or "Class Constructor" or "Class Method" or "Class Property" or "Hidden Property" or
            "IArgumentCompleter Class" or "Enum" => "Classes",
        "Comment Block" or "Function Help" or "Region Block" => "Documentation",
        "do-until" or "do-while" or "for" or "for-reversed" or "foreach" or "foreach-item" or
            "Foreach with Progress" or "while" => "Loops",
        "ForEach-Object -Parallel" or "Parallel Pipeline Function" => "Parallel Processing",
        "else" or "elseif" or "if" or "IfShouldProcess" or "switch" or "Ternary Operator" => "Conditionals",
        "try-catch" or "try-catch-finally" or "try-finally" => "Error Handling",
        "Here-String" or "Here-String (Literal)" => "Strings",
        "ModuleManifest" => "Modules",
        "Suppress PSScriptAnalyzer Rule" or "Scope: Suppress PSScriptAnalyzer Rule" or
            "Function: Suppress PSScriptAnalyzer Rule" => "Analysis",
        "Function-Advanced" or "Function-Advanced-Doc-Full-Example-From-ISE" or
            "Function-Inline" or "function" or "Pipeline Function" => "Functions",
        "splat" => "Parameters",
        _ => "PowerShell"
    };

    public sealed class SnippetDefinition
    {
        private readonly bool _usesMicrosoftDefaults;

        public string Prefix { get; }
        public IReadOnlyList<string> Prefixes { get; }
        public string Name { get; }
        public string Source { get; }
        public string Category { get; }
        public string Description { get; }
        public string Text { get; }
        public string KeywordText => string.Join(", ", Prefixes);
        public string SourceCategory => $"{Source} · {Category}";

        public SnippetDefinition(string name, IReadOnlyList<string> prefixes, string description, string text,
            string source, string category, bool usesMicrosoftDefaults = false)
        {
            Name = name;
            Prefixes = prefixes;
            Prefix = prefixes[0];
            Source = source;
            Category = category;
            Description = description;
            Text = text;
            _usesMicrosoftDefaults = usesMicrosoftDefaults;
        }

        public Snippet BuildSnippet(TextArea? textArea = null)
        {
            if (!_usesMicrosoftDefaults) return PowerShellSnippetFormatAdapter.Build(Text);
            var selectedText = textArea?.Selection.GetText() ?? string.Empty;
            return PowerShellSnippetFormatAdapter.BuildMicrosoftBody(Text, selectedText);
        }

        public string BuildPreviewText()
        {
            var editor = new ICSharpCode.AvalonEdit.TextEditor();
            BuildSnippet(editor.TextArea).Insert(editor.TextArea);
            return editor.Text;
        }
    }

    private sealed class SnippetCompletionData(SnippetDefinition definition, string prefix) : ICompletionData
    {
        public System.Windows.Media.ImageSource? Image => null;
        public string Text => prefix;
        public object Content => $"snippet: {prefix}";
        public object Description => $"{definition.Source} · {definition.Category} — {definition.Description}";
        public double Priority => 95;

        public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs)
        {
            InsertCompletion(textArea, completionSegment, definition);
        }
    }
}

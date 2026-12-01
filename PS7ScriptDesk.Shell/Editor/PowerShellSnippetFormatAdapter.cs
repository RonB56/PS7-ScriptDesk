using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ICSharpCode.AvalonEdit.Snippets;

namespace PS7ScriptDesk.Shell.Editor;

/// <summary>Adapts the built-in Microsoft subset to AvalonEdit's native snippet elements.</summary>
internal static class PowerShellSnippetFormatAdapter
{
    internal static bool IsSupported(string body)
    {
        try { _ = Build(body); return true; }
        catch (FormatException) { return false; }
    }

    internal static Snippet Build(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return new SnippetParser(body, allowMicrosoftConstructs: false).Build();
    }

    internal static bool IsSupportedMicrosoftBody(string body)
    {
        try { _ = BuildMicrosoftBody(body, string.Empty); return true; }
        catch (FormatException) { return false; }
    }

    internal static Snippet BuildMicrosoftBody(string body, string selectedText)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(selectedText);
        var selectedDefaults = new Dictionary<string, string>(StringComparer.Ordinal);
        var normalized = body.Replace("${$TM_SELECTED_TEXT}", "${TM_SELECTED_TEXT}", StringComparison.Ordinal);
        const string foreachFallback = "${0:${TM_SELECTED_TEXT:<# $${1} is the current item #>}}";
        normalized = normalized.Replace(foreachFallback,
            selectedText.Length == 0 ? "<# $${1} is the current item #>$0" : "${TM_SELECTED_TEXT}$0",
            StringComparison.Ordinal);
        normalized = Regex.Replace(normalized, @"\$\{(?<slot>\d+):\$TM_SELECTED_TEXT\}", match =>
        {
            var slot = match.Groups["slot"].Value;
            if (selectedText.Length == 0) return "${" + slot + ":}";
            var sentinel = "__SDS_SELECTED_TEXT_" + selectedDefaults.Count.ToString(CultureInfo.InvariantCulture) + "__";
            selectedDefaults[sentinel] = selectedText;
            return "${" + slot + ":" + sentinel + "}";
        });
        normalized = Regex.Replace(normalized,
            @"\$\{(?<slot>\d+):\{\$TM_SELECTED_TEXT(?::(?<fallback>[^{}]*))?\}\}",
            match =>
            {
                var slot = match.Groups["slot"].Value;
                var fallback = match.Groups["fallback"].Success ? match.Groups["fallback"].Value : string.Empty;
                if (selectedText.Length == 0) return "${" + slot + ":{" + fallback + "}}";
                var sentinel = "__SDS_SELECTED_TEXT_" + selectedDefaults.Count.ToString(CultureInfo.InvariantCulture) + "__";
                selectedDefaults[sentinel] = selectedText;
                return "${" + slot + ":{" + sentinel + "}}";
            });
        normalized = Regex.Replace(normalized,
            @"\$\{(?<slot>\d+):\$\{TM_SELECTED_TEXT(?::(?<fallback>[^{}]*))?\}\}",
            match =>
            {
                var slot = match.Groups["slot"].Value;
                var fallback = match.Groups["fallback"].Success ? match.Groups["fallback"].Value : string.Empty;
                if (selectedText.Length == 0) return "${" + slot + ":" + fallback + "}";
                var sentinel = "__SDS_SELECTED_TEXT_" + selectedDefaults.Count.ToString(CultureInfo.InvariantCulture) + "__";
                selectedDefaults[sentinel] = selectedText;
                return "${" + slot + ":" + sentinel + "}";
            });
        normalized = Regex.Replace(normalized,
            @"\$\{0:\$\{(?<slot>\d+)/(?<pattern>(?:\\.|[^/])*)/(?<replacement>(?:\\.|[^/])*)/(?<flags>[^}]*)\}\}",
            match => "${" + match.Groups["slot"].Value + "/" + match.Groups["pattern"].Value + "/" +
                     match.Groups["replacement"].Value + "/" + match.Groups["flags"].Value + "}$0");
        var snippet = new SnippetParser(normalized, allowMicrosoftConstructs: true).Build();
        foreach (var element in snippet.Elements.OfType<SnippetReplaceableTextElement>())
            foreach (var (sentinel, replacement) in selectedDefaults)
                if (element.Text.Contains(sentinel, StringComparison.Ordinal))
                    element.Text = element.Text.Replace(sentinel, replacement, StringComparison.Ordinal);
        return snippet;
    }

    private sealed class SnippetParser(string body, bool allowMicrosoftConstructs)
    {
        private readonly Snippet _snippet = new();
        private readonly Dictionary<string, SnippetReplaceableTextElement> _namedTargets = new(StringComparer.Ordinal);
        private readonly Dictionary<int, SnippetReplaceableTextElement> _numberedTargets = new();
        private readonly StringBuilder _literal = new();

        public Snippet Build()
        {
            for (var index = 0; index < body.Length;)
            {
                if (ReadEscapedDollar(ref index) || ReadDollarConstruct(ref index)) continue;
                _literal.Append(body[index++]);
            }
            FlushText();
            return _snippet;
        }

        private bool ReadEscapedDollar(ref int index)
        {
            if (body[index] != '\\' || index + 1 >= body.Length || body[index + 1] != '$') return false;
            _literal.Append('$');
            index += 2;
            return true;
        }

        private bool ReadDollarConstruct(ref int index)
        {
            if (body[index] != '$') return false;
            if (index + 1 < body.Length && body[index + 1] == '$')
            {
                _literal.Append('$');
                index += index + 2 < body.Length && body[index + 2] == '{' ? 1 : 2;
                return true;
            }
            if (index + 1 < body.Length && body[index + 1] == '{')
            {
                ReadBracedPlaceholder(ref index);
                return true;
            }
            if (index + 1 < body.Length && char.IsAsciiDigit(body[index + 1]))
            {
                var end = index + 2;
                while (end < body.Length && char.IsAsciiDigit(body[end])) end++;
                FlushText();
                AddPlaceholder(body[(index + 1)..end]);
                index = end;
                return true;
            }
            if (index + 1 < body.Length && (char.IsAsciiLetter(body[index + 1]) || body[index + 1] == '_'))
            {
                var end = index + 2;
                while (end < body.Length && (char.IsAsciiLetterOrDigit(body[end]) || body[end] == '_')) end++;
                var variable = body[(index + 1)..end];
                if (variable.Equals("BLOCK_COMMENT_START", StringComparison.Ordinal) && allowMicrosoftConstructs)
                {
                    FlushText();
                    _snippet.Elements.Add(new SnippetTextElement { Text = "<#" });
                }
                else if (variable.Equals("BLOCK_COMMENT_END", StringComparison.Ordinal) && allowMicrosoftConstructs)
                {
                    FlushText();
                    _snippet.Elements.Add(new SnippetTextElement { Text = "#>" });
                }
                else if (variable.Equals("TM_SELECTED_TEXT", StringComparison.Ordinal))
                {
                    FlushText();
                    _snippet.Elements.Add(new SnippetSelectionElement());
                }
                else
                {
                    throw new FormatException($"Unsupported snippet variable '{variable}'.");
                }
                index = end;
                return true;
            }
            return false;
        }

        private void ReadBracedPlaceholder(ref int index)
        {
            var depth = 1;
            var end = index + 2;
            while (end < body.Length && depth > 0)
            {
                if (body[end] == '\\' && end + 1 < body.Length && body[end + 1] == '$') { end += 2; continue; }
                if (body[end] == '$' && end + 1 < body.Length && body[end + 1] == '{') { depth++; end += 2; continue; }
                if (body[end++] == '}') depth--;
            }
            if (depth != 0) throw new FormatException("Unclosed placeholder.");
            FlushText();
            AddPlaceholder(body[(index + 2)..(end - 1)]);
            index = end;
        }

        private void AddPlaceholder(string token)
        {
            if (token.Equals("TM_SELECTED_TEXT", StringComparison.Ordinal))
            {
                _snippet.Elements.Add(new SnippetSelectionElement());
                return;
            }
            if (token.Equals("BLOCK_COMMENT_START", StringComparison.Ordinal)) { AddText("<#"); return; }
            if (token.Equals("BLOCK_COMMENT_END", StringComparison.Ordinal)) { AddText("#>"); return; }
            if (token.Equals("cursor", StringComparison.Ordinal)) { _snippet.Elements.Add(new SnippetCaretElement()); return; }

            var transform = ParseTransform(token);
            if (transform is not null)
            {
                if (!allowMicrosoftConstructs) throw new FormatException("Transformations are not part of the strict subset.");
                var target = GetNumberedTarget(transform.Value.Index);
                _snippet.Elements.Add(new SnippetTransformBoundElement(target, transform.Value.Pattern,
                    transform.Value.Replacement, transform.Value.Options));
                return;
            }

            if (TryReadChoice(token, out var choiceIndex, out var choice))
            {
                if (!allowMicrosoftConstructs) throw new FormatException("Choices are not part of the strict subset.");
                AddNumberedPlaceholder(choiceIndex, true, choice);
                return;
            }

            if (!allowMicrosoftConstructs && token.Contains("${", StringComparison.Ordinal))
                throw new FormatException("Nested placeholders are not part of the strict subset.");

            var colon = FindTopLevelColon(token);
            var key = colon < 0 ? token : token[..colon];
            var value = colon < 0 ? string.Empty : token[(colon + 1)..];
            if (key.Contains('/') || key.Contains('|') || key.Contains('{') || key.Contains('}'))
                throw new FormatException($"Unsupported placeholder '{key}'.");
            if (int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var tabStop))
            {
                AddNumberedPlaceholder(tabStop, colon >= 0, value);
                return;
            }
            AddNamedPlaceholder(key, colon >= 0, value);
        }

        private void AddNumberedPlaceholder(int index, bool hasDefault, string value)
        {
            if (index == 0)
            {
                if (!hasDefault) { _snippet.Elements.Add(new SnippetCaretElement()); return; }
                var finalField = new SnippetReplaceableTextElement { Text = Unescape(value) };
                _numberedTargets[index] = finalField;
                _snippet.Elements.Add(finalField);
                return;
            }

            if (_numberedTargets.TryGetValue(index, out var existing))
            {
                var expanded = Unescape(value);
                if (hasDefault && string.IsNullOrEmpty(existing.Text)) existing.Text = expanded;
                _snippet.Elements.Add(new SnippetBoundElement { TargetElement = existing });
                return;
            }
            var target = new SnippetReplaceableTextElement { Text = hasDefault ? Unescape(value) : string.Empty };
            _numberedTargets.Add(index, target);
            _snippet.Elements.Add(target);
        }

        private SnippetReplaceableTextElement GetNumberedTarget(int index)
        {
            if (index <= 0) throw new FormatException("Transformations require a numbered placeholder above zero.");
            if (_numberedTargets.TryGetValue(index, out var target)) return target;
            target = new SnippetReplaceableTextElement();
            _numberedTargets.Add(index, target);
            return target;
        }

        private void AddNamedPlaceholder(string key, bool hasDefault, string value)
        {
            if (key.Length == 0 || key.StartsWith("TM_", StringComparison.Ordinal))
                throw new FormatException($"Unsupported snippet variable or placeholder '{key}'.");
            if (_namedTargets.TryGetValue(key, out var existing))
            {
                if (hasDefault && existing.Text.Length == 0) existing.Text = Unescape(value);
                _snippet.Elements.Add(new SnippetBoundElement { TargetElement = existing });
                return;
            }
            var target = new SnippetReplaceableTextElement { Text = hasDefault ? Unescape(value) : key };
            _namedTargets.Add(key, target);
            _snippet.Elements.Add(target);
        }

        private static (int Index, string Pattern, string Replacement, RegexOptions Options)? ParseTransform(string token)
        {
            var firstSlash = token.IndexOf('/');
            if (firstSlash <= 0 || !int.TryParse(token[..firstSlash], NumberStyles.None, CultureInfo.InvariantCulture, out var index)) return null;
            var parts = token.Split('/', 4);
            if (parts.Length < 3) throw new FormatException("Malformed placeholder transformation.");
            var flags = parts.Length == 4 ? parts[3] : string.Empty;
            if (flags.Any(flag => flag is not ('i' or 'm' or 's' or 'u'))) throw new FormatException("Unsupported transformation flags.");
            var options = (flags.Contains('i') ? RegexOptions.IgnoreCase : RegexOptions.None) |
                          (flags.Contains('m') ? RegexOptions.Multiline : RegexOptions.None) |
                          (flags.Contains('s') ? RegexOptions.Singleline : RegexOptions.None);
            try { _ = new Regex(parts[1], options); }
            catch (ArgumentException ex) { throw new FormatException("Invalid transformation pattern.", ex); }
            return (index, parts[1], parts[2], options);
        }

        private static bool TryReadChoice(string token, out int index, out string choice)
        {
            index = 0;
            choice = string.Empty;
            var opening = token.IndexOf('|');
            if (opening <= 0 || !int.TryParse(token[..opening], NumberStyles.None, CultureInfo.InvariantCulture, out index) ||
                !token.EndsWith('|')) return false;
            var options = token[(opening + 1)..^1].Split(',');
            if (options.Length == 0) throw new FormatException("Choice placeholder contains no values.");
            choice = options[0].Replace("\\,", ",", StringComparison.Ordinal).Replace("\\|", "|", StringComparison.Ordinal);
            return true;
        }

        private static int FindTopLevelColon(string token)
        {
            var depth = 0;
            for (var index = 0; index < token.Length; index++)
            {
                if (token[index] == '$' && index + 1 < token.Length && token[index + 1] == '{') { depth++; index++; }
                else if (token[index] == '}' && depth > 0) depth--;
                else if (token[index] == ':' && depth == 0) return index;
            }
            return -1;
        }

        private static string Unescape(string value) => value.Replace("\\$", "$", StringComparison.Ordinal)
            .Replace("$$", "$", StringComparison.Ordinal);
        private void AddText(string text) => _snippet.Elements.Add(new SnippetTextElement { Text = text });

        private void FlushText()
        {
            if (_literal.Length == 0) return;
            AddText(_literal.ToString());
            _literal.Clear();
        }
    }

    private sealed class SnippetTransformBoundElement : SnippetBoundElement
    {
        private readonly string _pattern;
        private readonly string _replacement;
        private readonly RegexOptions _options;

        public SnippetTransformBoundElement(SnippetReplaceableTextElement target, string pattern,
            string replacement, RegexOptions options)
        {
            TargetElement = target;
            _pattern = pattern;
            _replacement = replacement;
            _options = options;
        }

        public override string ConvertText(string input) => Regex.Replace(input, _pattern, _replacement, _options);
    }
}

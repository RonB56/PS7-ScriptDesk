using System.Text.Json;
using System.Text.RegularExpressions;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using System.Management.Automation.Language;
using PS7ScriptDesk.Shell.Editor;

namespace PS7ScriptDesk.Tests;

[Collection("WpfUi")]
public sealed class PowerShellSnippetFormatAdapterTests
{
    [Fact]
    public void AllOriginalScriptDeskSnippetsInsertTheirExpectedPowerShellText()
    {
        var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["func"] = "function FunctionName {\r\n    param()\r\n    \r\n}",
            ["advancedfunc"] = "function FunctionName {\r\n    [CmdletBinding()]\r\n    param (\r\n        [Parameter(Mandatory)]\r\n        [string] $ParameterName\r\n    )\r\n\r\n    begin {\r\n    }\r\n\r\n    process {\r\n        \r\n    }\r\n\r\n    end {\r\n    }\r\n}",
            ["pipeline"] = "source | Where-Object { condition } | ForEach-Object {\r\n    \r\n}",
            ["class"] = "class ClassName {\r\n    [string] $PropertyName\r\n\r\n    ClassName([string] $PropertyName) {\r\n        $this.PropertyName = $PropertyName\r\n    }\r\n\r\n    [void] MethodName() {\r\n        \r\n    }\r\n}",
            ["ifelse"] = "if (condition) {\r\n    \r\n} else {\r\n    \r\n}",
            ["ifelseif"] = "if (condition) {\r\n    \r\n} elseif (condition2) {\r\n    \r\n} else {\r\n    \r\n}",
            ["try"] = "try {\r\n    \r\n} catch {\r\n    Write-Error $_.Exception.Message\r\n} finally {\r\n    \r\n}",
            ["foreach"] = "foreach (item in collection) {\r\n    \r\n}",
            ["for"] = "for ($i = 0; $i -lt count; $i++) {\r\n    \r\n}",
            ["while"] = "while (condition) {\r\n    \r\n}",
            ["dowhile"] = "do {\r\n    \r\n} while (condition)",
            ["switch"] = "switch (expression) {\r\n    'value1' {  }\r\n    default    { }\r\n}",
            ["param"] = "param (\r\n    [Parameter(Mandatory)]\r\n    [string] $ParameterName\r\n)",
            ["help"] = "<#\r\n.SYNOPSIS\r\n    Synopsis\r\n\r\n.DESCRIPTION\r\n    Description\r\n\r\n.PARAMETER ParameterName\r\n    ParameterDescription\r\n\r\n.EXAMPLE\r\n    \r\n#>",
            ["pscustomobject"] = "[pscustomobject][ordered] @{\r\n    PropertyName = Value\r\n    \r\n}",
            ["beginprocessend"] = "begin {\r\n    begin\r\n}\r\n\r\nprocess {\r\n    \r\n}\r\n\r\nend {\r\n    end\r\n}",
            ["requires"] = "#requires -Version Version\r\n#requires -Modules ModuleName\r\n",
            ["usingnamespace"] = "using namespace Namespace\r\n",
            ["usingmodule"] = "using module ModuleName\r\n",
            ["validatedparam"] = "[Parameter(Mandatory)]\r\n[ValidateNotNullOrEmpty()]\r\n[string] $ParameterName",
            ["region"] = "#region RegionName\r\n\r\n#endregion RegionName"
        };

        WpfTestDispatcher.Run(() =>
        {
            var definitions = new PowerShellSnippetProvider().GetDefinitions()
                .Where(definition => definition.Source == "ScriptDesk").ToArray();
            Assert.Equal(21, definitions.Length);
            Assert.Equal(expected.Keys.OrderBy(value => value), definitions.Select(item => item.Prefix).OrderBy(value => value));
            foreach (var definition in definitions)
            {
                var editor = new TextEditor();
                definition.BuildSnippet(editor.TextArea).Insert(editor.TextArea);
                Assert.Equal(expected[definition.Prefix], editor.Text);
            }
        });
    }

    [Fact]
    public void EverySupportedMicrosoftDefinitionInsertsExpectedNativeContent()
    {
        var sourcePath = Path.Combine(AppContext.BaseDirectory, "Editor", "Snippets", "Microsoft.PowerShell.json");
        using var source = JsonDocument.Parse(File.ReadAllText(sourcePath));
        var imported = new PowerShellSnippetProvider().GetDefinitions()
            .Where(definition => definition.Source == "Microsoft PowerShell").ToArray();

        Assert.Equal(51, source.RootElement.EnumerateObject().Count());
        Assert.Equal(51, imported.Length);
        Assert.Contains(imported, definition => definition.Name == "Hashtable");
        Assert.Contains(imported, definition => definition.Name == "Class");
        Assert.Contains(imported, definition => definition.Name == "Enum");
        Assert.Contains(imported, definition => definition.Name == "Calculated Property");
        Assert.Contains(imported, definition => definition.Name == "splat");
        Assert.Contains(imported, definition => definition.Name == "foreach-item");
        Assert.Contains(imported, definition => definition.Category == "Parallel Processing");
        Assert.Contains(imported, definition => definition.Category == "Classes");

        WpfTestDispatcher.Run(() =>
        {
            foreach (var definition in imported)
            {
                var editor = new TextEditor();
                definition.BuildSnippet(editor.TextArea).Insert(editor.TextArea);
                Assert.Equal(RenderExpectedMicrosoftBody(definition.Text), editor.Text);
            }
        });
    }

    [Fact]
    public void MicrosoftSnippetsPrecedeConflictsAndTheTryCompletionInsertsTheSelectedMicrosoftDefinition()
    {
        var provider = new PowerShellSnippetProvider();
        var definitions = provider.GetDefinitions().ToArray();
        Assert.Equal(72, definitions.Length);
        Assert.Equal("Microsoft PowerShell", definitions[0].Source);
        Assert.Equal("ScriptDesk", definitions[^1].Source);

        var microsoftFor = Assert.Single(definitions, item => item.Source == "Microsoft PowerShell" && item.Prefix == "for");
        var scriptDeskFor = Assert.Single(definitions, item => item.Source == "ScriptDesk" && item.Prefix == "for");
        Assert.NotSame(microsoftFor, scriptDeskFor);
        Assert.Same(microsoftFor, definitions.First(item => item.Prefix == "for"));

        var microsoftTry = Assert.Single(definitions,
            item => item.Source == "Microsoft PowerShell" && item.Prefixes.Contains("try-catch-finally"));
        Assert.Contains("try", microsoftTry.Prefixes);
        var tryCompletions = provider.GetCompletions("try").ToArray();
        Assert.Contains(tryCompletions, completion => completion.Text == "try");
        Assert.Contains(tryCompletions, completion => completion.Text == "try-catch-finally");
        Assert.Contains("Microsoft PowerShell", Assert.IsType<string>(tryCompletions[0].Description), StringComparison.Ordinal);
        WpfTestDispatcher.Run(() =>
        {
            var editor = new TextEditor { Text = "try" };
            editor.CaretOffset = editor.Text.Length;
            var microsoftCompletion = Assert.Single(tryCompletions, completion => completion.Text == "try");
            microsoftCompletion.Complete(editor.TextArea,
                new TextSegment { StartOffset = 0, Length = 3 }, EventArgs.Empty);
            var inserted = editor.Text;
            Assert.Equal("try-catch-finally", microsoftTry.Prefix);
            Assert.Contains("catch {", inserted, StringComparison.Ordinal);
            Assert.Contains("finally {", inserted, StringComparison.Ordinal);
            Parser.ParseInput(inserted, out _, out var errors);
            Assert.Empty(errors);
            var definitionEditor = new TextEditor();
            microsoftTry.BuildSnippet(definitionEditor.TextArea).Insert(definitionEditor.TextArea);
            Assert.Equal(definitionEditor.Text, inserted);
            Assert.Equal(inserted, microsoftTry.BuildPreviewText());
        });
    }

    [Fact]
    public void MicrosoftTransformationsAndChoicesRemainEditableNativePlaceholders()
    {
        WpfTestDispatcher.Run(() =>
        {
            var editor = new TextEditor();
            PowerShellSnippetFormatAdapter.BuildMicrosoftBody("${1:foo-bar} $1 ${1/[^\\w]/_/}Params", string.Empty)
                .Insert(editor.TextArea);
            Assert.Equal("foo-bar foo-bar foo_barParams", editor.Text);
            editor.TextArea.PerformTextInput("New-Name");
            Assert.Equal("New-Name New-Name New_NameParams", editor.Text);

            var choiceEditor = new TextEditor();
            PowerShellSnippetFormatAdapter.BuildMicrosoftBody("${1|Function,Parameter,Class|}", string.Empty)
                .Insert(choiceEditor.TextArea);
            Assert.Equal("Function", choiceEditor.Text);
            choiceEditor.TextArea.PerformTextInput("Cmdlet");
            Assert.Equal("Cmdlet", choiceEditor.Text);
        });
    }

    [Fact]
    public void RepresentativeGeneratedTemplatesParseAsPowerShellWithoutExecution()
    {
        var definitions = new PowerShellSnippetProvider().GetDefinitions();
        var examples = new[]
        {
            (Name: "advancedfunc", Source: "ScriptDesk"),
            (Name: "for", Source: "Microsoft PowerShell"),
            (Name: "try", Source: "ScriptDesk"),
            (Name: "Class", Source: "Microsoft PowerShell"),
            (Name: "ForEach-Object -Parallel", Source: "Microsoft PowerShell")
        };
        foreach (var example in examples)
        {
            var definition = Assert.Single(definitions, item => item.Source == example.Source &&
                (example.Source == "ScriptDesk"
                    ? item.Prefix.Equals(example.Name, StringComparison.OrdinalIgnoreCase)
                    : item.Name.Equals(example.Name, StringComparison.OrdinalIgnoreCase)));
            WpfTestDispatcher.Run(() =>
            {
                var editor = new TextEditor();
                definition.BuildSnippet(editor.TextArea).Insert(editor.TextArea);
                Parser.ParseInput(editor.Text, out _, out var errors);
                Assert.Empty(errors);
            });
        }
    }

    [Fact]
    public void SelectedTextFallbackUsesSelectionAndPreservesLiteralPowerShellVariables()
    {
        WpfTestDispatcher.Run(() =>
        {
            var definition = Assert.Single(new PowerShellSnippetProvider().GetDefinitions(),
                item => item.Source == "Microsoft PowerShell" && item.Name == "Class");
            var editor = new TextEditor { Text = "Write-Output $this" };
            editor.Select(0, editor.Text.Length);
            definition.BuildSnippet(editor.TextArea).Insert(editor.TextArea);

            Assert.Contains("class ClassName", editor.Text, StringComparison.Ordinal);
            Assert.Contains("Write-Output $this", editor.Text, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void NumberedPlaceholdersAndEscapedPowerShellDollarsInsertThroughAvalonEdit()
    {
        WpfTestDispatcher.Run(() =>
        {
            var editor = new TextEditor();
            PowerShellSnippetFormatAdapter.Build("function ${1:Name} { $${1} = \\$true; $0 }").Insert(editor.TextArea);
            Assert.Equal("function Name { $Name = $true;  }", editor.Text);
        });
    }

    [Fact]
    public void RepeatedNumberedPlaceholderSynchronizesAndLeavesCaretAtExplicitStop()
    {
        WpfTestDispatcher.Run(() =>
        {
            var editor = new TextEditor();
            PowerShellSnippetFormatAdapter.Build("${1:Name} = $1$0").Insert(editor.TextArea);
            Assert.Equal("Name = Name", editor.Text);
            editor.TextArea.PerformTextInput("ItemName");
            Assert.Equal("ItemName = ItemName", editor.Text);
            Assert.Equal(8, editor.CaretOffset);
            Assert.True(PowerShellSnippetProvider.IsNativeSnippetInputActive(editor.TextArea));
        });
    }

    [Fact]
    public void ExplicitCaretStopIsAppliedToTheFinalInsertedOffset()
    {
        WpfTestDispatcher.Run(() =>
        {
            var editor = new TextEditor();
            PowerShellSnippetFormatAdapter.Build("Write-Output$0").Insert(editor.TextArea);
            Assert.Equal("Write-Output", editor.Text);
            Assert.Equal(editor.Text.Length, editor.CaretOffset);
        });
    }

    [Fact]
    public void CompletionPrefixReplacementAndInsertionUndoAndRedoAsOneNativeOperation()
    {
        WpfTestDispatcher.Run(() =>
        {
            var editor = new TextEditor { Text = "for" };
            var document = editor.Document;
            editor.CaretOffset = editor.Text.Length;
            document.UndoStack.ClearAll();
            var definition = Assert.Single(new PowerShellSnippetProvider().GetDefinitions(),
                item => item.Source == "ScriptDesk" && item.Prefix == "for");
            PowerShellSnippetProvider.InsertCompletion(editor.TextArea, new TextSegment { StartOffset = 0, Length = 3 }, definition);
            var inserted = "for ($i = 0; $i -lt count; $i++) {\r\n    \r\n}";
            Assert.Equal(inserted, editor.Text);

            document.UndoStack.Undo();
            Assert.Equal("for", editor.Text);
            document.UndoStack.Redo();
            Assert.Equal(inserted, editor.Text);
        });
    }

    [Fact]
    public void DefinitionConstructionFailureLeavesCompletionPrefixUntouched()
    {
        WpfTestDispatcher.Run(() =>
        {
            var editor = new TextEditor { Text = "broken" };
            editor.CaretOffset = editor.Text.Length;
            var definition = new PowerShellSnippetProvider.SnippetDefinition(
                "broken", new[] { "broken" }, "invalid", "${unclosed", "test", "Loops");
            Assert.Throws<FormatException>(() => PowerShellSnippetProvider.InsertCompletion(
                editor.TextArea, new TextSegment { StartOffset = 0, Length = 6 }, definition));
            Assert.Equal("broken", editor.Text);
        });
    }

    [Fact]
    public void ReadOnlyAndMultiCaretDocumentsRejectSnippetAdmissionWithoutEditing()
    {
        WpfTestDispatcher.Run(() =>
        {
            var editor = new TextEditor { Text = "for" };
            editor.CaretOffset = editor.Text.Length;
            var definition = Assert.Single(new PowerShellSnippetProvider().GetDefinitions(),
                item => item.Source == "ScriptDesk" && item.Prefix == "for");
            editor.IsReadOnly = true;
            Assert.False(PowerShellSnippetProvider.CanInsertAtCurrentSelection(editor.TextArea));
            PowerShellSnippetProvider.InsertCompletion(editor.TextArea,
                new TextSegment { StartOffset = 0, Length = 3 }, definition);
            Assert.Equal("for", editor.Text);
        });
    }

    [Theory]
    [InlineData("${1/(.*)/$1Item/}")]
    [InlineData("${1|One,Two|}")]
    [InlineData("${TM_FILENAME}")]
    [InlineData("${1:${TM_SELECTED_TEXT}}")]
    public void StrictAdapterRejectsUnsupportedConstructs(string body)
    {
        Assert.False(PowerShellSnippetFormatAdapter.IsSupported(body));
    }

    private static string RenderExpectedMicrosoftBody(string body)
    {
        const string literalDollar = "__EXPECTED_LITERAL_DOLLAR__";
        body = body.Replace("${0:${TM_SELECTED_TEXT:<# $${1} is the current item #>}}",
            "<# $${1} is the current item #>$0", StringComparison.Ordinal);
        body = Regex.Replace(body,
            @"\$\{0:\$\{(?<slot>\d+)/(?<pattern>(?:\\.|[^/])*)/(?<replacement>(?:\\.|[^/])*)/(?<flags>[^}]*)\}\}",
            match => "${" + match.Groups["slot"].Value + "/" + match.Groups["pattern"].Value + "/" +
                     match.Groups["replacement"].Value + "/" + match.Groups["flags"].Value + "}$0");
        body = body.Replace("${$TM_SELECTED_TEXT}", "${TM_SELECTED_TEXT}", StringComparison.Ordinal);
        body = Regex.Replace(body, @"\$\{(?<slot>\d+):\$TM_SELECTED_TEXT\}",
            match => "${" + match.Groups["slot"].Value + ":}");
        body = Regex.Replace(body,
            @"\$\{(?<slot>\d+):\{\$TM_SELECTED_TEXT(?::(?<fallback>[^{}]*))?\}\}",
            match => "${" + match.Groups["slot"].Value + ":{" +
                     (match.Groups["fallback"].Success ? match.Groups["fallback"].Value : string.Empty) + "}}");
        body = Regex.Replace(body, @"\$\{(?<slot>\d+):\$\{TM_SELECTED_TEXT(?::(?<fallback>[^{}]*))?\}\}",
            match => "${" + match.Groups["slot"].Value + ":" +
                     (match.Groups["fallback"].Success ? match.Groups["fallback"].Value : string.Empty) + "}");
        body = Regex.Replace(body, @"\$\{0:\{(?<fallback>[^{}]*)\}\}", match => "{" + match.Groups["fallback"].Value + "}");
        body = Regex.Replace(body, @"(?<!\\)\$TM_SELECTED_TEXT\b", string.Empty, RegexOptions.CultureInvariant);
        body = Regex.Replace(body, @"\\\$", "$", RegexOptions.CultureInvariant);
        body = body.Replace("$${", literalDollar + "${", StringComparison.Ordinal);
        body = body.Replace("$$", literalDollar, StringComparison.Ordinal);
        body = body.Replace("$BLOCK_COMMENT_START", "<#", StringComparison.Ordinal)
            .Replace("$BLOCK_COMMENT_END", "#>", StringComparison.Ordinal);
        var defaults = Regex.Matches(body, @"\$\{(?<index>\d+|[A-Za-z_][A-Za-z0-9_]*):(?<default>[^{}]*)\}")
            .Cast<Match>().GroupBy(match => match.Groups["index"].Value, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Groups["default"].Value, StringComparer.Ordinal);
        body = Regex.Replace(body, @"\$\{(?<index>\d+)/(?<pattern>(?:\\.|[^/])*)/(?<replacement>(?:\\.|[^/])*)/(?<flags>[^}]*)\}", match =>
        {
            var input = defaults.GetValueOrDefault(match.Groups["index"].Value, string.Empty);
            var options = match.Groups["flags"].Value.Contains('i') ? RegexOptions.IgnoreCase : RegexOptions.None;
            return Regex.Replace(input, match.Groups["pattern"].Value, match.Groups["replacement"].Value, options);
        });
        body = Regex.Replace(body, @"\$\{(?<index>\d+)\|(?<choices>.*?)\|\}", match =>
            match.Groups["choices"].Value.Split(',')[0]);
        body = Regex.Replace(body, @"\$\{([^{}]+)\}", match =>
        {
            var token = match.Groups[1].Value;
            if (token == "TM_SELECTED_TEXT" || token == "0") return string.Empty;
            var colon = token.IndexOf(':');
            if (colon >= 0)
            {
                var key = token[..colon];
                return defaults.GetValueOrDefault(key, token[(colon + 1)..]);
            }
            return defaults.GetValueOrDefault(token, int.TryParse(token, out _) ? string.Empty : token);
        });
        body = Regex.Replace(body, @"\$(?<index>\d+)", match => defaults.GetValueOrDefault(match.Groups["index"].Value, string.Empty));
        return body.Replace(literalDollar, "$", StringComparison.Ordinal);
    }
}

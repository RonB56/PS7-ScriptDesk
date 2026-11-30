using System.Windows;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.Shell;
using PS7ScriptDesk.Shell.Editor;
using PS7ScriptDesk.UI.ViewModels;

namespace PS7ScriptDesk.Tests;

[Collection("WpfUi")]
public sealed class EditorFindReplaceControllerTests
{
    [Fact]
    public void LiteralAndRegexSearchResultsPreserveMatchingOptions()
    {
        RunOnStaThread(() =>
        {
            var editor = new TextEditor { Text = "Cat cat c?t" };
            var controller = CreateController(editor);

            Assert.Equal(new[] { 0, 4 }, controller.GetFindResults("cat", matchCase: false).Select(result => result.Offset));
            Assert.Equal(new[] { 4 }, controller.GetFindResults("cat", matchCase: true).Select(result => result.Offset));
            Assert.Equal(new[] { 0, 4, 8 }, controller.GetFindResults("c.t", matchCase: false, useRegex: true).Select(result => result.Offset));
        });
    }

    [Fact]
    public void HighlightPublicationKeepsAllMatchesAndInvalidatesOnNavigationAndDocumentChanges()
    {
        RunOnStaThread(() =>
        {
            var text = "$animal1 = 'cat'\n$animal2 = 'dog'\n$animal3 = 'cat'\n$animal4 = 'catalog'\n$animal5 = 'Cat'";
            var tab = new EditorTabViewModel("Untitled3.ps1", text);
            var editor = new TextEditor { Text = text, DataContext = tab };
            var controller = CreateController(editor);
            var matches = controller.GetFindResults("cat", matchCase: false);

            Assert.Equal(4, matches.Count);
            Assert.Equal(new[] { 1, 3, 4, 5 }, matches.Select(match => match.Line));
            controller.UpdateSearchHighlights(matches, enabled: true);
            var transformer = Assert.Single(editor.TextArea.TextView.LineTransformers.OfType<FindReplaceHighlightTransformer>());
            Assert.Equal(matches.Select(match => new FindReplaceHighlightRange(match.Offset, match.Length)), transformer.Ranges);
            Assert.Equal(matches[0].Offset, transformer.ActiveOffset);

            controller.NavigateToFindResult(matches[2]);
            Assert.Equal(matches[2].Offset, transformer.ActiveOffset);
            Assert.Equal(matches.Select(match => new FindReplaceHighlightRange(match.Offset, match.Length)), transformer.Ranges);

            var matchCase = controller.GetFindResults("cat", matchCase: true);
            Assert.Equal(3, matchCase.Count);
            controller.UpdateSearchHighlights(matchCase, enabled: true);
            var wholeWord = controller.GetFindResults("cat", matchCase: true, wholeWord: true);
            Assert.Equal(2, wholeWord.Count);
            controller.UpdateSearchHighlights(wholeWord, enabled: true);
            Assert.Equal(2, transformer.Ranges.Count);

            editor.Select(matches[1].Offset, matches[1].Length);
            var selection = (editor.SelectionStart, editor.SelectionLength);
            controller.UpdateSearchHighlights(wholeWord, enabled: false);
            Assert.Empty(editor.TextArea.TextView.LineTransformers.OfType<FindReplaceHighlightTransformer>());
            Assert.Equal(selection, (editor.SelectionStart, editor.SelectionLength));

            controller.UpdateSearchHighlights(matches, enabled: true);
            editor.Document.Insert(0, "# changed\n");
            Assert.Empty(editor.TextArea.TextView.LineTransformers.OfType<FindReplaceHighlightTransformer>());
            tab.DiagnosticDocument.AdvanceRevision();
            controller.UpdateSearchHighlights(matches, enabled: true);
            Assert.Empty(editor.TextArea.TextView.LineTransformers.OfType<FindReplaceHighlightTransformer>());
        });
    }

    [Fact]
    public void SearchAndReplacementRowsExposeSavedPathsAndKeepUnsavedDocumentIdentity()
    {
        RunOnStaThread(() =>
        {
            var savedPath = @"C:\Scripts\A_Very_Long_Owner_Uat_Script_Name.ps1";
            var saved = new EditorTabViewModel("A_Very_Long_Owner_Uat_Script_Name.ps1", "cat\ncat", savedPath);
            var editor = new TextEditor { Text = saved.Content, DataContext = saved };
            var controller = CreateController(editor);
            var rows = controller.GetFindResults("cat", matchCase: false);
            Assert.Equal(new[] { 1, 2 }, rows.Select(match => match.Line));
            var row = rows[0];
            Assert.Equal(saved.Title, row.DocumentName);
            Assert.Equal(savedPath, row.DocumentPath);
            Assert.Contains(savedPath, row.DocumentToolTip, StringComparison.Ordinal);

            var preview = controller.GetReplacementPreviewAsync("cat", "fox", false, false, false, CancellationToken.None)
                .GetAwaiter().GetResult();
            Assert.All(preview.Rows, previewRow => Assert.Equal(savedPath, previewRow.DocumentPath));
            Assert.Contains(savedPath, preview.Rows[0].DocumentToolTip, StringComparison.Ordinal);

            var unsaved = new EditorTabViewModel("Untitled3.ps1", "cat");
            editor.DataContext = unsaved;
            editor.Text = unsaved.Content;
            var unsavedRow = Assert.Single(controller.GetFindResults("cat", matchCase: false));
            Assert.Equal("Untitled3.ps1", unsavedRow.DocumentName);
            Assert.Null(unsavedRow.DocumentPath);
            Assert.DoesNotContain("\\", unsavedRow.DocumentToolTip, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void HighlightPublicationHandlesSameLineMatchesAndSwitchesDocumentOwnership()
    {
        RunOnStaThread(() =>
        {
            var firstTab = new EditorTabViewModel("First.ps1", "cat cat\ncat");
            var firstEditor = new TextEditor { Text = firstTab.Content, DataContext = firstTab };
            var secondTab = new EditorTabViewModel("Second.ps1", "cat");
            var secondEditor = new TextEditor { Text = secondTab.Content, DataContext = secondTab };
            TextEditor? activeEditor = firstEditor;
            var controller = new EditorFindReplaceController(new Window(), () => activeEditor, _ => { });
            var firstMatches = controller.GetFindResults("cat", matchCase: false);
            Assert.Equal(new[] { 1, 1, 2 }, firstMatches.Select(match => match.Line));
            controller.UpdateSearchHighlights(firstMatches, enabled: true);
            Assert.Equal(3, Assert.Single(firstEditor.TextArea.TextView.LineTransformers.OfType<FindReplaceHighlightTransformer>()).Ranges.Count);

            activeEditor = secondEditor;
            var secondMatches = controller.GetFindResults("cat", matchCase: false);
            controller.UpdateSearchHighlights(secondMatches, enabled: true);
            Assert.Empty(firstEditor.TextArea.TextView.LineTransformers.OfType<FindReplaceHighlightTransformer>());
            Assert.Collection(
                Assert.Single(secondEditor.TextArea.TextView.LineTransformers.OfType<FindReplaceHighlightTransformer>()).Ranges,
                range => Assert.Equal(new FindReplaceHighlightRange(secondMatches[0].Offset, secondMatches[0].Length), range));
        });
    }

    [Fact]
    public void WholeWordAndInvalidPatternBehaviorIsExplicit()
    {
        RunOnStaThread(() =>
        {
            var editor = new TextEditor { Text = "cat catalog Cat" };
            var controller = new EditorFindReplaceController(new Window(), () => editor, _ => { });

            Assert.Equal(new[] { 0, 4, 12 }, controller.GetFindResults("cat", false).Select(result => result.Offset));
            Assert.Equal(new[] { 0, 12 }, controller.GetFindResults("cat", false, wholeWord: true).Select(result => result.Offset));
            Assert.Empty(controller.GetFindResults("missing", true));

            Assert.ThrowsAny<ArgumentException>(() => controller.GetFindResults("[", true, useRegex: true));
        });
    }

    [Fact]
    public void WholeWordRegexGroupsAlternationWithoutChangingCaptureNumbering()
    {
        RunOnStaThread(() =>
        {
            var editor = new TextEditor { Text = "cat dog catalog" };
            var controller = CreateController(editor);

            var rows = controller.GetFindResults("(cat)|(dog)", true, wholeWord: true, useRegex: true);
            Assert.Equal(new[] { "cat", "dog" }, rows.Select(row => editor.Text.Substring(row.Offset, row.Length)));
            Assert.Equal("dog:", FindReplaceSearchEngine.BuildRegex("(cat)|(dog)", true, true, true).Match("dog").Result("$2:$1"));
            Assert.Equal("dog", FindReplaceSearchEngine.BuildRegex("((cat)|(dog))", true, true, true).Match("dog").Result("$3"));
            Assert.DoesNotContain(controller.GetFindResults("(cat)|(dog)", true, wholeWord: true, useRegex: true),
                row => editor.Text.Substring(row.Offset, row.Length) == "catalog");
        });
    }

    [Fact]
    public void MultilineAssignmentRegexMatchesCrLfAndLfAndProducesExactCaptureReplacements()
    {
        RunOnStaThread(() =>
        {
            var text = "$first = 'one'\r\n$second = 'two'\n$third = 'three'";
            var tab = new EditorTabViewModel("LineEndings.ps1", text);
            var editor = new TextEditor { Text = text, DataContext = tab };
            var controller = new EditorFindReplaceController(new Window(), () => editor, _ => { });
            const string find = @"(?m)^(\$\w+) = '(\w+)'(?=\r?$)";
            const string replace = "$1 = '$2-processed'";

            var found = controller.GetFindResults(find, true, useRegex: true);
            var preview = controller.GetReplacementPreviewAsync(find, replace, true, false, true, CancellationToken.None)
                .GetAwaiter().GetResult();

            Assert.Equal(3, found.Count);
            Assert.Equal(3, preview.TotalMatches);
            Assert.Equal(new[] { "$first = 'one-processed'", "$second = 'two-processed'", "$third = 'three-processed'" },
                preview.EditPlans!.SelectMany(plan => plan.Edits).Select(edit => edit.ReplacementText));
            Assert.Equal(text, editor.Text);
        });
    }

    [Fact]
    public void SelectedRangeLookaroundsAndGreedyMatchesUseTheBoundedSearchContract()
    {
        RunOnStaThread(() =>
        {
            var tab = new EditorTabViewModel("Bounds.ps1", "beforeXafter aaa");
            var editor = new TextEditor { Text = tab.Content, DataContext = tab };
            var controller = new EditorFindReplaceController(new Window(), () => editor, _ => { }, () => Capture([tab]));
            editor.Select(6, 1);
            Assert.True(controller.TryCaptureSelectedTextScope());

            var lookbehind = controller.GetFindResultsAsync("(?<=before)X", true, false, true, CancellationToken.None,
                FindReplaceScope.SelectedText).GetAwaiter().GetResult();
            var lookahead = controller.GetFindResultsAsync("X(?=after)", true, false, true, CancellationToken.None,
                FindReplaceScope.SelectedText).GetAwaiter().GetResult();
            Assert.Empty(lookbehind.Rows);
            Assert.Empty(lookahead.Rows);

            editor.Select(14, 2);
            Assert.True(controller.TryCaptureSelectedTextScope());
            var greedy = controller.GetFindResultsAsync("a+", true, false, true, CancellationToken.None,
                FindReplaceScope.SelectedText).GetAwaiter().GetResult();
            var preview = controller.GetReplacementPreviewAsync("a+", "b", true, false, true, CancellationToken.None,
                FindReplaceScope.SelectedText).GetAwaiter().GetResult();
            Assert.Equal(14, Assert.Single(greedy.Rows).Offset);
            Assert.Equal(2, greedy.Rows[0].Length);
            Assert.Equal(greedy.Rows.Select(row => (row.Offset, row.Length)),
                preview.EditPlans!.SelectMany(plan => plan.Edits).Select(edit => (edit.Offset, edit.Length)));
        });
    }

    [Fact]
    public void ReplacementOperationOwnsTheExactParametersAndRejectsRepeatedApply()
    {
        RunOnStaThread(() =>
        {
            var tab = new EditorTabViewModel("Identity.ps1", "x x");
            var editor = new TextEditor { Text = tab.Content, DataContext = tab };
            var controller = new EditorFindReplaceController(new Window(), () => editor, _ => { });
            var firstRequest = controller.CaptureReplacementOperation("x", "first", true, false, false,
                FindReplaceScope.CurrentScript, 7);
            var firstPreview = controller.GetReplacementPreviewAsync(firstRequest, CancellationToken.None).GetAwaiter().GetResult();
            var laterReplacementText = "second";
            var secondRequest = controller.CaptureReplacementOperation("x", laterReplacementText,
                true, false, false, FindReplaceScope.CurrentScript, 8);
            var secondPreview = controller.GetReplacementPreviewAsync(secondRequest, CancellationToken.None).GetAwaiter().GetResult();

            Assert.Equal(firstPreview.TotalMatches, secondPreview.TotalMatches);
            Assert.NotEqual(firstRequest.OperationId, secondRequest.OperationId);
            Assert.False(controller.IsCurrentReplacementPreview(firstPreview));
            Assert.Null(controller.ApplyAllPreview(firstPreview));
            Assert.Equal(2, controller.ApplyAllPreview(secondPreview));
            Assert.Equal("second second", editor.Text);
            Assert.Null(controller.ApplyAllPreview(secondPreview));
            Assert.Equal("second second", editor.Text);
            Assert.DoesNotContain(typeof(EditorFindReplaceController).GetFields(
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic),
                field => field.FieldType == typeof(HashSet<Guid>));
        });
    }

    [Fact]
    public void SelectedTextPreviewIsInvalidatedWhenSelectionOwnershipChanges()
    {
        RunOnStaThread(() =>
        {
            var tab = new EditorTabViewModel("SelectedPreview.ps1", "one one");
            var editor = new TextEditor { Text = tab.Content, DataContext = tab };
            var controller = new EditorFindReplaceController(new Window(), () => editor, _ => { }, () => Capture([tab]));
            editor.Select(0, 3);
            Assert.True(controller.TryCaptureSelectedTextScope());
            var preview = controller.GetReplacementPreviewAsync("one", "first", true, false, false,
                CancellationToken.None, FindReplaceScope.SelectedText).GetAwaiter().GetResult();

            editor.Select(4, 3);

            Assert.False(controller.IsCurrentReplacementPreview(preview));
            Assert.Null(controller.ApplyAllPreview(preview));
            Assert.Equal("one one", editor.Text);
        });
    }

    [Fact]
    public void ReplacementPlanningObservesCancellationWithoutPublishingPartialResults()
    {
        RunOnStaThread(() =>
        {
            using var enteredMaterialization = new ManualResetEventSlim();
            using var releaseMaterialization = new ManualResetEventSlim();
            var snapshot = new BlockingTextSnapshot(enteredMaterialization, releaseMaterialization, "a a");
            var id = Guid.NewGuid();
            var controller = new EditorFindReplaceController(new Window(), () => null, _ => { },
                () => [new FindReplaceDocumentSnapshot(id, 1, "Blocking.ps1", snapshot)]);
            var operation = controller.CaptureReplacementOperation("a", "b", true, false, false,
                FindReplaceScope.AllOpenScripts, 12);
            using var cancellation = new CancellationTokenSource();
            var request = controller.GetReplacementPreviewAsync(operation, cancellation.Token);

            Assert.True(enteredMaterialization.Wait(TimeSpan.FromSeconds(5)), "The background planner did not reach snapshot materialization.");
            cancellation.Cancel();
            releaseMaterialization.Set();

            Assert.ThrowsAny<OperationCanceledException>(() => request.GetAwaiter().GetResult());
        });
    }

    [Fact]
    public void PreviewContextsAreBoundedWhileAuthorizedReplacementTextRemainsExact()
    {
        RunOnStaThread(() =>
        {
            var longLine = new string('a', 700);
            var tab = new EditorTabViewModel("LongLine.ps1", longLine);
            var editor = new TextEditor { Text = longLine, DataContext = tab };
            var controller = new EditorFindReplaceController(new Window(), () => editor, _ => { });
            var replacement = new string('z', 1_000);
            var preview = controller.GetReplacementPreviewAsync("a+", replacement, true, false, true, CancellationToken.None)
                .GetAwaiter().GetResult();
            var row = Assert.Single(preview.Rows);

            Assert.True(row.Original.Length <= FindReplaceSearchEngine.MaximumDisplayedContextCharacters);
            Assert.True(row.Replacement.Length <= FindReplaceSearchEngine.MaximumDisplayedContextCharacters);
            Assert.Equal(longLine, row.MatchedText);
            Assert.Equal(replacement, row.ReplacementText);
        });
    }

    [Fact]
    public void ReplacementPreviewPublishesOnlyItsRowLimitAndRejectsExcessiveAggregatePlans()
    {
        RunOnStaThread(() =>
        {
            var text = string.Join(" ", Enumerable.Repeat("x", 2_050));
            var tab = new EditorTabViewModel("ManyMatches.ps1", text);
            var editor = new TextEditor { Text = text, DataContext = tab };
            var controller = new EditorFindReplaceController(new Window(), () => editor, _ => { });
            var preview = controller.GetReplacementPreviewAsync("x", "y", true, false, false, CancellationToken.None)
                .GetAwaiter().GetResult();
            Assert.Equal(2_050, preview.TotalMatches);
            Assert.Equal(2_000, preview.Rows.Count);
            Assert.Equal(2_050, preview.EditPlans!.Single().Edits.Count);
            Assert.True(preview.IsTruncated);

            var excessiveText = string.Join(" ", Enumerable.Repeat("x", 17_000));
            var excessiveTab = new EditorTabViewModel("Excessive.ps1", excessiveText);
            var excessiveEditor = new TextEditor { Text = excessiveText, DataContext = excessiveTab };
            var excessiveController = new EditorFindReplaceController(new Window(), () => excessiveEditor, _ => { });
            Assert.Throws<InvalidOperationException>(() => excessiveController.GetReplacementPreviewAsync(
                "x", new string('z', 1_000), true, false, false, CancellationToken.None).GetAwaiter().GetResult());
            Assert.Equal(excessiveText, excessiveEditor.Text);
        });
    }

    [Fact]
    public void ForwardAndBackwardSearchWrapAtDocumentBoundaries()
    {
        RunOnStaThread(() =>
        {
            var editor = new TextEditor { Text = "a b a" };
            var controller = CreateController(editor);

            editor.CaretOffset = editor.Text.Length;
            controller.ExecuteFindNext("a", matchCase: true);
            Assert.Equal(0, editor.SelectionStart);

            editor.CaretOffset = 0;
            controller.RepeatFind(backwards: true);
            Assert.Equal(4, editor.SelectionStart);
        });
    }

    [Fact]
    public async Task CanonicalPreviewApplyKeepsLiteralTextAndRegexCaptureSemantics()
    {
        await RunOnStaThreadAsync(async () =>
        {
            var firstTab = new EditorTabViewModel("Literal.ps1", "a a");
            var editor = new TextEditor { Text = firstTab.Content, DataContext = firstTab };
            var controller = CreateController(editor);

            var literalPreview = await controller.GetReplacementPreviewAsync("a", "$1", true, false, false, CancellationToken.None);
            Assert.Equal(2, controller.ApplyAllPreview(literalPreview));
            Assert.Equal("$1 $1", editor.Text);

            var secondTab = new EditorTabViewModel("Regex.ps1", "left-right");
            var secondEditor = new TextEditor { Text = secondTab.Content, DataContext = secondTab };
            var regexController = CreateController(secondEditor);
            var regexPreview = await regexController.GetReplacementPreviewAsync("(\\w+)-(\\w+)", "$2:$1", true, false, true, CancellationToken.None);
            Assert.Equal(1, regexController.ApplyAllPreview(regexPreview));
            Assert.Equal("right:left", secondEditor.Text);
        });
    }

    [Fact]
    public void RegexSearchRejectsZeroLengthMatchesAndBoundsExecutionTime()
    {
        RunOnStaThread(() =>
        {
            var editor = new TextEditor { Text = "alpha beta" };
            var controller = CreateController(editor);

            var zeroLength = Assert.Throws<InvalidOperationException>(() =>
                controller.GetFindResults("^", matchCase: true, useRegex: true));
            Assert.Contains("Zero-length", zeroLength.Message, StringComparison.Ordinal);

            editor.Text = new string('a', 40_000) + "!";
            Assert.Throws<System.Text.RegularExpressions.RegexMatchTimeoutException>(() =>
                controller.GetFindResults("^(a+)+$", matchCase: true, useRegex: true));
        });
    }

    [Fact]
    public async Task CanonicalPreviewApplyUsesDocumentEditsAndPreservesUndoHistory()
    {
        await RunOnStaThreadAsync(async () =>
        {
            var tab = new EditorTabViewModel("UndoReplace.ps1", "a a a");
            var editor = new TextEditor { Text = tab.Content, DataContext = tab };
            var controller = CreateController(editor);

            var preview = await controller.GetReplacementPreviewAsync("a", "longer", true, false, false, CancellationToken.None);
            Assert.Equal(3, controller.ApplyAllPreview(preview));

            Assert.Equal("longer longer longer", editor.Text);
            Assert.True(editor.Document.UndoStack.CanUndo);
            editor.Undo();
            Assert.Equal("a a a", editor.Text);
        });
    }

    [Fact]
    public void OrdinarySearchContextsStayBoundedAndRemainCenteredOnEachMatch()
    {
        RunOnStaThread(() =>
        {
            var text = new string('a', 500) + "needle" + new string('b', 800) + "needle" + new string('c', 500);
            var editor = new TextEditor { Text = text };
            var controller = CreateController(editor);

            var results = controller.GetFindResults("needle", matchCase: true);

            Assert.Equal(new[] { 500, 1_306 }, results.Select(row => row.Offset));
            Assert.All(results, row =>
            {
                Assert.Equal(6, row.Length);
                Assert.True(row.Preview.Length <= FindReplaceSearchEngine.MaximumDisplayedContextCharacters);
                Assert.Contains("needle", row.Preview, StringComparison.Ordinal);
                Assert.Contains("…", row.Preview, StringComparison.Ordinal);
            });
            Assert.Equal(text, editor.Text);
        });
    }

    [Fact]
    public void ReplacementExpansionEstimateBoundsEverySupportedTokenAndLiteralFallback()
    {
        var regex = FindReplaceSearchEngine.BuildRegex("(?<word>abc)(x)?", true, false, true);
        var input = "beforeabc-after";
        var match = regex.Match(input);
        var templates = new[]
        {
            "$$", "$&", "$0", "$`", "$'", "$_", "$+", "${word}", "$1", "$2", "$12", "$99",
            "${missing}", "${", "${missing", "$x", "$"
        };

        foreach (var template in templates)
        {
            var expanded = match.Result(template);
            var estimate = FindReplaceReplacementPreviewEngine.EstimateReplacementLength(regex, regex.GetGroupNumbers(), match, template, input.Length);
            Assert.True(estimate >= expanded.Length, $"Estimate {estimate} underbounded '{template}' expansion of {expanded.Length} characters.");
        }
    }

    [Fact]
    public void OperationBudgetExpirationAndFinalCancellationAreDeterministic()
    {
        var expired = Assert.Throws<TimeoutException>(() => EditorFindReplaceController.RunWithinOperationBudget(
            CancellationToken.None, _ => "completed", armBudget: source => source.Cancel()));
        Assert.Contains("workload budget", expired.Message, StringComparison.OrdinalIgnoreCase);

        using var callerCancellation = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => EditorFindReplaceController.RunWithinOperationBudget(
            callerCancellation.Token, _ =>
            {
                callerCancellation.Cancel();
                return "incomplete";
            }, armBudget: source => source.CancelAfter(Timeout.InfiniteTimeSpan)));
    }

    [Fact]
    public async Task ProgrammaticReplaceAllUsesCanonicalPreviewOwnershipAndMutation()
    {
        await RunOnStaThreadAsync(async () =>
        {
            var tab = new EditorTabViewModel("ProgrammaticReplace.ps1", "a a");
            var editor = new TextEditor { Text = tab.Content, DataContext = tab };
            var controller = CreateController(editor);

            Assert.Equal(2, await controller.ExecuteReplaceAllAsync("a", "b", matchCase: true));
            Assert.Equal("b b", editor.Text);
        });
    }

    [Fact]
    public async Task CancelledProgrammaticReplaceAllCannotMutateDocuments()
    {
        await RunOnStaThreadAsync(async () =>
        {
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var tab = new EditorTabViewModel("CancelledReplace.ps1", "a a");
            var editor = new TextEditor { Text = tab.Content, DataContext = tab };
            var snapshot = new BlockingTextSnapshot(entered, release, tab.Content);
            var controller = new EditorFindReplaceController(new Window(), () => editor, _ => { },
                () => [new FindReplaceDocumentSnapshot(tab.DiagnosticDocument.DocumentId,
                    tab.DiagnosticDocument.Revision, tab.Title, snapshot)]);
            using var cancellation = new CancellationTokenSource();
            var request = controller.ExecuteReplaceAllAsync("a", "b", true, cancellationToken: cancellation.Token);

            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)), "The replacement operation did not reach its immutable snapshot.");
            cancellation.Cancel();
            release.Set();

            Assert.Null(await request);
            Assert.Equal("a a", editor.Text);
        });
    }

    [Fact]
    public async Task ConcurrentApplyRequestsConsumeOneOperationOnce()
    {
        await RunOnStaThreadAsync(async () =>
        {
            var tab = new EditorTabViewModel("ConcurrentReplace.ps1", "x x");
            var editor = new TextEditor { Text = tab.Content, DataContext = tab };
            var controller = CreateController(editor);
            var preview = await controller.GetReplacementPreviewAsync("x", "y", true, false, false, CancellationToken.None);

            var attempts = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
                editor.Dispatcher.Invoke(() => controller.ApplyAllPreview(preview)))));

            Assert.Equal(new int?[] { null, 2 }.OrderBy(value => value), attempts.OrderBy(value => value));
            Assert.Equal("y y", editor.Text);
        });
    }

    [Fact]
    public async Task ObsoleteProgrammaticReplacementFailureDoesNotPublishOverCurrentOperation()
    {
        await RunOnStaThreadAsync(async () =>
        {
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var snapshot = new FailingBlockingTextSnapshot(entered, release, new InvalidOperationException("obsolete failure"));
            var tab = new EditorTabViewModel("Failing.ps1", "a a");
            var editor = new TextEditor { Text = tab.Content, DataContext = tab };
            var id = tab.DiagnosticDocument.DocumentId;
            var statuses = new List<string>();
            var controller = new EditorFindReplaceController(new Window(), () => editor, statuses.Add,
                () => [new FindReplaceDocumentSnapshot(id, 1, "Failing.ps1", snapshot)]);
            var request = controller.ExecuteReplaceAllAsync("a", "b", matchCase: true);

            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)), "The operation did not reach immutable snapshot materialization.");
            var newer = controller.CaptureReplacementOperation("x", "y", true, false, false, FindReplaceScope.AllOpenScripts, 2);
            release.Set();
            Assert.Null(await request);

            Assert.DoesNotContain(statuses, status => status.Contains("obsolete failure", StringComparison.Ordinal));
            Assert.NotEqual(Guid.Empty, newer.OperationId);
        });
    }

    [Fact]
    public void ReplacementPreviewShowsRegexOutputAndSelectiveApplyIsUndoable()
    {
        RunOnStaThread(() =>
        {
            var tab = new EditorTabViewModel("Preview.ps1", "name = 'one'\nname = 'two'");
            var editor = new TextEditor { Text = tab.Content, DataContext = tab };
            var controller = new EditorFindReplaceController(new Window(), () => editor, _ => { });
            var preview = controller.GetReplacementPreviewAsync(
                "name = '(\\w+)'", "$1 = 'changed'", true, false, true, CancellationToken.None).GetAwaiter().GetResult();

            Assert.Equal(2, preview.TotalMatches);
            Assert.Equal("one = 'changed'", preview.Rows[0].Replacement);
            preview.Rows[1].IsSelected = false;
            Assert.Equal(1, controller.ApplySelectedPreview(preview, preview.Rows.Where(row => row.IsSelected)));
            Assert.Equal("one = 'changed'\nname = 'two'", editor.Text);
            Assert.True(editor.Document.UndoStack.CanUndo);
            editor.Undo();
            Assert.Equal(tab.Content, editor.Text);
        });
    }

    [Fact]
    public void ReplacementPreviewRejectsStaleDocumentRevision()
    {
        RunOnStaThread(() =>
        {
            var tab = new EditorTabViewModel("StalePreview.ps1", "a a");
            var editor = new TextEditor { Text = tab.Content, DataContext = tab };
            var controller = new EditorFindReplaceController(new Window(), () => editor, _ => { });
            var preview = controller.GetReplacementPreviewAsync("a", "b", true, false, false, CancellationToken.None).GetAwaiter().GetResult();
            tab.DiagnosticDocument.AdvanceRevision();

            Assert.Null(controller.ApplyAllPreview(preview));
            Assert.Equal("a a", editor.Text);
        });
    }

    [Fact]
    public void AllOpenReplacementPreviewBuildsPerDocumentPlansBeforeApplication()
    {
        RunOnStaThread(() =>
        {
            var first = new EditorTabViewModel("One.ps1", "$name = 'one'");
            var second = new EditorTabViewModel("Two.ps1", "$name = 'two'\n$name = 'three'");
            var editor = new TextEditor { Text = first.Content, DataContext = first };
            IReadOnlyList<FindReplaceDocumentEditPlan>? appliedPlans = null;
            var controller = new EditorFindReplaceController(
                new Window(), () => editor, _ => { }, () => Capture([first, second]),
                applyDocumentEdits: plans =>
                {
                    appliedPlans = plans;
                    var count = plans.Sum(plan => plan.Edits.Count);
                    return new FindReplaceApplicationResult(true, count, plans.Count(plan => plan.Edits.Count > 0));
                });

            var preview = controller.GetReplacementPreviewAsync(
                @"\$(\w+) = '(\w+)'", "$1 = '$2-processed'", true, false, true,
                CancellationToken.None, FindReplaceScope.AllOpenScripts).GetAwaiter().GetResult();

            Assert.Equal(3, preview.TotalMatches);
            Assert.Equal(new[] { "One.ps1", "Two.ps1", "Two.ps1" }, preview.Rows.Select(row => row.DocumentName));
            Assert.True(controller.IsCurrentReplacementPreview(preview));
            Assert.Equal(3, controller.ApplyAllPreview(preview));
            var capturedPlans = Assert.IsAssignableFrom<IReadOnlyList<FindReplaceDocumentEditPlan>>(appliedPlans);
            Assert.Equal(new[] { "One.ps1", "Two.ps1" }, capturedPlans.Select(plan =>
                preview.Rows.First(row => row.DocumentId == plan.DocumentId).DocumentName).Distinct());
            Assert.Equal(new[] { 1, 2 }, capturedPlans.Select(plan => plan.Edits.Count));
        });
    }

    [Fact]
    public void ResultsCarryDocumentRevisionAndRejectNavigationAfterAnEdit()
    {
        RunOnStaThread(() =>
        {
            var tab = new EditorTabViewModel("Test.ps1", "Get-Service");
            var editor = new TextEditor { Text = "Get-Service", DataContext = tab };
            string? status = null;
            var controller = new EditorFindReplaceController(new Window(), () => editor, value => status = value);

            var result = Assert.Single(controller.GetFindResults("Service", matchCase: true));
            Assert.Equal(tab.DiagnosticDocument.DocumentId, result.DocumentId);
            Assert.Equal(tab.DiagnosticDocument.Revision, result.DocumentRevision);

            tab.DiagnosticDocument.AdvanceRevision();
            controller.NavigateToFindResult(result);

            Assert.Equal(0, editor.SelectionLength);
            Assert.Contains("stale", status, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void ResultPublicationIsBoundedAndReportsTruncation()
    {
        RunOnStaThread(() =>
        {
            var editor = new TextEditor { Text = string.Join(" ", Enumerable.Repeat("x", 2_050)) };
            var controller = CreateController(editor);

            var results = controller.GetFindResults("x", matchCase: true);

            Assert.Equal(2_000, results.Count);
            Assert.True(controller.LastResultsTruncated);
            Assert.Equal(2_050, controller.LastResultTotalMatches);
        });
    }

    [Fact]
    public void AllOpenSearchUsesImmutableSnapshotsAndRejectsChangedDocumentSets()
    {
        RunOnStaThread(() =>
        {
            var first = new EditorTabViewModel("One.ps1", "needle in one");
            var second = new EditorTabViewModel("Two.ps1", "needle in two");
            var editor = new TextEditor { Text = first.Content, DataContext = first };
            var tabs = new[] { first, second };
            var controller = new EditorFindReplaceController(
                new Window(),
                () => editor,
                _ => { },
                () => Capture(tabs));

            var result = controller.GetFindResultsAsync("needle", true, false, false, CancellationToken.None, FindReplaceScope.AllOpenScripts)
                .GetAwaiter().GetResult();

            Assert.Equal(new[] { "One.ps1", "Two.ps1" }, result.Rows.Select(row => row.DocumentName));
            Assert.True(controller.IsCurrentSearchSnapshot(result));
            second.DiagnosticDocument.AdvanceRevision();
            Assert.False(controller.IsCurrentSearchSnapshot(result));
        });
    }

    [Fact]
    public void AllOpenSearchRejectsAClosedDocumentBeforeNavigationOrReplacement()
    {
        RunOnStaThread(() =>
        {
            var first = new EditorTabViewModel("Open.ps1", "needle");
            var closing = new EditorTabViewModel("Closing.ps1", "needle");
            var openTabs = new List<EditorTabViewModel> { first, closing };
            var editor = new TextEditor { Text = first.Content, DataContext = first };
            var controller = new EditorFindReplaceController(new Window(), () => editor, _ => { },
                () => Capture(openTabs));

            var results = controller.GetFindResultsAsync("needle", true, false, false, CancellationToken.None,
                FindReplaceScope.AllOpenScripts).GetAwaiter().GetResult();
            Assert.Equal(2, results.Rows.Count);
            openTabs.Remove(closing);

            Assert.False(controller.IsCurrentSearchSnapshot(results));
        });
    }

    [Fact]
    public void MultiDocumentApplicationFailureIsReturnedAsFailureWithPartialBoundary()
    {
        RunOnStaThread(() =>
        {
            var first = new EditorTabViewModel("One.ps1", "a");
            var second = new EditorTabViewModel("Two.ps1", "a");
            var editor = new TextEditor { Text = first.Content, DataContext = first };
            var controller = new EditorFindReplaceController(new Window(), () => editor, _ => { },
                () => Capture([first, second]), applyDocumentEdits: _ =>
                    new FindReplaceApplicationResult(false, 1, 1,
                        "Applied one replacement before failure; one document completed. Each document is individually undoable."));
            var preview = controller.GetReplacementPreviewAsync("a", "b", true, false, false,
                CancellationToken.None, FindReplaceScope.AllOpenScripts).GetAwaiter().GetResult();

            var failure = Assert.Throws<InvalidOperationException>(() =>
                controller.ApplyAllPreview(preview));

            Assert.Contains("before failure", failure.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void DisabledHistoryDoesNotPersistSearchOrReplacementTextButOptionsStillPersist()
    {
        RunOnStaThread(() =>
        {
            var settings = new ApplicationSettings
            {
                RememberFindReplaceHistory = false,
                FindReplacePinned = false,
                FindReplaceFindHistory = new List<string> { "old query" },
                FindReplaceReplacementHistory = new List<string> { "old replacement" }
            };
            var persistCount = 0;
            var controller = new EditorFindReplaceController(new Window(), () => null, _ => { },
                settings: settings, persistSettings: () => persistCount++);

            controller.SetRememberHistory(false);
            controller.SetPinned(true);
            controller.RecordSearchState("secret selection", "secret replacement", true, true, true, false);

            Assert.Empty(settings.FindReplaceFindHistory);
            Assert.Empty(settings.FindReplaceReplacementHistory);
            Assert.True(settings.FindReplaceMatchCase);
            Assert.True(settings.FindReplaceWholeWord);
            Assert.True(settings.FindReplaceUseRegex);
            Assert.False(settings.FindReplaceWrapAround);
            Assert.True(settings.FindReplacePinned);
            Assert.True(persistCount >= 2);
        });
    }

    [Fact]
    public void SearchRowsCarryTheQueryGenerationAndExactCountBeyondThePublishedCap()
    {
        RunOnStaThread(() =>
        {
            var tab = new EditorTabViewModel("Generation.ps1", string.Join(" ", Enumerable.Repeat("x", 2_050)));
            var editor = new TextEditor { Text = tab.Content, DataContext = tab };
            var controller = new EditorFindReplaceController(new Window(), () => editor, _ => { }, () => Capture([tab]));

            var results = controller.GetFindResultsAsync("x", true, false, false, CancellationToken.None,
                FindReplaceScope.CurrentScript, queryGeneration: 42).GetAwaiter().GetResult();

            Assert.Equal(2_000, results.Rows.Count);
            Assert.Equal(2_050, results.TotalMatches);
            Assert.True(results.IsTruncated);
            Assert.All(results.Rows, row => Assert.Equal(42, row.QueryGeneration));
        });
    }

    [Fact]
    public void OlderOrCancelledSearchCompletionsCannotReplaceCurrentResults()
    {
        Assert.False(FindReplaceSearchEngine.IsCurrentGeneration(resultGeneration: 4, activeGeneration: 5, cancellationRequested: false));
        Assert.False(FindReplaceSearchEngine.IsCurrentGeneration(resultGeneration: 5, activeGeneration: 5, cancellationRequested: true));
        Assert.True(FindReplaceSearchEngine.IsCurrentGeneration(resultGeneration: 5, activeGeneration: 5, cancellationRequested: false));
    }

    [Fact]
    public void ReplacementPreviewDoesNotChangeDirtyOrRecoveredDocumentState()
    {
        RunOnStaThread(() =>
        {
            var tab = new EditorTabViewModel("Recovered.ps1", "value = 'before'");
            tab.MarkRecovered("Recovered for testing");
            var editor = new TextEditor { Text = tab.Content, DataContext = tab };
            var controller = new EditorFindReplaceController(new Window(), () => editor, _ => { });

            var preview = controller.GetReplacementPreviewAsync("before", "after", true, false, false,
                CancellationToken.None, FindReplaceScope.CurrentScript).GetAwaiter().GetResult();

            Assert.Equal("value = 'before'", editor.Text);
            Assert.True(tab.IsDirty);
            Assert.True(tab.IsRecoveredContent);
            Assert.True(controller.IsCurrentReplacementPreview(preview));
        });
    }

    [Fact]
    public void LiveHighlightsPreserveTextAndSelectionAndCanBeRemoved()
    {
        RunOnStaThread(() =>
        {
            var tab = new EditorTabViewModel("Highlight.ps1", "needle and needle");
            var editor = new TextEditor { Text = tab.Content, DataContext = tab };
            editor.Select(0, 6);
            var controller = new EditorFindReplaceController(new Window(), () => editor, _ => { });
            var results = controller.GetFindResults("needle", true);
            var transformerCount = editor.TextArea.TextView.LineTransformers.Count;

            controller.UpdateSearchHighlights(results, enabled: true);

            Assert.Equal(tab.Content, editor.Text);
            Assert.Equal(0, editor.SelectionStart);
            Assert.Equal(6, editor.SelectionLength);
            Assert.Contains(editor.TextArea.TextView.LineTransformers, transformer => transformer is FindReplaceHighlightTransformer);

            controller.UpdateSearchHighlights(results, enabled: false);

            Assert.Equal(transformerCount, editor.TextArea.TextView.LineTransformers.Count);
            Assert.Equal(tab.Content, editor.Text);
            Assert.Equal(6, editor.SelectionLength);
        });
    }

    [Fact]
    public void HighlightBrushResolutionUsesCurrentThemeResources()
    {
        RunOnStaThread(() =>
        {
            var app = Assert.IsType<PS7ScriptDesk.Shell.App>(System.Windows.Application.Current);
            var key = "Theme.FindReplace.Highlight.Match";
            var activeKey = "Theme.FindReplace.Highlight.Active";
            var hadOriginal = app.Resources.Contains(key);
            var original = app.Resources[key];
            var hadOriginalActive = app.Resources.Contains(activeKey);
            var originalActive = app.Resources[activeKey];
            try
            {
                app.Resources[key] = new SolidColorBrush(Color.FromRgb(10, 20, 30));
                var first = Assert.IsType<SolidColorBrush>(FindReplaceHighlightTransformer.ResolveBrush(active: false));
                app.Resources[key] = new SolidColorBrush(Color.FromRgb(40, 50, 60));
                var second = Assert.IsType<SolidColorBrush>(FindReplaceHighlightTransformer.ResolveBrush(active: false));
                app.Resources[activeKey] = new SolidColorBrush(Color.FromRgb(70, 80, 90));
                var active = Assert.IsType<SolidColorBrush>(FindReplaceHighlightTransformer.ResolveBrush(active: true));

                Assert.Equal(Color.FromRgb(10, 20, 30), first.Color);
                Assert.Equal(Color.FromRgb(40, 50, 60), second.Color);
                Assert.Equal(Color.FromRgb(70, 80, 90), active.Color);
                Assert.True(first.Opacity > 0);
            }
            finally
            {
                if (hadOriginal) app.Resources[key] = original;
                else app.Resources.Remove(key);
                if (hadOriginalActive) app.Resources[activeKey] = originalActive;
                else app.Resources.Remove(activeKey);
            }
        });
    }

    [Fact]
    public void InvalidRestoredWindowBoundsAreRejectedWithoutMovingTheWindowOffScreen()
    {
        RunOnStaThread(() =>
        {
            var settings = new ApplicationSettings
            {
                FindReplaceWindowWidth = 780,
                FindReplaceWindowHeight = 178,
                FindReplaceWindowLeft = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth + 500,
                FindReplaceWindowTop = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight + 500
            };
            var owner = new Window();
            owner.Show();
            var controller = new EditorFindReplaceController(owner, () => null, _ => { }, settings: settings);
            var window = new FindReplaceWindow(owner, controller, string.Empty, string.Empty, false);
            var originalStartupLocation = window.WindowStartupLocation;

            controller.RestoreWindowBounds(window);

            Assert.Equal(originalStartupLocation, window.WindowStartupLocation);
            Assert.NotEqual(settings.FindReplaceWindowLeft, window.Left);
            Assert.NotEqual(settings.FindReplaceWindowTop, window.Top);
            window.Close();
            owner.Close();
        });
    }

    [Fact]
    public void SelectedTextSearchRetainsItsCapturedRangeUntilDocumentRevisionChanges()
    {
        RunOnStaThread(() =>
        {
            var tab = new EditorTabViewModel("Selection.ps1", "zero one two");
            var editor = new TextEditor { Text = tab.Content, DataContext = tab };
            var controller = new EditorFindReplaceController(new Window(), () => editor, _ => { }, () => Capture([tab]));
            editor.Select(5, 3);

            Assert.True(controller.TryCaptureSelectedTextScope());
            editor.Select(9, 3);
            var result = controller.GetFindResultsAsync("one", true, false, false, CancellationToken.None, FindReplaceScope.SelectedText)
                .GetAwaiter().GetResult();
            Assert.Equal(5, Assert.Single(result.Rows).Offset);

            tab.DiagnosticDocument.AdvanceRevision();
            Assert.Throws<InvalidOperationException>(() =>
            {
                _ = controller.GetFindResultsAsync("one", true, false, false, CancellationToken.None, FindReplaceScope.SelectedText);
            });
        });
    }

    private static IReadOnlyList<FindReplaceDocumentSnapshot> Capture(IEnumerable<EditorTabViewModel> tabs) =>
        tabs.Select(tab => new FindReplaceDocumentSnapshot(
            tab.DiagnosticDocument.DocumentId, tab.DiagnosticDocument.Revision, tab.Title, tab.CaptureContentSnapshot(),
            FilePath: tab.FilePath)).ToArray();

    private static EditorFindReplaceController CreateController(TextEditor editor) =>
        new(new Window(), () => editor, _ => { });

    private static void RunOnStaThread(Action action)
        => WpfTestDispatcher.Run(action);

    private static Task RunOnStaThreadAsync(Func<Task> action)
        => WpfTestDispatcher.Dispatcher.InvokeAsync(action).Task.Unwrap();

    private sealed class BlockingTextSnapshot(ManualResetEventSlim entered, ManualResetEventSlim release, string text) : IEditorTextSnapshot
    {
        public long Revision => 1;
        public int TextLength => text.Length;
        public string MaterializeText()
        {
            entered.Set();
            release.Wait();
            return text;
        }
    }

    private sealed class FailingBlockingTextSnapshot(ManualResetEventSlim entered, ManualResetEventSlim release, Exception failure) : IEditorTextSnapshot
    {
        public long Revision => 1;
        public int TextLength => 3;
        public string MaterializeText()
        {
            entered.Set();
            release.Wait();
            throw failure;
        }
    }
}

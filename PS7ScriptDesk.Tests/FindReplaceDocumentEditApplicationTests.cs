using System.Windows.Threading;
using PS7ScriptDesk.Shell.Editor;
using PS7ScriptDesk.UI.ViewModels;

namespace PS7ScriptDesk.Tests;

[Collection("WpfUi")]
public sealed class FindReplaceDocumentEditApplicationTests
{
    [Fact]
    public void EveryDocumentIsPrevalidatedBeforeAnyMutation()
    {
        WpfTestDispatcher.Run(() =>
        {
            var firstTab = new EditorTabViewModel("First.ps1", "a");
            var secondTab = new EditorTabViewModel("Second.ps1", "b");
            using var first = new EditorDocumentSession(firstTab, Dispatcher.CurrentDispatcher);
            using var second = new EditorDocumentSession(secondTab, Dispatcher.CurrentDispatcher);
            var plans = new[]
            {
                new FindReplaceDocumentEditPlan(first.DocumentId, first.Revision,
                    [new FindReplaceDocumentEdit(0, 1, "a", "changed")]),
                new FindReplaceDocumentEditPlan(second.DocumentId, second.Revision,
                    [new FindReplaceDocumentEdit(0, 1, "wrong", "changed")])
            };

            var result = FindReplaceDocumentEditApplication.Apply(plans,
                id => id == first.DocumentId ? first : id == second.DocumentId ? second : null,
                Dispatcher.CurrentDispatcher);

            Assert.False(result.Success);
            Assert.Equal("a", first.Document.Text);
            Assert.Equal("b", second.Document.Text);
        });
    }

    [Fact]
    public void OverlappingAndStalePlansAreRejectedWithoutMutation()
    {
        WpfTestDispatcher.Run(() =>
        {
            var tab = new EditorTabViewModel("Overlap.ps1", "abcd");
            using var session = new EditorDocumentSession(tab, Dispatcher.CurrentDispatcher);
            var overlapping = new FindReplaceDocumentEditPlan(session.DocumentId, session.Revision,
            [
                new FindReplaceDocumentEdit(0, 2, "ab", "X"),
                new FindReplaceDocumentEdit(1, 2, "bc", "Y")
            ]);
            var invalid = FindReplaceDocumentEditApplication.Apply([overlapping], _ => session, Dispatcher.CurrentDispatcher);
            Assert.False(invalid.Success);
            Assert.Equal("abcd", session.Document.Text);

            tab.DiagnosticDocument.AdvanceRevision();
            var stale = new FindReplaceDocumentEditPlan(session.DocumentId, session.Revision - 1,
                [new FindReplaceDocumentEdit(0, 1, "a", "z")]);
            var staleResult = FindReplaceDocumentEditApplication.Apply([stale], _ => session, Dispatcher.CurrentDispatcher);
            Assert.False(staleResult.Success);
            Assert.Equal("abcd", session.Document.Text);
        });
    }

    [Fact]
    public void EditsApplyInReverseOffsetOrderAsOneUndoUnit()
    {
        WpfTestDispatcher.Run(() =>
        {
            var tab = new EditorTabViewModel("Undo.ps1", "a a");
            using var session = new EditorDocumentSession(tab, Dispatcher.CurrentDispatcher);
            var plan = new FindReplaceDocumentEditPlan(session.DocumentId, session.Revision,
            [
                new FindReplaceDocumentEdit(0, 1, "a", "long"),
                new FindReplaceDocumentEdit(2, 1, "a", "long")
            ]);

            var result = FindReplaceDocumentEditApplication.Apply([plan], _ => session, Dispatcher.CurrentDispatcher);

            Assert.True(result.Success);
            Assert.Equal(2, result.AppliedCount);
            Assert.Equal("long long", session.Document.Text);
            Assert.True(session.Document.UndoStack.CanUndo);
            session.Document.UndoStack.Undo();
            Assert.Equal("a a", session.Document.Text);
            Assert.True(session.Document.UndoStack.CanRedo);
            session.Document.UndoStack.Redo();
            Assert.Equal("long long", session.Document.Text);
        });
    }

    [Fact]
    public void OutOfRangeAndClosedDocumentPlansAreRejectedWithoutMutation()
    {
        WpfTestDispatcher.Run(() =>
        {
            var tab = new EditorTabViewModel("Closed.ps1", "abcd");
            var session = new EditorDocumentSession(tab, Dispatcher.CurrentDispatcher);
            var invalid = new FindReplaceDocumentEditPlan(session.DocumentId, session.Revision,
                [new FindReplaceDocumentEdit(3, 2, "de", "x")]);
            var invalidResult = FindReplaceDocumentEditApplication.Apply([invalid], _ => session, Dispatcher.CurrentDispatcher);
            Assert.False(invalidResult.Success);
            Assert.Equal("abcd", session.Document.Text);

            session.Dispose();
            var closedResult = FindReplaceDocumentEditApplication.Apply([invalid], _ => session, Dispatcher.CurrentDispatcher);
            Assert.False(closedResult.Success);
        });
    }
}

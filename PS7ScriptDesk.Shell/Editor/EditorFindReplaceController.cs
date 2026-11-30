using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using PS7ScriptDesk.Shell;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.UI.ViewModels;

namespace PS7ScriptDesk.Shell.Editor
{
    internal sealed class EditorFindReplaceController
    {
        private readonly Window _owner;
        private readonly Func<TextEditor?> _resolveActiveEditor;
        private readonly Action<string> _publishStatus;
        private readonly Func<IReadOnlyList<FindReplaceDocumentSnapshot>>? _captureOpenDocuments;
        private readonly Action<Guid>? _activateDocument;
        private readonly ApplicationSettings? _settings;
        private readonly Action? _persistSettings;
        private readonly Func<IReadOnlyList<FindReplaceDocumentEditPlan>, FindReplaceApplicationResult>? _applyDocumentEdits;
        private readonly FindReplaceHistory _history;
        private TextEditor? _highlightEditor;
        private FindReplaceHighlightTransformer? _highlightTransformer;
        private FindReplaceDocumentSnapshot? _selectedTextScope;
        private FindReplaceWindow? _findReplaceWindow;
        private Guid? _currentReplacementOperationId;
        private bool _windowBoundsRestored;
        private string _lastFindText = string.Empty;
        private string _lastReplaceText = string.Empty;
        private string? _seededFromSelection;
        private bool _lastFindMatchCase;
        private bool _lastFindWholeWord;
        private bool _lastFindUseRegex;
        private bool _lastWrapAround = true;
        internal bool LastResultsTruncated { get; private set; }
        internal int LastResultTotalMatches { get; private set; }

        internal EditorFindReplaceController(
            Window owner,
            Func<TextEditor?> resolveActiveEditor,
            Action<string> publishStatus,
            Func<IReadOnlyList<FindReplaceDocumentSnapshot>>? captureOpenDocuments = null,
            Action<Guid>? activateDocument = null,
            ApplicationSettings? settings = null,
            Action? persistSettings = null,
            Func<IReadOnlyList<FindReplaceDocumentEditPlan>, FindReplaceApplicationResult>? applyDocumentEdits = null)
        {
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            _resolveActiveEditor = resolveActiveEditor ?? throw new ArgumentNullException(nameof(resolveActiveEditor));
            _publishStatus = publishStatus ?? throw new ArgumentNullException(nameof(publishStatus));
            _captureOpenDocuments = captureOpenDocuments;
            _activateDocument = activateDocument;
            _settings = settings;
            _persistSettings = persistSettings;
            _applyDocumentEdits = applyDocumentEdits;
            _history = new FindReplaceHistory(
                settings?.RememberFindReplaceHistory == true ? settings.FindReplaceFindHistory : null,
                settings?.RememberFindReplaceHistory == true ? settings.FindReplaceReplacementHistory : null);
            _lastFindText = _history.Find.FirstOrDefault() ?? string.Empty;
            _lastReplaceText = _history.Replacement.FirstOrDefault() ?? string.Empty;
            _lastFindMatchCase = settings?.FindReplaceMatchCase ?? false;
            _lastFindWholeWord = settings?.FindReplaceWholeWord ?? false;
            _lastFindUseRegex = settings?.FindReplaceUseRegex ?? false;
            _lastWrapAround = settings?.FindReplaceWrapAround ?? true;
        }

        internal IReadOnlyList<string> FindHistory => _history.Find;
        internal IReadOnlyList<string> ReplacementHistory => _history.Replacement;
        internal bool RememberHistory => _settings?.RememberFindReplaceHistory == true;
        internal bool HighlightAll => _settings?.FindReplaceHighlightAll ?? false;
        internal bool IsPinned => _settings?.FindReplacePinned ?? false;
        internal bool CanApplyToSearchScope => _applyDocumentEdits is not null;

        internal int GetActiveResultOrdinal(IReadOnlyList<FindResultRow> rows)
        {
            if (_resolveActiveEditor() is not TextEditor editor || editor.SelectionLength <= 0 ||
                editor.DataContext is not EditorTabViewModel tab) return 0;
            for (var index = 0; index < rows.Count; index++)
            {
                var row = rows[index];
                if (row.DocumentId == tab.DiagnosticDocument.DocumentId && row.Offset == editor.SelectionStart)
                    return index + 1;
            }
            return 0;
        }

        internal bool NavigateScopedResult(
            IReadOnlyList<FindResultRow> rows,
            string findText,
            string replaceText,
            bool matchCase,
            bool wholeWord,
            bool useRegex,
            bool backwards,
            bool wrapAround)
        {
            RecordSearchState(findText, replaceText, matchCase, wholeWord, useRegex, wrapAround);
            if (rows.Count == 0)
            {
                _findReplaceWindow?.ShowStatus("No matches are available in this scope.");
                return false;
            }
            if (_resolveActiveEditor() is not TextEditor editor || editor.DataContext is not EditorTabViewModel tab)
                return false;

            var currentIndex = -1;
            for (var index = 0; index < rows.Count; index++)
            {
                if (rows[index].DocumentId == tab.DiagnosticDocument.DocumentId && rows[index].Offset == editor.SelectionStart)
                {
                    currentIndex = index;
                    break;
                }
            }

            var targetIndex = currentIndex < 0 ? (backwards ? rows.Count - 1 : 0) : currentIndex + (backwards ? -1 : 1);
            if (targetIndex < 0 || targetIndex >= rows.Count)
            {
                if (!wrapAround)
                {
                    ShowNavigationStatus(backwards ? "There are no earlier results in this scope." : "There are no later results in this scope.");
                    return false;
                }
                targetIndex = backwards ? rows.Count - 1 : 0;
            }

            NavigateToFindResult(rows[targetIndex]);
            return true;
        }

        internal void SetHighlightAll(bool enabled)
        {
            if (_settings is null) return;
            _settings.FindReplaceHighlightAll = enabled;
            _persistSettings?.Invoke();
        }

        internal void SetPinned(bool pinned)
        {
            if (_settings is null) return;
            _settings.FindReplacePinned = pinned;
            _persistSettings?.Invoke();
        }

        internal void UpdateSearchHighlights(IEnumerable<FindResultRow> results, bool enabled)
        {
            var editor = _resolveActiveEditor();
            if (editor is null)
            {
                ClearSearchHighlights();
                return;
            }

            if (_highlightEditor is not null && !ReferenceEquals(_highlightEditor, editor))
            {
                RemoveHighlightTransformer();
            }

            if (!enabled)
            {
                ClearSearchHighlights();
                return;
            }

            var activeTab = editor.DataContext as EditorTabViewModel;
            var documentId = activeTab?.DiagnosticDocument.DocumentId;
            var matches = results
                .Where(result => result.Length > 0 &&
                    (result.DocumentId is null || result.DocumentId == documentId) &&
                    (result.DocumentRevision < 0 || activeTab is null || result.DocumentRevision == activeTab.DiagnosticDocument.Revision))
                .Select(result => new FindReplaceHighlightRange(result.Offset, result.Length))
                .Take(FindReplaceSearchEngine.MaximumPublishedResults)
                .ToArray();
            if (matches.Length == 0)
            {
                ClearSearchHighlights();
                return;
            }

            _highlightEditor = editor;
            _highlightTransformer ??= new FindReplaceHighlightTransformer();
            var activeOffset = matches.FirstOrDefault(match => editor.SelectionLength > 0 && match.Offset == editor.SelectionStart)?.Offset
                ?? matches[0].Offset;
            _highlightTransformer.Update(matches, activeOffset);
            if (!editor.TextArea.TextView.LineTransformers.Contains(_highlightTransformer))
            {
                editor.TextArea.TextView.LineTransformers.Add(_highlightTransformer);
                editor.Document.Changed += HighlightedDocument_Changed;
            }
            editor.TextArea.TextView.Redraw();
        }

        internal void ClearSearchHighlights()
        {
            RemoveHighlightTransformer();
        }

        private void RemoveHighlightTransformer()
        {
            if (_highlightEditor is not null && _highlightTransformer is not null)
            {
                _highlightEditor.Document.Changed -= HighlightedDocument_Changed;
                _highlightEditor.TextArea.TextView.LineTransformers.Remove(_highlightTransformer);
                _highlightEditor.TextArea.TextView.Redraw();
            }
            _highlightEditor = null;
            _highlightTransformer = null;
        }

        private void HighlightedDocument_Changed(object? sender, DocumentChangeEventArgs e)
        {
            ClearSearchHighlights();
        }

        internal void ClearHistory()
        {
            _history.Clear();
            if (_settings is not null)
            {
                _settings.FindReplaceFindHistory = new List<string>();
                _settings.FindReplaceReplacementHistory = new List<string>();
                _persistSettings?.Invoke();
            }
        }

        internal void SetRememberHistory(bool remember)
        {
            if (_settings is null) return;
            _settings.RememberFindReplaceHistory = remember;
            if (!remember)
            {
                _settings.FindReplaceFindHistory = new List<string>();
                _settings.FindReplaceReplacementHistory = new List<string>();
            }
            else
            {
                CopyHistoryToSettings();
            }
            _persistSettings?.Invoke();
        }

        internal void RecordSearchState(string findText, string replaceText, bool matchCase, bool wholeWord, bool useRegex, bool wrapAround)
        {
            _currentReplacementOperationId = null;
            var isUneditedSelectionSeed = _seededFromSelection is not null &&
                string.Equals(findText, _seededFromSelection, StringComparison.Ordinal);
            if (_seededFromSelection is not null && !isUneditedSelectionSeed) _seededFromSelection = null;
            _history.Remember(findText, replaceText, rememberFind: !isUneditedSelectionSeed);
            _lastFindText = findText ?? string.Empty;
            _lastReplaceText = replaceText ?? string.Empty;
            _lastFindMatchCase = matchCase;
            _lastFindWholeWord = wholeWord;
            _lastFindUseRegex = useRegex;
            _lastWrapAround = wrapAround;
            if (_settings is null) return;
            _settings.FindReplaceMatchCase = matchCase;
            _settings.FindReplaceWholeWord = wholeWord;
            _settings.FindReplaceUseRegex = useRegex;
            _settings.FindReplaceWrapAround = wrapAround;
            if (_settings.RememberFindReplaceHistory) CopyHistoryToSettings();
            _persistSettings?.Invoke();
        }

        private void CopyHistoryToSettings()
        {
            if (_settings is null || !_settings.RememberFindReplaceHistory) return;
            _settings.FindReplaceFindHistory = _history.Find.ToList();
            _settings.FindReplaceReplacementHistory = _history.Replacement.ToList();
        }

        internal bool TryCaptureSelectedTextScope()
        {
            if (_resolveActiveEditor() is not TextEditor editor || editor.SelectionLength <= 0 ||
                editor.DataContext is not EditorTabViewModel tab)
            {
                return false;
            }

            var snapshot = CaptureOpenDocument(tab) with
            {
                RangeStart = editor.SelectionStart,
                RangeLength = editor.SelectionLength
            };
            _selectedTextScope = snapshot;
            return true;
        }

        internal void ClearSelectedTextScope() => _selectedTextScope = null;

        internal void RepeatFind(bool backwards)
        {
            if (backwards)
                ExecuteFindPrev(_lastFindText, _lastFindMatchCase, _lastFindWholeWord, _lastFindUseRegex, _lastWrapAround);
            else
                ExecuteFindNext(_lastFindText, _lastFindMatchCase, _lastFindWholeWord, _lastFindUseRegex, _lastWrapAround);
        }
        internal void ExecuteFindNext(string findText, bool matchCase, bool wholeWord = false, bool useRegex = false, bool wrapAround = true)
        {
            RecordSearchState(findText, _lastReplaceText, matchCase, wholeWord, useRegex, wrapAround);
            _lastFindText = findText ?? string.Empty;
            _lastFindMatchCase = matchCase;
            _lastFindWholeWord = wholeWord;
            _lastFindUseRegex = useRegex;
            _lastWrapAround = wrapAround;

            if (_resolveActiveEditor() is not TextEditor editorTextEditor)
                return;

            if (string.IsNullOrWhiteSpace(findText))
            {
                _findReplaceWindow?.ShowStatus("Enter text to find");
                return;
            }

            try
            {
                if (!TryFindNext(editorTextEditor, findText, matchCase, wholeWord, useRegex, forward: true, wrapAround: wrapAround))
                    _findReplaceWindow?.ShowStatus("The search text was not found");
                else
                    _findReplaceWindow?.ShowStatus(null);
            }
            catch (ArgumentException ex)
            {
                _findReplaceWindow?.ShowStatus($"Invalid regex: {ex.Message}");
            }
            catch (Exception ex) when (ex is RegexMatchTimeoutException or InvalidOperationException)
            {
                _findReplaceWindow?.ShowStatus(SearchFailureMessage(ex));
            }
        }

        internal void ExecuteFindPrev(string findText, bool matchCase, bool wholeWord = false, bool useRegex = false, bool wrapAround = true)
        {
            RecordSearchState(findText, _lastReplaceText, matchCase, wholeWord, useRegex, wrapAround);
            _lastFindText = findText ?? string.Empty;
            _lastFindMatchCase = matchCase;
            _lastFindWholeWord = wholeWord;
            _lastFindUseRegex = useRegex;
            _lastWrapAround = wrapAround;

            if (_resolveActiveEditor() is not TextEditor editorTextEditor)
                return;

            if (string.IsNullOrWhiteSpace(findText))
            {
                _findReplaceWindow?.ShowStatus("Enter text to find");
                return;
            }

            try
            {
                if (!TryFindNext(editorTextEditor, findText, matchCase, wholeWord, useRegex, forward: false, wrapAround: wrapAround))
                    _findReplaceWindow?.ShowStatus("The search text was not found");
                else
                    _findReplaceWindow?.ShowStatus(null);
            }
            catch (ArgumentException ex)
            {
                _findReplaceWindow?.ShowStatus($"Invalid regex: {ex.Message}");
            }
            catch (Exception ex) when (ex is RegexMatchTimeoutException or InvalidOperationException)
            {
                _findReplaceWindow?.ShowStatus(SearchFailureMessage(ex));
            }
        }

        internal void ExecuteReplace(string findText, string replaceText, bool matchCase, bool wholeWord = false, bool useRegex = false, bool wrapAround = true)
        {
            RecordSearchState(findText, replaceText, matchCase, wholeWord, useRegex, wrapAround);
            _lastFindText = findText ?? string.Empty;
            _lastReplaceText = replaceText ?? string.Empty;
            _lastFindMatchCase = matchCase;
            _lastFindWholeWord = wholeWord;
            _lastFindUseRegex = useRegex;
            _lastWrapAround = wrapAround;

            if (_resolveActiveEditor() is not TextEditor editorTextEditor)
                return;

            if (string.IsNullOrWhiteSpace(findText))
            {
                _findReplaceWindow?.ShowStatus("Enter text to replace");
                return;
            }

            var sanitizedReplaceText = replaceText ?? string.Empty;
            string? statusMsg = null;
            try
            {
                if (!TryReplaceCurrent(editorTextEditor, findText, sanitizedReplaceText, matchCase, wholeWord, useRegex))
                    TryFindNext(editorTextEditor, findText, matchCase, wholeWord, useRegex, forward: true, wrapAround: _lastWrapAround);
            }
            catch (ArgumentException ex)
            {
                statusMsg = $"Invalid regex: {ex.Message}";
            }
            catch (Exception ex) when (ex is RegexMatchTimeoutException or InvalidOperationException)
            {
                statusMsg = SearchFailureMessage(ex);
            }
            _findReplaceWindow?.ShowStatus(statusMsg);
        }

        internal void OpenFindReplaceWindow(bool showReplace)
        {
            var selectedFindText = GetActiveEditorSelectedSearchText();
            if (!string.IsNullOrEmpty(selectedFindText))
            {
                _lastFindText = selectedFindText;
                _seededFromSelection = selectedFindText;
            }

            _findReplaceWindow ??= new FindReplaceWindow(_owner, this, _lastFindText, _lastReplaceText, _lastFindMatchCase);
            _findReplaceWindow.FindText = _lastFindText;
            _findReplaceWindow.ReplaceText = _lastReplaceText;
            _findReplaceWindow.MatchCase = _lastFindMatchCase;
            _findReplaceWindow.WholeWord = _lastFindWholeWord;
            _findReplaceWindow.UseRegex = _lastFindUseRegex;
            _findReplaceWindow.WrapAround = _lastWrapAround;
            RestoreWindowBounds(_findReplaceWindow);
            _findReplaceWindow.ShowStatus(null);
            _findReplaceWindow.RefreshResultList();
            _findReplaceWindow.Show();
            _findReplaceWindow.Activate();
            _findReplaceWindow.SetMode(showReplace);
        }

        internal void RefreshForActiveDocument()
        {
            _findReplaceWindow?.RefreshResultList();
        }

        internal void PersistWindowBounds(FindReplaceWindow window)
        {
            if (_settings is null || window.WindowState != WindowState.Normal ||
                !double.IsFinite(window.Left) || !double.IsFinite(window.Top) ||
                !double.IsFinite(window.Width) || !double.IsFinite(window.Height)) return;
            _settings.FindReplaceWindowLeft = window.Left;
            _settings.FindReplaceWindowTop = window.Top;
            _settings.FindReplaceWindowWidth = window.Width;
            _settings.FindReplaceWindowHeight = window.Height;
            _persistSettings?.Invoke();
        }

        internal void RestoreWindowBounds(FindReplaceWindow window)
        {
            if (_windowBoundsRestored) return;
            _windowBoundsRestored = true;
            if (_settings is null || _settings.FindReplaceWindowWidth is not double width ||
                _settings.FindReplaceWindowHeight is not double height ||
                _settings.FindReplaceWindowLeft is not double left || _settings.FindReplaceWindowTop is not double top ||
                !double.IsFinite(width) || !double.IsFinite(height) || !double.IsFinite(left) || !double.IsFinite(top) ||
                width < window.MinWidth || height < window.MinHeight || width > SystemParameters.VirtualScreenWidth ||
                height > SystemParameters.VirtualScreenHeight) return;

            var screenLeft = SystemParameters.VirtualScreenLeft;
            var screenTop = SystemParameters.VirtualScreenTop;
            var screenRight = screenLeft + SystemParameters.VirtualScreenWidth;
            var screenBottom = screenTop + SystemParameters.VirtualScreenHeight;
            var visibleWidth = Math.Min(width, screenRight - Math.Max(left, screenLeft));
            var visibleHeight = Math.Min(height, screenBottom - Math.Max(top, screenTop));
            if (visibleWidth < 120 || visibleHeight < 70) return;

            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Width = width;
            window.Height = height;
            window.Left = Math.Clamp(left, screenLeft, Math.Max(screenLeft, screenRight - width));
            window.Top = Math.Clamp(top, screenTop, Math.Max(screenTop, screenBottom - height));
        }

        private string GetActiveEditorSelectedSearchText()
        {
            if (_resolveActiveEditor() is not TextEditor editorTextEditor ||
                editorTextEditor.Document is null ||
                editorTextEditor.SelectionLength <= 0)
            {
                return string.Empty;
            }

            var selectedText = editorTextEditor.SelectedText ?? string.Empty;
            if (string.IsNullOrWhiteSpace(selectedText))
            {
                return string.Empty;
            }

            // The Find/Replace input is intentionally a single-line field. Do not
            // push a multi-line selection into it because that makes the dialog hard
            // to read and can look broken to non-advanced users.
            if (selectedText.Contains('\r') || selectedText.Contains('\n'))
            {
                return string.Empty;
            }

            return selectedText;
        }

        internal void ExecuteReplaceAll(string findText, string replaceText, bool matchCase,
            bool wholeWord = false, bool useRegex = false, bool wrapAround = true, CancellationToken cancellationToken = default)
        {
            _ = ExecuteReplaceAllAsync(findText, replaceText, matchCase, wholeWord, useRegex, wrapAround, cancellationToken);
        }

        internal async Task<int?> ExecuteReplaceAllAsync(string findText, string replaceText, bool matchCase,
            bool wholeWord = false, bool useRegex = false, bool wrapAround = true, CancellationToken cancellationToken = default)
        {
            RecordSearchState(findText, replaceText, matchCase, wholeWord, useRegex, wrapAround);
            if (string.IsNullOrWhiteSpace(findText))
            {
                _findReplaceWindow?.ShowStatus("Enter text to replace");
                return 0;
            }

            FindReplaceOperation operation;
            try
            {
                operation = CaptureReplacementOperation(findText, replaceText, matchCase, wholeWord, useRegex,
                    FindReplaceScope.CurrentScript, 0);
            }
            catch (InvalidOperationException ex)
            {
                _findReplaceWindow?.ShowStatus(ex.Message);
                return null;
            }

            try
            {
                var preview = await GetReplacementPreviewAsync(operation, cancellationToken).ConfigureAwait(false);
                return _owner.Dispatcher.Invoke(() =>
                {
                    if (!IsCurrentReplacementPreview(preview))
                    {
                        InvalidateReplacementOperation(operation.OperationId);
                        return (int?)null;
                    }
                    try
                    {
                        var applied = ApplyAllPreview(preview);
                        if (applied is null) InvalidateReplacementOperation(operation.OperationId);
                        return applied;
                    }
                    catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException or InvalidOperationException or TimeoutException)
                    {
                        var message = SearchFailureMessage(ex);
                        _publishStatus(message);
                        _findReplaceWindow?.ShowStatus(message);
                        InvalidateReplacementOperation(operation.OperationId);
                        return null;
                    }
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _owner.Dispatcher.Invoke(() => InvalidateReplacementOperation(operation.OperationId));
                return null;
            }
            catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException or InvalidOperationException or TimeoutException)
            {
                var message = SearchFailureMessage(ex);
                _owner.Dispatcher.Invoke(() =>
                {
                    if (_currentReplacementOperationId != operation.OperationId) return;
                    _publishStatus(message);
                    _findReplaceWindow?.ShowStatus(message);
                    InvalidateReplacementOperation(operation.OperationId);
                });
                return null;
            }
        }

        internal IReadOnlyList<FindResultRow> GetFindResults(string findText, bool matchCase, bool wholeWord = false, bool useRegex = false)
        {
            if (_resolveActiveEditor() is not TextEditor editorTextEditor ||
                editorTextEditor.Document is null ||
                string.IsNullOrWhiteSpace(findText))
            {
                LastResultsTruncated = false;
                LastResultTotalMatches = 0;
                return Array.Empty<FindResultRow>();
            }

            var text = editorTextEditor.Text ?? string.Empty;
            var tab = editorTextEditor.DataContext as EditorTabViewModel;
            var document = new FindReplaceDocumentSnapshot(tab?.DiagnosticDocument.DocumentId,
                tab?.DiagnosticDocument.Revision ?? -1, tab?.Title ?? string.Empty, new MaterializedTextSnapshot(text),
                FilePath: tab?.FilePath);
            var operation = CreateOperation(Guid.NewGuid(), 0, findText, _lastReplaceText, matchCase, wholeWord, useRegex,
                FindReplaceScope.CurrentScript, [document]);
            var results = RunWithinOperationBudget(CancellationToken.None,
                token => FindReplaceSearchEngine.Search(text, operation, document, token));
            LastResultsTruncated = results.IsTruncated;
            LastResultTotalMatches = results.TotalMatches;
            return results.Rows;
        }

        internal Task<FindReplaceSearchResults> GetFindResultsAsync(
            string findText,
            bool matchCase,
            bool wholeWord,
            bool useRegex,
            CancellationToken cancellationToken,
            FindReplaceScope scope = FindReplaceScope.CurrentScript,
            int queryGeneration = 0,
            string? replaceText = null)
        {
            var documents = CaptureSearchDocuments(scope);
            var operation = CreateOperation(Guid.NewGuid(), queryGeneration, findText, replaceText ?? _lastReplaceText,
                matchCase, wholeWord, useRegex, scope, documents);
            return Task.Run(() => RunWithinOperationBudget(cancellationToken, token =>
                SearchDocuments(operation, token)));
        }

        internal bool IsCurrentSearchSnapshot(FindReplaceSearchResults results)
        {
            var versions = results.SourceVersions ?? Array.Empty<FindReplaceDocumentVersion>();
            if (_captureOpenDocuments is null)
            {
                if (_resolveActiveEditor()?.DataContext is not EditorTabViewModel activeTab)
                {
                    return versions.Count == 0;
                }

                if (results.Scope == FindReplaceScope.CurrentScript &&
                    versions.Any(version => version.DocumentId != activeTab.DiagnosticDocument.DocumentId)) return false;
                return versions.All(version => version.DocumentId != activeTab.DiagnosticDocument.DocumentId ||
                                               version.Revision == activeTab.DiagnosticDocument.Revision);
            }

            var current = _captureOpenDocuments();
            if (results.Scope == FindReplaceScope.AllOpenScripts &&
                current.Count != versions.Count) return false;
            foreach (var version in versions)
            {
                var document = current.FirstOrDefault(snapshot => snapshot.DocumentId == version.DocumentId);
                if (document is null || document.Revision != version.Revision) return false;
            }

            if (results.Scope == FindReplaceScope.CurrentScript &&
                _resolveActiveEditor()?.DataContext is EditorTabViewModel active &&
                versions.Any(version => version.DocumentId != active.DiagnosticDocument.DocumentId)) return false;
            return true;
        }

        private IReadOnlyList<FindReplaceDocumentSnapshot> CaptureSearchDocuments(FindReplaceScope scope)
        {
            if (scope == FindReplaceScope.SelectedText)
            {
                if (_selectedTextScope is null)
                    throw new InvalidOperationException("Select text in the active script before using the Selected text scope.");

                var selected = _selectedTextScope;
                if (_captureOpenDocuments is not null && selected.DocumentId is Guid selectedId &&
                    !_captureOpenDocuments().Any(document => document.DocumentId == selectedId && document.Revision == selected.Revision))
                {
                    _selectedTextScope = null;
                    throw new InvalidOperationException("The captured selection is no longer valid. Choose Selected text again or use Current script.");
                }

                return [selected];
            }

            if (scope == FindReplaceScope.AllOpenScripts && _captureOpenDocuments is not null)
            {
                var openDocuments = _captureOpenDocuments();
                if (openDocuments.Count == 0)
                    throw new InvalidOperationException("There are no open PowerShell scripts to search.");
                return openDocuments;
            }

            IReadOnlyList<FindReplaceDocumentSnapshot> current = _resolveActiveEditor()?.DataContext is EditorTabViewModel tab
                ? [CaptureOpenDocument(tab)]
                : Array.Empty<FindReplaceDocumentSnapshot>();
            if (current.Count == 0)
                throw new InvalidOperationException("No active PowerShell script is available to search.");
            return current;
        }

        private FindReplaceDocumentSnapshot CaptureOpenDocument(EditorTabViewModel tab)
        {
            var document = _captureOpenDocuments?.Invoke()
                .FirstOrDefault(snapshot => snapshot.DocumentId == tab.DiagnosticDocument.DocumentId);
            return document ?? new FindReplaceDocumentSnapshot(
                tab.DiagnosticDocument.DocumentId,
                tab.DiagnosticDocument.Revision,
                tab.Title,
                tab.CaptureContentSnapshot(),
                FilePath: tab.FilePath);
        }

        private static FindReplaceSearchResults SearchDocuments(FindReplaceOperation operation, CancellationToken cancellationToken)
        {
            var rows = new List<FindResultRow>();
            var documents = operation.Documents;
            var versions = operation.DocumentVersions;
            var truncated = false;
            var totalMatches = 0;
            for (var index = 0; index < documents.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = FindReplaceSearchEngine.MaximumPublishedResults - rows.Count;
                var document = documents[index];
                var result = FindReplaceSearchEngine.Search(
                    document.TextSnapshot.MaterializeText(), operation, document, cancellationToken, remaining);
                rows.AddRange(result.Rows);
                totalMatches += result.TotalMatches;
                truncated |= result.IsTruncated;
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new FindReplaceSearchResults(rows, truncated || totalMatches > rows.Count,
                SourceVersions: versions, Scope: operation.Scope, TotalMatches: totalMatches, QueryGeneration: operation.Generation,
                Operation: operation);
        }

        private static FindReplaceDocumentSnapshot CaptureTextEditor(TextEditor editor)
        {
            if (editor.DataContext is EditorTabViewModel tab)
            {
                return new FindReplaceDocumentSnapshot(tab.DiagnosticDocument.DocumentId, tab.DiagnosticDocument.Revision,
                    tab.Title, tab.CaptureContentSnapshot(), FilePath: tab.FilePath);
            }

            var text = editor.Text ?? string.Empty;
            return new FindReplaceDocumentSnapshot(null, -1, string.Empty, new MaterializedTextSnapshot(text));
        }

        private sealed record MaterializedTextSnapshot(string Text) : IEditorTextSnapshot
        {
            public long Revision => -1;
            public int TextLength => Text.Length;
            public string MaterializeText() => Text;
        }

        internal Task<FindReplaceReplacementPreview> GetReplacementPreviewAsync(
            string findText,
            string replaceText,
            bool matchCase,
            bool wholeWord,
            bool useRegex,
            CancellationToken cancellationToken,
            FindReplaceScope scope = FindReplaceScope.CurrentScript)
        {
            var operation = CaptureReplacementOperation(findText, replaceText, matchCase, wholeWord, useRegex, scope, 0);
            return GetReplacementPreviewAsync(operation, cancellationToken);
        }

        internal FindReplaceOperation CaptureReplacementOperation(
            string findText, string replaceText, bool matchCase, bool wholeWord, bool useRegex, FindReplaceScope scope, int generation)
        {
            var operationId = Guid.NewGuid();
            var operation = CreateOperation(operationId, generation, findText, replaceText, matchCase, wholeWord, useRegex, scope,
                CaptureSearchDocuments(scope));
            _currentReplacementOperationId = operationId;
            return operation;
        }

        internal void InvalidateReplacementOperation() => _currentReplacementOperationId = null;

        internal void InvalidateReplacementOperation(Guid operationId)
        {
            if (_currentReplacementOperationId == operationId)
                _currentReplacementOperationId = null;
        }

        private static FindReplaceOperation CreateOperation(Guid id, int generation, string findText, string replaceText,
            bool matchCase, bool wholeWord, bool useRegex, FindReplaceScope scope, IReadOnlyList<FindReplaceDocumentSnapshot> documents)
            => new(id, generation, findText ?? string.Empty, replaceText ?? string.Empty, matchCase, wholeWord, useRegex,
                scope, Array.AsReadOnly(documents.ToArray()));

        internal Task<FindReplaceReplacementPreview> GetReplacementPreviewAsync(FindReplaceOperation operation, CancellationToken cancellationToken)
            => Task.Run(() => RunWithinOperationBudget(cancellationToken, token => BuildReplacementPreview(operation, token)));

        internal static T RunWithinOperationBudget<T>(CancellationToken callerToken, Func<CancellationToken, T> action,
            TimeSpan? operationBudget = null, Action<CancellationTokenSource>? armBudget = null)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
            if (armBudget is null) budget.CancelAfter(operationBudget ?? FindReplaceSearchEngine.OperationBudget);
            else armBudget(budget);
            try
            {
                budget.Token.ThrowIfCancellationRequested();
                var result = action(budget.Token);
                budget.Token.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
            {
                throw new TimeoutException($"The Find/Replace operation exceeded its {FindReplaceSearchEngine.OperationBudget.TotalSeconds:0}-second workload budget. Narrow the search or simplify the expression.");
            }
        }

        private static FindReplaceReplacementPreview BuildReplacementPreview(FindReplaceOperation operation, CancellationToken cancellationToken)
        {
            var rows = new List<FindReplaceReplacementPreviewRow>();
            var versions = new List<FindReplaceDocumentVersion>();
            var affectedNames = new List<string>();
            var editPlans = new List<FindReplaceDocumentEditPlan>();
            var documents = operation.Documents;
            var total = 0;
            long planCharacters = 0;
            foreach (var document in documents)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (document.DocumentId is Guid documentId)
                    versions.Add(new FindReplaceDocumentVersion(documentId, document.Revision));
                var preview = FindReplaceReplacementPreviewEngine.Build(
                    document.TextSnapshot.MaterializeText(), operation, document, cancellationToken,
                    new FindReplacePreviewLimits(
                        FindReplaceSearchEngine.MaximumPublishedResults - rows.Count,
                        FindReplaceSearchEngine.MaximumApplicableReplacements - total,
                        FindReplaceSearchEngine.MaximumReplacementPlanCharacters - planCharacters));
                total += preview.TotalMatches;
                planCharacters += preview.EditPlans?.SelectMany(plan => plan.Edits)
                    .Sum(edit => (long)edit.MatchedText.Length + edit.ReplacementText.Length) ?? 0;
                if (total > FindReplaceSearchEngine.MaximumApplicableReplacements ||
                    planCharacters > FindReplaceSearchEngine.MaximumReplacementPlanCharacters)
                    throw new InvalidOperationException("The complete replacement plan exceeds supported workload limits. Narrow the search before previewing or applying it.");
                if (preview.TotalMatches > 0) affectedNames.Add(document.Name);
                rows.AddRange(preview.Rows);
                editPlans.AddRange(preview.EditPlans ?? Array.Empty<FindReplaceDocumentEditPlan>());
            }

            cancellationToken.ThrowIfCancellationRequested();
            var title = documents.Count == 1 ? documents[0].Name : $"{documents.Count} scripts";
            return new FindReplaceReplacementPreview(Array.AsReadOnly(rows.ToArray()), documents.Count == 1 ? documents[0].DocumentId : null,
                documents.Count == 1 ? documents[0].Revision : -1, title, total, total > rows.Count, Array.AsReadOnly(versions.ToArray()),
                operation.Scope, Array.AsReadOnly(affectedNames.ToArray()), operation, Array.AsReadOnly(editPlans.ToArray()));
        }

        private static IReadOnlyList<FindReplaceDocumentEditPlan> BuildEditPlans(IEnumerable<FindReplaceReplacementPreviewRow> rows)
            => rows.Where(row => row.DocumentId is not null)
                .GroupBy(row => row.DocumentId!.Value)
                .Select(group => new FindReplaceDocumentEditPlan(
                    group.Key,
                    group.First().DocumentRevision,
                    group.Select(row => new FindReplaceDocumentEdit(row.Offset, row.Length, row.MatchedText, row.ReplacementText)).ToArray()))
                .ToArray();

        internal bool IsCurrentReplacementPreview(FindReplaceReplacementPreview preview)
        {
            if (!HasCurrentReplacementOwnership(preview) || !HasCurrentSelectedRange(preview.Operation!)) return false;
            return AreDocumentVersionsCurrent(preview);
        }

        private bool HasCurrentReplacementOwnership(FindReplaceReplacementPreview preview)
            => preview.Operation is { } operation && operation.OperationId == _currentReplacementOperationId &&
               operation.Scope == preview.Scope && operation.Documents.Count == (preview.SourceVersions?.Count ?? 0);

        private bool HasCurrentSelectedRange(FindReplaceOperation operation)
        {
            if (operation.Scope != FindReplaceScope.SelectedText) return true;
            if (_selectedTextScope is null || operation.Documents.Count != 1) return false;
            var captured = operation.Documents[0];
            if (captured.DocumentId != _selectedTextScope.DocumentId || captured.Revision != _selectedTextScope.Revision ||
                captured.RangeStart != _selectedTextScope.RangeStart || captured.RangeLength != _selectedTextScope.RangeLength ||
                _resolveActiveEditor() is not TextEditor editor) return false;
            return editor.SelectionStart == captured.RangeStart && editor.SelectionLength == captured.RangeLength;
        }

        private bool AreDocumentVersionsCurrent(FindReplaceReplacementPreview preview)
        {
            var versions = preview.SourceVersions ?? Array.Empty<FindReplaceDocumentVersion>();
            if (_captureOpenDocuments is not null)
            {
                var current = _captureOpenDocuments();
                if (preview.Scope == FindReplaceScope.AllOpenScripts && current.Count != versions.Count) return false;
                if (preview.Scope == FindReplaceScope.CurrentScript &&
                    (_resolveActiveEditor()?.DataContext is not EditorTabViewModel active ||
                     versions.Count != 1 || versions[0].DocumentId != active.DiagnosticDocument.DocumentId)) return false;
                return versions.All(version => current.Any(document => document.DocumentId == version.DocumentId && document.Revision == version.Revision));
            }
            if (_resolveActiveEditor()?.DataContext is not EditorTabViewModel tab) return versions.Count == 0;
            return versions.All(version => version.DocumentId == tab.DiagnosticDocument.DocumentId && version.Revision == tab.DiagnosticDocument.Revision);
        }

        internal int? ApplySelectedPreview(FindReplaceReplacementPreview preview, IEnumerable<FindReplaceReplacementPreviewRow> selectedRows)
        {
            var selected = selectedRows.ToArray();
            if (!IsCurrentReplacementPreview(preview)) return null;
            if (preview.Operation is not { } operation) return null;
            if (selected.Length == 0 || selected.Any(row => !preview.Rows.Contains(row) || !row.IsSelected))
                throw new InvalidOperationException("Selected rows do not belong to this replacement preview.");
            if (_applyDocumentEdits is not null)
            {
                var plans = BuildEditPlans(selected);
                if (!TryConsumeReplacementOperation(operation)) return null;
                var application = _applyDocumentEdits(plans);
                if (!application.Success)
                {
                    throw new InvalidOperationException(application.Message ?? "Some replacements could not be applied.");
                }
                return application.AppliedCount;
            }
            if (!TryResolvePreviewEditor(preview, out var editor))
            {
                return null;
            }
            var rows = selected.OrderByDescending(row => row.Offset).ToArray();
            if (rows.Length == 0) return 0;
            var text = editor.Text ?? string.Empty;
            foreach (var row in rows)
            {
                if (row.Offset < 0 || row.Length < 0 || row.Offset + row.Length > text.Length ||
                    !text.AsSpan(row.Offset, row.Length).SequenceEqual(row.MatchedText.AsSpan())) return null;
            }
            if (!TryConsumeReplacementOperation(operation)) return null;

            using (editor.Document.RunUpdate())
            {
                foreach (var row in rows) editor.Document.Replace(row.Offset, row.Length, row.ReplacementText);
            }

            editor.Focus();
            return rows.Length;
        }

        internal int? ApplyAllPreview(FindReplaceReplacementPreview preview)
        {
            if (!IsCurrentReplacementPreview(preview)) return null;
            if (preview.Operation is not { } operation) return null;
            if (!preview.CanApplyAll || preview.EditPlans is null || preview.TotalMatches > FindReplaceSearchEngine.MaximumApplicableReplacements)
                throw new InvalidOperationException("This replacement plan is not complete and cannot be applied. Narrow the search and refresh the preview.");
            if (_applyDocumentEdits is not null)
            {
                if (!TryConsumeReplacementOperation(operation)) return null;
                var application = _applyDocumentEdits(preview.EditPlans);
                if (!application.Success)
                {
                    throw new InvalidOperationException(application.Message ?? "Some replacements could not be applied.");
                }
                return application.AppliedCount;
            }
            if (!TryResolvePreviewEditor(preview, out var editor))
            {
                return null;
            }
            var plan = preview.EditPlans.SingleOrDefault(item => item.DocumentId == operation.Documents[0].DocumentId);
            if (plan is null || !ValidateInlinePlan(editor, plan))
            {
                return null;
            }
            if (!TryConsumeReplacementOperation(operation)) return null;
            using (editor.Document.RunUpdate())
            {
                foreach (var edit in plan.Edits.OrderByDescending(item => item.Offset))
                    editor.Document.Replace(edit.Offset, edit.Length, edit.ReplacementText);
            }

            editor.Focus();
            return plan.Edits.Count;
        }

        private bool TryConsumeReplacementOperation(FindReplaceOperation operation)
        {
            if (_currentReplacementOperationId != operation.OperationId) return false;
            _currentReplacementOperationId = null;
            return true;
        }

        private static bool ValidateInlinePlan(TextEditor editor, FindReplaceDocumentEditPlan plan)
        {
            var documentText = editor.Text ?? string.Empty;
            foreach (var edit in plan.Edits)
                if (edit.Offset < 0 || edit.Length <= 0 || edit.Offset + edit.Length > documentText.Length ||
                    !documentText.AsSpan(edit.Offset, edit.Length).SequenceEqual(edit.MatchedText.AsSpan())) return false;
            return true;
        }

        private bool TryResolvePreviewEditor(FindReplaceReplacementPreview preview, out TextEditor editor)
        {
            editor = _resolveActiveEditor()!;
            if (editor?.DataContext is not EditorTabViewModel tab ||
                tab.DiagnosticDocument.DocumentId != preview.DocumentId ||
                tab.DiagnosticDocument.Revision != preview.DocumentRevision)
            {
                ShowNavigationStatus("The replacement preview is stale. Refresh it before applying changes.");
                return false;
            }

            return true;
        }

        internal void NavigateToFindResult(FindResultRow result)
        {
            NavigateToFindResult(result, allowDocumentActivation: true);
        }

        private void NavigateToFindResult(FindResultRow result, bool allowDocumentActivation)
        {
            var editorTextEditor = _resolveActiveEditor();
            var activeTab = editorTextEditor?.DataContext as EditorTabViewModel;
            if (result.DocumentId is Guid resultDocumentId && activeTab?.DiagnosticDocument.DocumentId != resultDocumentId)
            {
                if (allowDocumentActivation && _activateDocument is not null)
                {
                    _activateDocument(resultDocumentId);
                    _owner.Dispatcher.BeginInvoke(DispatcherPriority.Loaded,
                        new Action(() => NavigateToFindResult(result, allowDocumentActivation: false)));
                    return;
                }

                ShowNavigationStatus("The result's document is no longer active or available.");
                return;
            }

            if (editorTextEditor is null)
            {
                ShowNavigationStatus("The selected script is not available for navigation.");
                return;
            }

            if (result.DocumentRevision >= 0 &&
                (activeTab is null || activeTab.DiagnosticDocument.Revision != result.DocumentRevision))
            {
                ShowNavigationStatus("The result is stale because the document changed. Refresh the search results.");
                return;
            }

            var textLength = editorTextEditor.Text?.Length ?? 0;
            if (textLength == 0)
            {
                return;
            }

            var safeOffset = Math.Clamp(result.Offset, 0, textLength);
            var safeLength = Math.Clamp(result.Length, 0, textLength - safeOffset);
            editorTextEditor.Select(safeOffset, safeLength);
            SetActiveHighlight(safeOffset);
            editorTextEditor.ScrollTo(result.Line, Math.Max(1, result.Column));
            editorTextEditor.CaretOffset = Math.Min(textLength, safeOffset + safeLength);
            editorTextEditor.Focus();

            _publishStatus(string.IsNullOrEmpty(result.DocumentName)
                ? $"Jumped to search result at line {result.Line}, column {result.Column}"
                : $"Jumped to {result.DocumentName} at line {result.Line}, column {result.Column}");
        }

        private void ShowNavigationStatus(string message)
        {
            _publishStatus(message);
            _findReplaceWindow?.ShowStatus(message);
        }

        internal void NavigateToFindResult(int offset, int length, int lineNumber, int column)
        {
            NavigateToFindResult(new FindResultRow(0, lineNumber, column, offset, length, string.Empty));
        }

        private static string SearchFailureMessage(Exception exception) => exception switch
        {
            RegexMatchTimeoutException => "Search timed out. Narrow the query or use a simpler regular expression.",
            _ => exception.Message
        };

        // Throws ArgumentException for invalid regex patterns and bounds execution time.
        private static Regex BuildFindRegex(string findText, bool matchCase, bool wholeWord, bool useRegex)
            => FindReplaceSearchEngine.BuildRegex(findText, matchCase, wholeWord, useRegex);

        private bool TryFindNext(TextEditor editorTextEditor, string findText, bool matchCase, bool wholeWord, bool useRegex, bool forward, bool wrapAround)
        {
            _currentReplacementOperationId = null;
            var text = editorTextEditor.Text ?? string.Empty;
            var rx = BuildFindRegex(findText, matchCase, wholeWord, useRegex);

            int searchFrom;
            if (forward)
            {
                searchFrom = editorTextEditor.SelectionLength > 0
                    ? editorTextEditor.SelectionStart + editorTextEditor.SelectionLength
                    : editorTextEditor.CaretOffset;
            }
            else
            {
                searchFrom = editorTextEditor.SelectionLength > 0
                    ? editorTextEditor.SelectionStart
                    : editorTextEditor.CaretOffset;
            }
            searchFrom = Math.Clamp(searchFrom, 0, text.Length);

            var m = FindMatch(rx, text, searchFrom, forward, wrapAround);

            if (!m.Success)
            {
                _publishStatus("Search text was not found");
                return false;
            }

            if (m.Length == 0)
            {
                throw new InvalidOperationException("This regular expression matches an empty position. Zero-length matches cannot be navigated safely.");
            }

            editorTextEditor.Select(m.Index, m.Length);
            SetActiveHighlight(m.Index);
            editorTextEditor.ScrollTo(editorTextEditor.Document.GetLineByOffset(m.Index).LineNumber, 1);
            editorTextEditor.CaretOffset = forward ? m.Index + m.Length : m.Index;
            editorTextEditor.Focus();

            _publishStatus($"Found '{findText}'");

            return true;
        }

        private static Match FindMatch(Regex regex, string text, int searchFrom, bool forward, bool wrapAround)
        {
            using var budget = new CancellationTokenSource(FindReplaceSearchEngine.OperationBudget);
            if (forward)
            {
                var match = regex.Match(text, searchFrom);
                if (match.Success || !wrapAround || searchFrom == 0) return match;
                foreach (var candidate in FindReplaceSearchEngine.EnumerateMatches(regex, text, 0, null, budget.Token))
                {
                    if (candidate.Index >= searchFrom) break;
                    return candidate;
                }
                return Match.Empty;
            }

            var last = Match.Empty;
            foreach (var candidate in FindReplaceSearchEngine.EnumerateMatches(regex, text, 0, null, budget.Token))
            {
                if (candidate.Index >= searchFrom) break;
                last = candidate;
            }

            if (last.Success || !wrapAround) return last;
            foreach (var candidate in FindReplaceSearchEngine.EnumerateMatches(regex, text, 0, null, budget.Token))
            {
                last = candidate;
            }

            return last;
        }

        private void SetActiveHighlight(int offset)
        {
            if (_highlightEditor is null || _highlightTransformer is null) return;
            _highlightTransformer.SetActiveOffset(offset);
            _highlightEditor.TextArea.TextView.Redraw();
        }

        private bool TryReplaceCurrent(TextEditor editorTextEditor, string findText, string replaceText, bool matchCase, bool wholeWord, bool useRegex)
        {
            var rx = BuildFindRegex(findText, matchCase, wholeWord, useRegex);
            var text = editorTextEditor.Text ?? string.Empty;
            var selectionStart = editorTextEditor.SelectionStart;
            var selectionLength = editorTextEditor.SelectionLength;
            var groupNumbers = useRegex ? rx.GetGroupNumbers() : Array.Empty<int>();
            var replacement = RunWithinOperationBudget(CancellationToken.None, token =>
            {
                var match = rx.Match(text, selectionStart);
                token.ThrowIfCancellationRequested();
                if (!match.Success || match.Length == 0 || match.Index != selectionStart || match.Length != selectionLength)
                    return null;

                if (useRegex && ((replaceText?.Length ?? 0) > FindReplaceSearchEngine.MaximumReplacementPlanCharacters ||
                    FindReplaceReplacementPreviewEngine.EstimateReplacementLength(rx, groupNumbers, match, replaceText ?? string.Empty, text.Length, token) >
                    FindReplaceSearchEngine.MaximumReplacementPlanCharacters))
                    throw new InvalidOperationException("The replacement expansion exceeds the supported size. Shorten the replacement before applying it.");
                var expanded = useRegex ? match.Result(replaceText ?? string.Empty) : replaceText ?? string.Empty;
                token.ThrowIfCancellationRequested();
                return expanded;
            });
            if (replacement is null) return false;
            editorTextEditor.Document.Replace(selectionStart, selectionLength, replacement);
            editorTextEditor.Select(selectionStart, replacement.Length);
            editorTextEditor.CaretOffset = selectionStart + replacement.Length;
            editorTextEditor.Focus();

            _publishStatus($"Replaced '{findText}'");

            return true;
        }

    }
}

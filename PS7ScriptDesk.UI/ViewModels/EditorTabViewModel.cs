using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using PS7ScriptDesk.Application.Diagnostics;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.UI.ViewModels
{
    public class EditorTabViewModel : INotifyPropertyChanged
    {
        private string _title;
        private string _content;
        private string? _filePath;
        private bool _isDirty;
        private string _lineNumbersText;
        private int _lineCount;
        private int _caretLine;
        private int _caretColumn;
        private int _selectionLength;
        private int _selectionStart;
        private int _caretOffset;
        private double _horizontalScrollOffset;
        private double _verticalScrollOffset;
        private readonly SortedDictionary<int, bool> _breakpoints = new();
        private int _enabledBreakpointCount;
        private readonly ObservableCollection<SyntaxErrorViewModel> _syntaxErrors = new();
        private readonly ObservableCollection<EditorDiagnosticSpanViewModel> _syntaxDiagnosticSpans = new();
        private string _syntaxDiagnosticsStatusText = "Syntax checking is waiting for a PowerShell runtime";
        private DateTime? _lastKnownFileWriteTimeUtc;
        private long? _lastKnownFileLength;
        private string? _lastKnownFileContentSha256;
        private string _recoveryId;
        private bool _isRecoveredContent;
        private bool _isDebugSourceStale;
        private string _recoveryNoticeText = string.Empty;
        private DocumentLanguage _language;
        private Func<IEditorTextSnapshot>? _contentSnapshotProvider;
        private bool _isPublishingProgrammaticContent;
        private bool _isEditorDocumentMutationNotification;
        private string? _snapshotContentCache;
        private long _snapshotContentCacheRevision = -1;
        private int _propertyChangedDeferralDepth;
        private readonly List<DeferredPropertyChangedNotification> _deferredPropertyChangedNotifications = new();

        public ScriptDocumentIdentity DiagnosticDocument { get; } = new();

        public EditorTabViewModel(string title, string content, string? filePath = null, string? recoveryId = null,
            RemoteDocumentIdentity? remoteDocument = null)
        {
            _title = title;
            _content = content;
            RemoteDocument = remoteDocument;
            _filePath = remoteDocument is null ? filePath : remoteDocument.Path;
            _language = DocumentLanguageClassifier.ClassifyPath(_filePath ?? title);
            _isDirty = false;
            _recoveryId = string.IsNullOrWhiteSpace(recoveryId) ? Guid.NewGuid().ToString("N") : recoveryId;
            _lineNumbersText = "1";
            _lineCount = 1;
            _caretLine = 1;
            _caretColumn = 1;
            _selectionLength = 0;
            _selectionStart = 0;
            _caretOffset = 0;
            SyntaxErrors = new ReadOnlyObservableCollection<SyntaxErrorViewModel>(_syntaxErrors);
            SyntaxDiagnosticSpans = new ReadOnlyObservableCollection<EditorDiagnosticSpanViewModel>(_syntaxDiagnosticSpans);

            RecalculateEditorMetrics();
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public RemoteDocumentIdentity? RemoteDocument { get; private set; }
        public bool IsRemoteOwned => RemoteDocument is not null;
        private bool _isRemoteEndpointAvailable;
        public bool IsRemoteEndpointAvailable
        {
            get => _isRemoteEndpointAvailable;
            set
            {
                if (_isRemoteEndpointAvailable == value) return;
                _isRemoteEndpointAvailable = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(EditorTabToolTip));
            }
        }
        public string? RemoteContentHash { get; set; }
        public System.Text.Encoding RemoteEncoding { get; set; } = new System.Text.UTF8Encoding(false);

        public void CommitRemoteIdentity(RemoteDocumentIdentity identity, string displayName)
        {
            if (RemoteDocument is null || !RemoteDocument.Endpoint.Matches(identity.Endpoint))
                throw new InvalidOperationException("Remote document ownership cannot be changed.");
            RemoteDocument = identity;
            FilePath = identity.Path;
            Title = displayName;
            OnPropertyChanged(nameof(RemoteDocument));
        }

        public string Title
        {
            get => _title;
            set
            {
                if (_title != value)
                {
                    _title = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(DisplayTitle));
                    OnPropertyChanged(nameof(EditorTabToolTip));
                }
            }
        }

        public string? FilePath
        {
            get => _filePath;
            private set
            {
                if (_filePath != value)
                {
                    _filePath = value;
                    Language = DocumentLanguageClassifier.ClassifyPath(value ?? Title);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(EditorTabToolTip));
                }
            }
        }

        public DocumentLanguage Language
        {
            get => _language;
            private set
            {
                if (_language == value) return;
                _language = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsPowerShellDocument));
            }
        }

        public bool IsPowerShellDocument => Language == DocumentLanguage.PowerShell;

        public string Content
        {
            get
            {
                if (_isPublishingProgrammaticContent || _contentSnapshotProvider is null) return _content;
                var snapshot = _contentSnapshotProvider();
                if (_snapshotContentCache is not null && _snapshotContentCacheRevision == snapshot.Revision)
                {
                    return _snapshotContentCache;
                }

                _snapshotContentCache = snapshot.MaterializeText();
                _snapshotContentCacheRevision = snapshot.Revision;
                return _snapshotContentCache;
            }
            set
            {
                var normalizedContent = value ?? string.Empty;
                if (!string.Equals(Content, normalizedContent, StringComparison.Ordinal))
                {
                    _content = normalizedContent;
                    ClearSnapshotContentCache();
                    _isPublishingProgrammaticContent = true;
                    DiagnosticDocument.AdvanceRevision();
                    try
                    {
                        OnPropertyChanged(nameof(Content));
                    }
                    finally
                    {
                        _isPublishingProgrammaticContent = false;
                    }

                    RecalculateEditorMetrics(normalizedContent);
                    if (!IsDirty) IsDirty = true;
                    OnPropertyChanged(nameof(DocumentRevision));
                }
            }
        }

        public long DocumentRevision => DiagnosticDocument.Revision;

        public bool IsEditorDocumentMutationNotification => _isEditorDocumentMutationNotification;

        public void AttachContentSnapshotProvider(Func<IEditorTextSnapshot> snapshotProvider)
        {
            _contentSnapshotProvider = snapshotProvider ?? throw new ArgumentNullException(nameof(snapshotProvider));
            _content = string.Empty;
            ClearSnapshotContentCache();
        }

        public void DetachContentSnapshotProvider()
        {
            if (_contentSnapshotProvider is null) return;
            var currentContent = _contentSnapshotProvider().MaterializeText();
            _contentSnapshotProvider = null;
            _content = currentContent;
            ClearSnapshotContentCache();
        }

        public IEditorTextSnapshot CaptureContentSnapshot()
            => _contentSnapshotProvider?.Invoke() ?? new StringEditorTextSnapshot(DiagnosticDocument.Revision, _content);

        /// <summary>Commits one AvalonEdit TextChanged event without copying document text.</summary>
        public void UpdateDocumentStateFromEditor(int editorLineCount)
        {
            DiagnosticDocument.AdvanceRevision();
            ClearSnapshotContentCache();
            _isEditorDocumentMutationNotification = true;
            try
            {
                OnPropertyChanged(nameof(Content));
            }
            finally
            {
                _isEditorDocumentMutationNotification = false;
            }
            if (!IsDirty) IsDirty = true;
            UpdateLineCount(editorLineCount);
            OnPropertyChanged(nameof(DocumentRevision));
        }

        /// <summary>
        /// Defers synchronous property observers until the editor session has finalized
        /// its revision and snapshot state for a document mutation.
        /// </summary>
        public IDisposable DeferPropertyChangedNotifications()
        {
            _propertyChangedDeferralDepth++;
            return new PropertyChangedNotificationDeferral(this);
        }

        /// <summary>
        /// Updates the backing text after an AvalonEdit edit without forcing another
        /// full-document line-number rebuild. AvalonEdit already owns the visual line
        /// number margin, so the view-model only needs the current line count for the
        /// status bar and breakpoint validation.
        /// </summary>
        public void UpdateContentFromEditor(string content, int editorLineCount)
        {
            var normalizedContent = content ?? string.Empty;
            var contentChanged = !string.Equals(_content, normalizedContent, StringComparison.Ordinal);

            if (contentChanged)
            {
                _content = normalizedContent;
                DiagnosticDocument.AdvanceRevision();
                ClearSnapshotContentCache();
                OnPropertyChanged(nameof(Content));

                if (!IsDirty)
                {
                    IsDirty = true;
                }
                OnPropertyChanged(nameof(DocumentRevision));
            }

            UpdateLineCount(editorLineCount);
        }

        public bool IsDirty
        {
            get => _isDirty;
            private set
            {
                if (_isDirty != value)
                {
                    _isDirty = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(DisplayTitle));
                }
            }
        }

        public int LineCount => _lineCount;

        public string LineNumbersText => _lineNumbersText;

        public int CaretLine => _caretLine;

        public int CaretColumn => _caretColumn;

        public int SelectionLength => _selectionLength;

        public int SelectionStart => _selectionStart;

        public int CaretOffset => _caretOffset;

        public double HorizontalScrollOffset => _horizontalScrollOffset;

        public double VerticalScrollOffset => _verticalScrollOffset;

        public string CaretDisplayText => $"Ln {_caretLine}, Col {_caretColumn}";

        public string EditorMetricsText => $"Lines: {_lineCount}";

        public string SelectionDisplayText => _selectionLength > 0
            ? $"Selection: {_selectionLength} char(s)"
            : "Selection: None";

        /// <summary>
        /// 1-based line number where execution is currently paused in the debugger, or -1 if not paused.
        /// The background renderer uses this to draw the yellow execution-arrow highlight.
        /// </summary>
        public int CurrentDebugLine { get; private set; } = -1;

        public bool IsDebugSourceStale => _isDebugSourceStale;

        public string EditorTabToolTip
        {
            get
            {
                var pathText = RemoteDocument is { } remote
                    ? $"{remote.Endpoint.Host} — {remote.Endpoint.Method} {remote.Endpoint.Port}\n{remote.Path ?? "Unsaved remote document"}\n{(IsRemoteEndpointAvailable ? "Endpoint available" : "Endpoint unavailable")}"
                    : string.IsNullOrWhiteSpace(FilePath) ? "Unsaved document" : FilePath;
                return IsDebugSourceStale
                    ? $"This document changed after debugging started. The debugger is using an older source snapshot. Restart debugging to restore accurate source navigation.\n\n{pathText}"
                    : pathText;
            }
        }

        public void SetCurrentDebugLine(int lineNumber)
        {
            var normalized = lineNumber > 0 ? lineNumber : -1;
            if (CurrentDebugLine == normalized)
            {
                return;
            }

            CurrentDebugLine = normalized;
            OnPropertyChanged(nameof(CurrentDebugLine));
        }

        public void ClearCurrentDebugLine()
        {
            if (CurrentDebugLine == -1)
            {
                return;
            }

            CurrentDebugLine = -1;
            OnPropertyChanged(nameof(CurrentDebugLine));
        }

        public bool SetDebugSourceStale(bool isStale)
        {
            if (_isDebugSourceStale == isStale)
            {
                return false;
            }

            _isDebugSourceStale = isStale;
            OnPropertyChanged(nameof(IsDebugSourceStale));
            OnPropertyChanged(nameof(DisplayTitle));
            OnPropertyChanged(nameof(EditorTabToolTip));
            return true;
        }

        public int BreakpointCount => _breakpoints.Count;

        public int EnabledBreakpointCount => _enabledBreakpointCount;

        public ReadOnlyObservableCollection<SyntaxErrorViewModel> SyntaxErrors { get; }

        public ReadOnlyObservableCollection<EditorDiagnosticSpanViewModel> SyntaxDiagnosticSpans { get; }

        public bool HasSyntaxErrors => DiagnosticErrorCount > 0;

        public bool HasDiagnosticWarnings => DiagnosticWarningCount > 0;

        public bool HasDiagnostics => _syntaxErrors.Count > 0;

        public int DiagnosticErrorCount => _syntaxErrors.Count(static diagnostic => diagnostic.IsError);

        public int DiagnosticWarningCount => _syntaxErrors.Count(static diagnostic => diagnostic.IsWarning);

        public bool HasSyntaxDiagnosticsStatusMessage =>
            !HasDiagnostics &&
            !string.IsNullOrWhiteSpace(_syntaxDiagnosticsStatusText) &&
            !string.Equals(_syntaxDiagnosticsStatusText, "Syntax: OK", StringComparison.Ordinal) &&
            !string.Equals(_syntaxDiagnosticsStatusText, "Diagnostics: OK", StringComparison.Ordinal) &&
            !string.Equals(_syntaxDiagnosticsStatusText, "Syntax checking…", StringComparison.Ordinal);

        public bool ShowSyntaxDiagnosticsPanel => HasSyntaxErrors || HasSyntaxDiagnosticsStatusMessage;

        public string SyntaxDiagnosticsStatusText => _syntaxDiagnosticsStatusText;

        public string BreakpointDisplayText => BreakpointCount == 0
            ? "Breakpoints: None"
            : $"Breakpoints: {string.Join(", ", _breakpoints.Select(pair => pair.Value ? pair.Key.ToString() : $"{pair.Key} (off)"))}";

        public string SyntaxErrorSummaryText => HasDiagnostics
            ? BuildDiagnosticsSummaryText(prefix: "Editor diagnostics")
            : _syntaxDiagnosticsStatusText;

        public string DiagnosticsTabHeaderText => HasDiagnostics
            ? BuildDiagnosticsSummaryText(prefix: "Diagnostics")
            : "Diagnostics";

        public string DiagnosticsBadgeText => HasDiagnostics
            ? BuildDiagnosticsSummaryText(prefix: string.Empty)
            : string.Empty;

        /// <summary>The set of 1-based line numbers that have a breakpoint, enabled or disabled.</summary>
        public IReadOnlyCollection<int> BreakpointLineNumbers => _breakpoints.Keys.ToArray();

        public int BreakpointVersion { get; private set; }

        public string DisplayTitle
        {
            get
            {
                var title = IsRecoveredContent ? $"{Title} (Recovered)" : Title;
                if (IsDirty)
                {
                    title += "*";
                }

                return IsDebugSourceStale ? $"{title}  ⚠ Debug Stale" : title;
            }
        }

        public string RecoveryId => _recoveryId;

        public bool IsRecoveredContent
        {
            get => _isRecoveredContent;
            private set
            {
                if (_isRecoveredContent != value)
                {
                    _isRecoveredContent = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(DisplayTitle));
                    OnPropertyChanged(nameof(HasRecoveryNotice));
                }
            }
        }

        public string RecoveryNoticeText
        {
            get => _recoveryNoticeText;
            private set
            {
                if (_recoveryNoticeText != value)
                {
                    _recoveryNoticeText = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(HasRecoveryNotice));
                }
            }
        }

        public bool HasRecoveryNotice => IsRecoveredContent && !string.IsNullOrWhiteSpace(RecoveryNoticeText);

        public DateTime? LastKnownFileWriteTimeUtc => _lastKnownFileWriteTimeUtc;

        public long? LastKnownFileLength => _lastKnownFileLength;

        public string? LastKnownFileContentSha256 => _lastKnownFileContentSha256;

        public bool HasLastKnownFileMetadata => LastKnownFileWriteTimeUtc.HasValue || LastKnownFileLength.HasValue;

        public void SetLastKnownFileMetadata(DateTime? lastKnownWriteTimeUtc, long? lastKnownLength)
        {
            _lastKnownFileWriteTimeUtc = lastKnownWriteTimeUtc;
            _lastKnownFileLength = lastKnownLength;
        }

        public void SetLastKnownFileState(DateTime? lastKnownWriteTimeUtc, long? lastKnownLength, string? contentSha256)
        {
            SetLastKnownFileMetadata(lastKnownWriteTimeUtc, lastKnownLength);
            _lastKnownFileContentSha256 = string.IsNullOrWhiteSpace(contentSha256) ? null : contentSha256;
        }

        public void ClearLastKnownFileMetadata()
        {
            SetLastKnownFileState(null, null, null);
        }

        public void SetFilePath(string filePath)
        {
            FilePath = filePath;
            Title = Path.GetFileName(filePath);
        }

        public void SetRecoveryId(string recoveryId)
        {
            if (string.IsNullOrWhiteSpace(recoveryId) || string.Equals(_recoveryId, recoveryId, StringComparison.Ordinal))
            {
                return;
            }

            _recoveryId = recoveryId;
            OnPropertyChanged(nameof(RecoveryId));
        }

        public void MarkSaved()
        {
            ClearRecoveryNotice();
            IsDirty = false;
        }

        /// <summary>
        /// Marks this tab as modified without changing the visible editor text.
        /// Used when a clean restored tab no longer matches the current file on disk;
        /// the visible buffer must be treated as the source of truth for Run/Debug.
        /// </summary>
        public void MarkExternallyStale()
        {
            IsDirty = true;
        }

        public void MarkRecovered(string noticeText)
        {
            RecoveryNoticeText = string.IsNullOrWhiteSpace(noticeText)
                ? "Recovered content is temporary until you save it."
                : noticeText;
            IsRecoveredContent = true;
            IsDirty = true;
        }

        public void ClearRecoveryNotice()
        {
            RecoveryNoticeText = string.Empty;
            IsRecoveredContent = false;
        }

        public bool HasBreakpoint(int lineNumber)
        {
            return _breakpoints.ContainsKey(Math.Max(1, lineNumber));
        }

        public bool IsBreakpointEnabled(int lineNumber)
        {
            return _breakpoints.TryGetValue(Math.Max(1, lineNumber), out var isEnabled) && isEnabled;
        }

        public IEnumerable<int> GetAllBreakpointLines()
        {
            return _breakpoints.Keys.ToArray();
        }

        public IEnumerable<int> GetEnabledBreakpointLines()
        {
            return _breakpoints.Where(pair => pair.Value).Select(pair => pair.Key).ToArray();
        }

        public bool ToggleBreakpoint(int lineNumber)
        {
            var normalizedLine = Math.Max(1, lineNumber);
            if (_breakpoints.ContainsKey(normalizedLine))
            {
                _breakpoints.Remove(normalizedLine);
                NotifyBreakpointsChanged();
                return false;
            }

            _breakpoints[normalizedLine] = true;
            NotifyBreakpointsChanged();
            return true;
        }

        public void SetBreakpointEnabled(int lineNumber, bool isEnabled)
        {
            var normalizedLine = Math.Max(1, lineNumber);
            if (!_breakpoints.TryGetValue(normalizedLine, out var currentValue) || currentValue == isEnabled)
            {
                return;
            }

            _breakpoints[normalizedLine] = isEnabled;
            NotifyBreakpointsChanged();
        }

        public bool RemoveBreakpoint(int lineNumber)
        {
            var removed = _breakpoints.Remove(Math.Max(1, lineNumber));
            if (removed)
            {
                NotifyBreakpointsChanged();
            }

            return removed;
        }

        /// <summary>Removes every breakpoint from this document and publishes one state change.</summary>
        public int ClearBreakpoints()
        {
            var removedCount = _breakpoints.Count;
            if (removedCount == 0)
            {
                return 0;
            }

            _breakpoints.Clear();
            NotifyBreakpointsChanged();
            return removedCount;
        }

        /// <summary>
        /// Replaces the editor's logical breakpoint coordinates after a document-aware
        /// tracker has followed them through an AvalonEdit mutation.
        /// </summary>
        public bool ReplaceBreakpointLines(IEnumerable<(int LineNumber, bool IsEnabled)> breakpoints)
        {
            var next = new SortedDictionary<int, bool>();
            foreach (var (lineNumber, isEnabled) in breakpoints ?? Enumerable.Empty<(int, bool)>())
            {
                var normalizedLine = Math.Max(1, lineNumber);
                next[normalizedLine] = isEnabled;
            }

            if (_breakpoints.SequenceEqual(next))
            {
                return false;
            }

            _breakpoints.Clear();
            foreach (var pair in next)
            {
                _breakpoints[pair.Key] = pair.Value;
            }

            NotifyBreakpointsChanged();
            return true;
        }

        public void ClearInvalidBreakpoints()
        {
            var invalidLines = _breakpoints.Keys.Where(line => line < 1 || line > _lineCount).ToList();
            if (invalidLines.Count == 0)
            {
                return;
            }

            foreach (var line in invalidLines)
            {
                _breakpoints.Remove(line);
            }

            NotifyBreakpointsChanged();
        }

        public bool SetSyntaxDiagnostics(IEnumerable<EditorDiagnosticSpanViewModel> diagnostics, string? successStatusText = null)
        {
            var incomingDiagnostics = (diagnostics ?? Enumerable.Empty<EditorDiagnosticSpanViewModel>()).ToList();
            var errorCount = incomingDiagnostics.Count(static diagnostic => diagnostic.IsError);
            var warningCount = incomingDiagnostics.Count(static diagnostic => diagnostic.IsWarning);
            var nextStatusText = incomingDiagnostics.Count > 0
                ? BuildDiagnosticsSummaryText(prefix: "Editor diagnostics", errorCount: errorCount, warningCount: warningCount)
                : (string.IsNullOrWhiteSpace(successStatusText) ? "Syntax: OK" : successStatusText);

            if (DiagnosticsAreEquivalent(_syntaxDiagnosticSpans, incomingDiagnostics) &&
                string.Equals(_syntaxDiagnosticsStatusText, nextStatusText, StringComparison.Ordinal))
            {
                return false;
            }

            _syntaxDiagnosticSpans.Clear();
            _syntaxErrors.Clear();

            foreach (var diagnostic in incomingDiagnostics)
            {
                _syntaxDiagnosticSpans.Add(diagnostic);
                _syntaxErrors.Add(new SyntaxErrorViewModel(diagnostic.LineNumber, diagnostic.ColumnNumber, diagnostic.Message, diagnostic.StartOffset, diagnostic.EndOffset, diagnostic.Severity, diagnostic.SourceId, diagnostic.RuleId));
            }

            _syntaxDiagnosticsStatusText = nextStatusText;

            OnPropertyChanged(nameof(SyntaxDiagnosticSpans));
            OnPropertyChanged(nameof(SyntaxErrors));
            NotifyDiagnosticSummaryChanged();
            return true;
        }

        public bool SetSyntaxDiagnosticsStatus(string statusText, bool clearErrors = false)
        {
            var diagnosticsChanged = false;
            if (clearErrors)
            {
                diagnosticsChanged = _syntaxDiagnosticSpans.Count > 0 || _syntaxErrors.Count > 0;
                _syntaxDiagnosticSpans.Clear();
                _syntaxErrors.Clear();
                if (diagnosticsChanged)
                {
                    OnPropertyChanged(nameof(SyntaxDiagnosticSpans));
                    OnPropertyChanged(nameof(SyntaxErrors));
                }
            }

            var nextStatusText = string.IsNullOrWhiteSpace(statusText)
                ? "Syntax checking status unavailable"
                : statusText;

            if (!diagnosticsChanged &&
                string.Equals(_syntaxDiagnosticsStatusText, nextStatusText, StringComparison.Ordinal))
            {
                return false;
            }

            _syntaxDiagnosticsStatusText = nextStatusText;

            NotifyDiagnosticSummaryChanged();
            return true;
        }


        private string BuildDiagnosticsSummaryText(string prefix)
        {
            return BuildDiagnosticsSummaryText(prefix, DiagnosticErrorCount, DiagnosticWarningCount);
        }

        private static string BuildDiagnosticsSummaryText(string prefix, int errorCount, int warningCount)
        {
            string detail;
            if (errorCount > 0 && warningCount > 0)
            {
                detail = $"{errorCount} error{(errorCount == 1 ? string.Empty : "s")}, {warningCount} warning{(warningCount == 1 ? string.Empty : "s")}";
            }
            else if (errorCount > 0)
            {
                detail = $"{errorCount} error{(errorCount == 1 ? string.Empty : "s")}";
            }
            else if (warningCount > 0)
            {
                detail = $"{warningCount} warning{(warningCount == 1 ? string.Empty : "s")}";
            }
            else
            {
                detail = "0";
            }

            return string.IsNullOrWhiteSpace(prefix)
                ? detail
                : $"{prefix}: {detail}";
        }

        private static bool DiagnosticsAreEquivalent(
            IReadOnlyList<EditorDiagnosticSpanViewModel> existingDiagnostics,
            IReadOnlyList<EditorDiagnosticSpanViewModel> incomingDiagnostics)
        {
            if (existingDiagnostics.Count != incomingDiagnostics.Count)
            {
                return false;
            }

            for (var index = 0; index < existingDiagnostics.Count; index++)
            {
                var existing = existingDiagnostics[index];
                var incoming = incomingDiagnostics[index];
                if (existing.LineNumber != incoming.LineNumber ||
                    existing.ColumnNumber != incoming.ColumnNumber ||
                    existing.StartOffset != incoming.StartOffset ||
                    existing.EndOffset != incoming.EndOffset ||
                    !string.Equals(existing.Message, incoming.Message, StringComparison.Ordinal) ||
                    !string.Equals(existing.SourceId, incoming.SourceId, StringComparison.Ordinal) ||
                    !string.Equals(existing.RuleId, incoming.RuleId, StringComparison.Ordinal) ||
                    !string.Equals(existing.Severity, incoming.Severity, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        private void NotifyDiagnosticSummaryChanged()
        {
            OnPropertyChanged(nameof(HasSyntaxErrors));
            OnPropertyChanged(nameof(HasDiagnosticWarnings));
            OnPropertyChanged(nameof(HasDiagnostics));
            OnPropertyChanged(nameof(DiagnosticErrorCount));
            OnPropertyChanged(nameof(DiagnosticWarningCount));
            OnPropertyChanged(nameof(SyntaxDiagnosticsStatusText));
            OnPropertyChanged(nameof(SyntaxErrorSummaryText));
            OnPropertyChanged(nameof(DiagnosticsTabHeaderText));
            OnPropertyChanged(nameof(DiagnosticsBadgeText));
            OnPropertyChanged(nameof(HasSyntaxDiagnosticsStatusMessage));
            OnPropertyChanged(nameof(ShowSyntaxDiagnosticsPanel));
        }

        public void UpdateCaretPosition(int line, int column, int selectionLength)
            => UpdateEditorViewState(line, column, _caretOffset, _selectionStart, selectionLength, _horizontalScrollOffset, _verticalScrollOffset);

        public void UpdateEditorViewState(int line, int column, int caretOffset, int selectionStart, int selectionLength, double horizontalScrollOffset, double verticalScrollOffset)
        {
            var normalizedLine = Math.Max(1, line);
            var normalizedColumn = Math.Max(1, column);
            var normalizedCaretOffset = Math.Max(0, caretOffset);
            var normalizedSelectionStart = Math.Max(0, selectionStart);
            var normalizedSelectionLength = Math.Max(0, selectionLength);
            var hasChanged = false;

            if (_caretLine != normalizedLine)
            {
                _caretLine = normalizedLine;
                OnPropertyChanged(nameof(CaretLine));
                hasChanged = true;
            }

            if (_caretColumn != normalizedColumn)
            {
                _caretColumn = normalizedColumn;
                OnPropertyChanged(nameof(CaretColumn));
                hasChanged = true;
            }

            if (_selectionLength != normalizedSelectionLength)
            {
                _selectionLength = normalizedSelectionLength;
                OnPropertyChanged(nameof(SelectionLength));
                OnPropertyChanged(nameof(SelectionDisplayText));
            }

            _caretOffset = normalizedCaretOffset;
            _selectionStart = normalizedSelectionStart;
            _horizontalScrollOffset = Math.Max(0, horizontalScrollOffset);
            _verticalScrollOffset = Math.Max(0, verticalScrollOffset);

            if (hasChanged)
            {
                OnPropertyChanged(nameof(CaretDisplayText));
            }
        }

        private void RecalculateEditorMetrics(string? content = null)
        {
            UpdateLineCount(CalculateLineCount(content ?? _content));
        }

        private void ClearSnapshotContentCache()
        {
            _snapshotContentCache = null;
            _snapshotContentCacheRevision = -1;
        }

        private void UpdateLineCount(int lineCount)
        {
            var normalizedLineCount = Math.Max(1, lineCount);
            if (_lineCount == normalizedLineCount)
            {
                return;
            }

            _lineCount = normalizedLineCount;
            OnPropertyChanged(nameof(LineCount));
            OnPropertyChanged(nameof(EditorMetricsText));

            if (_caretLine > _lineCount)
            {
                _caretLine = _lineCount;
                OnPropertyChanged(nameof(CaretLine));
                OnPropertyChanged(nameof(CaretDisplayText));
            }

            ClearInvalidBreakpoints();
        }

        private static int CalculateLineCount(string? text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return 1;
            }

            var lineCount = 1;
            foreach (var character in text)
            {
                if (character == '\n')
                {
                    lineCount++;
                }
            }

            return lineCount;
        }

        private sealed record StringEditorTextSnapshot(long Revision, string Text) : IEditorTextSnapshot
        {
            public int TextLength => Text.Length;
            public string MaterializeText() => Text;
        }

        private void NotifyBreakpointsChanged()
        {
            _enabledBreakpointCount = 0;
            foreach (var pair in _breakpoints)
            {
                if (pair.Value) _enabledBreakpointCount++;
            }

            BreakpointVersion++;
            OnPropertyChanged(nameof(BreakpointCount));
            OnPropertyChanged(nameof(EnabledBreakpointCount));
            OnPropertyChanged(nameof(BreakpointDisplayText));
            OnPropertyChanged(nameof(BreakpointVersion));
        }

        protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            if (_propertyChangedDeferralDepth > 0)
            {
                _deferredPropertyChangedNotifications.Add(new DeferredPropertyChangedNotification(
                    propertyName,
                    _isEditorDocumentMutationNotification && propertyName == nameof(Content)));
                return;
            }

            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        private void EndPropertyChangedNotificationDeferral()
        {
            if (_propertyChangedDeferralDepth <= 0)
            {
                throw new InvalidOperationException("Property change notification deferral is unbalanced.");
            }

            _propertyChangedDeferralDepth--;
            if (_propertyChangedDeferralDepth != 0 || _deferredPropertyChangedNotifications.Count == 0)
            {
                return;
            }

            var notifications = _deferredPropertyChangedNotifications.ToArray();
            _deferredPropertyChangedNotifications.Clear();
            foreach (var notification in notifications)
            {
                _isEditorDocumentMutationNotification = notification.IsEditorDocumentMutation;
                try
                {
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(notification.PropertyName));
                }
                finally
                {
                    _isEditorDocumentMutationNotification = false;
                }
            }
        }

        private sealed record DeferredPropertyChangedNotification(string? PropertyName, bool IsEditorDocumentMutation);

        private sealed class PropertyChangedNotificationDeferral(EditorTabViewModel owner) : IDisposable
        {
            private EditorTabViewModel? _owner = owner;

            public void Dispose()
            {
                var currentOwner = _owner;
                _owner = null;
                currentOwner?.EndPropertyChangedNotificationDeferral();
            }
        }
    }
}

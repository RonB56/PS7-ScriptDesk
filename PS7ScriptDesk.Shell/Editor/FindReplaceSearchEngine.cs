using System.Text.RegularExpressions;
using PS7ScriptDesk.UI.ViewModels;

namespace PS7ScriptDesk.Shell.Editor;

internal sealed record FindReplaceSearchResults(
    IReadOnlyList<FindResultRow> Rows,
    bool IsTruncated,
    Guid? DocumentId = null,
    long DocumentRevision = -1,
    IReadOnlyList<FindReplaceDocumentVersion>? SourceVersions = null,
    FindReplaceScope Scope = FindReplaceScope.CurrentScript,
    int TotalMatches = 0,
    int QueryGeneration = 0,
    FindReplaceOperation? Operation = null);

internal sealed record FindReplaceDocumentSnapshot(
    Guid? DocumentId,
    long Revision,
    string Name,
    IEditorTextSnapshot TextSnapshot,
    int RangeStart = 0,
    int? RangeLength = null,
    string? FilePath = null);

internal readonly record struct FindReplaceDocumentVersion(Guid DocumentId, long Revision);

/// <summary>Immutable identity and snapshot ownership for one find/replace request.</summary>
internal sealed record FindReplaceOperation(
    Guid OperationId,
    int Generation,
    string FindText,
    string ReplaceText,
    bool MatchCase,
    bool WholeWord,
    bool UseRegex,
    FindReplaceScope Scope,
    IReadOnlyList<FindReplaceDocumentSnapshot> Documents)
{
    internal IReadOnlyList<FindReplaceDocumentVersion> DocumentVersions => Documents
        .Where(document => document.DocumentId is not null)
        .Select(document => new FindReplaceDocumentVersion(document.DocumentId!.Value, document.Revision))
        .ToArray();
}

internal enum FindReplaceScope
{
    CurrentScript,
    SelectedText,
    AllOpenScripts
}

/// <summary>Runs bounded, immutable-text searches without touching WPF or AvalonEdit controls.</summary>
internal static class FindReplaceSearchEngine
{
    internal const int MaximumPublishedResults = 2_000;
    internal const int MaximumApplicableReplacements = 100_000;
    internal const int MaximumReplacementPlanCharacters = 16_000_000;
    internal const int MaximumDisplayedContextCharacters = 240;
    internal static readonly TimeSpan OperationBudget = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    internal static bool IsCurrentGeneration(int resultGeneration, int activeGeneration, bool cancellationRequested) =>
        resultGeneration == activeGeneration && !cancellationRequested;

    internal static Regex BuildRegex(string findText, bool matchCase, bool wholeWord, bool useRegex)
    {
        var pattern = useRegex ? findText : Regex.Escape(findText);
        if (wholeWord) pattern = $@"\b(?:{pattern})\b";
        var options = matchCase ? RegexOptions.None : RegexOptions.IgnoreCase;
        return new Regex(pattern, options, MatchTimeout);
    }

    internal static IEnumerable<Match> EnumerateMatches(Regex regex, string text, int rangeStart, int? rangeLength,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var boundedStart = Math.Clamp(rangeStart, 0, text.Length);
        var boundedLength = Math.Clamp(rangeLength ?? text.Length - boundedStart, 0, text.Length - boundedStart);
        for (var match = regex.Match(text, boundedStart, boundedLength); match.Success; match = match.NextMatch())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (match.Length == 0)
                throw new InvalidOperationException("This regular expression matches an empty position. Zero-length matches cannot be navigated or replaced safely.");
            yield return match;
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    internal static FindReplaceSearchResults Search(
        string text,
        FindReplaceOperation operation,
        FindReplaceDocumentSnapshot document,
        CancellationToken cancellationToken,
        int maximumResults = MaximumPublishedResults)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(operation.FindText) || text.Length == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new FindReplaceSearchResults(Array.Empty<FindResultRow>(), false, document.DocumentId, document.Revision,
                CaptureVersion(document.DocumentId, document.Revision), operation.Scope, QueryGeneration: operation.Generation, Operation: operation);
        }

        var regex = BuildRegex(operation.FindText, operation.MatchCase, operation.WholeWord, operation.UseRegex);
        var rows = new List<FindResultRow>(Math.Min(64, MaximumPublishedResults));
        var lineCursor = new LineCursor(text);
        var totalMatches = 0;
        foreach (var match in EnumerateMatches(regex, text, document.RangeStart, document.RangeLength, cancellationToken))
        {
            totalMatches++;
            if (rows.Count < maximumResults)
                rows.Add(CreateResultRow(match, lineCursor, document.DocumentId, document.Revision, document.Name,
                    document.FilePath, rows.Count + 1, operation.Generation));
        }

        cancellationToken.ThrowIfCancellationRequested();

        return new FindReplaceSearchResults(Array.AsReadOnly(rows.ToArray()), totalMatches > rows.Count,
            document.DocumentId, document.Revision, CaptureVersion(document.DocumentId, document.Revision),
            operation.Scope, totalMatches, operation.Generation, operation);
    }

    private static IReadOnlyList<FindReplaceDocumentVersion> CaptureVersion(Guid? documentId, long documentRevision) =>
        documentId is Guid id ? [new FindReplaceDocumentVersion(id, documentRevision)] : Array.Empty<FindReplaceDocumentVersion>();

    private static FindResultRow CreateResultRow(Match match, LineCursor lineCursor, Guid? documentId, long documentRevision,
        string documentName, string? documentPath, int number, int queryGeneration)
    {
        var (line, column, preview) = lineCursor.Get(match.Index);
        return new FindResultRow(number, line, column, match.Index, match.Length, preview, documentId, documentRevision,
            documentName, queryGeneration, documentPath);
    }

    internal sealed class LineCursor(string text)
    {
        private int _scannedTo;
        private int _lineStart;
        private int _lineNumber = 1;

        public (int Line, int Column, string Preview) Get(int offset)
        {
            var (lineNumber, column) = GetPosition(offset);
            var lineEnd = text.IndexOfAny(['\r', '\n'], offset);
            if (lineEnd < 0) lineEnd = text.Length;
            var limit = MaximumDisplayedContextCharacters;
            var lineLength = lineEnd - _lineStart;
            var matchOffset = Math.Clamp(offset - _lineStart, 0, lineLength);
            var start = Math.Max(0, matchOffset - limit / 2);
            if (start + limit > lineLength) start = Math.Max(0, lineLength - limit);
            var end = Math.Min(lineLength, start + limit);
            var abbreviated = start > 0 || end < lineLength;
            if (abbreviated)
            {
                var contentLimit = limit - (start > 0 ? 1 : 0) - (end < lineLength ? 1 : 0);
                end = Math.Min(lineLength, start + contentLimit);
            }
            var preview = text.Substring(_lineStart + start, end - start).Trim();
            if (start > 0) preview = "…" + preview;
            if (end < lineLength) preview += "…";
            return (lineNumber, column, preview.Length == 0 ? "(blank line)" : preview);
        }

        public (int Line, int Column) GetPosition(int offset)
        {
            while (_scannedTo < offset)
            {
                AdvanceLinePosition(text, ref _scannedTo, ref _lineStart, ref _lineNumber);
            }
            return (_lineNumber, Math.Max(1, offset - _lineStart + 1));
        }

        public string GetLineContent(int offset)
        {
            _ = Get(offset);
            var lineEnd = text.IndexOfAny(['\r', '\n'], offset);
            return text[_lineStart..(lineEnd < 0 ? text.Length : lineEnd)];
        }
    }

    private static void AdvanceLinePosition(string text, ref int scannedTo, ref int lineStart, ref int lineNumber)
    {
        if (text[scannedTo] == '\r')
        {
            if (scannedTo + 1 < text.Length && text[scannedTo + 1] == '\n') scannedTo++;
            lineNumber++;
            lineStart = scannedTo + 1;
        }
        else if (text[scannedTo] == '\n')
        {
            lineNumber++;
            lineStart = scannedTo + 1;
        }

        scannedTo++;
    }
}

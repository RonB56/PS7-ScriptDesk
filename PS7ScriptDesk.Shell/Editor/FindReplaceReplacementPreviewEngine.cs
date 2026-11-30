using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace PS7ScriptDesk.Shell.Editor;

internal sealed record FindReplaceReplacementPreview(
    IReadOnlyList<FindReplaceReplacementPreviewRow> Rows,
    Guid? DocumentId,
    long DocumentRevision,
    string DocumentName,
    int TotalMatches,
    bool IsTruncated,
    IReadOnlyList<FindReplaceDocumentVersion>? SourceVersions = null,
    FindReplaceScope Scope = FindReplaceScope.CurrentScript,
    IReadOnlyList<string>? AffectedDocumentNames = null,
    FindReplaceOperation? Operation = null,
    IReadOnlyList<FindReplaceDocumentEditPlan>? EditPlans = null,
    bool CanApplyAll = true,
    string? DocumentPath = null);

internal sealed record FindReplaceDocumentEdit(int Offset, int Length, string MatchedText, string ReplacementText);

internal sealed record FindReplaceDocumentEditPlan(Guid DocumentId, long DocumentRevision, IReadOnlyList<FindReplaceDocumentEdit> Edits);

internal sealed record FindReplaceApplicationResult(bool Success, int AppliedCount, int AppliedDocumentCount, string? Message = null);
internal readonly record struct FindReplacePreviewLimits(int PublishedRows, int Matches, long PlanCharacters);

internal sealed class FindReplaceReplacementPreviewRow : INotifyPropertyChanged
{
    private bool _isSelected = true;

    internal FindReplaceReplacementPreviewRow(int line, int column, int offset, int length, string matchedText, string replacementText, string original, string replacement,
        Guid? documentId = null, long documentRevision = -1, string documentName = "", string? documentPath = null)
    {
        Line = line;
        Column = column;
        Offset = offset;
        Length = length;
        MatchedText = matchedText;
        ReplacementText = replacementText;
        Original = original;
        Replacement = replacement;
        DocumentId = documentId;
        DocumentRevision = documentRevision;
        DocumentName = documentName;
        DocumentPath = documentPath;
    }

    public int Line { get; }
    public int Column { get; }
    public int Offset { get; }
    public int Length { get; }
    public string MatchedText { get; }
    public string ReplacementText { get; }
    public string Original { get; }
    public string Replacement { get; }
    public Guid? DocumentId { get; }
    public long DocumentRevision { get; }
    public string DocumentName { get; }
    public string? DocumentPath { get; }
    public string DocumentToolTip => string.IsNullOrWhiteSpace(DocumentPath) ? DocumentName : $"{DocumentName}{Environment.NewLine}{DocumentPath}";
    public string Location => string.IsNullOrEmpty(DocumentName) ? $"{Line}:{Column}" : $"{DocumentName} · {Line}:{Column}";
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Builds accurate, non-mutating replacement context from the same regex semantics as search.</summary>
internal static class FindReplaceReplacementPreviewEngine
{
    internal static FindReplaceReplacementPreview Build(
        string text,
        FindReplaceOperation operation,
        FindReplaceDocumentSnapshot document,
        CancellationToken cancellationToken,
        FindReplacePreviewLimits limits)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var rows = new List<FindReplaceReplacementPreviewRow>();
        var edits = new List<FindReplaceDocumentEdit>();
        long planCharacters = 0;
        if (operation.ReplaceText.Length > FindReplaceSearchEngine.MaximumReplacementPlanCharacters)
            throw new InvalidOperationException($"The replacement text exceeds {FindReplaceSearchEngine.MaximumReplacementPlanCharacters:N0} characters. Shorten it before previewing.");
        if (string.IsNullOrWhiteSpace(operation.FindText) || text.Length == 0)
            return new FindReplaceReplacementPreview(Array.AsReadOnly(rows.ToArray()), document.DocumentId, document.Revision, document.Name, 0, false,
                document.DocumentId is Guid emptyId ? [new FindReplaceDocumentVersion(emptyId, document.Revision)] : Array.Empty<FindReplaceDocumentVersion>(),
                AffectedDocumentNames: Array.Empty<string>(), DocumentPath: document.FilePath);

        var regex = FindReplaceSearchEngine.BuildRegex(operation.FindText, operation.MatchCase, operation.WholeWord, operation.UseRegex);
        var groupNumbers = regex.GetGroupNumbers();
        var lineCursor = new FindReplaceSearchEngine.LineCursor(text);
        var totalMatches = 0;
        foreach (var match in FindReplaceSearchEngine.EnumerateMatches(regex, text, document.RangeStart, document.RangeLength, cancellationToken))
        {
            if (totalMatches >= limits.Matches)
                throw new InvalidOperationException($"This operation exceeds {FindReplaceSearchEngine.MaximumApplicableReplacements:N0} replacements. Narrow the search before previewing or applying it.");
            var expansionUpperBound = operation.UseRegex
                ? EstimateReplacementLength(regex, groupNumbers, match, operation.ReplaceText, text.Length, cancellationToken)
                : operation.ReplaceText.Length;
            if (planCharacters + match.Length + expansionUpperBound > limits.PlanCharacters)
                throw new InvalidOperationException($"The replacement plan exceeds {FindReplaceSearchEngine.MaximumReplacementPlanCharacters:N0} characters. Narrow the search or shorten the replacement.");
            var replacement = operation.UseRegex ? match.Result(operation.ReplaceText) : operation.ReplaceText;
            cancellationToken.ThrowIfCancellationRequested();
            planCharacters += match.Length + replacement.Length;
            var matchedText = match.Value;
            edits.Add(new FindReplaceDocumentEdit(match.Index, match.Length, matchedText, replacement));
            if (rows.Count < limits.PublishedRows)
            {
                var (line, column) = lineCursor.GetPosition(match.Index);
                var (originalContext, replacementContext) = BuildContexts(text, match, replacement);
                rows.Add(new FindReplaceReplacementPreviewRow(line, column, match.Index, match.Length, matchedText, replacement,
                    originalContext, replacementContext, document.DocumentId, document.Revision, document.Name, document.FilePath));
            }
            totalMatches++;
        }

        var plans = document.DocumentId is Guid editDocumentId
            ? new[] { new FindReplaceDocumentEditPlan(editDocumentId, document.Revision, Array.AsReadOnly(edits.ToArray())) }
            : Array.Empty<FindReplaceDocumentEditPlan>();
        cancellationToken.ThrowIfCancellationRequested();
        return new FindReplaceReplacementPreview(Array.AsReadOnly(rows.ToArray()), document.DocumentId, document.Revision, document.Name, totalMatches,
            totalMatches > rows.Count, document.DocumentId is Guid id ? [new FindReplaceDocumentVersion(id, document.Revision)] : Array.Empty<FindReplaceDocumentVersion>(),
            AffectedDocumentNames: totalMatches > 0 ? [document.Name] : Array.Empty<string>(), EditPlans: plans,
            DocumentPath: document.FilePath);
    }

    internal static long EstimateReplacementLength(Regex regex, int[] groupNumbers, Match match, string replacement,
        int inputLength, CancellationToken cancellationToken = default)
    {
        long length = 0;
        for (var index = 0; index < replacement.Length; index++)
        {
            if ((index & 0xFF) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (replacement[index] != '$' || index + 1 >= replacement.Length)
            {
                length++;
                continue;
            }
            length += EstimateReplacementToken(regex, groupNumbers, match, replacement, inputLength, ref index);
        }
        return length;
    }

    private static long EstimateReplacementToken(Regex regex, int[] groupNumbers, Match match, string replacement, int inputLength, ref int index)
    {
        var dollarIndex = index;
        var token = replacement[++index];
        return token switch
        {
            '$' => 1,
            '&' or '0' => match.Length,
            '`' => match.Index,
            '\'' => inputLength - match.Index - match.Length,
            '_' => inputLength,
            '+' => LastCaptureLength(match),
            '{' => NamedGroupLength(regex, match, replacement, dollarIndex, ref index),
            _ when char.IsAsciiDigit(token) => NumericGroupLength(groupNumbers, match, replacement, dollarIndex, ref index),
            _ => 2
        };
    }

    private static long LastCaptureLength(Match match)
    {
        for (var group = match.Groups.Count - 1; group > 0; group--)
            if (match.Groups[group].Success) return match.Groups[group].Length;
        return 0;
    }

    private static long NamedGroupLength(Regex regex, Match match, string replacement, int dollarIndex, ref int index)
    {
        var close = replacement.IndexOf('}', index + 1);
        if (close < 0)
        {
            var remaining = replacement.Length - dollarIndex;
            index = replacement.Length;
            return remaining;
        }
        var groupName = replacement[(index + 1)..close];
        var groupNumber = regex.GroupNumberFromName(groupName);
        var length = groupNumber >= 0 ? match.Groups[groupNumber].Length : close - dollarIndex + 1;
        index = close;
        return length;
    }

    private static long NumericGroupLength(int[] groupNumbers, Match match, string replacement, int dollarIndex, ref int index)
    {
        var digitStart = index;
        while (index + 1 < replacement.Length && char.IsAsciiDigit(replacement[index + 1])) index++;
        var digits = replacement[digitStart..(index + 1)];
        var hasGroupNumber = int.TryParse(digits, out var groupNumber) && Array.IndexOf(groupNumbers, groupNumber) >= 0;
        return hasGroupNumber ? match.Groups[groupNumber].Length : index - dollarIndex + 1;
    }

    private static (string Original, string Replacement) BuildContexts(string text, Match match, string replacement)
    {
        const int limit = FindReplaceSearchEngine.MaximumDisplayedContextCharacters;
        var lineStart = match.Index == 0 ? 0 : text.LastIndexOfAny(['\r', '\n'], match.Index - 1) + 1;
        var lineEnd = text.IndexOfAny(['\r', '\n'], match.Index);
        if (lineEnd < 0) lineEnd = text.Length;
        var start = Math.Max(lineStart, match.Index - limit / 2);
        var end = Math.Min(lineEnd, Math.Max(match.Index + match.Length, match.Index) + limit / 2);
        var original = text[start..Math.Min(end, start + limit)];
        if (start > lineStart) original = "…" + original[Math.Min(1, original.Length)..];
        if (end < lineEnd && original.Length >= limit) original = original[..(limit - 1)] + "…";

        var prefixStart = Math.Max(start, match.Index - limit / 3);
        var prefix = text[prefixStart..match.Index];
        var suffixStart = Math.Min(lineEnd, match.Index + match.Length);
        var suffixEnd = Math.Min(lineEnd, suffixStart + limit / 3);
        var suffix = text[suffixStart..suffixEnd];
        var remaining = Math.Max(0, limit - prefix.Length - suffix.Length - 2);
        var replacementPart = replacement.Length <= remaining ? replacement : replacement[..Math.Max(0, remaining - 1)] + "…";
        var display = prefix + replacementPart + suffix;
        if (display.Length > limit) display = display[..(limit - 1)] + "…";
        else if (prefixStart > lineStart) display = "…" + display[Math.Min(1, display.Length)..];
        if (suffixEnd < lineEnd && display.Length >= limit) display = display[..(limit - 1)] + "…";
        return (original, display);
    }
}

using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;
using System.Windows;
using System.Windows.Media;

namespace PS7ScriptDesk.Shell.Editor;

/// <summary>Paints search matches without changing document text or AvalonEdit selections.</summary>
internal sealed class FindReplaceHighlightTransformer : DocumentColorizingTransformer
{
    private IReadOnlyList<FindReplaceHighlightRange> _ranges = Array.Empty<FindReplaceHighlightRange>();
    private int _activeOffset = -1;

    internal IReadOnlyList<FindReplaceHighlightRange> Ranges => _ranges;
    internal int ActiveOffset => _activeOffset;

    internal void Update(IEnumerable<FindReplaceHighlightRange> ranges, int activeOffset)
    {
        _ranges = ranges.Where(range => range.Length > 0).OrderBy(range => range.Offset).ToArray();
        _activeOffset = activeOffset;
    }

    internal void SetActiveOffset(int activeOffset) => _activeOffset = activeOffset;

    protected override void ColorizeLine(DocumentLine line)
    {
        var start = line.Offset;
        var end = line.EndOffset;
        foreach (var range in _ranges)
        {
            if (range.Offset >= end) break;
            var rangeEnd = range.Offset + range.Length;
            if (rangeEnd <= start) continue;

            var from = Math.Max(start, range.Offset);
            var to = Math.Min(end, rangeEnd);
            if (to <= from) continue;
            var isActive = range.Offset == _activeOffset;
            ChangeLinePart(from, to, element => element.TextRunProperties.SetBackgroundBrush(ResolveBrush(isActive)));
        }
    }

    internal static Brush ResolveBrush(bool active)
    {
        var key = active ? "Theme.FindReplace.Highlight.Active" : "Theme.FindReplace.Highlight.Match";
        if (System.Windows.Application.Current?.TryFindResource(key) is Brush brush)
        {
            return brush;
        }
        return active ? SystemColors.HighlightBrush : SystemColors.InactiveSelectionHighlightBrush;
    }
}

internal sealed record FindReplaceHighlightRange(int Offset, int Length);

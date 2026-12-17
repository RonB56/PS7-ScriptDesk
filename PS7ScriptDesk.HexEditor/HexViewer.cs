using System.IO;
using System.Text;

using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace PS7ScriptDesk.HexEditor;

public static class HexOffsetParser
{
    public static bool TryParse(string? input, out long offset, out string error)
    {
        offset = 0;
        error = "";
        var value = input?.Trim() ?? "";
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) value = value[2..];
        if (value.Length == 0 || value.Length > 16 || value.Any(character => !Uri.IsHexDigit(character)))
        {
            error = "Enter a hexadecimal offset, for example 0x12AF.";
            return false;
        }
        if (!long.TryParse(value, System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out offset) || offset < 0)
        {
            error = "The offset is outside the supported 64-bit range.";
            return false;
        }
        return true;
    }
}

public sealed class HexRowSelection : INotifyPropertyChanged
{
    private int _selectedByteIndex = -1;
    private bool _isSelected;
    private string _activeNibble = "None";
    public int SelectedByteIndex { get => _selectedByteIndex; set { if (_selectedByteIndex == value) return; _selectedByteIndex = value; OnPropertyChanged(); OnPropertyChanged(nameof(SelectionLeft)); OnPropertyChanged(nameof(SelectionOpacity)); OnPropertyChanged(nameof(ActiveNibbleLeft)); OnPropertyChanged(nameof(ActiveNibbleOpacity)); } }
    public bool IsSelected { get => _isSelected; set { if (_isSelected == value) return; _isSelected = value; OnPropertyChanged(); } }
    public string ActiveNibble { get => _activeNibble; set { if (string.Equals(_activeNibble, value, StringComparison.Ordinal)) return; _activeNibble = value; OnPropertyChanged(); OnPropertyChanged(nameof(ActiveNibbleTop)); OnPropertyChanged(nameof(ActiveNibbleOpacity)); } }
    public double CellWidthDip { get; set; } = 10;
    public double SelectionLeft => SelectedByteIndex < 0 ? 0 : SelectedByteIndex * CellWidthDip;
    public double SelectionOpacity => SelectedByteIndex < 0 ? 0 : 0.10;
    public double ActiveNibbleLeft => SelectionLeft;
    public double ActiveNibbleTop => string.Equals(ActiveNibble, "Low", StringComparison.Ordinal) ? 36 : 18;
    public double ActiveNibbleOpacity => SelectedByteIndex >= 0 && !string.Equals(ActiveNibble, "None", StringComparison.Ordinal) ? 0.70 : 0;
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) => PropertyChanged?.Invoke(this, new(propertyName));
}

public sealed record HexRow(long Offset, IReadOnlyList<byte> Bytes, string OffsetText, string Characters, string HighNibbles, string LowNibbles)
{
    public string GutterText { get; init; } = "";
    public bool IsTargetRow { get; init; }
    public int BytesPerRow { get; init; } = HexRowBuilder.DefaultBytesPerRow;
    public long PhysicalLineStartOffset { get; init; }
    public bool IsPhysicalLineStart { get; init; } = true;
    public bool IsModified { get; init; }
    public bool IsSelected { get; init; }
    public int SelectedByteIndex { get; init; } = -1;
    public double CellWidthDip { get; init; } = 10;
    public string ActiveNibble { get; init; } = "None";
    public HexRowSelection Selection { get; init; } = new();
    public double SelectionLeft => SelectedByteIndex < 0 ? 0 : SelectedByteIndex * CellWidthDip;
    public double SelectionWidth => CellWidthDip;
    public double SelectionOpacity => SelectedByteIndex < 0 ? 0 : 0.10;
    public double ActiveNibbleLeft => SelectionLeft;
    public double ActiveNibbleTop => string.Equals(ActiveNibble, "Low", StringComparison.Ordinal) ? 36 : 18;
    public double ActiveNibbleOpacity => SelectedByteIndex >= 0 && !string.Equals(ActiveNibble, "None", StringComparison.Ordinal) ? 0.70 : 0;
}

public enum HexHitLine { Character, HighNibble, LowNibble }
public readonly record struct HexHitTestResult(int ByteIndex, HexHitLine Line);

public static class HexHitTesting
{
    public static bool TryResolve(double x, double y, double byteColumnLeft, double cellWidth, double lineHeight, int byteCount, out HexHitTestResult result)
    {
        result = default;
        if (double.IsNaN(x) || double.IsNaN(y) || cellWidth <= 0 || lineHeight <= 0 || x < byteColumnLeft || y < 0) return false;
        var byteIndex = (int)Math.Floor((x - byteColumnLeft) / cellWidth);
        var lineIndex = (int)Math.Floor(y / lineHeight);
        if (byteIndex < 0 || byteIndex >= byteCount || lineIndex is < 0 or > 2) return false;
        result = new(byteIndex, (HexHitLine)lineIndex);
        return true;
    }
}

public enum HexNavigationKey { Left, Right, Up, Down, Tab, ShiftTab }
public enum HexNavigationNibble { High, Low }
public readonly record struct HexNavigationResult(long ByteIndex, HexNavigationNibble Nibble);
public enum HexNavigationCell { Character, HighNibble, LowNibble }
public readonly record struct HexCellNavigationResult(long ByteIndex, HexNavigationCell Cell);

public static class HexEditorNavigation
{
    public static bool TryMove(HexNavigationKey key, long byteIndex, HexNavigationNibble nibble, long byteCount, out HexNavigationResult result)
    {
        result = new(byteIndex, nibble);
        if (byteIndex < 0 || byteIndex >= byteCount) return false;
        if (key is HexNavigationKey.Up or HexNavigationKey.Down)
        {
            result = new(byteIndex, key == HexNavigationKey.Up ? HexNavigationNibble.High : HexNavigationNibble.Low);
            return true;
        }
        var delta = key is HexNavigationKey.Left or HexNavigationKey.ShiftTab ? -1 : 1;
        var next = byteIndex + delta;
        if (next < 0 || next >= byteCount) return false;
        result = new(next, nibble);
        return true;
    }

    public static bool TryMove(HexNavigationKey key, long byteIndex, HexNavigationCell cell, long byteCount, out HexCellNavigationResult result)
    {
        result = new(byteIndex, cell);
        if (byteIndex < 0 || byteIndex >= byteCount) return false;
        if (key is HexNavigationKey.Up or HexNavigationKey.Down)
        {
            result = new(byteIndex, key == HexNavigationKey.Up
                ? cell switch { HexNavigationCell.LowNibble => HexNavigationCell.HighNibble, _ => HexNavigationCell.Character }
                : cell switch { HexNavigationCell.Character => HexNavigationCell.HighNibble, _ => HexNavigationCell.LowNibble });
            return true;
        }
        var delta = key is HexNavigationKey.Left or HexNavigationKey.ShiftTab ? -1 : 1;
        var next = byteIndex + delta;
        if (next < 0 || next >= byteCount) return false;
        result = new(next, cell);
        return true;
    }
}

public static class HexRowBuilder
{
    public const int DefaultBytesPerRow = 16;
    public const int BytesPerRow = DefaultBytesPerRow;

    public static HexRow Build(ReadOnlySpan<byte> bytes, long offset) => Build(bytes, offset, DefaultBytesPerRow);

    public static HexRow Build(ReadOnlySpan<byte> bytes, long offset, int bytesPerRow)
    {
        if (bytesPerRow < 1) throw new ArgumentOutOfRangeException(nameof(bytesPerRow));
        var actual = Math.Min(bytes.Length, bytesPerRow);
        var copied = bytes[..actual].ToArray();
        var characters = new StringBuilder(bytesPerRow);
        var high = new StringBuilder(bytesPerRow);
        var low = new StringBuilder(bytesPerRow);
        for (var index = 0; index < actual; index++)
        {
            var value = bytes[index];
            characters.Append(value is >= 0x20 and <= 0x7E ? (char)value : '·');
            high.Append((value >> 4).ToString("X1"));
            low.Append((value & 0x0F).ToString("X1"));
        }
        return new HexRow(offset, copied, FormatOffset(offset), characters.ToString(), high.ToString(), low.ToString()) with { BytesPerRow = bytesPerRow, PhysicalLineStartOffset = offset };
    }

    public static string FormatOffset(long offset) => offset <= uint.MaxValue ? offset.ToString("X8") : offset.ToString("X16");
}

public static class HexLineLayout
{
    public static IReadOnlyList<long> BuildLineOffsets(ReadOnlySpan<byte> bytes, long startOffset, string? encodingName = null, string? endianness = null)
    {
        var offsets = new List<long>();
        if (bytes.Length == 0) return offsets;
        var unitWidth = string.Equals(encodingName, "UTF-16", StringComparison.OrdinalIgnoreCase) ? 2 : string.Equals(encodingName, "UTF-32", StringComparison.OrdinalIgnoreCase) ? 4 : 1;
        var lineStart = 0;
        for (var position = 0; position < bytes.Length;)
        {
            var terminatorLength = GetTerminatorLength(bytes[position..], encodingName, endianness);
            if (terminatorLength == 0)
            {
                position += Math.Min(unitWidth, bytes.Length - position);
                continue;
            }

            offsets.Add(startOffset + lineStart);
            position += terminatorLength;
            lineStart = position;
        }

        if (lineStart < bytes.Length) offsets.Add(startOffset + lineStart);
        return offsets;
    }

    public static IReadOnlyList<long> BuildRowOffsets(ReadOnlySpan<byte> bytes, long startOffset, int maxBytesPerRow, bool lineAware, string? encodingName = null, string? endianness = null)
        => BuildRows(bytes, startOffset, maxBytesPerRow, lineAware, encodingName, endianness).Select(row => row.Offset).ToArray();

    public static IReadOnlyList<HexRow> BuildRows(ReadOnlySpan<byte> bytes, long startOffset, int maxBytesPerRow, bool lineAware, string? encodingName = null, string? endianness = null)
    {
        if (maxBytesPerRow < 1) throw new ArgumentOutOfRangeException(nameof(maxBytesPerRow));
        if (!lineAware) return BuildWidthRows(bytes, startOffset, maxBytesPerRow);
        var rows = new List<HexRow>();
        var position = 0;
        var physicalLineStart = startOffset;
        while (position < bytes.Length)
        {
            var rowStart = position;
            var rowLineStart = physicalLineStart;
            var consumed = 0;
            var endedLine = false;
            while (position < bytes.Length && consumed < maxBytesPerRow)
            {
                var terminatorLength = GetTerminatorLength(bytes[position..], encodingName, endianness);
                var available = Math.Min(terminatorLength == 0 ? 1 : terminatorLength, bytes.Length - position);
                var take = Math.Min(available, maxBytesPerRow - consumed);
                position += take;
                consumed += take;
                if (terminatorLength != 0 && take == terminatorLength)
                {
                    physicalLineStart = startOffset + position;
                    endedLine = true;
                    break;
                }
            }
            var row = HexRowBuilder.Build(bytes[rowStart..position], startOffset + rowStart, maxBytesPerRow) with
            {
                PhysicalLineStartOffset = rowLineStart,
                IsPhysicalLineStart = startOffset + rowStart == rowLineStart
            };
            rows.Add(row);
            if (endedLine && position < bytes.Length) physicalLineStart = startOffset + position;
        }
        return rows;
    }

    public static int FindLastTerminatorEnd(ReadOnlySpan<byte> bytes, string? encodingName, string? endianness)
    {
        for (var index = bytes.Length - 1; index >= 0; index--)
        {
            var length = GetTerminatorLength(bytes[index..], encodingName, endianness);
            if (length != 0 && index + length <= bytes.Length) return index + length;
        }
        return -1;
    }

    private static IReadOnlyList<HexRow> BuildWidthRows(ReadOnlySpan<byte> bytes, long startOffset, int bytesPerRow)
    {
        var rows = new List<HexRow>();
        for (var index = 0; index < bytes.Length; index += bytesPerRow)
        {
            var length = Math.Min(bytesPerRow, bytes.Length - index);
            rows.Add(HexRowBuilder.Build(bytes[index..(index + length)], startOffset + index, bytesPerRow));
        }
        return rows;
    }

    private static int GetTerminatorLength(ReadOnlySpan<byte> bytes, string? encodingName, string? endianness)
    {
        var littleEndian = string.Equals(endianness, "Little-endian", StringComparison.OrdinalIgnoreCase);
        if (string.Equals(encodingName, "UTF-16", StringComparison.OrdinalIgnoreCase))
        {
            if (bytes.Length >= 4 && IsUnit(bytes, 0x0D, littleEndian) && IsUnit(bytes[2..], 0x0A, littleEndian)) return 4;
            if (bytes.Length >= 2 && (IsUnit(bytes, 0x0D, littleEndian) || IsUnit(bytes, 0x0A, littleEndian))) return 2;
            return 0;
        }
        if (string.Equals(encodingName, "UTF-32", StringComparison.OrdinalIgnoreCase))
        {
            if (bytes.Length >= 8 && IsScalar(bytes, 0x0D, littleEndian) && IsScalar(bytes[4..], 0x0A, littleEndian)) return 8;
            if (bytes.Length >= 4 && (IsScalar(bytes, 0x0D, littleEndian) || IsScalar(bytes, 0x0A, littleEndian))) return 4;
            return 0;
        }
        if (bytes.Length >= 2 && bytes[0] == 0x0D && bytes[1] == 0x0A) return 2;
        return bytes.Length > 0 && (bytes[0] == 0x0D || bytes[0] == 0x0A) ? 1 : 0;
    }

    private static bool IsUnit(ReadOnlySpan<byte> bytes, int value, bool littleEndian) => bytes.Length >= 2 && (littleEndian ? bytes[0] | bytes[1] << 8 : bytes[0] << 8 | bytes[1]) == value;
    private static bool IsScalar(ReadOnlySpan<byte> bytes, int value, bool littleEndian) => bytes.Length >= 4 && (littleEndian ? bytes[0] | bytes[1] << 8 | bytes[2] << 16 | bytes[3] << 24 : bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3]) == value;
}

public static class HexViewerLayout
{
    public const int MinimumBytesPerRow = 1;
    public const int MaximumBytesPerRow = 512;
    public const int MinimumZoomPercent = 50;
    public const int MaximumZoomPercent = 300;
    public const int ZoomStepPercent = 10;

    public static int CalculateBytesPerRow(double viewportWidthDip, double offsetColumnWidthDip, double byteColumnWidthDip, double horizontalPaddingDip, double dpiScale = 1)
    {
        _ = dpiScale; // WPF measurements are device-independent pixels; PixelsPerDip is used when measuring the font.
        if (double.IsNaN(viewportWidthDip) || double.IsInfinity(viewportWidthDip) || viewportWidthDip <= 0) return MinimumBytesPerRow;
        if (double.IsNaN(offsetColumnWidthDip) || double.IsInfinity(offsetColumnWidthDip) || offsetColumnWidthDip < 0) offsetColumnWidthDip = 0;
        if (double.IsNaN(horizontalPaddingDip) || double.IsInfinity(horizontalPaddingDip) || horizontalPaddingDip < 0) horizontalPaddingDip = 0;
        if (double.IsNaN(byteColumnWidthDip) || double.IsInfinity(byteColumnWidthDip) || byteColumnWidthDip <= 0) return MinimumBytesPerRow;
        var usableWidth = Math.Max(0, viewportWidthDip - offsetColumnWidthDip - horizontalPaddingDip);
        return Math.Clamp((int)Math.Floor(usableWidth / byteColumnWidthDip), MinimumBytesPerRow, MaximumBytesPerRow);
    }

    public static long RowStartOffset(long offset, int bytesPerRow)
    {
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (bytesPerRow < 1) throw new ArgumentOutOfRangeException(nameof(bytesPerRow));
        return offset / bytesPerRow * bytesPerRow;
    }

    public static long RowIndexForOffset(long offset, int bytesPerRow) => RowStartOffset(offset, bytesPerRow) / bytesPerRow;

    public static int ClampZoom(int zoomPercent) => Math.Clamp(zoomPercent, MinimumZoomPercent, MaximumZoomPercent);
}

public sealed class RawBytePageSource
{
    public const int PageSizeBytes = 64 * 1024;
    public string FilePath { get; }
    public long Length { get; }

    public RawBytePageSource(string filePath)
    {
        FilePath = filePath;
        Length = new FileInfo(filePath).Length;
    }

    public async Task<byte[]> ReadRangeAsync(long offset, int count, CancellationToken cancellationToken = default)
    {
        if (offset < 0 || offset > Length) throw new ArgumentOutOfRangeException(nameof(offset));
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (count == 0 || offset == Length) return [];
        var requested = (int)Math.Min(count, Length - offset);
        await using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, PageSizeBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
        stream.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[requested];
        var read = 0;
        while (read < requested)
        {
            var amount = await stream.ReadAsync(buffer.AsMemory(read, requested - read), cancellationToken).ConfigureAwait(false);
            if (amount == 0) break;
            read += amount;
        }
        return read == buffer.Length ? buffer : buffer[..read];
    }
}

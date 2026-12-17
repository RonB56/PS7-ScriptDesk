using System.IO;
using System.Collections.ObjectModel;

namespace PS7ScriptDesk.HexEditor;

public sealed record HexFileSnapshot(string FullPath, long Length, long LastWriteUtcTicks)
{
    public static HexFileSnapshot Capture(string path)
    {
        var info = new FileInfo(path);
        return new(Path.GetFullPath(path), info.Length, info.LastWriteTimeUtc.Ticks);
    }
}

public sealed record ByteEditEntry(byte Original, byte Current);
public sealed record ByteEditTransaction(long Offset, byte Original, byte Before, byte After);

public sealed class ByteEditSession
{
    private readonly Dictionary<long, ByteEditEntry> _changes = [];
    private readonly Stack<ByteEditTransaction> _undo = [];
    private readonly Stack<ByteEditTransaction> _redo = [];

    public IReadOnlyDictionary<long, ByteEditEntry> Changes => new ReadOnlyDictionary<long, ByteEditEntry>(_changes);
    public int ModifiedCount => _changes.Count;
    public bool IsDirty => _changes.Count != 0;
    public byte GetByte(long offset, byte underlying) => _changes.TryGetValue(offset, out var edit) ? edit.Current : underlying;

    public void PreviewByte(long offset, byte underlying, byte current)
    {
        var original = _changes.TryGetValue(offset, out var existing) ? existing.Original : underlying;
        SetCurrent(offset, original, current);
    }

    public bool CommitByte(long offset, byte underlying, byte before, byte after)
    {
        var original = _changes.TryGetValue(offset, out var existing) ? existing.Original : underlying;
        SetCurrent(offset, original, after);
        if (before == after) return false;
        _undo.Push(new ByteEditTransaction(offset, original, before, after));
        _redo.Clear();
        return true;
    }

    public void RestoreByte(long offset, byte underlying, byte value)
    {
        var original = _changes.TryGetValue(offset, out var existing) ? existing.Original : underlying;
        SetCurrent(offset, original, value);
    }

    public bool Undo()
    {
        if (!_undo.TryPop(out var transaction)) return false;
        SetCurrent(transaction.Offset, transaction.Original, transaction.Before);
        _redo.Push(transaction);
        return true;
    }

    public bool Redo()
    {
        if (!_redo.TryPop(out var transaction)) return false;
        SetCurrent(transaction.Offset, transaction.Original, transaction.After);
        _undo.Push(transaction);
        return true;
    }

    public void ResetAfterSave()
    {
        _changes.Clear();
        _undo.Clear();
        _redo.Clear();
    }

    private void SetCurrent(long offset, byte original, byte current)
    {
        if (original == current) _changes.Remove(offset);
        else _changes[offset] = new ByteEditEntry(original, current);
    }
}

public sealed class ExternalFileChangedException : IOException
{
    public ExternalFileChangedException(string message) : base(message) { }
}

public static class HexFileSaveService
{
    private const int CopyBufferSize = 64 * 1024;

    public static async Task<HexFileSnapshot> SaveAsync(string path, HexFileSnapshot openedSnapshot, ByteEditSession session, CancellationToken cancellationToken = default)
    {
        EnsureSnapshot(path, openedSnapshot);
        if (!session.IsDirty) return HexFileSnapshot.Capture(path);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, CopyBufferSize, FileOptions.Asynchronous | FileOptions.WriteThrough);
        EnsureSnapshot(path, openedSnapshot, stream.Length);
        foreach (var range in GroupRanges(session.Changes))
        {
            cancellationToken.ThrowIfCancellationRequested();
            stream.Seek(range.Start, SeekOrigin.Begin);
            await stream.WriteAsync(range.Bytes, cancellationToken).ConfigureAwait(false);
        }
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (stream.Length != openedSnapshot.Length) throw new ExternalFileChangedException("The file length changed while saving.");
        session.ResetAfterSave();
        return HexFileSnapshot.Capture(path);
    }

    public static async Task SaveAsAsync(string sourcePath, HexFileSnapshot openedSnapshot, ByteEditSession session, string destinationPath, CancellationToken cancellationToken = default)
    {
        EnsureSnapshot(sourcePath, openedSnapshot);
        if (string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(destinationPath), StringComparison.OrdinalIgnoreCase)) throw new IOException("Save As requires a different destination file.");
        await using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var destination = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[CopyBufferSize];
        long position = 0;
        while (position < source.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, source.Length - position)), cancellationToken).ConfigureAwait(false);
            if (count == 0) break;
            foreach (var change in session.Changes)
                if (change.Key >= position && change.Key < position + count) buffer[(int)(change.Key - position)] = change.Value.Current;
            await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            position += count;
        }
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void EnsureSnapshot(string path, HexFileSnapshot expected, long? openedLength = null)
    {
        var current = HexFileSnapshot.Capture(path);
        if (!string.Equals(current.FullPath, expected.FullPath, StringComparison.OrdinalIgnoreCase) || current.Length != expected.Length || current.LastWriteUtcTicks != expected.LastWriteUtcTicks || openedLength is long length && length != expected.Length)
            throw new ExternalFileChangedException("The file changed outside EncodeID after it was opened. Save was stopped to avoid overwriting newer data.");
    }

    private static IEnumerable<(long Start, byte[] Bytes)> GroupRanges(IReadOnlyDictionary<long, ByteEditEntry> changes)
    {
        var ordered = changes.OrderBy(pair => pair.Key).ToArray();
        for (var index = 0; index < ordered.Length;)
        {
            var start = ordered[index].Key;
            var bytes = new List<byte> { ordered[index].Value.Current };
            var next = start + 1;
            index++;
            while (index < ordered.Length && ordered[index].Key == next)
            {
                bytes.Add(ordered[index].Value.Current);
                next++;
                index++;
            }
            yield return (start, bytes.ToArray());
        }
    }
}

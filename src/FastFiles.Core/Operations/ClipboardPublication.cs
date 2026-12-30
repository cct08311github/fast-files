namespace FastFiles.Core.Operations;

public enum ClipboardPublication
{
    /// <summary>FastFiles did not change the clipboard. Another application may have done so.</summary>
    Unchanged,
    /// <summary>Clearing was successful or uncertain. Warn against pasting: even the full file list may be available.</summary>
    Unconfirmed,
    /// <summary>All formats were verified, the clipboard was closed and the selection is available.</summary>
    Published,
}

public sealed partial class PasteTicket
{
    /// <summary>Immediate data only. A successful Send transfers ownership of that block to the clipboard.</summary>
    public interface IClipboard
    {
        uint Sequence { get; }
        nint Owner { get; }
        int Count { get; }
        uint Register(string name);
        bool Open(nint owner);
        bool Empty();
        bool Close();
        nint Allocate(ReadOnlySpan<byte> value);
        bool Send(uint format, nint block);
        bool Check(uint format, ReadOnlySpan<byte> value);
        void Free(nint block);
    }

    private sealed class Part(uint format, byte[] bytes)
    {
        public readonly uint Format = format;
        public readonly byte[] Bytes = bytes;
        public nint Block;
    }

    private int _started;

    private bool Pending
    {
        get { lock (_gate) return !_ended && _sequence == 0; }
    }

    public ClipboardPublication Publish(IClipboard board, DiagnosticEvents? reports = null)
    {
        var changed = false;
        try
        {
            if (Interlocked.Exchange(ref _started, 1) == 0 && Pending
                && Seal(Exchange(board, _previous, publish: true, out changed))) return ClipboardPublication.Published;
        }
        catch (Exception error) { reports?.Report(DiagnosticStage.Clipboard, error); }
        Forget();
        return changed ? ClipboardPublication.Unconfirmed : ClipboardPublication.Unchanged;
    }

    public FileOperations.PasteSelection? Read(IClipboard board, nint owner, DiagnosticEvents? reports = null)
    {
        try
        {
            var before = board.Sequence;
            if (Matches(owner, before) && board.Owner == owner)
                return Take(Exchange(board, before, publish: false, out _));
        }
        catch (Exception error) { reports?.Report(DiagnosticStage.Clipboard, error); }
        Forget();
        return null;
    }

    private Evidence Exchange(IClipboard board, uint before, bool publish, out bool changed)
    {
        changed = false;
        const uint fileDrop = 15;
        var marker = board.Register("FastFiles.PaneSelection.1");
        if (marker == 0) return default;
        var parts = new List<Part> { new(marker, Marker.ToByteArray()) };
        uint sequence;
        bool closed;
        try
        {
            if (_saved.Kind == OperationKind.Copy)
            {
                var effect = board.Register("Preferred DropEffect");
                if (effect == 0) return default;
                parts.Add(new(effect, [1, 0, 0, 0])); // DROPEFFECT_COPY only
                parts.Add(new(fileDrop, FileDrop())); // Always publish the paths last.
            }
            if (publish)
                foreach (var part in parts)
                    if ((part.Block = board.Allocate(part.Bytes)) == 0) return default;
            if (!board.Open(_owner)) return default;
            try
            {
                if (board.Sequence != before) return default;
                if (publish)
                {
                    if (!Pending) return default;
                    // If Empty throws, its effect is unknown. A definite refusal leaves the old data alone.
                    changed = true;
                    if (!board.Empty()) { changed = false; return default; }
                    foreach (var part in parts)
                    {
                        if (!Pending || board.Owner != _owner || !board.Send(part.Format, part.Block)) return default;
                        part.Block = 0;
                    }
                }
                sequence = board.Sequence;
                if (sequence == 0 || !publish && sequence != before || board.Owner != _owner
                    || board.Count != parts.Count || !parts.All(part => board.Check(part.Format, part.Bytes))
                    || board.Sequence != sequence) return default;
            }
            finally { closed = board.Close(); }
        }
        finally
        {
            foreach (var part in parts)
            {
                Array.Clear(part.Bytes);
                if (part.Block != 0) board.Free(part.Block);
            }
        }
        // No rollback. Someone else may own the clipboard as soon as it closes.
        return closed && board.Owner == _owner ? new(_owner, sequence, board.Sequence, Marker) : default;
    }
}

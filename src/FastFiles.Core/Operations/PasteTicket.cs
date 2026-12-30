using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;

namespace FastFiles.Core.Operations;

/// <summary>One publication of one captured selection. No paths or actions are ever imported from the clipboard.</summary>
public sealed partial class PasteTicket
{
    /// <summary>The sequence while the clipboard was open and immediately after closing it must agree.</summary>
    internal readonly record struct Evidence(nint Owner, uint Sequence, uint Closed, Guid Marker);

    // Reissuing a consumed cut would give the same capture a second life. Never keep a capture alive for this check.
    private static readonly ConditionalWeakTable<FileOperations.PasteSelection, object> Issued = new();
    private readonly FileOperations.PasteSelection _saved;
    private readonly Lock _gate = new();
    private readonly nint _owner;
    private readonly uint _previous;
    private uint _sequence;
    private bool _ended;

    private PasteTicket(FileOperations.PasteSelection saved, nint owner, uint previous) =>
        (_saved, _owner, _previous) = (saved, owner, previous);

    /// <summary>Remember the exact selection and clipboard version before the worker opens any source.</summary>
    public static Request? Begin(OperationKind kind, Selection? items, nint owner, uint sequence) =>
        kind is OperationKind.Copy or OperationKind.Move && items is { Drop: null } && owner != 0 && sequence != 0
            ? new Request(kind, items, owner, sequence) : null;

    public sealed class Request
    {
        private readonly OperationKind _kind;
        private readonly Selection _items;
        private readonly nint _owner;
        private readonly uint _sequence;
        private int _ended;

        internal Request(OperationKind kind, Selection items, nint owner, uint sequence) =>
            (_kind, _items, _owner, _sequence) = (kind, items, owner, sequence);

        public void Forget() => Interlocked.Exchange(ref _ended, 1);

        public PasteTicket? Complete(FileOperations.PasteSelection saved, nint owner, uint sequence)
        {
            if (Interlocked.Exchange(ref _ended, 1) != 0 || _owner != owner || _sequence != sequence
                || _kind != saved.Kind || !ReferenceEquals(_items, saved.Items) || !CanPublish(saved)
                || !Issued.TryAdd(saved, new object())) return null;
            return new PasteTicket(saved, owner, sequence);
        }
    }

    internal Guid Marker { get; } = Guid.NewGuid();

    /// <summary>A cut never exports names. A copy is all or nothing, including the names Explorer can represent.</summary>
    private static bool CanPublish(FileOperations.PasteSelection saved)
    {
        var items = saved.Items;
        if (saved.Kind == OperationKind.Copy)
        {
            var folder = items.Folder;
            if (!PreviewFile.LocalPath(folder) || folder.Contains('/') || !CopyText.IsSafe(folder)
                || items.Items.Count is 0 or > Launching.MenuLimit) return false;
            var prefix = folder.TrimEnd('\\').Length + 1;
            foreach (var entry in items.Items)
                if (entry.HasCaseTwin || !PreviewFile.Ordinary(entry.Attributes) || !Launching.CanSendName(entry.Name)
                    || !CopyText.IsSafe(entry.Name) || prefix + entry.Name.Length >= 260) return false;
        }
        return saved.Kind is OperationKind.Copy or OperationKind.Move;
    }

    /// <summary>CF_HDROP: a DROPFILES header followed by just the chosen UTF-16 names and an extra terminator.</summary>
    internal byte[] FileDrop()
    {
        if (_saved.Kind != OperationKind.Copy) return [];
        var items = _saved.Items;
        var prefix = items.Folder.TrimEnd('\\') + '\\';
        const int header = 20;
        var size = items.Items.Sum(item => prefix.Length + item.Name.Length + 1) + 1;
        var bytes = new byte[header + 2 * size];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, header);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 1); // fWide
        var next = header;
        foreach (var item in items.Items)
        {
            next += Encoding.Unicode.GetBytes(prefix, bytes.AsSpan(next));
            next += Encoding.Unicode.GetBytes(item.Name, bytes.AsSpan(next)) + 2;
        }
        return bytes;
    }

    private bool Stable(nint owner, Evidence seen) => owner != 0 && owner == seen.Owner && seen.Marker == Marker
        && seen.Sequence != 0 && seen.Sequence == seen.Closed;

    internal bool Seal(Evidence seen)
    {
        lock (_gate)
        {
            if (!_ended && _sequence == 0 && seen.Sequence > _previous && Stable(_owner, seen))
            {
                _sequence = seen.Sequence;
                return true;
            }
            _ended = true;
            return false;
        }
    }

    /// <summary>Reject a foreign or changed clipboard before asking Windows for any data.</summary>
    internal bool Matches(nint owner, uint sequence)
    {
        lock (_gate)
        {
            if (!_ended && _sequence != 0 && _sequence == sequence && owner == _owner) return true;
            _ended = true;
            return false;
        }
    }

    /// <summary>Returns only the original selection. Even a cancelled paste needs another cut.</summary>
    internal FileOperations.PasteSelection? Take(Evidence seen)
    {
        lock (_gate)
        {
            if (!_ended && _sequence == seen.Sequence && Stable(_owner, seen))
            {
                _ended = _saved.Kind == OperationKind.Move;
                return _saved;
            }
            _ended = true;
            return null;
        }
    }

    public void Forget()
    {
        lock (_gate) _ended = true;
    }
}

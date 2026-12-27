using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace FastFiles.Core.Operations;

/// <summary>Find the requested rows by exact spelling, retaining no other names. Scan to the end for case twins.</summary>
internal sealed class DropRows
{
    private readonly Dictionary<string, int> _places;
    private readonly ExplorerDrop _drop;
    private readonly FileEntry[] _rows;
    private int _remaining;
    private bool _failed;

    internal DropRows(ExplorerDrop drop)
    {
        _drop = drop;
        _rows = new FileEntry[drop.Names.Length];
        _remaining = _rows.Length;
        _places = new(_remaining, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < _remaining; i++) _places.Add(drop.Names[i], i);
    }

    [SupportedOSPlatform("windows")]
    internal static FileEntry[]? Read(FixedDirectory folder, ExplorerDrop drop, CancellationToken stop)
    {
        if (folder.Folder != drop.Folder || stop.IsCancellationRequested) return null;
        var scan = new DropRows(drop);
        var page = new long[65536 / sizeof(long)];
        var kind = Native.FileFullDirectoryRestartInfo;
        while (DirectoryEntries.ReadPage(folder.Handle, page, kind))
        {
            if (!scan.Add(MemoryMarshal.AsBytes(page.AsSpan()), stop)) return null;
            kind = Native.FileFullDirectoryInfo;
        }
        return !stop.IsCancellationRequested && folder.Current() ? scan.Finish() : null;
    }

    // Each page must be complete. Finishing early would miss a differently spelt twin on a later page.
    internal bool Add(ReadOnlySpan<byte> page, CancellationToken stop)
    {
        if (_failed) return false;
        _failed = true;
        var lookup = _places.GetAlternateLookup<ReadOnlySpan<char>>();
        while (true)
        {
            if (stop.IsCancellationRequested || !DirectoryEntries.TryEntry(page, out var bytes, out var next)) return false;
            var name = MemoryMarshal.Cast<byte, char>(page.Slice(DirectoryEntries.NameOffset, bytes));
            if (lookup.TryGetValue(name, out var i))
            {
                var text = _drop.Names[i];
                if (_rows[i].Name is not null || !name.SequenceEqual(text)) return false;
                var size = BinaryPrimitives.ReadInt64LittleEndian(page[40..]);
                var attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(page[56..]);
                var written = ItemStamp.Ticks(BinaryPrimitives.ReadInt64LittleEndian(page[24..]));
                var created = ItemStamp.Ticks(BinaryPrimitives.ReadInt64LittleEndian(page[8..]));
                if (size < 0 || written <= ItemStamp.Ticks(0) || created <= ItemStamp.Ticks(0)
                    || !PreviewFile.Ordinary(attributes) || (attributes & (FileAttributes.Directory | FileAttributes.Encrypted)) != 0)
                    return false;
                _rows[i] = new FileEntry(text, size, written, attributes) { Created = created };
                _remaining--;
            }
            if (next == 0) break;
            page = page[next..];
        }
        _failed = false;
        return true;
    }

    internal FileEntry[]? Finish()
    {
        if (_failed || _remaining != 0) return null;
        _failed = true;
        return _rows;
    }
}

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FastFiles.Core.Operations;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.Core;

/// <summary>One search directory. No row is usable until the last complete page has been read.</summary>
internal sealed class SearchListing
{
    private readonly List<FileEntry> _entries = [];
    private bool _self, _parent, _retired;

    // Check both the metadata handle and its empty-name reopen. Only a name search can
    // use a directory without an ID. A resolved local device must never lead to a server.
    internal static bool CanList(ItemStamp? stamp, bool localOnly, bool physicalRoot)
    {
        if (stamp is not { IsFolder: true, ReparseTag: 0 } || !PreviewFile.Ordinary(stamp.Attributes)) return false;
        if (localOnly) return stamp.Id.IsKnown && !stamp.Id.OnServer;
        return !physicalRoot || !stamp.Id.OnServer;
    }

    [SupportedOSPlatform("windows")]
    internal static Listing Read(SafeFileHandle handle, long[] buffer, string folder, SortOrder order,
        CancellationToken stop)
    {
        var scan = new SearchListing();
        var kind = Native.FileFullDirectoryRestartInfo;
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            if (!DirectoryEntries.ReadPage(handle, buffer, kind)) break;
            scan.Add(MemoryMarshal.AsBytes(buffer.AsSpan()), stop);
            kind = Native.FileFullDirectoryInfo;
        }
        stop.ThrowIfCancellationRequested();
        return scan.Finish(folder, order);
    }

    internal void Add(ReadOnlySpan<byte> page, CancellationToken stop)
    {
        if (_retired) throw new InvalidOperationException();
        _retired = true;
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            if (!DirectoryEntries.TryEntry(page, out var length, out var next)) throw new IOException();
            var name = MemoryMarshal.Cast<byte, char>(page.Slice(DirectoryEntries.NameOffset, length));
            if (name is ['.'])
            {
                if (_self) throw new IOException();
                _self = true;
            }
            else if (name is ['.', '.'])
            {
                if (_parent) throw new IOException();
                _parent = true;
            }
            else
            {
                // Keep even a name that cannot later be opened. FolderWalk decides what it may enter.
                if (name.IndexOfAny('\0', '/', '\\') >= 0) throw new IOException();
                var attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(page[56..]);
                var size = (attributes & FileAttributes.Directory) != 0 ? 0 : BinaryPrimitives.ReadInt64LittleEndian(page[40..]);
                if (size < 0) throw new IOException();
                var written = ItemStamp.Ticks(BinaryPrimitives.ReadInt64LittleEndian(page[24..]));
                var created = ItemStamp.Ticks(BinaryPrimitives.ReadInt64LittleEndian(page[8..]));
                _entries.Add(new FileEntry(name.ToString(), size, written, attributes) { Created = created });
            }
            if (next == 0) break;
            page = page[next..];
        }
        _retired = false;
    }

    internal Listing Finish(string folder, SortOrder order)
    {
        if (_retired) throw new InvalidOperationException();
        _retired = true;
        return Listing.Create(CollectionsMarshal.AsSpan(_entries), order, true, folder: folder);
    }
}

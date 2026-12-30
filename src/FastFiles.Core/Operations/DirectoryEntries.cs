using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.Core.Operations;

/// <summary>Checks FILE_FULL_DIR_INFO pages for children. Only one "." and one ".." can be ignored across pages.</summary>
internal struct DirectoryEntries
{
    [SupportedOSPlatform("windows")]
    internal static unsafe bool ReadPage(SafeFileHandle directory, long[] buffer, int kind)
    {
        Array.Clear(buffer);
        fixed (long* start = buffer)
        {
            if (Native.GetFileInformationByHandleEx(directory, kind, start, (uint)(buffer.Length * sizeof(long)))) return true;
            const int noMoreFiles = 18;
            var error = Marshal.GetLastPInvokeError();
            if (error == noMoreFiles) return false;
            throw new IOException(null, unchecked((int)0x8007_0000) | error);
        }
    }

    internal const int NameOffset = 68;
    private bool _self, _parent;

    // Both scans must reject a partial name, overlap or an offset outside the supplied page.
    internal static bool TryEntry(ReadOnlySpan<byte> entries, out int bytes, out int next)
    {
        bytes = next = 0;
        if (entries.Length < NameOffset) return false;
        var offset = BinaryPrimitives.ReadUInt32LittleEndian(entries);
        var size = BinaryPrimitives.ReadUInt32LittleEndian(entries[60..]);
        if (size == 0 || size % 2 != 0 || size > entries.Length - NameOffset
            || offset != 0 && (offset % 8 != 0 || offset < NameOffset + size || offset > entries.Length - NameOffset))
            return false;
        bytes = (int)size;
        next = (int)offset;
        return true;
    }

    public FsError Read(ReadOnlySpan<byte> entries, HashSet<string>? remaining = null)
    {
        while (true)
        {
            if (!TryEntry(entries, out var bytes, out var next)) return new(FsKind.Other);
            var name = entries.Slice(NameOffset, bytes);
            if (name is [46, 0])
            {
                if (_self) return new(FsKind.Other);
                _self = true;
            }
            else if (name is [46, 0, 46, 0])
            {
                if (_parent) return new(FsKind.Other);
                _parent = true;
            }
            else if (remaining is null) return new(FsKind.NotEmpty);
            else if (!remaining.GetAlternateLookup<ReadOnlySpan<char>>().Remove(MemoryMarshal.Cast<byte, char>(name)))
                return new(FsKind.ProofLost);
            if (next == 0) return default;
            entries = entries[next..];
        }
    }
}

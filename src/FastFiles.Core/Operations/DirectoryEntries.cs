using System.Buffers.Binary;

namespace FastFiles.Core.Operations;

/// <summary>Checks FILE_FULL_DIR_INFO pages for children. Only one "." and one ".." can be ignored across pages.</summary>
internal struct DirectoryEntries
{
    private bool _self, _parent;

    public FsError Read(ReadOnlySpan<byte> entries)
    {
        const int header = 68;
        while (true)
        {
            if (entries.Length < header) return new(FsKind.Other);
            var next = BinaryPrimitives.ReadUInt32LittleEndian(entries);
            var bytes = BinaryPrimitives.ReadUInt32LittleEndian(entries[60..]);
            if (bytes == 0 || bytes % 2 != 0 || bytes > entries.Length - header
                || next != 0 && (next % 8 != 0 || next < header + bytes || next > entries.Length - header))
                return new(FsKind.Other);
            var name = entries.Slice(header, (int)bytes);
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
            else return new(FsKind.NotEmpty);
            if (next == 0) return default;
            entries = entries[(int)next..];
        }
    }
}

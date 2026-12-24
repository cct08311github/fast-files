using System.Buffers.Binary;

namespace FastFiles.Core.Operations;

/// <summary>
/// The list of streams as Windows gives it (FILE_STREAM_INFO): for each, the offset of the next entry and the length of
/// the name in bytes (4 bytes each), the size and the allocated size (8 bytes each), then the name.
/// </summary>
internal static class StreamList
{
    /// <summary>Adds the named streams. False when the list does not stay inside its buffer, as a server could send.</summary>
    public static bool Read(ReadOnlySpan<byte> buffer, List<NamedStream> found)
    {
        const int header = 24;
        for (var at = 0; ;)
        {
            if (buffer.Length - at < header) return false;
            var entry = buffer[at..];
            var next = BinaryPrimitives.ReadUInt32LittleEndian(entry);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
            if (length % 2 != 0 || length > entry.Length - header) return false;
            var name = new string(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(entry.Slice(header, (int)length)));
            if (name != "::$DATA") found.Add(new NamedStream(name, BinaryPrimitives.ReadInt64LittleEndian(entry[8..])));
            if (next == 0) return true;
            // Forward, past this entry, and not out of the buffer.
            if (next < header + length || next >= entry.Length) return false;
            at += (int)next;
        }
    }
}

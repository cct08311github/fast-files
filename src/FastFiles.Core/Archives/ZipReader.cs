using System.Buffers.Binary;
using System.IO.Compression;

namespace FastFiles.Core.Archives;

/// <summary>Why a whole file cannot be used.</summary>
internal enum ZipProblem { None, NotZip, Damaged, Ambiguous, Split, TooMany, DirectoryTooLarge, TooDeep, Overlapping }

/// <summary>A refusal of the whole file.</summary>
internal sealed class ZipException(ZipProblem problem) : Exception($"ZIP: {problem}")
{
    public ZipProblem Problem => problem;
}

/// <summary>Why one entry cannot be handled, as far as the directory and the names show it.</summary>
internal enum ZipRefusal { None, Encrypted, Method, Inconsistent, Special, Undecodable, Name, SameName, FileAndFolder }

/// <summary>What unpacking one entry found.</summary>
internal enum ZipFault { None, HeadersDiffer, Size, Crc, Data, Surplus, Descriptor }

internal sealed class ZipEntry
{
    public required int Index { get; init; }
    public required ReadOnlyMemory<byte> RawName { get; init; }
    public bool Utf8Flag => (Flags & 0x800) != 0;
    public required ushort Flags { get; init; }
    public required ushort Method { get; init; }
    public required uint Crc { get; init; }
    public required long Size { get; init; }
    public required long CompressedSize { get; init; }
    public required long Offset { get; init; }
    public required uint ExternalAttributes { get; init; }
    public required byte Host { get; init; }
    /// <summary>.NET UTC ticks, 0 where there is no usable time.</summary>
    public required long ModifiedUtc { get; init; }
    /// <summary>From the directory header alone; names are not judged here.</summary>
    public required ZipRefusal Refusal { get; init; }
    /// <summary>Whether the directory holds a size of this entry in Zip64, which widens its data descriptor.</summary>
    public required bool SizesInZip64 { get; init; }
    /// <summary>Where the next entry or the directory begins: nothing of this entry lies at or after it.</summary>
    public long Bound { get; set; }
}

internal delegate void ZipSink(ReadOnlySpan<byte> bytes);

/// <summary>
/// Uses the same raw header name for display and extraction. Both headers must match. Other readers may use
/// extra fields (notably Info-ZIP Unicode Path) or a different code page and show a different name.
/// </summary>
internal sealed class ZipReader
{
    internal const int MostEntries = 200_000, MostDirectory = 64 * 1024 * 1024;

    private const int EndLength = 22, LocatorLength = 20, Zip64EndLength = 56, CentralLength = 46, LocalLength = 30;
    private const uint AllOnes32 = uint.MaxValue;
    private const ushort AllOnes16 = ushort.MaxValue;

    private readonly Stream archive;
    private byte[]? buffer;

    public IReadOnlyList<ZipEntry> Entries { get; }

    private ZipReader(Stream archive, ZipEntry[] entries)
    {
        this.archive = archive;
        Entries = entries;
    }

    /// <summary>The stream must seek and stays the caller's. Its failures pass through.</summary>
    public static ZipReader Open(Stream archive, TimeZoneInfo local, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var (count, offset, size) = FindDirectory(archive, stop);
        var directory = new byte[size];
        ReadAt(archive, offset, directory, stop);
        var entries = new ZipEntry[count];
        var at = 0;
        for (var i = 0; i < entries.Length; i++)
        {
            if (i % 4096 == 0) stop.ThrowIfCancellationRequested();
            entries[i] = ReadEntry(directory, ref at, i, local);
        }
        if (at != directory.Length) throw new ZipException(ZipProblem.Damaged);
        CheckLayout(entries, offset, stop);
        return new ZipReader(archive, entries);
    }

    /// <summary>The count, place and size of the directory, all within their limits.</summary>
    private static (int Count, long Offset, int Size) FindDirectory(Stream archive, CancellationToken stop)
    {
        var length = archive.Length;
        if (length < EndLength) throw new ZipException(ZipProblem.NotZip);
        var tail = new byte[(int)Math.Min(length, AllOnes16 + EndLength + LocatorLength)];
        ReadAt(archive, length - tail.Length, tail, stop);

        var found = -1;
        for (var p = tail.Length - EndLength; p >= 0; p--)
        {
            if (U32(tail, p) != 0x06054B50 || p + EndLength + U16(tail, p + 20) != tail.Length) continue;
            if (found >= 0) throw new ZipException(ZipProblem.Ambiguous);
            found = p;
        }
        if (found < 0) throw new ZipException(ZipProblem.NotZip);

        var end = tail.AsSpan(found);
        ushort disk = U16(end, 4), directoryDisk = U16(end, 6), here = U16(end, 8), total = U16(end, 10);
        uint size32 = U32(end, 12), offset32 = U32(end, 16);
        if (disk is not (0 or AllOnes16) || directoryDisk is not (0 or AllOnes16)
            || here != total && here != AllOnes16 && total != AllOnes16)
            throw new ZipException(ZipProblem.Split);

        var wide = disk == AllOnes16 || directoryDisk == AllOnes16 || here == AllOnes16 || total == AllOnes16
            || size32 == AllOnes32 || offset32 == AllOnes32;
        var located = found >= LocatorLength && U32(tail, found - LocatorLength) == 0x07064B50;
        if (wide && !located) throw new ZipException(ZipProblem.Damaged);

        var directoryEnd = length - tail.Length + found;
        ulong count = total, size = size32, offset = offset32;
        // Some writers add a Zip64 end that nothing asks for. It is accepted only if it repeats every value of the end record.
        if (located)
        {
            var locator = tail.AsSpan(found - LocatorLength, LocatorLength);
            if (U32(locator, 4) != 0 || U32(locator, 16) > 1) throw new ZipException(ZipProblem.Split);
            directoryEnd -= LocatorLength + Zip64EndLength;
            if (directoryEnd < 0 || U64(locator, 8) != (ulong)directoryEnd) throw new ZipException(ZipProblem.Damaged);
            Span<byte> record = stackalloc byte[Zip64EndLength];
            ReadAt(archive, directoryEnd, record, stop);
            if (U32(record, 0) != 0x06064B50 || U64(record, 4) != Zip64EndLength - 12) throw new ZipException(ZipProblem.Damaged);
            count = U64(record, 32);
            size = U64(record, 40);
            offset = U64(record, 48);
            if (U32(record, 16) != 0 || U32(record, 20) != 0 || U64(record, 24) != count) throw new ZipException(ZipProblem.Split);
            // A field that is not all ones must say the same as the Zip64 record.
            if (here != AllOnes16 && here != count || total != AllOnes16 && total != count
                || size32 != AllOnes32 && size32 != size || offset32 != AllOnes32 && offset32 != offset)
                throw new ZipException(ZipProblem.Damaged);
        }

        if (offset > (ulong)directoryEnd || size != (ulong)directoryEnd - offset) throw new ZipException(ZipProblem.Damaged);
        if (count > MostEntries) throw new ZipException(ZipProblem.TooMany);
        if (size > MostDirectory) throw new ZipException(ZipProblem.DirectoryTooLarge);
        if (count * CentralLength > size) throw new ZipException(ZipProblem.Damaged);
        return ((int)count, (long)offset, (int)size);
    }

    private static ZipEntry ReadEntry(byte[] directory, ref int at, int index, TimeZoneInfo local)
    {
        if (directory.Length - at < CentralLength) throw new ZipException(ZipProblem.Damaged);
        var head = directory.AsSpan(at, CentralLength);
        if (U32(head, 0) != 0x02014B50) throw new ZipException(ZipProblem.Damaged);
        int nameLength = U16(head, 28), extraLength = U16(head, 30), commentLength = U16(head, 32);
        var whole = CentralLength + nameLength + extraLength + commentLength;
        if (directory.Length - at < whole) throw new ZipException(ZipProblem.Damaged);
        var name = directory.AsMemory(at + CentralLength, nameLength);
        var extra = ReadExtra(directory.AsMemory(at + CentralLength + nameLength, extraLength));
        at += whole;

        ushort flags = U16(head, 8), method = U16(head, 10), disk = U16(head, 34);
        uint compressed32 = U32(head, 20), size32 = U32(head, 24), offset32 = U32(head, 42), attributes = U32(head, 38);
        ulong size = size32, compressed = compressed32, offset = offset32;
        uint startDisk = disk;
        var needed = (size32 == AllOnes32 ? 8 : 0) + (compressed32 == AllOnes32 ? 8 : 0) + (offset32 == AllOnes32 ? 8 : 0)
            + (disk == AllOnes16 ? 4 : 0);
        var inconsistent = extra.Broken;
        if (needed > 0)
        {
            if (extra.Broken || extra.Zip64Count != 1 || extra.Zip64.Length != needed) throw new ZipException(ZipProblem.Damaged);
            var field = extra.Zip64.Span;
            if (size32 == AllOnes32) size = Take(ref field);
            if (compressed32 == AllOnes32) compressed = Take(ref field);
            if (offset32 == AllOnes32) offset = Take(ref field);
            if (disk == AllOnes16) startDisk = U32(field, 0);
        }
        else if (extra.Zip64Count > 0) inconsistent = true;
        if (startDisk != 0) throw new ZipException(ZipProblem.Split);

        var type = attributes >> 16 & 0xF000;
        var refusal =
            (flags & 0x2041) != 0 || method == 99 ? ZipRefusal.Encrypted
            : type is not (0 or 0x8000 or 0x4000) || (attributes & 0x400) != 0 ? ZipRefusal.Special
            : inconsistent ? ZipRefusal.Inconsistent
            : (flags & 0x20) != 0 || method is not (0 or 8) ? ZipRefusal.Method
            : method == 0 && size != compressed ? ZipRefusal.Inconsistent
            : ZipRefusal.None;

        return new ZipEntry
        {
            Index = index,
            RawName = name,
            Flags = flags,
            Method = method,
            Crc = U32(head, 16),
            Size = (long)size,
            CompressedSize = (long)compressed,
            Offset = (long)offset,
            ExternalAttributes = attributes,
            Host = head[5],
            ModifiedUtc = Modified(extra, U16(head, 12), U16(head, 14), local),
            Refusal = refusal,
            SizesInZip64 = size32 == AllOnes32 || compressed32 == AllOnes32,
        };

        static ulong Take(ref ReadOnlySpan<byte> field)
        {
            var value = U64(field, 0);
            if (value > long.MaxValue) throw new ZipException(ZipProblem.Damaged);
            field = field[8..];
            return value;
        }
    }

    private static void CheckLayout(ZipEntry[] entries, long directory, CancellationToken stop)
    {
        var order = (ZipEntry[])entries.Clone();
        Array.Sort(order, static (a, b) => a.Offset.CompareTo(b.Offset));
        for (var i = 0; i < order.Length; i++)
        {
            if (i % 4096 == 0) stop.ThrowIfCancellationRequested();
            var entry = order[i];
            entry.Bound = i + 1 < order.Length ? Math.Min(order[i + 1].Offset, directory) : directory;
            if (!FitsLocal(entry.Offset, entry.Bound, entry.RawName.Length, 0, entry.CompressedSize))
                throw new ZipException(ZipProblem.Overlapping);
        }
    }

    // Check the order before subtracting the header lengths. Zip64 offsets can span the whole positive long range.
    internal static bool FitsLocal(long offset, long bound, int nameLength, int extraLength, long compressedSize) =>
        offset >= 0 && offset <= bound && nameLength >= 0 && extraLength >= 0 && compressedSize >= 0
        && compressedSize <= bound - offset - LocalLength - nameLength - extraLength;

    /// <summary>
    /// Gives the content of an entry that has no refusal to the sink, never more of it than declared. What was given
    /// is good only if the result is <see cref="ZipFault.None"/>. Not thread safe, and the sink must not call it again.
    /// </summary>
    public ZipFault Extract(ZipEntry entry, ZipSink sink, CancellationToken stop)
    {
        if (entry.Refusal != ZipRefusal.None) throw new InvalidOperationException("The entry is refused.");
        stop.ThrowIfCancellationRequested();

        Span<byte> head = stackalloc byte[LocalLength];
        ReadAt(archive, entry.Offset, head, stop);
        int nameLength = U16(head, 26), extraLength = U16(head, 28);
        if (U32(head, 0) != 0x04034B50 || U16(head, 6) != entry.Flags || U16(head, 8) != entry.Method
            || nameLength != entry.RawName.Length
            || !FitsLocal(entry.Offset, entry.Bound, nameLength, extraLength, entry.CompressedSize))
            return ZipFault.HeadersDiffer;
        var rest = new byte[nameLength + extraLength];
        ReadAt(archive, entry.Offset + LocalLength, rest, stop);
        if (!rest.AsSpan(0, nameLength).SequenceEqual(entry.RawName.Span)) return ZipFault.HeadersDiffer;

        var extra = ReadExtra(rest.AsMemory(nameLength));
        if (!LocalValuesAgree(entry, head, extra)) return ZipFault.HeadersDiffer;

        var data = entry.Offset + LocalLength + rest.Length;
        var fault = Unpack(entry, data, sink, stop);
        if (fault != ZipFault.None || (entry.Flags & 8) == 0) return fault;
        return DescriptorAgrees(entry, data + entry.CompressedSize, entry.SizesInZip64 || extra.Zip64Count > 0, stop)
            ? ZipFault.None
            : ZipFault.Descriptor;
    }

    private static bool LocalValuesAgree(ZipEntry entry, ReadOnlySpan<byte> head, Extra extra)
    {
        var later = (entry.Flags & 8) != 0;
        uint crc = U32(head, 14), compressed32 = U32(head, 18), size32 = U32(head, 22);
        ulong size = size32, compressed = compressed32;
        var needed = (size32 == AllOnes32 ? 8 : 0) + (compressed32 == AllOnes32 ? 8 : 0);
        // As in the directory, allow exactly one source for each size, also with a descriptor.
        if (extra.Broken || extra.Zip64Count != (needed > 0 ? 1 : 0)) return false;
        if (needed > 0)
        {
            if (extra.Zip64.Length != needed) return false;
            var field = extra.Zip64.Span;
            if (size32 == AllOnes32) size = U64(field, 0);
            if (compressed32 == AllOnes32) compressed = U64(field, needed - 8);
        }
        return Agrees(crc, entry.Crc) && Agrees(size, (ulong)entry.Size) && Agrees(compressed, (ulong)entry.CompressedSize);

        bool Agrees(ulong found, ulong expected) => found == expected || later && found == 0;
    }

    private ZipFault Unpack(ZipEntry entry, long data, ZipSink sink, CancellationToken stop)
    {
        buffer ??= new byte[81920];
        var packed = new Bounded(archive, data, entry.CompressedSize, stop);
        using var inflate = entry.Method == 8 ? new DeflateStream(packed, CompressionMode.Decompress, leaveOpen: true) : null;
        Stream source = inflate is null ? packed : inflate;
        var crc = new Crc32();
        long total = 0;
        while (true)
        {
            int read;
            // Only the reading is guarded: what the sink throws is its own.
            try { read = source.Read(buffer, 0, buffer.Length); }
            catch (InvalidDataException) { return ZipFault.Data; }
            stop.ThrowIfCancellationRequested();
            if (read == 0) break;
            if (read > entry.Size - total) return ZipFault.Size;
            total += read;
            crc.Append(buffer.AsSpan(0, read));
            sink(buffer.AsSpan(0, read));
            stop.ThrowIfCancellationRequested();
        }
        return total != entry.Size ? ZipFault.Size
            : !packed.Exhausted ? ZipFault.Surplus
            : crc.Value != entry.Crc ? ZipFault.Crc
            // A complete raw DEFLATE stream stops on its own. Asking for more input after the last byte
            // means a block was cut short even if it had already produced every expected byte.
            // Keep supporting empty entries with no blocks at all, after checking size and CRC above.
            : inflate is not null && entry.CompressedSize > 0 && packed.AskedPastEnd ? ZipFault.Data
            : ZipFault.None;
    }

    private bool DescriptorAgrees(ZipEntry entry, long at, bool wide, CancellationToken stop)
    {
        var width = wide ? 8 : 4;
        Span<byte> bytes = stackalloc byte[24];
        bytes = bytes[..(int)Math.Min(bytes.Length, entry.Bound - at)];
        ReadAt(archive, at, bytes, stop);
        return bytes.Length >= 4 && U32(bytes, 0) == 0x08074B50 && Matches(bytes[4..]) || Matches(bytes);

        bool Matches(ReadOnlySpan<byte> record) =>
            record.Length >= 4 + 2 * width && U32(record, 0) == entry.Crc
            && Value(record, 4) == (ulong)entry.CompressedSize && Value(record, 4 + width) == (ulong)entry.Size;

        ulong Value(ReadOnlySpan<byte> record, int from) => wide ? U64(record, from) : U32(record, from);
    }

    /// <summary>The fields of an extra area that matter here; of a repeated time field the first counts.</summary>
    private readonly record struct Extra(
        bool Broken, int Zip64Count, ReadOnlyMemory<byte> Zip64, ReadOnlyMemory<byte>? Ntfs, ReadOnlyMemory<byte>? Unix);

    private static Extra ReadExtra(ReadOnlyMemory<byte> area)
    {
        var count = 0;
        ReadOnlyMemory<byte> zip64 = default;
        ReadOnlyMemory<byte>? ntfs = null, unix = null;
        while (area.Length >= 4)
        {
            ushort id = U16(area.Span, 0), length = U16(area.Span, 2);
            if (length > area.Length - 4) return new(true, count, zip64, ntfs, unix);
            var data = area.Slice(4, length);
            if (id == 0x0001)
            {
                count++;
                zip64 = data;
            }
            else if (id == 0x000A) ntfs ??= data;
            else if (id == 0x5455) unix ??= data;
            area = area[(4 + length)..];
        }
        // A few zeros of padding may be left over.
        return new(area.Span.ContainsAnyExcept((byte)0), count, zip64, ntfs, unix);
    }

    private static long Modified(Extra extra, ushort time, ushort date, TimeZoneInfo local)
    {
        if (extra.Ntfs is { Length: > 4 } ntfs)
            for (var tags = ntfs.Span[4..]; tags.Length >= 4;)
            {
                ushort tag = U16(tags, 0), length = U16(tags, 2);
                if (length > tags.Length - 4) break;
                if (tag == 1 && length >= 8)
                {
                    var file = U64(tags, 4);
                    var epoch = DateTime.FromFileTimeUtc(0).Ticks;
                    if (file != 0 && file <= (ulong)(DateTime.MaxValue.Ticks - epoch)) return epoch + (long)file;
                    break;
                }
                tags = tags[(4 + length)..];
            }
        if (extra.Unix is { Length: >= 5 } unix && (unix.Span[0] & 1) != 0)
            return DateTime.UnixEpoch.Ticks + BinaryPrimitives.ReadInt32LittleEndian(unix.Span[1..]) * TimeSpan.TicksPerSecond;

        int year = 1980 + (date >> 9), month = date >> 5 & 15, day = date & 31;
        int hour = time >> 11, minute = time >> 5 & 63, second = (time & 31) * 2;
        if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) || hour > 23 || minute > 59 || second > 59) return 0;
        var wall = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified);
        return local.IsInvalidTime(wall) ? 0 : TimeZoneInfo.ConvertTimeToUtc(wall, local).Ticks;
    }

    private static void ReadAt(Stream archive, long at, Span<byte> into, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        archive.Position = at;
        // A central directory can be tens of MiB on a share. Also observe cancellation on short reads.
        while (!into.IsEmpty)
        {
            var read = archive.Read(into[..Math.Min(into.Length, 1024 * 1024)]);
            stop.ThrowIfCancellationRequested();
            if (read == 0) throw new EndOfStreamException();
            into = into[read..];
        }
    }

    private static ushort U16(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt16LittleEndian(bytes[at..]);
    private static uint U32(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[at..]);
    private static ulong U64(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt64LittleEndian(bytes[at..]);

    /// <summary>
    /// The compressed bytes of one entry and nothing more. The last one is held back until all others are taken, so that
    /// a decompressor that ends without asking for it shows that something follows its stream.
    /// </summary>
    private sealed class Bounded(Stream archive, long start, long length, CancellationToken stop) : Stream
    {
        private long taken;

        public bool Exhausted => taken == length;
        public bool AskedPastEnd { get; private set; }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            // DeflateStream can ask repeatedly without producing output, e.g. for empty blocks.
            stop.ThrowIfCancellationRequested();
            var left = length - taken;
            if (left == 0)
            {
                AskedPastEnd = true;
                return 0;
            }
            var most = left == 1 ? 1 : left - 1;
            archive.Position = start + taken;
            var read = archive.Read(buffer[..(int)Math.Min(buffer.Length, most)]);
            stop.ThrowIfCancellationRequested();
            // The file is held open against writing, so it cannot have become shorter.
            if (read == 0) throw new EndOfStreamException();
            taken += read;
            return read;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

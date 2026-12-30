using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using FastFiles.Core.Archives;

namespace FastFiles.Tests.Archives;

/// <summary>Writes a correct ZIP field by field. A test then changes what it wants, before or after <see cref="Build"/>.</summary>
internal sealed class ZipBytes
{
    internal sealed class Item
    {
        public byte[] Name = [];
        public byte[]? LocalName;
        public byte[] Content = [];
        public byte[]? Data;
        public ushort Flags, Method;
        public ushort? LocalFlags, LocalMethod;
        public uint? Crc;
        public ulong? Size, CompressedSize, Offset;
        public bool Zip64Size, Zip64Compressed, Zip64Offset, LocalZip64;
        public bool Descriptor, Signed = true;
        public byte[] Extra = [], LocalExtra = [], Comment = [], Trailing = [];
        public uint Attributes;
        public byte Host;
        public ushort DosTime, DosDate, DiskStart;

        public int LocalAt, DataAt, DescriptorAt, CentralAt;
    }

    public readonly List<Item> Items = [];
    public byte[] Prefix = [], Comment = [];
    public bool Zip64End;
    /// <summary>A Zip64 end beside an end record that holds every value itself.</summary>
    public bool RedundantZip64End;
    public int DirectoryAt, Zip64At, LocatorAt, EndAt;

    public Item Add(string name, string content = "", ushort method = 0) => Add(Encoding.UTF8.GetBytes(name), Encoding.UTF8.GetBytes(content), method);

    public Item Add(byte[] name, byte[] content, ushort method = 0)
    {
        var item = new Item { Name = name, Content = content, Method = method, Flags = name.Any(b => b >= 0x80) ? (ushort)0x800 : (ushort)0 };
        Items.Add(item);
        return item;
    }

    public static byte[] Deflated(byte[] content, CompressionLevel level = CompressionLevel.Optimal)
    {
        var target = new MemoryStream();
        using (var deflate = new DeflateStream(target, level, leaveOpen: true)) deflate.Write(content);
        // Nothing written leaves nothing at all; a real tool writes an empty final block.
        return target.Length == 0 ? [3, 0] : target.ToArray();
    }

    public static uint CrcOf(ReadOnlySpan<byte> bytes)
    {
        var crc = new Crc32();
        crc.Append(bytes);
        return crc.Value;
    }

    public static byte[] Field(ushort id, params byte[] data) => [.. U16(id), .. U16((ushort)data.Length), .. data];

    public static byte[] U16(ushort value)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
        return bytes;
    }

    public static byte[] U32(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        return bytes;
    }

    public static byte[] U64(ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        return bytes;
    }

    public static void Put(byte[] target, int at, byte[] value) => value.CopyTo(target, at);

    public byte[] Build()
    {
        var output = new MemoryStream();
        void Bytes(byte[] b) => output.Write(b);
        void W16(ushort v) => Bytes(U16(v));
        void W32(uint v) => Bytes(U32(v));
        void W64(ulong v) => Bytes(U64(v));
        (uint Crc, ulong Size, ulong Compressed, byte[] Data) Facts(Item item)
        {
            var data = item.Data ?? (item.Method == 8 ? Deflated(item.Content) : item.Content);
            return (item.Crc ?? CrcOf(item.Content), item.Size ?? (ulong)item.Content.Length, item.CompressedSize ?? (ulong)data.Length, data);
        }

        Bytes(Prefix);
        foreach (var item in Items)
        {
            var (crc, size, compressed, data) = Facts(item);
            item.LocalAt = (int)output.Length;
            var flags = item.LocalFlags ?? (ushort)(item.Flags | (item.Descriptor ? 8 : 0));
            var name = item.LocalName ?? item.Name;
            byte[] extra = item.LocalZip64
                ? [.. Field(1, [.. U64(item.Descriptor ? 0 : size), .. U64(item.Descriptor ? 0 : compressed)]), .. item.LocalExtra]
                : item.LocalExtra;
            W32(0x04034B50); W16(20); W16(flags); W16(item.LocalMethod ?? item.Method); W16(item.DosTime); W16(item.DosDate);
            W32(item.Descriptor ? 0 : crc);
            W32(item.LocalZip64 ? uint.MaxValue : item.Descriptor ? 0 : (uint)compressed);
            W32(item.LocalZip64 ? uint.MaxValue : item.Descriptor ? 0 : (uint)size);
            W16((ushort)name.Length); W16((ushort)extra.Length);
            Bytes(name); Bytes(extra);
            item.DataAt = (int)output.Length;
            Bytes(data);
            item.DescriptorAt = (int)output.Length;
            if (item.Descriptor)
            {
                if (item.Signed) W32(0x08074B50);
                W32(crc);
                if (item.LocalZip64 || item.Zip64Size || item.Zip64Compressed) { W64(compressed); W64(size); }
                else { W32((uint)compressed); W32((uint)size); }
            }
            Bytes(item.Trailing);
        }

        DirectoryAt = (int)output.Length;
        foreach (var item in Items)
        {
            var (crc, size, compressed, _) = Facts(item);
            var offset = item.Offset ?? (ulong)item.LocalAt;
            List<byte> wide = [];
            if (item.Zip64Size) wide.AddRange(U64(size));
            if (item.Zip64Compressed) wide.AddRange(U64(compressed));
            if (item.Zip64Offset) wide.AddRange(U64(offset));
            byte[] extra = wide.Count > 0 ? [.. Field(1, [.. wide]), .. item.Extra] : item.Extra;
            item.CentralAt = (int)output.Length;
            W32(0x02014B50); W16((ushort)(item.Host << 8 | 20)); W16(20);
            W16((ushort)(item.Flags | (item.Descriptor ? 8 : 0))); W16(item.Method); W16(item.DosTime); W16(item.DosDate);
            W32(crc);
            W32(item.Zip64Compressed ? uint.MaxValue : (uint)compressed);
            W32(item.Zip64Size ? uint.MaxValue : (uint)size);
            W16((ushort)item.Name.Length); W16((ushort)extra.Length); W16((ushort)item.Comment.Length);
            W16(item.DiskStart); W16(0); W32(item.Attributes);
            W32(item.Zip64Offset ? uint.MaxValue : (uint)offset);
            Bytes(item.Name); Bytes(extra); Bytes(item.Comment);
        }
        var directory = (ulong)(output.Length - DirectoryAt);

        var many = Zip64End || Items.Count >= ushort.MaxValue;
        if (many || RedundantZip64End)
        {
            Zip64At = (int)output.Length;
            W32(0x06064B50); W64(44); W16(45); W16(45); W32(0); W32(0);
            W64((ulong)Items.Count); W64((ulong)Items.Count); W64(directory); W64((ulong)DirectoryAt);
            LocatorAt = (int)output.Length;
            W32(0x07064B50); W32(0); W64((ulong)Zip64At); W32(1);
        }
        EndAt = (int)output.Length;
        W32(0x06054B50); W16(0); W16(0);
        W16(many ? ushort.MaxValue : (ushort)Items.Count);
        W16(many ? ushort.MaxValue : (ushort)Items.Count);
        W32(many ? uint.MaxValue : (uint)directory);
        W32(many ? uint.MaxValue : (uint)DirectoryAt);
        W16((ushort)Comment.Length); Bytes(Comment);
        return output.ToArray();
    }

    public static ZipReader Open(byte[] bytes) => ZipReader.Open(new MemoryStream(bytes), TimeZoneInfo.Utc, default);

    public static (ZipFault Fault, byte[] Output) Extract(ZipReader reader, ZipEntry entry)
    {
        var output = new MemoryStream();
        var fault = reader.Extract(entry, output.Write, default);
        return (fault, output.ToArray());
    }
}

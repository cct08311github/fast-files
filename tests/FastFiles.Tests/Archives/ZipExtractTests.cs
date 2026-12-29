using System.IO.Compression;
using System.Text;
using FastFiles.Core.Archives;
using Xunit;
using static FastFiles.Tests.Archives.ZipBytes;

namespace FastFiles.Tests.Archives;

public sealed class ZipExtractTests
{
    private const string Text = "maple maple maple maple maple maple";

    private static (ZipFault Fault, byte[] Output) Run(Action<ZipBytes.Item> set, ushort method = 8, Action<ZipBytes, byte[]>? patch = null)
    {
        var zip = new ZipBytes();
        var item = zip.Add("oak.txt", Text, method);
        set(item);
        var bytes = zip.Build();
        patch?.Invoke(zip, bytes);
        var reader = Open(bytes);
        return Extract(reader, reader.Entries[0]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public void ContentComesOutAsDeclared(int method)
    {
        var (fault, output) = Run(_ => { }, (ushort)method);
        Assert.Equal((ZipFault.None, Text), (fault, Encoding.UTF8.GetString(output)));
    }

    [Theory]
    [InlineData("signature")]
    [InlineData("flags")]
    [InlineData("method")]
    [InlineData("name")]
    [InlineData("name length")]
    [InlineData("extra length")]
    [InlineData("crc")]
    [InlineData("compressed")]
    [InlineData("size")]
    public void TheTwoHeadersMustAgree(string change)
    {
        var (fault, output) = Run(item =>
        {
            if (change == "flags") item.LocalFlags = 0x800;
            if (change == "method") item.LocalMethod = 0;
            if (change == "name") item.LocalName = "Oak.txt"u8.ToArray();
            if (change == "name length") item.LocalName = "oak.txtx"u8.ToArray();
        }, patch: (zip, bytes) =>
        {
            var at = zip.Items[0].LocalAt;
            if (change == "signature") bytes[at] = 0;
            if (change == "extra length") Put(bytes, at + 28, U16(1000));
            if (change == "crc") Put(bytes, at + 14, U32(1));
            if (change == "compressed") Put(bytes, at + 18, U32(1));
            if (change == "size") Put(bytes, at + 22, U32(0));
        });
        Assert.Equal((ZipFault.HeadersDiffer, 0), (fault, output.Length));
    }

    [Fact]
    public void AnExtraAreaThatReachesTheNextEntryIsRefused()
    {
        var zip = new ZipBytes();
        zip.Add("oak", "oak");
        zip.Add("fir", "a long enough second entry to read from");
        var bytes = zip.Build();
        Put(bytes, zip.Items[0].LocalAt + 28, U16(4));
        var reader = Open(bytes);
        Assert.Equal(ZipFault.HeadersDiffer, Extract(reader, reader.Entries[0]).Fault);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheLocalHeaderMayUseZip64WhereTheDirectoryDoesNot(bool descriptor)
    {
        var (fault, output) = Run(item => (item.LocalZip64, item.Descriptor) = (true, descriptor));
        Assert.Equal((ZipFault.None, Text.Length), (fault, output.Length));
    }

    [Theory]
    [InlineData("no field")]
    [InlineData("field not asked for")]
    [InlineData("short")]
    [InlineData("twice")]
    [InlineData("wrong size")]
    [InlineData("zero without descriptor")]
    [InlineData("broken extra")]
    public void WrongLocalZip64(string change)
    {
        var length = (ulong)Text.Length;
        var good = Field(1, [.. U64(length), .. U64(length)]);
        var (fault, _) = Run(item =>
        {
            item.LocalExtra = change switch
            {
                "no field" => [],
                "short" => Field(1, U64(length)),
                "twice" => [.. good, .. good],
                "wrong size" => Field(1, [.. U64(length + 1), .. U64(length)]),
                "zero without descriptor" => Field(1, [.. U64(0), .. U64(length)]),
                "broken extra" => [.. good, 1],
                _ => good,
            };
        }, method: 0, patch: (zip, bytes) =>
        {
            if (change != "field not asked for") Put(bytes, zip.Items[0].LocalAt + 18, [.. U32(uint.MaxValue), .. U32(uint.MaxValue)]);
        });
        Assert.Equal(ZipFault.HeadersDiffer, fault);
    }

    [Fact]
    public void OnlyTheFieldThatIsAllOnesIsInTheLocalField()
    {
        var (fault, _) = Run(item => item.LocalExtra = Field(1, U64((ulong)Text.Length)),
            method: 0, patch: (zip, bytes) => Put(bytes, zip.Items[0].LocalAt + 22, U32(uint.MaxValue)));
        Assert.Equal(ZipFault.None, fault);
    }

    [Theory]
    [InlineData(false, 18)]
    [InlineData(false, 22)]
    [InlineData(true, 18)]
    [InlineData(true, 22)]
    [InlineData(true, 0)]
    public void ExtraLocalSizesAreAmbiguousEvenWhenTheyAgree(bool descriptor, int sentinel)
    {
        var size = U64((ulong)Text.Length);
        var (fault, _) = Run(item =>
        {
            item.LocalExtra = Field(1, [.. size, .. size]);
            item.Descriptor = descriptor;
        }, method: 0, patch: (zip, bytes) =>
        {
            if (sentinel != 0) Put(bytes, zip.Items[0].LocalAt + sentinel, U32(uint.MaxValue));
        });
        Assert.Equal(ZipFault.HeadersDiffer, fault);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyZip64SizesNeedAWideDescriptor(bool signed)
    {
        var (offsetOnly, output) = Run(item => (item.Descriptor, item.Signed, item.Zip64Offset) = (true, signed, true));
        Assert.Equal((ZipFault.None, Text), (offsetOnly, Encoding.UTF8.GetString(output)));

        // Leave a short descriptor with correct CRC and sizes, but require wide sizes in the directory.
        var (shortRecord, _) = Run(item =>
        {
            item.Descriptor = true;
            item.Signed = signed;
            item.Extra = Field(1, [.. U64((ulong)Text.Length), .. U64((ulong)Text.Length)]);
        }, 0, (zip, bytes) => bytes.AsSpan(zip.Items[0].CentralAt + 20, 8).Fill(0xff));
        Assert.Equal(ZipFault.Descriptor, shortRecord);
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, false, true)]
    public void ADescriptorFollowsTheData(bool signed, bool localWide, bool directoryWide, bool filledHeader)
    {
        var (fault, _) = Run(item => (item.Descriptor, item.Signed, item.LocalZip64, item.Zip64Size) = (true, signed, localWide, directoryWide),
            patch: (zip, bytes) =>
            {
                // A tool may also leave the values in the local header.
                var at = zip.Items[0].LocalAt;
                if (filledHeader) Array.Copy(bytes, zip.Items[0].CentralAt + 16, bytes, at + 14, 12);
            });
        Assert.Equal(ZipFault.None, fault);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void TheCrcMayEqualTheOptionalDescriptorSignature(bool signed, bool wide)
    {
        byte[] content = [0xAC, 0x0A, 0x7A, 0xD5];
        Assert.Equal(0x08074B50u, CrcOf(content));
        var zip = new ZipBytes();
        var item = zip.Add("oak"u8.ToArray(), content);
        (item.Descriptor, item.Signed) = (true, signed);
        // A Zip64 compressed size widens both sizes in the descriptor. A Zip64 offset does not.
        (item.Zip64Compressed, item.Zip64Offset) = (wide, !wide);
        var reader = Open(zip.Build());
        Assert.Equal((signed ? 4 : 0) + (wide ? 20 : 12), zip.DirectoryAt - item.DescriptorAt);
        var (fault, output) = Extract(reader, Assert.Single(reader.Entries));
        Assert.Equal(ZipFault.None, fault);
        Assert.Equal(content, output);
    }

    [Theory]
    [InlineData(true, false, 0)]  // Signature
    [InlineData(true, false, 4)]  // CRC
    [InlineData(true, false, 8)]  // Compressed size
    [InlineData(true, false, 12)] // Size
    [InlineData(false, false, 0)]
    [InlineData(false, false, 4)]
    [InlineData(false, false, 8)]
    [InlineData(true, true, 12)] // High halves of the Zip64 sizes
    [InlineData(true, true, 20)]
    [InlineData(false, true, 8)]
    [InlineData(false, true, 16)]
    public void AWrongDescriptorIsReported(bool signed, bool wide, int at)
    {
        var (fault, output) = Run(item => (item.Descriptor, item.Signed, item.Zip64Compressed) = (true, signed, wide),
            patch: (zip, bytes) => bytes[zip.Items[0].DescriptorAt + at] ^= 1);
        Assert.Equal(ZipFault.Descriptor, fault);
        Assert.Equal(Text, Encoding.UTF8.GetString(output));
    }

    [Fact]
    public void ADescriptorMayNotReachTheNextEntry()
    {
        var zip = new ZipBytes();
        var item = zip.Add("oak", "oak");
        item.Flags = 8;
        zip.Add("fir", "fir");
        var reader = Open(zip.Build());
        Assert.Equal(ZipFault.Descriptor, Extract(reader, reader.Entries[0]).Fault);
    }

    [Theory]
    [InlineData(0, ZipFault.Size)]
    [InlineData(10, ZipFault.Size)]
    [InlineData(34, ZipFault.Size)]
    [InlineData(36, ZipFault.Size)]
    [InlineData(1000000, ZipFault.Size)]
    public void TheSizeMustBeExact(int declared, object expectedValue)
    {
        var expected = (ZipFault)expectedValue;
        var (fault, output) = Run(item => item.Size = (ulong)declared);
        Assert.Equal(expected, fault);
        Assert.InRange(output.Length, 0, declared);
    }

    [Fact]
    public void NothingBeyondTheDeclaredSizeReachesTheSink()
    {
        var zip = new ZipBytes();
        var item = zip.Add("zeros", "", 8);
        item.Content = new byte[10_000_000];
        item.Size = 10;
        var reader = Open(zip.Build());
        var (fault, output) = Extract(reader, reader.Entries[0]);
        Assert.Equal(ZipFault.Size, fault);
        Assert.InRange(output.Length, 0, 10);
    }

    [Fact]
    public void AWrongCrcIsReported() => Assert.Equal(ZipFault.Crc, Run(item => item.Crc = 1).Fault);

    [Theory]
    [InlineData(new byte[] { 7, 0, 0 })]
    [InlineData(new byte[] { 0x1F, 0x8B, 8, 0, 0, 0, 0, 0 })]
    public void WhatIsNotRawDeflateIsBadData(byte[] data) => Assert.Equal(ZipFault.Data, Run(item => item.Data = data).Fault);

    [Fact]
    public void CutDataIsCaughtBySize() => Assert.Equal(ZipFault.Size, Run(item => item.Data = Deflated(Encoding.UTF8.GetBytes(Text))[..4]).Fault);

    [Fact]
    public void NonFinalBlocksAreNotCompleteEvenWhenAllContentAndTheCrcMatch()
    {
        var zip = new ZipBytes();
        // Stored DEFLATE block, LEN=3, NLEN=0xfffc. Only the final bit differs.
        zip.Add("whole", "abc", 8).Data = [1, 3, 0, 0xfc, 0xff, 97, 98, 99];
        var cut = zip.Add("cut", "abc", 8);
        cut.Data = [0, 3, 0, 0xfc, 0xff, 97, 98, 99];
        cut.Descriptor = true;
        zip.Add("truncated", "abc", 8).Data = [.. cut.Data, 3];
        zip.Add("complete", "abc", 8).Data = [.. cut.Data, 3, 0];
        zip.Add("empty", "", 8).Data = [3];
        zip.Add("empty-final", "", 8).Data = [3, 0];
        var reader = Open(zip.Build());
        ZipFault[] faults = [ZipFault.None, ZipFault.Data, ZipFault.Data, ZipFault.None, ZipFault.Data, ZipFault.None];
        foreach (var entry in reader.Entries)
        {
            var (fault, output) = Extract(reader, entry);
            Assert.Equal(faults[entry.Index], fault);
            if (fault == ZipFault.None) Assert.Equal(zip.Items[entry.Index].Content, output);
        }
    }

    [Fact]
    public void NoCompressedBytesGiveNoContent()
    {
        var zip = new ZipBytes();
        zip.Add("oak", "", 8).Data = [];
        var reader = Open(zip.Build());
        Assert.Equal(ZipFault.None, Extract(reader, reader.Entries[0]).Fault);
    }

    // Depends on how DeflateStream of this .NET asks for input. Run again when the SDK is upgraded.
    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 5000)]
    [InlineData(35, 1)]
    [InlineData(35, 5000)]
    [InlineData(100_000, 1)]
    [InlineData(100_000, 5000)]
    public void BytesAfterTheDeflateStreamAreSurplus(int length, int extra)
    {
        var content = Content(length);
        var zip = new ZipBytes();
        var item = zip.Add("oak"u8.ToArray(), content, 8);
        item.Data = [.. Deflated(content), .. new byte[extra]];
        var reader = Open(zip.Build());
        Assert.Equal(ZipFault.Surplus, Extract(reader, reader.Entries[0]).Fault);
    }

    private static byte[] Content(int length)
    {
        var content = new byte[length];
        var random = new Random(length);
        for (var i = 0; i < length; i++) content[i] = (byte)random.Next(i / 1000 % 2 == 0 ? 4 : 256);
        return content;
    }

    // Depends on how DeflateStream of this .NET asks for input. Run again when the SDK is upgraded.
    [Fact]
    public void ACompleteStreamIsNeverTakenForSurplus()
    {
        int[] lengths = [.. Enumerable.Range(0, 300), 8191, 8192, 8193, 65536, 81919, 81920, 81921, 300_000];
        foreach (var level in new[] { CompressionLevel.NoCompression, CompressionLevel.Fastest, CompressionLevel.Optimal, CompressionLevel.SmallestSize })
        {
            var zip = new ZipBytes();
            foreach (var length in lengths) zip.Add(Encoding.ASCII.GetBytes($"f{length}"), Content(length), 8).Data = Deflated(Content(length), level);
            var reader = Open(zip.Build());
            for (var i = 0; i < lengths.Length; i++)
            {
                var (fault, output) = Extract(reader, reader.Entries[i]);
                Assert.Equal((level, lengths[i], ZipFault.None), (level, lengths[i], fault));
                Assert.Equal(Content(lengths[i]), output);
            }
        }
    }

    [Fact]
    public void ARefusedEntryCannotBeExtracted()
    {
        var zip = new ZipBytes();
        zip.Add("oak", "oak").Flags = 1;
        var reader = Open(zip.Build());
        Assert.Throws<InvalidOperationException>(() => Extract(reader, reader.Entries[0]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public void WhatTheSinkThrowsPassesThrough(int method)
    {
        var zip = new ZipBytes();
        zip.Add("oak", Text, (ushort)method);
        var reader = Open(zip.Build());
        foreach (Exception thrown in new Exception[] { new InvalidDataException(), new IOException() })
            Assert.Same(thrown, Assert.ThrowsAny<Exception>(() => reader.Extract(reader.Entries[0], _ => throw thrown, default)));
    }

    private sealed class CancelOnRead(byte[] bytes, CancellationTokenSource stop) : ZipReadStream(bytes)
    {
        public long At = -1;
        public int Requests, RequestsAfterCancel, Requested;
        public bool Short;

        public override int Read(Span<byte> buffer)
        {
            Requests++;
            if (stop.IsCancellationRequested) RequestsAfterCancel++;
            if (Position != At) return base.Read(buffer);
            Requested = buffer.Length;
            var count = base.Read(Short && !buffer.IsEmpty ? buffer[..1] : buffer);
            stop.Cancel();
            return count;
        }
    }

    [Theory]
    [InlineData("span", 2)]
    [InlineData("array", 2)]
    [InlineData("byte", 1)]
    public void EachReadIsCountedOnceEvenWhenShort(string kind, int requested)
    {
        using var stop = new CancellationTokenSource();
        using var source = new CancelOnRead([11, 22], stop) { At = 0, Short = true };
        byte[] buffer = [1, 0, 0, 2];
        int Read()
        {
            if (kind == "byte") return source.ReadByte();
            var count = kind == "span" ? source.Read(buffer.AsSpan(1, 2)) : source.Read(buffer, 1, 2);
            Assert.InRange(count, 0, 1);
            return count == 1 ? buffer[1] : -1;
        }

        Assert.Equal(11, Read());
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal((1, 0, requested), (source.Requests, source.RequestsAfterCancel, source.Requested));
        Assert.Equal(22, Read());
        Assert.Equal((2, 1), (source.Requests, source.RequestsAfterCancel));
        Assert.Equal(2, source.Position);
        Assert.Equal(-1, Read());
        Assert.Equal((3, 2), (source.Requests, source.RequestsAfterCancel));
        byte[] expected = kind == "byte" ? [1, 0, 0, 2] : [1, 22, 0, 2];
        Assert.Equal(expected, buffer);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("zip64")]
    [InlineData("tail")]
    public void CancellationStopsShortReadsAndBoundsDirectoryRequests(string where)
    {
        var zip = new ZipBytes { Zip64End = true };
        for (var i = 0; i < 20; i++) zip.Add($"item{i}").Comment = new byte[60_000];
        var bytes = zip.Build();
        using var stop = new CancellationTokenSource();
        using var source = new CancelOnRead(bytes, stop)
        {
            At = where switch
            {
                "zip64" => zip.Zip64At,
                "tail" => bytes.Length - (ushort.MaxValue + 22 + 20),
                _ => zip.DirectoryAt,
            },
            Short = true,
        };
        Assert.Throws<OperationCanceledException>(() => ZipReader.Open(source, TimeZoneInfo.Utc, stop.Token));
        Assert.InRange(source.Requested, 1, 1024 * 1024);
        Assert.Equal(0, source.RequestsAfterCancel);
    }

    [Theory]
    [InlineData("no output")]
    [InlineData("stored")]
    [InlineData("deflated")]
    [InlineData("header")]
    [InlineData("descriptor")]
    public void CancellationDuringInputDoesNotWaitForOutputOrMoreReads(string where)
    {
        var zip = new ZipBytes();
        var item = zip.Add("oak", where == "no output" ? "" : Text, where == "stored" ? (ushort)0 : (ushort)8);
        if (where == "no output")
        {
            // Many non-final empty stored blocks followed by a valid final block.
            var data = new byte[5 * 10000 + 2];
            for (var i = 0; i < data.Length - 2; i += 5) data[i + 3] = data[i + 4] = 0xff;
            data[^2] = 3;
            item.Data = data;
        }
        item.Descriptor = true;
        var bytes = zip.Build();
        using var stop = new CancellationTokenSource();
        using var source = new CancelOnRead(bytes, stop);
        var reader = ZipReader.Open(source, TimeZoneInfo.Utc, stop.Token);
        source.At = where switch
        {
            "header" => item.LocalAt,
            "descriptor" => item.DescriptorAt,
            _ => item.DataAt,
        };
        source.Short = where == "header";
        var output = 0;
        Assert.Throws<OperationCanceledException>(() =>
            reader.Extract(reader.Entries[0], part => output += part.Length, stop.Token));
        Assert.Equal(0, source.RequestsAfterCancel);
        Assert.Equal(where == "descriptor" ? Text.Length : 0, output);
    }

    private sealed class Failing(byte[] bytes) : MemoryStream(bytes)
    {
        public long From = long.MaxValue;
        public Exception? Throws;

        // MemoryStream sends the reading into a span through this method too.
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position < From) return base.Read(buffer, offset, count);
            return Throws is null ? 0 : throw Throws;
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public void FailuresOfTheSourcePassThrough(int method)
    {
        var zip = new ZipBytes();
        zip.Add("oak", Text, (ushort)method);
        var source = new Failing(zip.Build());
        var reader = ZipReader.Open(source, TimeZoneInfo.Utc, default);
        source.From = zip.Items[0].DataAt;
        Assert.Throws<EndOfStreamException>(() => Extract(reader, reader.Entries[0]));
        var thrown = new IOException("gone");
        source.Throws = thrown;
        Assert.Same(thrown, Assert.Throws<IOException>(() => Extract(reader, reader.Entries[0])));
        source.From = 0;
        Assert.Same(thrown, Assert.Throws<IOException>(() => ZipReader.Open(source, TimeZoneInfo.Utc, default)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public void CancellationIsSeenAfterEachPiece(int method)
    {
        var zip = new ZipBytes();
        zip.Add("oak"u8.ToArray(), new byte[500_000], (ushort)method);
        var reader = Open(zip.Build());
        using var stop = new CancellationTokenSource();
        var pieces = 0;
        Assert.Throws<OperationCanceledException>(() => reader.Extract(reader.Entries[0], bytes =>
        {
            Assert.InRange(bytes.Length, 1, 81920);
            pieces++;
            stop.Cancel();
        }, stop.Token));
        Assert.Equal(1, pieces);
    }
}

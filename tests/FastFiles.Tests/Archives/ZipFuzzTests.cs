using System.Diagnostics;
using FastFiles.Core.Archives;
using Xunit;
using static FastFiles.Tests.Archives.ZipBytes;

namespace FastFiles.Tests.Archives;

[Collection(nameof(ZipViewSpeed))]
public sealed class ZipFuzzTests
{
    private static byte[][] Samples()
    {
        var plain = new ZipBytes();
        plain.Add("oak/", "");
        plain.Add("oak/a.txt", "stored text");
        plain.Add("oak/松.txt", "deflated deflated deflated", 8);
        var streamed = new ZipBytes();
        var first = streamed.Add("a", "signed descriptor descriptor", 8);
        first.Descriptor = true;
        var second = streamed.Add("b", "bare descriptor");
        (second.Descriptor, second.Signed) = (true, false);
        var wide = new ZipBytes { Zip64End = true };
        var third = wide.Add("c", "zip64 zip64 zip64 zip64", 8);
        (third.Zip64Size, third.Zip64Compressed, third.Zip64Offset, third.LocalZip64, third.Descriptor) = (true, true, true, true, true);
        third.Extra = Field(0x000A, [.. U32(0), .. U16(1), .. U16(24), .. new byte[24]]);
        wide.Add("d/e", "tail").Extra = Field(0x5455, 1, 2, 3, 4, 5);
        var redundant = new ZipBytes { RedundantZip64End = true };
        redundant.Add("f", "redundant end", 8).LocalZip64 = true;
        return [plain.Build(), streamed.Build(), wide.Build(), redundant.Build()];
    }

    /// <summary>Returns how many entries passed. Any exception but a refusal of the file fails the test.</summary>
    private static int Try(byte[] bytes) => Try(bytes, out _);

    private static int Try(byte[] bytes, out int attempted)
    {
        attempted = 0;
        ZipReader reader;
        try { reader = Open(bytes); }
        catch (ZipException) { return 0; }
        foreach (var coding in new[] { ZipNameCoding.Automatic, ZipNameCoding.Big5 })
        {
            try { ZipContents.Build(reader, ZipNames.For(reader.Entries, coding, 437), default); }
            catch (ZipException) { }
        }
        var passed = 0;
        foreach (var entry in reader.Entries.Where(e => e.Refusal == ZipRefusal.None))
        {
            attempted++;
            long length = 0;
            var crc = new Crc32();
            var fault = reader.Extract(entry, piece =>
            {
                length += piece.Length;
                crc.Append(piece);
            }, default);
            Assert.True(length <= entry.Size);
            if (fault != ZipFault.None) continue;
            Assert.Equal((entry.Size, entry.Crc), (length, crc.Value));
            passed++;
        }
        return passed;
    }

    [Fact]
    public void RandomDeflateDataNeverDoesHarm()
    {
        var random = new Random(20260502);
        var zip = new ZipBytes();
        for (var i = 0; i < 3000; i++)
        {
            var item = zip.Add($"f{i}", "", 8);
            item.Data = new byte[random.Next(1, 200)];
            random.NextBytes(item.Data);
            item.Size = (ulong)random.Next(1000);
        }
        Try(zip.Build(), out var attempted);
        Assert.Equal(3000, attempted);
    }

    [Fact]
    public void ChangedAndCutFilesNeverDoHarm()
    {
        var watch = Stopwatch.StartNew();
        var samples = Samples();
        Assert.Equal([3, 2, 2, 1], samples.Select(Try));
        var random = new Random(20260501);
        foreach (var sample in samples)
        {
            for (var length = 0; length < sample.Length; length++) Try(sample[..length]);
            for (var at = 0; at < sample.Length; at++)
                foreach (var value in new byte[] { (byte)(sample[at] ^ 0xFF), (byte)(sample[at] + 1), (byte)(sample[at] == 0 ? 0x80 : 0) })
                {
                    var changed = (byte[])sample.Clone();
                    changed[at] = value;
                    Try(changed);
                }
        }
        for (var round = 0; round < 20_000; round++)
        {
            var changed = (byte[])samples[round % samples.Length].Clone();
            for (var i = random.Next(2, 9); i > 0; i--) changed[random.Next(changed.Length)] = (byte)random.Next(256);
            Try(changed);
        }
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(20));
    }
}

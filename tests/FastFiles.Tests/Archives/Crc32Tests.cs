using System.Text;
using FastFiles.Core.Archives;
using Xunit;

namespace FastFiles.Tests.Archives;

public sealed class Crc32Tests
{
    [Fact]
    public void KnownValues()
    {
        Assert.Equal(0u, new Crc32().Value);
        Assert.Equal(0xCBF43926u, ZipBytes.CrcOf("123456789"u8));
        Assert.Equal(0x414FA339u, ZipBytes.CrcOf("The quick brown fox jumps over the lazy dog"u8));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(1000)]
    public void PiecesGiveTheSameAsOneCall(int piece)
    {
        var bytes = new byte[5000];
        new Random(3).NextBytes(bytes);
        var crc = new Crc32();
        for (var at = 0; at < bytes.Length; at += piece) crc.Append(bytes.AsSpan(at, Math.Min(piece, bytes.Length - at)));
        Assert.Equal(ZipBytes.CrcOf(bytes), crc.Value);
        uint slow = uint.MaxValue;
        foreach (var b in bytes)
        {
            slow ^= b;
            for (var bit = 0; bit < 8; bit++) slow = (slow & 1) != 0 ? slow >> 1 ^ 0xEDB88320 : slow >> 1;
        }
        Assert.Equal(~slow, crc.Value);
    }
}

using System.Text;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests;

public sealed class LiteralBytesTests
{
    private const string PrivateText = "青松𠮷";
    private static readonly (LiteralEncoding Kind, Encoding Codec)[] Codecs =
    [
        (LiteralEncoding.Utf8, Encoding.UTF8),
        (LiteralEncoding.Utf16Le, Encoding.Unicode),
        (LiteralEncoding.Utf16Be, Encoding.BigEndianUnicode),
    ];

    // Everything after the supplied prefix is zero, even when the reported stream is extremely large.
    private sealed class Input(byte[] bytes) : FileComparison.IInput
    {
        public long? VirtualLength { get; init; }
        public int Limit { get; init; } = int.MaxValue;
        public long FaultAt { get; init; } = -1;
        public string? Fault { get; init; }
        public Action<long>? OnRead { get; init; }
        public List<(long At, int Requested)> Requests { get; } = [];
        public bool Closed { get; private set; }
        public string? Device => throw new NotSupportedException();
        public ItemStamp? Inspect() => throw new NotSupportedException();
        public bool PathMatches() => throw new NotSupportedException();
        public void Dispose() => Closed = true;

        public bool Read(long offset, Span<byte> into, out int read)
        {
            Requests.Add((offset, into.Length));
            OnRead?.Invoke(offset);
            read = (int)Math.Clamp((VirtualLength ?? bytes.LongLength) - offset, 0, Math.Min(into.Length, Limit));
            into[..read].Clear();
            if (offset < bytes.Length)
                bytes.AsSpan((int)offset, Math.Min(read, bytes.Length - (int)offset)).CopyTo(into);
            if (offset == FaultAt)
                switch (Fault)
                {
                    case "false": return false;
                    case "throw": throw new IOException(PrivateText);
                    case "short": read = 0; break;
                    case "negative": read = -1; break;
                    case "over": read = into.Length + 1; break;
                }
            return true;
        }
    }

    private static long? Find(LiteralBytes pattern, byte[] bytes, int limit = int.MaxValue)
    {
        using var input = new Input(bytes) { Limit = limit };
        var result = pattern.Find(input, bytes.Length, TestContext.Current.CancellationToken);
        Assert.False(input.Closed);
        return result;
    }

    [Fact]
    public void RejectsBadQueriesWithoutReplacingCharactersOrTruncatingPairs()
    {
        foreach (var (kind, codec) in Codecs)
        {
            foreach (var text in new string?[] { null, "", "a\0b", "\uD800", "x\uDC00", "\uD800x", "\uDC00\uD800" })
                Assert.Null(LiteralBytes.Create(text, kind));
            foreach (var longest in new[] { new string('葉', 1024), string.Concat(Enumerable.Repeat("𠮷", 512)) })
            {
                var pattern = LiteralBytes.Create(longest, kind);
                Assert.NotNull(pattern);
                Assert.Equal(0L, Find(pattern, codec.GetBytes(longest), 3));
                Assert.Null(LiteralBytes.Create(longest + "x", kind));
            }
        }
        Assert.Null(LiteralBytes.Create("leaf", (LiteralEncoding)(-1)));
        Assert.Null(LiteralBytes.Create("leaf", (LiteralEncoding)3));
    }

    [Fact]
    public void ExactEncodingCountsTheBomAndStopsAtTheFirstLiteral()
    {
        foreach (var (kind, codec) in Codecs)
        {
            var pattern = LiteralBytes.Create(PrivateText, kind)!;
            var preamble = codec.GetPreamble();
            var prefix = codec.GetBytes("葉");
            var word = codec.GetBytes(PrivateText);
            Assert.Equal((long)preamble.Length + prefix.Length, Find(pattern, [.. preamble, .. prefix, .. word, .. word], 1));
            foreach (var (other, _) in Codecs)
                if (other != kind) Assert.Null(Find(LiteralBytes.Create(PrivateText, other)!, word));
            Assert.Null(Find(LiteralBytes.Create("é", kind)!, codec.GetBytes("e\u0301É")));
            Assert.Equal(0L, Find(LiteralBytes.Create(" \r\n.*?", kind)!, codec.GetBytes(" \r\n.*?")));
        }
        Assert.Null(Find(LiteralBytes.Create("\uFFFD", LiteralEncoding.Utf8)!, [0xff]));
    }

    [Fact]
    public void OddUtf16HitsAreIgnoredWithoutLosingOverlappingEvenHits()
    {
        foreach (var kind in new[] { LiteralEncoding.Utf16Le, LiteralEncoding.Utf16Be })
        {
            var pattern = LiteralBytes.Create("\u4141\u4141", kind)!;
            Assert.Null(Find(pattern, [0xff, 65, 65, 65, 65], 1));
            Assert.Equal(2L, Find(pattern, [0xff, 65, 65, 65, 65, 65, 0xff], 1));
        }
        Assert.Equal(1L, Find(LiteralBytes.Create("AA", LiteralEncoding.Utf8)!, [0xff, 65, 65]));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(37)]
    [InlineData(65536)]
    public void MatchCanSplitASupplementaryCharacterAcrossAFullBlock(int limit)
    {
        foreach (var (kind, codec) in Codecs)
        {
            var pattern = LiteralBytes.Create("𠮷葉", kind)!;
            var word = codec.GetBytes("𠮷葉");
            var start = kind == LiteralEncoding.Utf8 ? 65535 : 65534;
            byte[] bytes = [.. new byte[start], .. word];
            using var source = new Input(bytes) { Limit = limit };
            Assert.Equal((long)start, pattern.Find(source, bytes.Length, default));
            Assert.Equal(65536, source.Requests.Max(r => r.Requested));
            Assert.Contains(source.Requests, r => r.At == 65536);
        }
    }

    [Fact]
    public void RepeatedPrefixesStayWithinOneSearchAndDoNotLeakIntoTheNextFile()
    {
        foreach (var (kind, codec) in Codecs)
        {
            var pattern = LiteralBytes.Create(new string('a', 1023) + "b", kind)!;
            var prefix = new string('a', 3 * 65536);
            Assert.Null(Find(pattern, codec.GetBytes(prefix)));
            Assert.Null(Find(pattern, codec.GetBytes("b")));
            Assert.Equal((long)codec.GetByteCount(prefix[..^1023]), Find(pattern, codec.GetBytes(prefix + "b")));
            Assert.Null(Find(pattern, []));
        }
    }

    [Fact]
    public void MatchesASimpleByteByByteReferenceOnRandomBinaryFiles()
    {
        var random = new Random(479);
        string[] letters = ["a", "b", "a", "葉", "𠮷", "\u4141", "\n", "\uFEFF"];
        foreach (var (kind, codec) in Codecs)
            for (var trial = 0; trial < 200; trial++)
            {
                var text = string.Concat(Enumerable.Range(0, random.Next(1, 10)).Select(_ => letters[random.Next(letters.Length)]));
                var pattern = LiteralBytes.Create(text, kind)!;
                var word = codec.GetBytes(text);
                var data = new byte[random.Next(0, 257)];
                random.NextBytes(data);
                for (var n = 0; n < trial % 4 && data.Length >= word.Length; n++)
                    word.CopyTo(data, random.Next(data.Length - word.Length + 1));

                long? expected = null;
                var step = kind == LiteralEncoding.Utf8 ? 1 : 2;
                for (var at = 0; at <= data.Length - word.Length; at += step)
                    if (data.AsSpan(at, word.Length).SequenceEqual(word)) { expected = at; break; }
                Assert.Equal(expected, Find(pattern, data, random.Next(1, 19)));
            }
    }

    [Theory]
    [InlineData("false", 0)]
    [InlineData("throw", 2)]
    [InlineData("negative", 2)]
    [InlineData("short", 2)]
    [InlineData("over", 2)]
    [InlineData("short", 15)]
    [InlineData("over", 15)]
    [InlineData("false", 16)]
    [InlineData("negative", 16)]
    public void InvalidReadsAreErrorsEvenWhenThePrefixMatches(string failure, long at)
    {
        var pattern = LiteralBytes.Create(PrivateText, LiteralEncoding.Utf8)!;
        var bytes = Encoding.UTF8.GetBytes(PrivateText);
        using var source = new Input(bytes) { VirtualLength = 16, Limit = 2, FaultAt = at, Fault = failure };
        var error = Assert.Throws<IOException>(() => pattern.Find(source, 16, default));
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(PrivateText, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(PrivateText, pattern.ToString()!, StringComparison.Ordinal);
        Assert.Equal(0L, Find(pattern, bytes));
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(65536, 65537)]
    [InlineData(65537, 65536)]
    public void AFalseLengthCannotConfirmEitherAnswer(long claimed, long actual)
    {
        foreach (var text in new[] { "a", "b" })
        {
            var pattern = LiteralBytes.Create(text, LiteralEncoding.Utf8)!;
            using var source = new Input([97]) { VirtualLength = actual };
            Assert.Throws<IOException>(() => pattern.Find(source, claimed, default));
            if (claimed < 0) Assert.Empty(source.Requests);
        }
    }

    [Fact]
    public void AHitOnlyProbesTheEndOfAHugeTailAndNeverAddsToTheLength()
    {
        using var source = new Input([97]) { VirtualLength = long.MaxValue };
        var pattern = LiteralBytes.Create("a", LiteralEncoding.Utf8)!;
        Assert.Equal(0L, pattern.Find(source, long.MaxValue, default));
        Assert.Equal([(0L, 65536), (long.MaxValue - 1, 1), (long.MaxValue, 1)], source.Requests.ToArray());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(15)]
    [InlineData(16)]
    public void CancellationBeforeDuringOrAtTheEndStopsTheSearch(long at)
    {
        using var stop = new CancellationTokenSource();
        if (at < 0) stop.Cancel();
        var pattern = LiteralBytes.Create("a", LiteralEncoding.Utf8)!;
        using var source = new Input([97])
        {
            VirtualLength = 16, Limit = 2,
            OnRead = offset => { if (offset == at) stop.Cancel(); },
        };
        var error = Assert.Throws<OperationCanceledException>(() => pattern.Find(source, 16, stop.Token));
        Assert.Equal(stop.Token, error.CancellationToken);
        if (at < 0) Assert.Empty(source.Requests);
        else Assert.Equal(at, source.Requests[^1].At);
        Assert.False(source.Closed);
    }
}

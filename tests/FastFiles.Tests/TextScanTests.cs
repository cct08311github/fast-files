using System.Buffers;
using System.Text;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests;

public sealed class TextScanTests
{
    private const string PrivateText = "青松𠮷";
    private static readonly Encoding Big5 = CodePagesEncodingProvider.Instance.GetEncoding(950)!;
    private static readonly (TextCode Kind, Encoding Codec)[] Marked =
    [
        (TextCode.Utf8, Encoding.UTF8),
        (TextCode.Utf16Le, Encoding.Unicode),
        (TextCode.Utf16Be, Encoding.BigEndianUnicode),
    ];

    // Everything after the supplied prefix is the fill byte, even when the reported stream is extremely large.
    private sealed class Input(byte[] bytes) : FileComparison.IInput
    {
        public long? VirtualLength { get; init; }
        public byte Fill { get; init; } = (byte)' ';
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
            into[..read].Fill(Fill);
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

    // Rents exactly what is asked for, so that a buffer that is too small shows, and checks that it comes back clean.
    // With junk given, arrays are longer and already full of it, as a shared pool may hand them out.
    private sealed class CleanPool<T>(T[]? junk = null) : ArrayPool<T>
    {
        private readonly HashSet<T[]> _out = [];
        public int Rented, Largest;
        public int Outstanding => _out.Count;

        public override T[] Rent(int minimumLength)
        {
            Rented++;
            Largest = Math.Max(Largest, minimumLength);
            var array = new T[junk is null ? minimumLength : minimumLength + 64];
            for (var i = 0; junk is not null && i < array.Length; i++) array[i] = junk[i % junk.Length];
            _out.Add(array);
            return array;
        }

        public override void Return(T[] array, bool clearArray = false)
        {
            Assert.True(_out.Remove(array));
            Assert.True(clearArray);
            Array.Clear(array);
        }
    }

    private static TextScanResult Scan(byte[] bytes, string text, bool exact = false, int limit = int.MaxValue,
        int block = TextScan.BlockSize)
    {
        using var input = new Input(bytes) { Limit = limit };
        CleanPool<byte> a = new();
        CleanPool<char> b = new();
        var result = TextScan.Find(input, bytes.Length, TextQuery.Create(text, exact)!, TestContext.Current.CancellationToken,
            block, a, b);
        Assert.False(input.Closed);
        Assert.Equal((0, 0), (a.Outstanding, b.Outstanding));
        // Longer arrays that still hold the searched text must change nothing.
        using var again = new Input(bytes) { Limit = limit };
        CleanPool<byte> c = new(Encoding.UTF8.GetBytes(text + "\n"));
        CleanPool<char> d = new((text + "\n").ToCharArray());
        Assert.Equal(result, TextScan.Find(again, bytes.Length, TextQuery.Create(text, exact)!, TestContext.Current.CancellationToken,
            block, c, d));
        Assert.Equal((0, 0), (c.Outstanding, d.Outstanding));
        return result;
    }

    private static TextHit Hit(byte[] bytes, string text, bool exact = false, int block = TextScan.BlockSize)
    {
        var result = Scan(bytes, text, exact, block: block);
        Assert.Equal(TextState.Found, result.State);
        return result.Hit!;
    }

    private static void None(byte[] bytes, string text, bool exact = false) =>
        Assert.Equal(TextState.None, Scan(bytes, text, exact).State);

    private static void NotText(byte[] bytes, string text, bool exact = false)
    {
        foreach (var block in Blocks) Assert.Equal(new(TextState.NotText), Scan(bytes, text, exact, block: block));
    }

    private static readonly int[] Blocks = [1, 2, 5, 7, 4096, TextScan.BlockSize];

    private static byte[] WithMark(Encoding codec, string text) => [.. codec.GetPreamble(), .. codec.GetBytes(text)];

    [Fact]
    public void RejectsBadQueriesWithoutReplacingCharactersOrTruncatingPairs()
    {
        foreach (var text in new string?[] { null, "", "a\0b", "a\rb", "a\nb", "\uD800", "x\uDC00", "\uD800x", "\uDC00\uD800" })
        {
            Assert.Null(TextQuery.Create(text!, false));
            Assert.Null(TextQuery.Create(text!, true));
            Assert.ThrowsAny<ArgumentException>(() => new TextQuery(text!, false));
        }
        foreach (var longest in new[] { new string('葉', 256), string.Concat(Enumerable.Repeat("𠮷", 128)) })
        {
            foreach (var (_, codec) in Marked)
            {
                using var input = new Input(WithMark(codec, longest)) { Limit = 3 };
                Assert.Equal(TextState.Found, TextScan.Find(input, WithMark(codec, longest).Length,
                    TextQuery.Create(longest, false)!, default, 7).State);
            }
            Assert.Null(TextQuery.Create(longest + "x", false));
        }
        Assert.DoesNotContain(PrivateText, TextQuery.Create(PrivateText, false)!.ToString()!, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryEncodingWithItsMarkFindsTheFirstOfTheText()
    {
        foreach (var (kind, codec) in Marked)
        {
            var hit = Hit(WithMark(codec, "葉" + PrivateText + PrivateText), PrivateText);
            Assert.Equal(new TextHit(1, 2, "葉" + PrivateText + PrivateText, kind), hit);
            None(WithMark(codec, "e\u0301É"), "é", exact: true);
            Assert.Equal(1, Hit(WithMark(codec, " .*?"), " .*?").Column);
        }
        // Neither a mark nor a byte that is no character may become the replacement character of a query.
        NotText([0xff], "\uFFFD");
    }

    [Fact]
    public void Utf16UnitsAreNeverReadAcrossTheirBoundary()
    {
        foreach (var (kind, codec) in Marked[1..])
        {
            None([.. codec.GetPreamble(), 0xff, 65, 65, 65, 65], "\u4141\u4141", exact: true);
            var hit = Hit([.. codec.GetPreamble(), 0xff, 65, 65, 65, 65, 65, 0xff], "\u4141\u4141", exact: true);
            Assert.Equal((2, kind), (hit.Column, hit.Code));
        }
        // Overlapping starts in one byte encodings.
        Assert.Equal(2, Hit("xaaab"u8.ToArray(), "aab").Column - 1);
    }

    [Fact]
    public void Big5TrailBytesAreNeverLetters()
    {
        var bytes = Big5.GetBytes("許功蓋一");
        Assert.Contains((byte)0x5c, bytes);
        Assert.Equal((byte)0x40, bytes[^1]);
        None(bytes, "\\");
        None(bytes, "@");
        Assert.Equal(new TextHit(1, 2, "許功蓋一", TextCode.Big5), Hit(bytes, "功蓋"));
        Assert.Equal(4, Hit(bytes, "一").Column);
        // Simplified finds Traditional, as with names.
        Assert.Equal(3, Hit(bytes, "盖").Column);
        None(bytes, "盖", exact: true);
    }

    [Fact]
    public void WhatIsUtf8UpToTheMatchStaysUtf8AndTheRestIsReadAsBig5()
    {
        byte[] bytes = [.. "start\r\n"u8, .. Big5.GetBytes("中文")];
        foreach (var block in new[] { 3, 8, TextScan.BlockSize })
        {
            Assert.Equal(new TextHit(1, 1, "start", TextCode.Utf8), Hit(bytes, "start", block: block));
            Assert.Equal(new TextHit(2, 1, "中文", TextCode.Big5), Hit(bytes, "中文", block: block));
        }
        // With a mark the file stays what the mark says.
        byte[] marked = [.. Encoding.UTF8.GetPreamble(), .. bytes];
        None(marked, "中文");
        Assert.Equal(TextCode.Utf8, Hit([.. marked, .. " end"u8], "end").Code);
        // A character that is cut off at the end is not UTF-8 either.
        Assert.Equal(TextCode.Big5, Hit([(byte)'a', 0xe4], "a").Code);
        NotText([(byte)'b', 0xe4], "a");
    }

    [Fact]
    public void AnAsciiWordOfABig5LineIsReadAsBig5WithTheWholeLine()
    {
        var bytes = Big5.GetBytes("error 中文說明\r\nnext");
        // Seen in the block of the match, and only when the excerpt is read.
        foreach (var block in new[] { 1, 5, 6, TextScan.BlockSize })
            Assert.Equal(new TextHit(1, 1, "error 中文說明", TextCode.Big5), Hit(bytes, "error", block: block));
    }

    [Fact]
    public void AWrongByteBeyondTheExcerptLeavesTheFileUtf8()
    {
        var bytes = Encoding.UTF8.GetBytes("word " + new string('中', 300));
        bytes[^1] = 0xff;
        foreach (var block in new[] { 1, 7, TextScan.BlockSize })
            Assert.Equal(new TextHit(1, 1, "word " + new string('中', 155), TextCode.Utf8), Hit(bytes, "word", block: block));
    }

    [Fact]
    public void AUtf8MatchThatBig5CannotFindIsKeptWithTheShorterExcerpt()
    {
        byte[] bytes = [.. Encoding.UTF8.GetBytes("x\n中文說明 "), 0xff, .. " tail"u8];
        foreach (var block in new[] { 1, 5, TextScan.BlockSize })
            Assert.Equal(new TextHit(2, 1, "中文說明 ", TextCode.Utf8), Hit(bytes, "中文", block: block));

        // Both readings are confirmed against the claimed end.
        using var source = new Input(bytes) { VirtualLength = bytes.Length + 1 };
        CleanPool<byte> a = new();
        CleanPool<char> b = new();
        Assert.Throws<IOException>(() => TextScan.Find(source, bytes.Length, TextQuery.Create("中文", false)!, default,
            bytePool: a, charPool: b));
        Assert.Equal((0, 0), (a.Outstanding, b.Outstanding));
    }

    [Fact]
    public void AWrongByteInLongUtf8DoesNotHideWhatFollows()
    {
        byte[] bytes = [.. "x\n中文 甲\n"u8, 0xff, .. Encoding.UTF8.GetBytes(new string('中', 3000) + "\n尋找目標 kite")];
        foreach (var block in Blocks)
        {
            Assert.Equal(new TextHit(4, 1, "尋找目標 kite", TextCode.Utf8), Hit(bytes, "尋找目標", block: block));
            // An ASCII word after a space is whole in the Big5 reading too, which comes first.
            var ascii = Hit(bytes, "kite", block: block);
            Assert.Equal(TextCode.Big5, ascii.Code);
        }
        NotText(bytes, "沒有的字");
    }

    [Fact]
    public void ALenientMatchBesideAWrongByteIsNotTrusted()
    {
        // The unit before, the match and the unit after, the last also in the next block.
        foreach (var around in new byte[][]
        {
            // The first wrong byte comes before the text, so that the strict reading does not have it.
            [0xff, .. "目標"u8], [0xff, .. " 目標"u8, 0xff], [.. "目"u8, 0xff, .. "標"u8],
        })
        {
            byte[] bytes = [.. "中文中文\n"u8, .. around];
            NotText(bytes, "目標");
        }
        // Only the first match of the lenient reading counts.
        NotText([0xff, .. "目標 目標"u8], "目標");
        byte[] apart = [0xff, .. " 目標 "u8, 0xff];
        foreach (var block in Blocks)
            Assert.Equal(TextCode.Utf8, Hit(apart, "目標", block: block).Code);
    }

    [Fact]
    public void CleanBig5IsSearchedAlsoWithUserDefinedCharacters()
    {
        var clean = Big5.GetBytes("中文\t內容\r\n\u001B\u001A");
        None(clean, "沒有");
        byte[] own = [.. clean, 0xfa, 0x40];
        foreach (var block in Blocks) Assert.Equal(default, Scan(own, "沒有", block: block));
    }

    [Fact]
    public void Big5WithAWrongByteNeverGivesATrailByteAsAMatch()
    {
        byte[] bytes = [.. Big5.GetBytes("許功蓋一"), 0xff];
        NotText(bytes, "\\");
        NotText(bytes, "@");
        foreach (var block in Blocks) Assert.Equal(TextCode.Big5, Hit(bytes, "功蓋", block: block).Code);
    }

    [Fact]
    public void Utf16WithoutAMarkAndWithoutZerosIsNotSaidToBeSearched()
    {
        var text = string.Concat(Enumerable.Repeat("這是沒有任何標記的純中文內容", 200));
        foreach (var (_, codec) in Marked[1..])
        {
            var bytes = codec.GetBytes(text);
            Assert.True(bytes.Length > TextScan.SniffSize);
            Assert.DoesNotContain((byte)0, bytes);
            NotText(bytes, "尋找");
        }
    }

    [Fact]
    public void TheLenientReadingConfirmsTheEndToo()
    {
        byte[] bytes = [0xff, .. " 目標 tail"u8];
        foreach (var query in new[] { "目標", "沒有" })
        {
            using var source = new Input(bytes) { VirtualLength = bytes.Length + 1 };
            CleanPool<byte> a = new();
            CleanPool<char> b = new();
            Assert.Throws<IOException>(() => TextScan.Find(source, bytes.Length, TextQuery.Create(query, false)!, default,
                bytePool: a, charPool: b));
            Assert.Equal((0, 0), (a.Outstanding, b.Outstanding));
        }
    }

    [Theory]
    [InlineData("Ab葉", "aB叶", true)]
    [InlineData("臺灣", "台湾", true)]
    [InlineData("Straße", "STRAẞE", true)]
    [InlineData("İnfo", "info", true)]
    [InlineData("衞生 麪包 査詢數値", "卫生 面包 查询数值", true)]
    [InlineData("Straße", "STRASSE", false)]
    [InlineData("İ", "i\u0307", false)]
    [InlineData("Ｆａｓｔ", "fast", true)]
    [InlineData("ABC", "abc", true)]
    [InlineData("ABC", "abd", false)]
    [InlineData("臺灣", "台弯", false)]
    [InlineData("Ｆａｓｔ", "last", false)]
    public void CaseWidthAndScriptAreOneUnlessExact(string content, string query, bool found)
    {
        var bytes = Encoding.UTF8.GetBytes("x " + content);
        Assert.Equal(found, Scan(bytes, query).State == TextState.Found);
        None(bytes, query, exact: true);
        Assert.Equal(new TextHit(1, 3, "x " + content, TextCode.Utf8), Hit(bytes, content, exact: true));
    }

    [Fact]
    public void EveryKindOfLineEndCountsOnceAlsoAcrossBlocks()
    {
        const string text = "a\r\nb\rc\nd\n\r\n\r\ntarget\r\nafter";
        foreach (var (_, codec) in Marked)
            for (var block = 1; block <= 24; block++)
            {
                var hit = Hit(WithMark(codec, text), "target", block: block);
                Assert.Equal((7L, 1, "target"), (hit.Line, hit.Column, hit.Excerpt));
            }
        Assert.Equal((3L, 3), (Hit("\r\r  x"u8.ToArray(), "x").Line, Hit("\r\r  x"u8.ToArray(), "x").Column));
    }

    [Fact]
    public void AVeryLongLineGivesAShortExcerptInBoundedMemory()
    {
        var text = new string('a', 500_000) + "needle" + new string('b', 500_000);
        var bytes = Encoding.UTF8.GetBytes(text);
        using var input = new Input(bytes);
        CleanPool<byte> a = new();
        CleanPool<char> b = new();
        var result = TextScan.Find(input, bytes.Length, TextQuery.Create("needle", false)!, default,
            TextScan.BlockSize, a, b);
        Assert.Equal((1L, 500_001), (result.Hit!.Line, result.Hit.Column));
        Assert.Equal(new string('a', 40) + "needle" + new string('b', 114), result.Hit.Excerpt);
        Assert.Equal((0, 0, 2), (a.Outstanding, b.Outstanding, b.Rented));
        Assert.InRange(a.Largest, 1, TextScan.BlockSize + 4);
        Assert.InRange(b.Largest, 1, TextScan.BlockSize + 1024);
        // Blocks up to the one with the match, and no further: the excerpt ends within it.
        Assert.Equal(500_000 / TextScan.BlockSize + 1, input.Requests.Count(r => r.Requested == TextScan.BlockSize));
        // Apart from the confirmation of the end, a byte at a time, the tail is never read.
        Assert.InRange(input.Requests.Where(r => r.Requested > 1).Max(r => r.At + r.Requested), 1, bytes.Length * 2 / 3);
        Assert.Equal([(bytes.Length - 1L, 1), (bytes.Length, 1)], input.Requests.Where(r => r.Requested == 1));

        // Near the end of a line, more of what is before is shown.
        var tail = Hit(Encoding.UTF8.GetBytes(new string('a', 300) + "end\nnext"), "end");
        Assert.Equal(new string('a', 157) + "end", tail.Excerpt);
        // A query longer than an excerpt.
        var query = new string('q', 200);
        Assert.Equal(new string('q', 160), Hit(Encoding.UTF8.GetBytes("x\n" + query), query, block: 5).Excerpt);
    }

    [Fact]
    public void AnExcerptNeverCutsAPairInHalf()
    {
        var pairs = string.Concat(Enumerable.Repeat("𠮷", 200));
        foreach (var lead in new[] { "", "x" })
            foreach (var block in new[] { 4, 9, TextScan.BlockSize })
            {
                var hit = Hit(Encoding.UTF8.GetBytes(pairs + lead + "Z" + pairs), "Z", block: block);
                Assert.True(SafeNames.IsWellFormedUtf16(hit.Excerpt));
                Assert.InRange(hit.Excerpt.Length, 157, 160);
                Assert.Contains("Z", hit.Excerpt, StringComparison.Ordinal);
            }
    }

    [Fact]
    public void ZeroBytesTellUtf16FromWhatIsNoText()
    {
        foreach (var (kind, codec) in Marked[1..])
        {
            foreach (var (text, query) in new[]
            {
                ("a", "a"), ("plain words\r\n", "words"),
                ("中文內容的資料很多\r\n第二行的內容也是很多一" + new string('字', 20) + "\r\n找", "找"),
            })
            {
                var hit = Hit(codec.GetBytes(text), query);
                Assert.Equal(kind, hit.Code);
            }
        }
        foreach (var bytes in new byte[][]
        {
            [0], [0, 0], "hello\0"u8.ToArray(), "a\0b"u8.ToArray(), [1, 0, 0, 0, 2, 0, 0, 0],
            [0x7f, 0x45, 0x4c, 0x46, 2, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0],
        })
        {
            Assert.Equal(TextState.NotText, Scan(bytes, "a").State);
        }
        // A zero after the first 4,096 bytes is only a character.
        Assert.Equal(TextCode.Utf8, Hit([.. new byte[5000].Select(_ => (byte)'x'), 0, (byte)'y'], "y").Code);
        None([], "a");
        None(Encoding.UTF8.GetPreamble(), "a");
        None([0xff, 0xfe], "a");
        None([0xff, 0xfe, 65], "a");
        Assert.Equal(TextCode.Utf16Le, Hit([0xff, 0xfe, 65, 0], "a").Code);
        // UTF-32 is not supported, in either byte order, and is not taken for UTF-16.
        foreach (var codec in new[] { new UTF32Encoding(false, true), new UTF32Encoding(true, true) })
            Assert.Equal(TextState.NotText, Scan([.. codec.GetPreamble(), .. codec.GetBytes("ab")], "ab").State);
    }

    [Fact]
    public void AGuessOfUtf16WithoutAMatchIsNotSaidToBeSearched()
    {
        // Names that end with a zero, on either side of a unit: byte text that passes for UTF-16.
        foreach (var (bytes, kind, codec) in new[]
        {
            ("one.txt\0two.txt\0"u8.ToArray(), TextCode.Utf16Le, Encoding.Unicode),
            ("\0one.txt\0two.txt"u8.ToArray(), TextCode.Utf16Be, Encoding.BigEndianUnicode),
        })
        {
            // What only the UTF-16 reading has shows that the guess was made.
            Assert.Equal(kind, Hit(bytes, codec.GetString(bytes, 0, 4), exact: true).Code);
            NotText(bytes, "two");
        }
        foreach (var (kind, codec) in Marked[1..])
        {
            const string text = "plain words\r\n中文內容\r\n";
            foreach (var block in Blocks)
            {
                Assert.Equal(kind, Hit(codec.GetBytes(text), "words", block: block).Code);
                Assert.Equal(kind, Hit(codec.GetBytes(text), "內容", block: block).Code);
                // With a mark there is no guess, and the file was searched.
                Assert.Equal(default, Scan(WithMark(codec, text), "two", block: block));
            }
            NotText(codec.GetBytes(text), "two");
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(37)]
    [InlineData(65536)]
    public void MatchCanSplitASupplementaryCharacterAcrossAFullBlock(int limit)
    {
        foreach (var (kind, codec) in Marked)
        {
            var word = codec.GetBytes("𠮷葉");
            var start = kind == TextCode.Utf8 ? 65535 : 65534;
            byte[] bytes = [.. codec.GetPreamble(), .. codec.GetBytes(new string('a', codec.GetCharCount(new byte[start]))), .. word];
            using var source = new Input(bytes) { Limit = limit };
            var result = TextScan.Find(source, bytes.Length, TextQuery.Create("𠮷葉", false)!, default);
            Assert.Equal((TextState.Found, kind), (result.State, result.Hit!.Code));
            Assert.Equal(65536, source.Requests.Max(r => r.Requested));
        }
    }

    [Fact]
    public void RepeatedPrefixesStayWithinOneSearchAndDoNotLeakIntoTheNextFile()
    {
        var query = new string('a', 255) + "b";
        foreach (var (_, codec) in Marked)
        {
            var prefix = new string('a', 3 * 65536);
            None(WithMark(codec, prefix), query);
            None(WithMark(codec, "b"), query);
            Assert.Equal(prefix.Length - 254, Hit(WithMark(codec, prefix + "b"), query).Column);
            None([], query);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void SmallBlocksAgreeWithDecodingEverythingAtOnce(int kind)
    {
        var random = new Random(479 + kind);
        string[] letters = kind == 4
            ? ["a", "b", "A", "中", "文", "許", "一", "臺", "\r", "\n", " ", "\\", "@"]
            : kind == 5
            ? ["中", "文", "目", "標", "臺", "台", "尋", "找", "\r", "\n", " ", "a"]
            : ["a", "b", "A", "葉", "叶", "臺", "台", "𠮷", "\u4141", "\r", "\n", " ", "é"];
        Encoding codec = kind switch { 2 => Encoding.Unicode, 3 => Encoding.BigEndianUnicode, 4 => Big5, _ => Encoding.UTF8 };
        int hits = 0, lenientHits = 0, unsure = 0;
        for (var trial = 0; trial < 1500; trial++)
        {
            string Some(int most) => string.Concat(Enumerable.Range(0, random.Next(most)).Select(_ => letters[random.Next(letters.Length)]));
            var needle = string.Concat(Enumerable.Range(0, random.Next(1, 4)).Select(_ => letters[random.Next(letters.Length)]))
                .Replace("\r", "a").Replace("\n", "b");
            var content = Some(trial % 10 == 0 ? 600 : 60);
            if (trial % 2 == 0) content += needle + Some(300);
            byte[] bytes = [.. kind is 1 or 2 or 3 ? codec.GetPreamble() : [], .. codec.GetBytes(content)];
            // Some wrong bytes: UTF-8 then turns into Big5, unless it has a mark.
            if (trial % 3 == 0 && bytes.Length > 8)
                for (var i = 0; i < 3; i++) bytes[random.Next(4, bytes.Length)] = (byte)random.Next(1, 256);
            var exact = trial % 5 == 0;
            // UTF-8 Chinese with a few wrong bytes, early enough that Big5 is tried.
            if (kind == 5) bytes = [.. trial % 4 == 0 ? (byte[])[] : [0xff], .. bytes];

            var block = random.Next(1, 40);
            var expected = Reference(bytes, needle, exact, kind);
            var actual = Scan(bytes, needle, exact, random.Next(1, 19), block);
            Assert.True(expected.Result == actual, $"trial {trial}: {expected.Result} != {actual}");
            if (actual.Hit is not null) hits++;
            if (expected.Lenient && actual.State == TextState.Found) lenientHits++;
            if (actual.State == TextState.NotText) unsure++;
        }
        Assert.InRange(hits, 300, 1500);
        if (kind == 5)
        {
            Assert.InRange(lenientHits, 30, 1500);
            Assert.InRange(unsure, 30, 1500);
        }
    }

    // The rules, written the slow way over the whole file.
    private static (TextScanResult Result, bool Lenient) Reference(byte[] bytes, string needle, bool exact, int kind)
    {
        int Place(string text) => exact ? text.IndexOf(needle, StringComparison.Ordinal)
            : FindFolding.Fold(text).IndexOf(FindFolding.Fold(needle), StringComparison.Ordinal);

        TextHit? In(string text, TextCode code)
        {
            var at = Place(text);
            if (at < 0) return null;
            var lines = text[..at].Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var lineStart = at - lines[^1].Length;
            var rest = text.IndexOfAny(['\r', '\n'], at);
            var line = text[lineStart..(rest < 0 ? text.Length : rest)];
            var column = at - lineStart;
            var start = Math.Max(0, column - 40);
            var end = Math.Min(line.Length, start + 160);
            start = Math.Max(0, Math.Min(start, end - 160));
            if (start < end && char.IsLowSurrogate(line[start])) start++;
            if (end > start && char.IsHighSurrogate(line[end - 1])) end--;
            return new TextHit(lines.Length, column + 1, line[start..end], code);
        }

        static (TextScanResult, bool) Of(TextHit? hit) => (hit is null ? default : new(TextState.Found, hit), false);

        if (kind == 1) return Of(In(Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3), TextCode.Utf8));
        if (kind == 2) return Of(In(Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), TextCode.Utf16Le));
        if (kind == 3) return Of(In(Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2), TextCode.Utf16Be));
        var big5 = CodePagesEncodingProvider.Instance.GetEncoding(950, EncoderFallback.ReplacementFallback,
            new DecoderReplacementFallback("\uFFFD"))!.GetString(bytes);

        var chars = new char[bytes.Length];
        var status = System.Text.Unicode.Utf8.ToUtf16(bytes, chars, out _, out var good, replaceInvalidSequences: false);
        var text = new string(chars, 0, good);
        var wrong = status != OperationStatus.Done;
        var at = Place(text);
        if (at >= 0)
        {
            // The excerpt is cut short when its line has not ended, and it has not 160 units, where the wrong byte is.
            var from = Math.Max(text.LastIndexOfAny(['\r', '\n'], at) + 1, at - 40);
            var cut = wrong && text.IndexOfAny(['\r', '\n'], at) < 0 && text.Length - from < 160;
            return Of(cut ? In(big5, TextCode.Big5) ?? In(text, TextCode.Utf8) : In(text, TextCode.Utf8));
        }
        if (!wrong) return Of(null);
        if (In(big5, TextCode.Big5) is { } found) return Of(found);
        if (!big5.Any(c => c is '\uFFFD' or '\uF8F8' || char.IsControl(c) && !"\t\n\v\f\r\u001A\u001B".Contains(c)))
            return Of(null);

        // Once more with the wrong bytes replaced: no replacement in the first match or right beside it.
        var lenient = Encoding.UTF8.GetString(bytes);
        var place = Place(lenient);
        var sound = place >= 0 && !lenient[Math.Max(0, place - 1)..Math.Min(lenient.Length, place + needle.Length + 1)]
            .Contains('\uFFFD');
        return (sound ? new(TextState.Found, In(lenient, TextCode.Utf8)) : new(TextState.NotText), true);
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
        var query = TextQuery.Create(PrivateText, false)!;
        var bytes = Encoding.UTF8.GetBytes(PrivateText);
        CleanPool<byte> a = new();
        CleanPool<char> b = new();
        using var source = new Input(bytes) { VirtualLength = 16, Limit = 2, FaultAt = at, Fault = failure };
        var error = Assert.Throws<IOException>(() => TextScan.Find(source, 16, query, default, bytePool: a, charPool: b));
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(PrivateText, error.ToString(), StringComparison.Ordinal);
        Assert.Equal((0, 0), (a.Outstanding, b.Outstanding));
        Assert.Equal(1, Hit(bytes, PrivateText).Column);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(65536, 65537)]
    [InlineData(65537, 65536)]
    public void AFalseLengthCannotConfirmEitherAnswer(long claimed, long actual)
    {
        foreach (var (text, fill) in new[] { ("a", (byte)' '), ("b", (byte)' '), ("a", (byte)0) })
        {
            using var source = new Input([97]) { VirtualLength = actual, Fill = fill };
            Assert.Throws<IOException>(() => TextScan.Find(source, claimed, TextQuery.Create(text, false)!, default));
            if (claimed < 0) Assert.Empty(source.Requests);
        }
    }

    [Fact]
    public void AHitOnlyProbesTheEndOfAHugeTailAndNeverAddsToTheLength()
    {
        using var source = new Input([97]) { VirtualLength = long.MaxValue };
        var result = TextScan.Find(source, long.MaxValue, TextQuery.Create("a", false)!, default);
        Assert.Equal((1L, 1), (result.Hit!.Line, result.Hit.Column));
        Assert.Equal([(0L, 4096), (0L, 65536), (long.MaxValue - 1, 1), (long.MaxValue, 1)], source.Requests.ToArray());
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
        CleanPool<byte> a = new();
        CleanPool<char> b = new();
        using var source = new Input([97])
        {
            VirtualLength = 16, Limit = 2,
            OnRead = offset => { if (offset == at) stop.Cancel(); },
        };
        var error = Assert.Throws<OperationCanceledException>(
            () => TextScan.Find(source, 16, TextQuery.Create("a", false)!, stop.Token, bytePool: a, charPool: b));
        Assert.Equal(stop.Token, error.CancellationToken);
        if (at < 0) Assert.Empty(source.Requests);
        else Assert.Equal(at, source.Requests[^1].At);
        Assert.Equal((0, 0), (a.Outstanding, b.Outstanding));
        Assert.False(source.Closed);
    }
}

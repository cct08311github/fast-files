using System.Text;
using FastFiles.Core.Archives;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests.Archives;

public sealed class ZipNamesTests
{
    private static (ZipNames Names, IReadOnlyList<ZipEntry> Entries) For(ZipNameCoding wanted, int oem, bool flag, params byte[][] names)
    {
        var zip = new ZipBytes();
        foreach (var name in names) zip.Add(name, []).Flags = flag ? (ushort)0x800 : (ushort)0;
        var entries = ZipBytes.Open(zip.Build()).Entries;
        return (ZipNames.For(entries, wanted, oem), entries);
    }

    private static string? Decode(ZipNameCoding wanted, byte[] name, bool flag = false, int oem = 437)
    {
        var (names, entries) = For(wanted, oem, flag, name);
        return names.Decode(entries[0]);
    }

    [Theory]
    [InlineData("oak.txt", ZipNameCoding.Utf8)]
    [InlineData("松.txt", ZipNameCoding.Utf8)]
    public void AutomaticTakesUtf8WhenEveryNameIsUtf8(string name, object usedValue)
    {
        var used = (ZipNameCoding)usedValue;
        var (names, entries) = For(ZipNameCoding.Automatic, 437, false, Encoding.UTF8.GetBytes(name), "fir"u8.ToArray());
        Assert.Equal(used, names.Used);
        Assert.Equal(name, names.Decode(entries[0]));
    }

    [Fact]
    public void AutomaticTakesTheOemPageForTheWholeFileOtherwise()
    {
        var (names, entries) = For(ZipNameCoding.Automatic, 437, false, [0x82], Encoding.UTF8.GetBytes("é"));
        Assert.Equal(ZipNameCoding.Oem, names.Used);
        Assert.Equal("é", names.Decode(entries[0]));
        Assert.Equal("├⌐", names.Decode(entries[1]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomaticStopsBeforeTheNextNameEvenWhenTheFirstWouldDecideTheCoding(bool invalid)
    {
        var (_, entries) = For(ZipNameCoding.Automatic, 437, false, invalid ? [0x82] : "ok"u8.ToArray(), "next"u8.ToArray());
        using var stop = new CancellationTokenSource();
        var cancel = new CancelOnReadList<ZipEntry>(entries, stop);
        var error = Assert.Throws<OperationCanceledException>(() => ZipNames.For(cancel, ZipNameCoding.Automatic, 437, stop.Token));
        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.Equal(1, cancel.Reads);
        Assert.Throws<OperationCanceledException>(() => ZipNames.For(cancel, ZipNameCoding.Automatic, 437, stop.Token));
        Assert.Throws<OperationCanceledException>(() => ZipNames.For([], ZipNameCoding.Big5, 437, stop.Token));
        Assert.Equal(1, cancel.Reads);
    }

    [Fact]
    public void AFlaggedNameIsUtf8WhateverIsWanted()
    {
        var (names, entries) = For(ZipNameCoding.Automatic, 437, true, [0x82]);
        Assert.Equal(ZipNameCoding.Utf8, names.Used);
        Assert.Null(names.Decode(entries[0]));
        foreach (var coding in Enum.GetValues<ZipNameCoding>())
            Assert.Equal("松", Decode(coding, Encoding.UTF8.GetBytes("松"), flag: true));
    }

    [Theory]
    [InlineData(ZipNameCoding.Big5, new byte[] { 0xA5, 0x5C }, "功")]
    [InlineData(ZipNameCoding.Big5, new byte[] { 0xB3, 0x5C }, "許")]
    [InlineData(ZipNameCoding.Big5, new byte[] { 0xBB, 0x5C }, "蓋")]
    [InlineData(ZipNameCoding.ShiftJis, new byte[] { 0x95, 0x5C }, "表")]
    [InlineData(ZipNameCoding.Gbk, new byte[] { 0xCB, 0xC9 }, "松")]
    [InlineData(ZipNameCoding.Oem, new byte[] { 0x87, 0x81 }, "çü")]
    [InlineData(ZipNameCoding.Automatic, new byte[] { 0xB3, 0xF8, 0xAA, 0xED }, "│°¬φ")]
    [InlineData(ZipNameCoding.Big5, new byte[] { 0xB3, 0xF8, 0xAA, 0xED }, "報表")]
    public void CodePages(object codingValue, byte[] bytes, string expected)
    {
        var coding = (ZipNameCoding)codingValue;
        var name = Decode(coding, bytes)!;
        Assert.Equal(expected, name);
        // Some names have a backslash as a trail byte. It must not split the name.
        Assert.True(ZipNames.TrySplit(name, out var parts, out _));
        Assert.Equal([expected], parts);
    }

    [Fact]
    public void TheOemPageMayBeAnyPage()
    {
        Assert.Equal("功", Decode(ZipNameCoding.Oem, [0xA5, 0x5C], oem: 950));
        Assert.Equal("松", Decode(ZipNameCoding.Oem, Encoding.UTF8.GetBytes("松"), oem: 65001));
        Assert.Null(Decode(ZipNameCoding.Oem, [0x82], oem: 65001));
        Assert.Null(Decode(ZipNameCoding.Oem, [0x82], oem: 12345));
        Assert.Null(Decode(ZipNameCoding.Oem, [0x82], oem: -1));
    }

    [Theory]
    [InlineData(12345)]
    [InlineData(-1)]
    [InlineData(65536)]
    [InlineData(int.MaxValue)]
    public void AnUnavailableOemPageDoesNotOverrideUtf8Flags(int page)
    {
        var zip = new ZipBytes();
        zip.Add([0x82], []).Flags = 0;
        zip.Add("oak");
        zip.Add("松");
        var entries = ZipBytes.Open(zip.Build()).Entries;
        foreach (var wanted in new[] { ZipNameCoding.Automatic, ZipNameCoding.Oem })
        {
            var names = ZipNames.For(entries, wanted, page);
            Assert.Equal(ZipNameCoding.Oem, names.Used);
            Assert.Null(names.Decode(entries[0]));
            Assert.Null(names.Decode(entries[1]));
            Assert.Equal("松", names.Decode(entries[2]));
        }
    }

    [Theory]
    [InlineData(ZipNameCoding.Utf8, new byte[] { 0xC0, 0xAF })]
    [InlineData(ZipNameCoding.Utf8, new byte[] { 0xE0, 0x80, 0xAF })]
    [InlineData(ZipNameCoding.Utf8, new byte[] { 0xED, 0xA0, 0x80 })]
    [InlineData(ZipNameCoding.Utf8, new byte[] { 0x80 })]
    [InlineData(ZipNameCoding.Utf8, new byte[] { 0xEE, 0x80, 0x80 })] // U+E000
    [InlineData(ZipNameCoding.Utf8, new byte[] { 0xEF, 0xA3, 0xBF })] // U+F8FF
    [InlineData(ZipNameCoding.Big5, new byte[] { 0x81 })]
    [InlineData(ZipNameCoding.Big5, new byte[] { 0xFA, 0x40 })] // user-defined area
    [InlineData(ZipNameCoding.Gbk, new byte[] { 0x81 })]
    [InlineData(ZipNameCoding.ShiftJis, new byte[] { 0xF0, 0x40 })]
    [InlineData(ZipNameCoding.ShiftJis, new byte[] { 0x81 })]
    public void WhatCannotBeDecodedIsNull(object codingValue, byte[] bytes)
    {
        var coding = (ZipNameCoding)codingValue;
        Assert.Null(Decode(coding, bytes));
    }

    [Theory]
    [InlineData("a", false, "a")]
    [InlineData("a/", true, "a")]
    [InlineData("a\\", true, "a")]
    [InlineData("a/b.txt", false, "a|b.txt")]
    [InlineData("a\\b", false, "a|b")]
    [InlineData("a\\b/c/", true, "a|b|c")]
    [InlineData("COM10", false, "COM10")]
    [InlineData("LPT10.txt", false, "LPT10.txt")]
    [InlineData("console.txt", false, "console.txt")]
    [InlineData("auxiliary", false, "auxiliary")]
    [InlineData(".gitignore", false, ".gitignore")]
    [InlineData("a.b.c", false, "a.b.c")]
    public void Splitting(string name, bool folder, string parts)
    {
        Assert.True(ZipNames.TrySplit(name, out var found, out var isFolder));
        Assert.Equal((parts, folder), (string.Join('|', found), isFolder));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../a")]
    [InlineData("/a")]
    [InlineData("\\a")]
    [InlineData("\\\\host\\a")]
    [InlineData("C:a")]
    [InlineData("C:/a")]
    [InlineData("a/../b")]
    [InlineData("a/./b")]
    [InlineData("a//b")]
    [InlineData("a//")]
    [InlineData("a:b")]
    [InlineData("CON")]
    [InlineData("CON .txt")]
    [InlineData("con.txt")]
    [InlineData("a/NUL/b")]
    [InlineData("AUX")]
    [InlineData("PRN")]
    [InlineData("COM1")]
    [InlineData("COM2")]
    [InlineData("dir/com9.txt")]
    [InlineData("lpt2.log")]
    [InlineData("LPT9")]
    [InlineData("COM\u00B9")]
    [InlineData("COM\u00B2")]
    [InlineData("COM\u00B3")]
    [InlineData("LPT\u00B9")]
    [InlineData("LPT\u00B2")]
    [InlineData("LPT\u00B3")]
    [InlineData("folder/com\u00B3.txt")]
    [InlineData("lpt\u00B2.log")]
    [InlineData("CONIN$")]
    [InlineData("CONOUT$")]
    [InlineData("LPT1.txt")]
    [InlineData("a./b")]
    [InlineData("a /b")]
    [InlineData("a?b")]
    [InlineData("a<b")]
    [InlineData("a>b")]
    [InlineData("a|b")]
    [InlineData("a\"b")]
    [InlineData("a\u0001b")]
    [InlineData("a.")]
    [InlineData("a ")]
    [InlineData("a*b")]
    [InlineData("a\0b")]
    [InlineData("a\u061Cb")]
    [InlineData("a\u200Eb")]
    [InlineData("a\u200Fb")]
    [InlineData("a\u202Ab")]
    [InlineData("a\u202Bb")]
    [InlineData("a\u202Cb")]
    [InlineData("a\u202Db")]
    [InlineData("a\u202Eb")]
    [InlineData("a\u2066b")]
    [InlineData("a\u2067b")]
    [InlineData("a\u2068b")]
    [InlineData("a\u2069b")]
    public void NamesThatAreNotTaken(string name) => Assert.False(ZipNames.TrySplit(name, out _, out _));

    [Theory]
    [InlineData("name.txt", false, false)]
    [InlineData("other.txt", false, false)]
    [InlineData("other.txt", true, false)]
    [InlineData("other.txt", false, true)]
    public void AnOptionalUnicodePathDoesNotOverrideEitherHeader(string alias, bool badCrc, bool repeated)
    {
        var zip = new ZipBytes();
        var item = zip.Add("name.txt", "data");
        var crc = ZipBytes.CrcOf(item.Name);
        byte[] Field(string name) => ZipBytes.Field(0x7075,
            [1, .. ZipBytes.U32(badCrc ? ~crc : crc), .. System.Text.Encoding.UTF8.GetBytes(name)]);
        item.LocalExtra = Field(alias);
        item.Extra = repeated ? [.. Field(alias), .. Field("extra.txt")] : Field(alias);
        var reader = ZipBytes.Open(zip.Build());
        var contents = ZipContents.Build(reader, ZipNames.For(reader.Entries, ZipNameCoding.Automatic, 437), default);
        var file = Assert.Single(contents.Root.Children);
        Assert.Equal("name.txt", file.Name);
        Assert.True(file.CanExtract);
        Assert.Equal(ZipFault.None, reader.Extract(file.Entry!, _ => { }, default));
    }

    [Fact]
    public void ALongPartIsNotTaken()
    {
        Assert.True(ZipNames.TrySplit(new string('a', 255), out _, out _));
        Assert.False(ZipNames.TrySplit(new string('a', 256), out _, out _));
    }

    [Fact]
    public void TheOemPageOfThisSystem()
    {
        var page = ZipNames.OemPage();
        if (OperatingSystem.IsWindows()) Assert.True(page > 0);
        else Assert.Equal(437, page);
    }
}

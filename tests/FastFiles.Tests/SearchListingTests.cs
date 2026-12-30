using System.Buffers.Binary;
using System.Runtime.InteropServices;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests;

public sealed class SearchListingTests
{
    [Fact]
    public void ContentNeedsAKnownLocalDirectoryEvenOnAnEmptyNameReopen()
    {
        var folder = new ItemStamp(new(7, 1), 0, 0, 0, FileAttributes.Directory, 0, 1);
        Assert.True(SearchListing.CanList(folder, localOnly: true, physicalRoot: true));
        foreach (var id in new FileIdentity[] { default, new(0, 1), new(7, 0), new(7, UInt128.MaxValue) })
        {
            var unknown = folder with { Id = id };
            Assert.False(SearchListing.CanList(unknown, localOnly: true, physicalRoot: true));
            Assert.False(SearchListing.CanList(unknown, localOnly: true, physicalRoot: false));
            Assert.True(SearchListing.CanList(unknown, localOnly: false, physicalRoot: true));
            var remote = folder with { Id = id with { OnServer = true } };
            Assert.True(SearchListing.CanList(remote, localOnly: false, physicalRoot: false));
            Assert.False(SearchListing.CanList(remote, localOnly: false, physicalRoot: true));
        }
        var server = folder with { Id = folder.Id with { OnServer = true } };
        Assert.False(SearchListing.CanList(server, localOnly: true, physicalRoot: false));
        Assert.False(SearchListing.CanList(folder with { ReparseTag = 1 }, localOnly: false, physicalRoot: false));
        Assert.False(SearchListing.CanList(folder with { Attributes = FileAttributes.Directory | FileAttributes.Offline },
            localOnly: false, physicalRoot: false));
    }

    private static byte[] Entry(string name, FileAttributes attributes = FileAttributes.Archive, long size = 123,
        long written = 987, long created = 456, bool more = false)
    {
        var bytes = name.Length * sizeof(char);
        var record = new byte[(68 + bytes + 7) & ~7];
        BinaryPrimitives.WriteInt32LittleEndian(record, more ? record.Length : 0);
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(8), created);
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(24), written);
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(40), size);
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(56), (int)attributes);
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(60), bytes);
        name.AsSpan().CopyTo(MemoryMarshal.Cast<byte, char>(record.AsSpan(68)));
        return record;
    }

    [Fact]
    public void ACompleteListingIncludesTheOriginalSpellingsAndBothTimesAcrossPages()
    {
        var scan = new SearchListing();
        var link = FileAttributes.Directory | FileAttributes.ReparsePoint;
        scan.Add([.. Entry(".", more: true), .. Entry("梨𠮷.txt", more: true), .. Entry("z", link, 79)], default);
        scan.Add([.. Entry("..", more: true), .. Entry("A.", written: -1, created: long.MaxValue)], default);
        scan.Add([.. Entry("A", more: true), .. Entry("a", more: true), .. Entry("x\ny")], default);
        var listing = scan.Finish(@"C:\Grove", new(SortColumn.Size, false));
        Assert.True(listing.Complete);
        Assert.Equal(@"C:\Grove", listing.Folder);
        Assert.Equal(6, listing.Count);
        Assert.Equal(new FileEntry("z", 0, ItemStamp.Ticks(987), link) { Created = ItemStamp.Ticks(456) }, listing[0]);
        var rows = listing.Entries.ToArray();
        Assert.Contains(new FileEntry("梨𠮷.txt", 123, ItemStamp.Ticks(987), FileAttributes.Archive)
            { Created = ItemStamp.Ticks(456) }, rows);
        Assert.Contains(rows, e => e is { Name: "A.", Modified: 0, Created: 0 });
        Assert.Contains(rows, e => e.Name == "x\ny");
        Assert.Contains(rows, e => e.Name == "A");
        Assert.Contains(rows, e => e.Name == "a");
    }

    [Fact]
    public void AnEmptyFolderIsCompleteOnlyAfterTheEnd()
    {
        var scan = new SearchListing();
        var listing = scan.Finish(@"C:\Empty", default);
        Assert.True(listing.Complete);
        Assert.Equal(0, listing.Count);
        Assert.Throws<InvalidOperationException>(() => scan.Finish("other", default));
    }

    [Fact]
    public void ANameEndingAtThePageBoundaryKeepsItsRawCodeUnitsAndFileTimes()
    {
        const long last = 2_650_467_743_999_999_999;
        var scan = new SearchListing();
        var name = new string('葉', 253) + "𠮷";
        var page = Entry(name, size: long.MaxValue, written: last, created: 0);
        scan.Add(page.AsSpan(0, DirectoryEntries.NameOffset + name.Length * sizeof(char)), default);
        scan.Add(Entry("xy", size: 0, written: last + 1, created: -1), default);
        var listing = scan.Finish("folder", new(SortColumn.Unsorted, false));
        Assert.Equal(new FileEntry(name, long.MaxValue, DateTime.MaxValue.Ticks, FileAttributes.Archive)
            { Created = ItemStamp.Ticks(0) }, listing[0]);
        Assert.Equal(new FileEntry("xy", 0, 0, FileAttributes.Archive) { Created = 0 }, listing[1]);
    }

    [Fact]
    public void NamesThatCannotBeOpenedStillBelongToTheListing()
    {
        var names = new[] { "NUL", "end ", "x:y", "*?", "a\uD800" };
        var scan = new SearchListing();
        foreach (var name in names) scan.Add(Entry(name), default);
        var listing = scan.Finish("folder", new(SortColumn.Unsorted, false));
        Assert.Equal(names, listing.Entries.ToArray().Select(row => row.Name));
        Assert.All(names, name => Assert.False(SafeNames.IsReachable(name)));
    }

    [Fact]
    public void NoPrefixOfTwoRecordsPublishesTheFirstOne()
    {
        byte[] full = [.. Entry("first", more: true), .. Entry("xy")];
        for (var i = 0; i < full.Length; i++)
        {
            var scan = new SearchListing();
            Assert.Throws<IOException>(() => scan.Add(full.AsSpan(0, i), default));
            Assert.Throws<InvalidOperationException>(() => scan.Finish("folder", default));
        }
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a\0b")]
    [InlineData("a/b")]
    [InlineData(@"a\b")]
    public void BadSecondPageRetiresTheEntireFolder(string malformed)
    {
        var scan = new SearchListing();
        scan.Add([.. Entry(".", more: true), .. Entry("..", more: true), .. Entry("valid")], default);
        Assert.Throws<IOException>(() => scan.Add(Entry(malformed), default));
        Assert.Throws<InvalidOperationException>(() => scan.Finish("folder", default));
    }

    [Theory]
    [InlineData(0, 8)]
    [InlineData(0, 72)]
    [InlineData(0, 81)]
    [InlineData(0, 88)]
    [InlineData(0, -8)]
    [InlineData(60, 0)]
    [InlineData(60, 5)]
    [InlineData(60, 14)]
    [InlineData(60, 86)]
    [InlineData(60, -2)]
    public void ACorruptOffsetOrLengthOnTheSecondPageInvalidatesAllPages(int field, int value)
    {
        var scan = new SearchListing();
        scan.Add(Entry("valid"), default);
        // First record occupies 80 bytes, followed by a 72-byte record.
        byte[] page = [.. Entry("abc", more: true), .. Entry("xy")];
        BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(field), value);
        Assert.Throws<IOException>(() => scan.Add(page, default));
        Assert.Throws<InvalidOperationException>(() => scan.Add(Entry("more"), default));
        Assert.Throws<InvalidOperationException>(() => scan.Finish("folder", default));
    }

    [Fact]
    public void NegativeFileSizeIsNotAnEmptyFile()
    {
        var scan = new SearchListing();
        Assert.Throws<IOException>(() => scan.Add(Entry("leaf", size: -1), default));
        Assert.Throws<InvalidOperationException>(() => scan.Finish("folder", default));
    }

    [Fact]
    public void CancellationBetweenPagesKeepsNoPartialListing()
    {
        var scan = new SearchListing();
        scan.Add(Entry("one"), default);
        Assert.Throws<OperationCanceledException>(() => scan.Add(Entry("two"), new CancellationToken(true)));
        Assert.Throws<InvalidOperationException>(() => scan.Finish("folder", default));
    }
}

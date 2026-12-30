using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests;

public class PreviewFileTests
{
    private static FileEntry Entry(string name = "seed.bin") =>
        new(name, 300, 638_800_000_000_000_000, FileAttributes.Archive) { Created = 638_700_000_000_000_000 };

    private static Listing List(params FileEntry[] items) => Listing.Create(items, default, true, folder: @"C:\Grove");

    [Theory]
    [InlineData(@"\\mint\wood")]
    [InlineData(@"\\?\C:\Grove")]
    [InlineData(@"\\.\C:\Grove")]
    [InlineData("C:")]
    [InlineData(@"C:\Pine\..\Grove")]
    [InlineData(@"C:\Pine. ")]
    [InlineData(@"C:\Pine:Leaf")]
    [InlineData(@"C:\Grove\\Tree")]
    [InlineData("C:\\Grove\0Tree")]
    [InlineData("/oak")]
    public void A_folder_must_have_one_unambiguous_drive_path(string folder) =>
        Assert.False(PreviewFile.LocalPath(folder));

    [Theory]
    [InlineData(@"\Device\Mup\mint\wood")]
    [InlineData(@"\Device\LanmanRedirector\mint\wood")]
    [InlineData(@"\??\C:\grove")]
    [InlineData(@"\Device\HarddiskVolume")]
    [InlineData(@"\Device\HarddiskVolume3\folder")]
    [InlineData(@"\Device\HarddiskVolume3:stream")]
    [InlineData(@"\Device\HarddiskVolume２")]
    [InlineData(@"\Device\HarddiskVolumeShadowCopy3")]
    public void A_redirected_or_unknown_mapping_is_not_a_local_disk(string device) =>
        Assert.False(PreviewFile.LocalVolume(device));

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"d:\松林")]
    [InlineData("C:/Grove/")]
    public void A_local_path_may_be_the_root(string path)
    {
        Assert.True(PreviewFile.LocalPath(path));
        Assert.True(PreviewFile.LocalVolume(@"\Device\HarddiskVolume12"));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("NUL.txt")]
    [InlineData("seed.txt.")]
    [InlineData("seed:part")]
    [InlineData("seed/other")]
    [InlineData("seed\\other")]
    [InlineData("seed\0other")]
    [InlineData("seed?")]
    public void Only_one_reachable_name_is_possible(string name) =>
        Assert.NotNull(PreviewFile.Refusal(Entry(name)));

    [Theory]
    [InlineData(0x10)]
    [InlineData(0x40)]
    [InlineData(0x400)]
    [InlineData(0x1000)]
    [InlineData(0x40000)]
    [InlineData(0x400000)]
    public void Folders_links_devices_and_recall_never_qualify(int attributes) =>
        Assert.NotNull(PreviewFile.Refusal(Entry() with { Attributes = (FileAttributes)attributes }));

    [Fact]
    public void Only_the_listed_item_in_a_finished_reading_can_be_used()
    {
        var item = Entry();
        var listing = List(item);
        Assert.Null(PreviewFile.Check(listing, item, default));
        Assert.NotNull(PreviewFile.Check(listing.AsEarlier(), item, default));
        Assert.NotNull(PreviewFile.Check(Listing.Create([item], default, true, problem: "busy", folder: @"C:\Grove"), item, default));
        Assert.NotNull(PreviewFile.Check(Listing.Create([item], default, true), item, default));
        Assert.NotNull(PreviewFile.Check(List(item, item), item, default));
        Assert.NotNull(PreviewFile.Check(List(item, Entry("SEED.bin")), item, default));
        Assert.NotNull(PreviewFile.Check(List(Entry("SEED.bin")), item, default));
        Assert.NotNull(PreviewFile.Check(listing, item with { Size = 1 }, default));
        Assert.NotNull(PreviewFile.Check(listing, item with { Created = 0 }, default));
        Assert.NotNull(PreviewFile.Check(listing, item with { Modified = 0 }, default));
        Assert.NotNull(PreviewFile.Refusal(Entry() with { Size = -1 }));
        Assert.Null(PreviewFile.Refusal(Entry() with { Size = 200_000_000 }));
        Assert.NotNull(PreviewFile.Refusal(Entry() with { Size = 200_000_001 }));
        Assert.Throws<OperationCanceledException>(() => PreviewFile.Check(listing, item, new CancellationToken(true)));
    }

    [Fact]
    public void Page_positions_and_lengths_stay_within_the_original_file()
    {
        Assert.Equal(0, PreviewFile.Count(0, 0));
        Assert.Equal(256, PreviewFile.Count(256, 0));
        Assert.Equal(256, PreviewFile.Count(257, 0));
        Assert.Equal(1, PreviewFile.Count(257, 256));
        Assert.Equal(256, PreviewFile.Count(200_000_000, 199_999_744));
        foreach (var offset in new long[] { 1, -256, 512, long.MinValue, long.MaxValue })
            Assert.Throws<ArgumentOutOfRangeException>(() => PreviewFile.Count(401, offset));
        Assert.Throws<ArgumentOutOfRangeException>(() => PreviewFile.Count(256, 256));
        Assert.Throws<ArgumentOutOfRangeException>(() => PreviewFile.Count(long.MaxValue, 0));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(256)]
    public void One_page_can_take_many_reads_but_no_other_bytes(int chunk)
    {
        var into = new byte[256];
        var calls = 0;
        bool Read(long offset, Span<byte> bytes, out int got)
        {
            Assert.Equal(256 + calls++ * chunk, offset);
            got = Math.Min(chunk, bytes.Length);
            for (var i = 0; i < got; i++) bytes[i] = (byte)(offset + i);
            return true;
        }
        Assert.Equal(chunk != 0, PreviewFile.Fill(256, into, Read, default));
        if (chunk != 0) Assert.Equal(Enumerable.Range(0, 256).Select(i => (byte)i), into);
    }

    [Fact]
    public void A_read_error_or_cancellation_on_the_last_byte_discards_the_result()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Assert.False(PreviewFile.Fill(0, new byte[1], (long _, Span<byte> _, out int got) => { got = 1; return false; }, default));
        Assert.False(PreviewFile.Fill(0, new byte[1], (long _, Span<byte> _, out int got) => { got = 2; return true; }, default));
        Assert.Throws<OperationCanceledException>(() => PreviewFile.Fill(0, new byte[1],
            (long _, Span<byte> _, out int got) => { got = 1; stop.Cancel(); return true; }, stop.Token));
    }

    [Fact]
    public void Both_stamps_must_still_describe_the_same_listed_local_file()
    {
        var entry = Entry();
        var stamp = new ItemStamp(new FileIdentity(23, 43), entry.Size, entry.Modified, entry.Modified, entry.Attributes, 0, 1)
        { Created = entry.Created };
        Assert.True(PreviewFile.Matches(entry, stamp, null));
        Assert.True(PreviewFile.Matches(entry, stamp, stamp));
        foreach (var other in new[]
        {
            stamp with { Id = default }, stamp with { Id = stamp.Id with { OnServer = true } },
            stamp with { ReparseTag = 0x9000001a }, stamp with { Attributes = FileAttributes.Offline },
            stamp with { Created = stamp.Created + 1 }, stamp with { Modified = stamp.Modified + 1 },
            stamp with { Size = stamp.Size + 1 }, stamp with { Links = 0 },
            stamp with { Attributes = stamp.Attributes | FileAttributes.Hidden },
            stamp with { Changed = 0 }, stamp with { Changed = ItemStamp.Ticks(0) },
        })
        {
            Assert.False(PreviewFile.Matches(entry, other, null));
            Assert.False(PreviewFile.Matches(entry, other, stamp));
        }
        Assert.False(PreviewFile.Matches(entry, stamp with { Changed = stamp.Changed + 1 }, stamp));
        Assert.False(PreviewFile.Matches(entry, stamp with { Id = new FileIdentity(23, 44) }, stamp));
    }
}

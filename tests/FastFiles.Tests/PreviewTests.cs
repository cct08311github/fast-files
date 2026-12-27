using System.Globalization;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests;

public class PreviewTests
{
    private static FileEntry File(string name, long length = 300) =>
        new(name, length, 638_800_000_000_000_000, FileAttributes.Archive) { Created = 638_700_000_000_000_000 };

    private static Listing Folder(params FileEntry[] items) =>
        Listing.Create(items, new SortOrder(SortColumn.Name, false), true, folder: @"C:\Grove");

    private static ListRows Show(Listing listing, string? selected = null)
    {
        var rows = new ListRows();
        rows.Show(listing, null, selected, true, true, false, false, true);
        return rows;
    }

    [Theory]
    [InlineData("枝葉.txt")]
    [InlineData("枝葉.docx")]
    [InlineData("枝葉.xlsx")]
    [InlineData("枝葉.pptx")]
    [InlineData("枝葉.pdf")]
    [InlineData("枝葉.jpg")]
    [InlineData("枝葉.zip")]
    [InlineData("枝葉.exe")]
    [InlineData("枝葉.unknown")]
    [InlineData("枝葉")]
    public void The_same_byte_view_accepts_every_ending_but_only_the_visible_choice(string name)
    {
        var entry = File(name);
        var listing = Folder(entry);
        var rows = Show(listing);
        Assert.True(rows.OnParent);
        Assert.Null(rows.Preview(true).File);
        rows.MoveTo(1);
        Assert.Equal(new PreviewTarget(listing, entry, null), rows.Preview(true));
        Assert.Null(rows.Preview(false).File);
        rows.ToggleCurrent();
        rows.MoveTo(0);
        Assert.Equal(entry, rows.Preview(false).File);
    }

    [Fact]
    public void Comparison_keeps_the_visible_choice_rules_for_files_larger_than_a_preview()
    {
        var a = File("ash", PreviewFile.Limit + 1);
        var b = File("birch");
        var list = Folder(a, b);
        var rows = Show(list, a.Name);
        Assert.Null(rows.Preview(true).File);
        Assert.Null(rows.Preview(false, comparing: true).File);
        Assert.Equal(a, rows.Preview(true, comparing: true).File);
        rows.ToggleCurrent();
        rows.MoveTo(2);
        Assert.Equal(a, rows.Preview(false, comparing: true).File);
        rows.ToggleCurrent();
        Assert.Null(rows.Preview(true, comparing: true).File);
        rows.ToggleCurrent();
        rows.Show(list, [1], null, false, true, true, false, true);
        Assert.Equal(b, rows.CurrentEntry);
        Assert.Null(rows.Preview(true, comparing: true).File);
        rows.Marks.Clear();
        Assert.Equal(b, rows.Preview(true, comparing: true).File);
    }

    [Fact]
    public void One_mark_wins_until_cleared_and_a_hidden_mark_never_falls_back_to_the_cursor()
    {
        var (a, b) = (File("ash"), File("birch"));
        var listing = Folder(a, b);
        var rows = Show(listing, a.Name);
        rows.ToggleCurrent();
        rows.MoveTo(2);
        Assert.Equal(a, rows.Preview(true).File);
        rows.ToggleCurrent();
        Assert.Null(rows.Preview(true).File);
        rows.ToggleCurrent();
        Assert.Equal(a, rows.Preview(true).File);
        rows.Show(listing, [1], null, false, true, true, false, true);
        Assert.Equal(b, rows.CurrentEntry);
        Assert.Null(rows.Preview(true).File);
        rows.Marks.Clear();
        Assert.Equal(b, rows.Preview(true).File);
        rows.Marks.Restore();
        Assert.Null(rows.Preview(true).File);
        rows.Show(listing, [1, 0], null, false, true, true, false, true);
        Assert.Equal(a, rows.Preview(true).File);
        rows.Marks.Clear();
        Assert.Equal(b, rows.Preview(true).File);
    }

    [Fact]
    public void Reusing_a_filter_buffer_cannot_substitute_an_unmarked_file()
    {
        var (a, b) = (File("ash"), File("birch"));
        var listing = Folder(a, b);
        var rows = Show(listing, a.Name);
        rows.ToggleCurrent();
        int[] shown = [0];
        rows.Show(listing, shown, null, false, true, true, false, true);
        Assert.Equal(a, rows.Preview(true).File);
        shown[0] = 1;
        rows.Show(listing, shown, null, false, true, true, false, true);
        Assert.Equal(b, rows.CurrentEntry);
        Assert.Null(rows.Preview(true).File);
        Assert.Equal(0, rows.Sum().Files);
    }

    [Fact]
    public void Closing_a_stack_never_switches_a_hidden_mark_to_the_head()
    {
        var older = File("rain_v1.docx");
        var latest = File("rain_v2.docx");
        var listing = Folder(older, latest, File("orchard.txt"));
        var rows = Show(listing, older.Name);
        rows.Arrive(listing, Versions.Find(listing, TestContext.Current.CancellationToken));
        Assert.True(rows.CurrentStack is { Open: true });
        rows.ToggleCurrent();
        Assert.Equal(older, rows.Preview(true).File);
        Assert.True(rows.SetStack(false));
        Assert.Equal(latest, rows.CurrentEntry);
        Assert.Null(rows.Preview(true).File);
        Assert.True(rows.SetStack(true));
        Assert.Equal(older, rows.Preview(true).File);
    }

    [Fact]
    public void An_automatic_view_cannot_acknowledge_a_lost_file()
    {
        var first = File("ash");
        var second = File("cedar");
        var rows = Show(Folder(first, second), first.Name);
        rows.Show(Folder(second), null, null, false, true, false, false, true);
        Assert.Equal(second, rows.CurrentEntry);
        Assert.Null(rows.Preview(true).File);
        Assert.Null(rows.Preview(true).File);
        Assert.True(rows.ShowFirst(true, out var lost));
        Assert.True(lost);
        rows.MoveTo(1);
        Assert.Equal(second, rows.Preview(true).File);
    }

    [Fact]
    public void Refuse_a_directory_duplicate_outdated_listing_or_missing_search_hit()
    {
        var a = File("ash");
        var dir = File("grove") with { Attributes = FileAttributes.Directory };
        Assert.Null(Show(Folder(dir), dir.Name).Preview(true).File);
        Assert.Null(Show(Folder(a).AsEarlier(), a.Name).Preview(true).File);
        Assert.Null(Show(Folder(a), "pine").Preview(true).File);
        var rows = Show(Folder(a, a));
        rows.MoveTo(1);
        Assert.Null(rows.Preview(true).File);
    }

    private static PreviewPage Page(long length, long offset, byte[] bytes)
    {
        var entry = File("leaf", length);
        return new(offset, bytes, new ItemStamp(new FileIdentity(1, 2), length, entry.Modified, entry.Modified,
            entry.Attributes, 0, 1) { Created = entry.Created }, null);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    public void Every_byte_has_one_hex_pair_and_one_safe_printed_character(int width)
    {
        var source = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        var view = ByteView.Format(Page(257, 0, source), width);
        var positions = view.Positions.Split('\n');
        var pairs = view.Hex.Split('\n');
        var printed = view.Ascii.Split('\n');
        Assert.Equal(256 / width, positions.Length);
        Assert.Equal(positions.Length, pairs.Length);
        Assert.Equal(positions.Length, printed.Length);
        for (var row = 0; row < positions.Length; row++)
        {
            Assert.Equal((row * width).ToString("X8", CultureInfo.InvariantCulture), positions[row]);
            var hex = pairs[row].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(width, hex.Length);
            Assert.Equal(width, printed[row].Length);
            for (var i = 0; i < width; i++)
            {
                var b = source[row * width + i];
                Assert.Equal(b.ToString("X2", CultureInfo.InvariantCulture), hex[i]);
                Assert.Equal(b is >= 32 and < 127 ? (char)b : '.', printed[row][i]);
            }
        }
        Assert.Equal(256, view.Last);
        Assert.Equal("第 1 / 2 頁　1–256 / 257 位元組", view.Range);
    }

    [Fact]
    public void Empty_last_and_short_pages_have_exact_bounds_and_no_padding_bytes()
    {
        var empty = ByteView.Format(Page(0, 0, []), 16);
        Assert.Equal(new ByteView("", "", "", "空白檔案，0 位元組", 0), empty);
        var last = ByteView.Format(Page(257, 256, [0xE5]), 8);
        Assert.Equal(new ByteView("00000100", "E5", ".", "第 2 / 2 頁　257–257 / 257 位元組", 256), last);
        var maximum = ByteView.Format(Page(PreviewFile.Limit, 199_999_744, new byte[256]), 16);
        Assert.Equal(199_999_744, maximum.Last);
        Assert.Equal("第 781,250 / 781,250 頁　199,999,745–200,000,000 / 200,000,000 位元組", maximum.Range);
        Assert.Throws<ArgumentException>(() => ByteView.Format(Page(300, 0, [1]), 8));
        Assert.Throws<ArgumentException>(() => ByteView.Format(PreviewPage.Failed("忙碌"), 16));
        Assert.Throws<ArgumentOutOfRangeException>(() => ByteView.Format(Page(0, 0, []), 0));
    }
}

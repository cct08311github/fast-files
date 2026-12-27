using FastFiles.App;
using FastFiles.Core;
using Xunit;
using static FastFiles.Core.DuplicateFiles;

namespace FastFiles.Tests;

public sealed class DuplicatesTextTests
{
    private const string Root = "/grove";

    private static Item File(string folder, string name, long size) => new(folder, new FileEntry(name, size, 0, FileAttributes.Normal));

    private static readonly Group Three = new(1234,
        [File(Root, "ash", 1234), File(Path.Join(Root, "leaf"), "ash copy", 1234), File(Root, "oak", 1234)]);

    private static Result Result(State state, Counts counts, params Group[] groups) => new(state, counts, [.. groups]);

    [Fact]
    public void Each_group_is_a_heading_and_its_files()
    {
        var rows = DuplicatesText.Rows(Result(State.Complete, default, Three));
        Assert.Equal(4, rows.Count);
        Assert.Null(rows[0].File);
        Assert.Equal("3 個相同的檔案，每個 1,234 位元組，多出 2,468 位元組", DuplicatesText.Line(rows[0], Root));
        Assert.Equal(["ash", "ash copy　leaf", "oak"], rows.Skip(1).Select(r => DuplicatesText.Line(r, Root)));
        Assert.Empty(DuplicatesText.Rows(default));
    }

    [Fact]
    public void Progress_names_the_two_stages()
    {
        Assert.Equal("讀取資料夾，看過 2,000 個檔案、3 個資料夾", DuplicatesText.Progress(new(false, 3, 2000, 0, 0)));
        Assert.Equal("比較內容 5／1,000", DuplicatesText.Progress(new(true, 3, 2000, 5, 1000)));
    }

    [Fact]
    public void Only_a_search_that_left_nothing_out_has_seen_everything()
    {
        var clean = new Counts(2, 4, 0, 0, 0, 0);
        Assert.Equal("找到 1 組重複，共 3 個檔案，多出 2,468 位元組。看過 4 個檔案、2 個資料夾。全部看完。",
            DuplicatesText.Done(Result(State.Complete, clean, Three), true));
        Assert.Equal("沒有找到內容相同的檔案。看過 4 個檔案、2 個資料夾。這一層全部看完。",
            DuplicatesText.Done(Result(State.Complete, clean), false));
        // Empty files are not compared, but nothing was missed.
        Assert.Equal("沒有找到內容相同的檔案。看過 4 個檔案、2 個資料夾。7 個空檔案沒有比較。全部看完。",
            DuplicatesText.Done(Result(State.Complete, clean with { Empty = 7 }), true));
        foreach (var counts in (Counts[])[clean with { Skipped = 1 }, clean with { Unreadable = 1 }, clean with { NotEntered = 1 }])
        {
            var said = DuplicatesText.Done(Result(State.Complete, counts), true);
            Assert.DoesNotContain("全部看完", said);
            Assert.StartsWith("比較過的檔案裡沒有找到內容相同的。", said);
        }
    }

    [Fact]
    public void Everything_left_out_is_said()
    {
        Assert.Equal("比較過的檔案裡沒有找到內容相同的。看過 2,000 個檔案、1,000 個資料夾。"
            + "另有 5 個檔案沒有比較（讀不到、中途變更、離線或另有其他名稱）。2 個資料夾讀不到。4 個連結或特殊資料夾沒有進入。"
            + "3 個空檔案沒有比較。已達上限，結果不完整。",
            DuplicatesText.Done(Result(State.Limited, new(1000, 2000, 5, 3, 2, 4)), true));
        Assert.Equal("已停止，沒有結果。", DuplicatesText.Done(Result(State.Cancelled, default), true));
        Assert.Equal(DuplicatesText.LocalOnly, DuplicatesText.Done(Result(State.LocalOnly, default), true));
        Assert.Equal("無法讀取起點資料夾或核對檔案，沒有結果。", DuplicatesText.Done(default, true));
    }
}

using FastFiles.App;
using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public sealed class FindTextTests
{
    private static FileFinder.Found Row(string name, TextHit? hit = null, FileAttributes attributes = FileAttributes.Normal,
        string folder = "/grove/leaf") => new(folder, new FileEntry(name, 1234, 0, attributes), hit);

    private static FileFinder.Result Result(FileFinder.State state, FileFinder.Counts counts) =>
        new(state, state == FileFinder.State.Limited ? FileFinder.Limits.Hits : FileFinder.Limits.None, counts);

    [Fact]
    public void Only_a_search_that_left_nothing_out_has_seen_everything()
    {
        var clean = new FileFinder.Counts(2, 4, 0, 0, 0, 0);
        Assert.Equal("找到 2 項，看過 4 個檔案、2 個資料夾。全部看完。", FindText.Done(Result(FileFinder.State.Complete, clean), 2, true));
        Assert.Equal("找到 0 項，看過 4 個檔案、2 個資料夾。這一層全部看完。", FindText.Done(Result(FileFinder.State.Complete, clean), 0, false));
        foreach (var counts in (FileFinder.Counts[])[clean with { Skipped = 1 }, clean with { Unreadable = 1 }, clean with { NotEntered = 1 }])
            Assert.DoesNotContain("全部看完", FindText.Done(Result(FileFinder.State.Complete, counts), 2, true));
    }

    [Fact]
    public void A_restore_failure_reports_only_the_earlier_results_and_says_the_search_stopped()
    {
        var counts = new FileFinder.Counts(0, 2, 0, 0, 0, 0);
        Assert.Equal("找到 1 項，看過 2 個檔案、0 個資料夾。無法確認已還原檔案讀取設定，搜尋已停止，結果不完整。",
            FindText.Done(Result(FileFinder.State.RestoreFailed, counts), 1, true));
    }

    [Fact]
    public void Everything_left_out_is_said()
    {
        var counts = new FileFinder.Counts(1_000, 2_000, 5, 3, 2, 4);
        Assert.Equal("找到 10,000 項，看過 2,000 個檔案、1,000 個資料夾。另有 5 個檔案沒有核對內容（其中 3 個不是文字檔或編碼無法確定）。"
            + "2 個資料夾讀不到。4 個連結或特殊資料夾沒有進入。已達上限，結果不完整。",
            FindText.Done(Result(FileFinder.State.Limited, counts), 10_000, true));
        Assert.Equal("找到 1 項，看過 2,000 個檔案、1,000 個資料夾。另有 5 個檔案沒有核對內容。已停止，結果不完整。",
            FindText.Done(Result(FileFinder.State.Cancelled, counts with { NotText = 0, Unreadable = 0, NotEntered = 0 }), 1, true));
    }

    [Fact]
    public void A_search_that_cannot_start_says_why()
    {
        Assert.Equal("無法讀取起點資料夾，沒有結果。",
            FindText.Done(Result(FileFinder.State.Unavailable, new(0, 0, 0, 0, 1, 0)), 0, true));
        Assert.Null(FindText.Refusal("kite", "", false));
        Assert.Null(FindText.Refusal("", " ", true));
        Assert.Null(FindText.Refusal("", new string('a', 256), true));
        Assert.Equal("請填寫名稱或內容。", FindText.Refusal("  ", "", true));
        Assert.Equal("內容最多 256 個字。", FindText.Refusal("", new string('a', 257), true));
        Assert.Equal("內容不可含換行。", FindText.Refusal("", "a\nb", true));
        Assert.Equal("內容不可含換行。", FindText.Refusal("", "a\r", true));
        Assert.Equal("內容含有無法搜尋的字元。", FindText.Refusal("", "a\0b", true));
        Assert.Equal(FindText.LocalOnly, FindText.Refusal("kite", "a", false));
    }

    [Fact]
    public void A_row_names_the_folder_below_the_start_and_the_line()
    {
        var hit = new TextHit(12, 3, "a kite", TextCode.Utf8);
        Assert.Equal("a.txt", FindText.Line(Row("a.txt", folder: "/grove"), "/grove"));
        Assert.Equal("a.txt　leaf　第 12 行", FindText.Line(Row("a.txt", hit), "/grove"));
        Assert.Equal("bud（資料夾）　leaf", FindText.Line(Row("bud", attributes: FileAttributes.Directory), "/grove"));
        Assert.Contains("note.pdf.exe（最後的副檔名屬於程式檔）", FindText.Line(Row("note.pdf.exe"), "/grove"));
        Assert.DoesNotContain('\u202E', FindText.Line(Row("a\u202Ecod.exe"), "/grove"));
    }

    [Theory]
    [InlineData("red KITE flies", "kite", false, "KITE")]
    [InlineData("紙鳶與风筝", "風箏", false, "风筝")]
    [InlineData("紙鳶與风箏", "風箏", false, "风箏")]
    [InlineData("Kite kite", "kite", true, "kite")]
    [InlineData("\tindented kite", "kite", false, "kite")]
    public void The_match_is_marked_where_it_was_folded_to(string excerpt, string wanted, bool exact, string marked)
    {
        var (text, start, length) = FindText.Detail(Row("a.txt", new TextHit(2, 1, excerpt, TextCode.Big5)), wanted, exact);
        Assert.Equal(marked, text.Substring(start, length));
        Assert.Contains("行號　第 2 行\n編碼　Big5\n前後文字　" + excerpt.Replace('\t', ' '), text);
        Assert.Contains("大小　1,234 位元組", text);
    }

    [Fact]
    public void Nothing_is_marked_when_the_place_cannot_be_told()
    {
        // Longer than the excerpt that was kept.
        var (_, _, length) = FindText.Detail(Row("a.txt", new TextHit(1, 1, "aaaa", TextCode.Utf8)), "aaaaaaaa", false);
        Assert.Equal(0, length);
        Assert.Equal(0, FindText.Detail(Row("a.txt"), null, false).Length);
    }

    [Fact]
    public void Hidden_characters_of_a_file_are_shown_and_said()
    {
        var (text, start, length) = FindText.Detail(Row("a.txt", new TextHit(1, 1, "\u202Ekite\u0007", TextCode.Utf16Le)), "kite", false);
        Assert.DoesNotContain('\u202E', text);
        Assert.DoesNotContain('\u0007', text);
        Assert.Equal("kite", text.Substring(start, length));
        Assert.Contains("編碼　UTF-16 LE", text);
        Assert.Contains("部分字元已替換顯示", text);
    }
}

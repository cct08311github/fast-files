using FastFiles.App;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests;

public sealed class BatchNamesTests
{
    private static FileEntry Entry(string name) => new(name, 20, 700, FileAttributes.Archive) { Created = 500 };
    private static Listing ListingOf(IEnumerable<FileEntry> entries, string? problem = null) =>
        Listing.Create([.. entries], new(SortColumn.Name, false), true, problem, @"C:\grove");

    private static BatchNames Draft(string change, params string[] names)
    {
        var rows = names.Select(Entry).ToArray();
        return Assert.IsType<BatchNames>(BatchNames.Preview(ListingOf(rows), new Choice(rows, 0), change, default));
    }

    [Fact]
    public void A_subset_stays_in_original_choice_order_and_the_answer_is_frozen()
    {
        var rows = new[] { Entry("松木.bin"), Entry("木棉.bin"), Entry("柏木.bin") };
        var source = ListingOf(rows);
        var draft = Assert.IsType<BatchNames>(BatchNames.Preview(source, new Choice(rows, 0), "青松木.bin", default));
        var first = rows[0];
        rows[0] = Entry("別株.bin");
        Assert.Equal(3, draft.Count);
        Assert.Equal(3, draft.Included);
        Assert.Equal(first.Name, draft[0].Name);
        Assert.True(draft.Toggle(1));
        var picked = draft.Freeze();
        Assert.NotNull(picked);
        Assert.True(draft.Toggle(2));
        Assert.Equal(1, draft.Included);
        Assert.Null(draft.Freeze());
        Assert.Equal(new[] { first, rows[2] }, picked.Value.Choice.Items);
        Assert.Equal(0, picked.Value.Choice.Hidden);
        Assert.Equal(new RenamePair[] { new("松木.bin", "青松木.bin"), new("柏木.bin", "青柏木.bin") },
            picked.Value.Pairs);
        var selected = Selection.FromChoice(source, picked.Value.Choice, out var why);
        Assert.Equal(Reason.None, why);
        Assert.NotNull(selected);
        Assert.Equal(picked.Value.Pairs.Select(p => p.SourceName), selected.Items.Select(i => i.Name));
    }

    [Fact]
    public void Each_extension_change_needs_a_new_individual_opt_in()
    {
        var draft = Draft("oak.log", "oak.bin", "fir.bin", "ash.bin");
        Assert.Equal(0, draft.Included);
        Assert.Equal("待選　oak.bin　→　oak.log", draft.Line(0));
        Assert.Contains("副檔名會改變", draft.Detail(0));
        Assert.True(draft.Toggle(0));
        Assert.Equal("改名　oak.bin　→　oak.log", draft.Line(0));
        Assert.Null(draft.Freeze());
        Assert.True(draft.Toggle(2));
        var picked = draft.Freeze();
        Assert.NotNull(picked);
        Assert.Equal(new[] { "oak.log", "ash.log" }, picked.Value.Pairs.Select(p => p.TargetName));
        Assert.False(draft.IsIncluded(1));
        Assert.Equal(0, Draft("oak.txt", "oak.bin", "fir.bin", "ash.bin").Included);
    }

    [Fact]
    public void Dropping_an_unlike_number_is_never_automatic()
    {
        var draft = Draft("照片.jpg", "照片_2024.jpg", "合照_2019.jpg");
        Assert.False(draft.IsIncluded(1));
        Assert.Equal(RenameCertainty.Unsure, draft[1].Certainty);
        Assert.NotEmpty(draft[1].Reason);
        Assert.True(draft.Toggle(1));
        Assert.True(draft.IsIncluded(1));
    }

    [Theory]
    [InlineData("one", "one")]
    [InlineData("oak", "NUL")]
    [InlineData("oak.txt", "oak.exe")]
    [InlineData("oak", "../oak")]
    [InlineData("oak", "oak. ")]
    [InlineData("oak", "a\u200Db")]
    [InlineData("oak", "oak:leaf")]
    [InlineData("oak", "")]
    [InlineData("oak\uFE0F", "oak")]
    [InlineData("oak.txt", "oak.txt.cmd")]
    public void Invalid_examples_do_not_create_suggestions(string example, string change)
    {
        var rows = new[] { Entry(example), Entry("fir.bin") };
        Assert.Null(BatchNames.Preview(ListingOf(rows), new Choice(rows, 0), change, default));
    }

    [Theory]
    [InlineData("only one")]
    [InlineData("too many")]
    [InlineData("incomplete")]
    [InlineData("failed")]
    [InlineData("hidden")]
    [InlineData("folder")]
    [InlineData("link")]
    [InlineData("repeat")]
    [InlineData("case twin")]
    [InlineData("unselected twin")]
    [InlineData("different row")]
    [InlineData("unlisted")]
    public void Invalid_source_snapshots_are_rejected(string problem)
    {
        var rows = new[] { Entry("oak.bin"), Entry("fir.bin") };
        switch (problem)
        {
            case "only one": rows = [rows[0]]; break;
            case "too many": rows = [.. Enumerable.Range(0, FileOperations.BatchRenameLimit + 1).Select(i => Entry($"leaf{i}.bin"))]; break;
            case "folder": rows[1] = rows[1] with { Attributes = FileAttributes.Directory }; break;
            case "link": rows[1] = rows[1] with { Attributes = FileAttributes.ReparsePoint }; break;
            case "repeat": rows[1] = rows[0]; break;
            case "case twin": rows[1] = Entry("OAK.bin"); break;
        }
        var source = ListingOf([.. rows, Entry(problem == "unselected twin" ? "FIR.bin" : "palm.bin")],
            problem == "failed" ? "unavailable" : null);
        if (problem == "incomplete") source = source.AsEarlier();
        if (problem == "different row") rows[1] = rows[1] with { Modified = 1 };
        if (problem == "unlisted") rows[1] = Entry("absent.bin");
        Assert.Null(BatchNames.Preview(source, new Choice(rows, problem == "hidden" ? 1 : 0), "new-oak.bin", default));
    }

    [Theory]
    [InlineData("accepted", 2, null)]
    [InlineData("accepted", FileOperations.BatchRenameLimit, null)]
    [InlineData("accepted", 1, "批次改名請先選取兩個以上的檔案。")]
    [InlineData("accepted", FileOperations.BatchRenameLimit + 1, "批次改名一次最多 1,024 個檔案，請減少選取。")]
    [InlineData("hidden", 2, "另有 1 個已選取但沒有顯示，這次沒有包含。請先清除篩選。")]
    // Two selected, one of them hidden by the filter.
    [InlineData("hidden", 1, "另有 1 個已選取但沒有顯示，這次沒有包含。請先清除篩選。")]
    [InlineData("folder", 2, "批次改名只處理檔案，請取消選取資料夾或連結。")]
    [InlineData("link", 2, "批次改名只處理檔案，請取消選取資料夾或連結。")]
    [InlineData("unseen", 2, "選取的名稱含有無法使用或看不見的字元，請改用單項改名。")]
    [InlineData("failed", 2, "資料夾還沒有讀取完整，請重新整理後再試。")]
    [InlineData("incomplete", 1, "資料夾還沒有讀取完整，請重新整理後再試。")]
    [InlineData("incomplete", 2, "資料夾還沒有讀取完整，請重新整理後再試。")]
    public void A_refusal_says_why_exactly_when_there_is_no_example(string problem, int count, string? why)
    {
        var rows = Enumerable.Range(0, count).Select(i => Entry($"leaf{i}.bin")).ToArray();
        switch (problem)
        {
            case "folder": rows[1] = rows[1] with { Attributes = FileAttributes.Directory }; break;
            case "link": rows[1] = rows[1] with { Attributes = FileAttributes.ReparsePoint }; break;
            case "unseen": rows[1] = Entry("a\u200Db"); break;
        }
        var listing = ListingOf(rows, problem == "failed" ? "unavailable" : null);
        if (problem == "incomplete") listing = listing.AsEarlier();
        var choice = new Choice(rows, problem == "hidden" ? 1 : 0);
        Assert.Equal(why, BatchNames.Refusal(listing, choice));
        Assert.Equal(why is null ? rows[0].Name : null, BatchNames.Example(listing, choice));
    }

    [Fact]
    public void An_occupied_target_is_unavailable_even_if_the_user_requests_it()
    {
        var rows = new[] { Entry("oak.txt"), Entry("fir.txt"), Entry("ash.txt") };
        var listing = ListingOf([.. rows, Entry("NEW-FIR.txt") with { Attributes = FileAttributes.Directory }]);
        var draft = Assert.IsType<BatchNames>(BatchNames.Preview(listing, new Choice(rows, 0), "new-oak.txt", default));
        Assert.Equal("new-fir.txt", draft[1].NewName);
        Assert.Equal("不改　fir.txt　→　new-fir.txt", draft.Line(1));
        Assert.Contains("資料夾裡已經有這個名稱", draft.Detail(1));
        Assert.True(draft[1].NameTaken);
        Assert.False(draft[0].NameTaken);
        Assert.False(draft.CanInclude(1));
        Assert.False(draft.Toggle(1));
        Assert.False(draft.IsIncluded(1));
        Assert.Equal(2, draft.Included);
    }

    [Fact]
    public void A_missing_suggestion_cannot_be_included()
    {
        var draft = Draft("newoak.txt", "oak.txt", "fir_091.txt");
        Assert.Null(draft[1].NewName);
        Assert.Contains("無法推算", draft.Detail(1));
        Assert.False(draft.Toggle(1));
        Assert.Null(draft.Freeze());
    }

    [Fact]
    public void A_proposal_equal_to_another_original_is_never_an_available_rename()
    {
        var draft = Draft("1_2.txt", "2_1.txt", "1_2.txt");
        Assert.False(draft.CanInclude(0));
        Assert.False(draft.CanInclude(1));
        Assert.Null(draft.Freeze());
    }

    [Theory]
    [InlineData("leaf.txt", "ash.txt", "oak.txt")]
    [InlineData("newoak.txt", "oak.txt", "fir.txt")]
    public void Equal_destinations_never_become_selected(string target, string first, string other)
    {
        var draft = Draft(target, first, other);
        Assert.Equal(target, draft[1].NewName);
        Assert.True(draft[0].NameTaken);
        Assert.True(draft[1].NameTaken);
        Assert.All(Enumerable.Range(0, draft.Count), i => Assert.False(draft.CanInclude(i)));
        Assert.Equal(0, draft.Included);
    }

    [Fact]
    public void Broken_utf16_is_not_silently_repaired_for_an_example()
    {
        var rows = new[] { Entry("oak.bin"), Entry("fir.bin") };
        Assert.Null(BatchNames.Preview(ListingOf(rows), new Choice(rows, 0), "oak\udc00.bin", default));
    }

    private static string[] Targets(BatchNames draft) =>
        [.. Enumerable.Range(0, draft.Count).Select(i => draft[i].NewName!)];

    private static BatchNames Pears(string change = "香梨 01.txt") => Draft(change, "梨 01.txt", "梨 02.txt", "梨 03.txt");

    private static int Reading(BatchNames draft, string part) =>
        Enumerable.Range(1, draft.Readings.Count - 1).Single(i => draft.Readings[i].Contains(part, StringComparison.Ordinal));

    [Fact]
    public void Choosing_the_number_of_each_name_accepts_every_unambiguous_row()
    {
        var draft = Pears();
        Assert.Equal(3, draft.Readings.Count);
        Assert.Equal("尚未指定，只改沒有疑義的項目", draft.Readings[0]);
        Assert.Equal(1, draft.Included);
        draft.Read(Reading(draft, "原名的「01」"));
        Assert.Equal(3, draft.Included);
        Assert.Equal(new[] { "香梨 01.txt", "香梨 02.txt", "香梨 03.txt" }, Targets(draft));
        Assert.Equal(Targets(draft), draft.Freeze()!.Value.Pairs.Select(p => p.TargetName));
    }

    [Fact]
    public void Choosing_the_fixed_text_leaves_every_clashing_row_unavailable()
    {
        var draft = Pears();
        draft.Read(Reading(draft, " 01」"));
        Assert.All(Targets(draft), name => Assert.Equal("香梨 01.txt", name));
        Assert.All(Enumerable.Range(0, draft.Count), i => Assert.False(draft.CanInclude(i)));
        Assert.Equal(0, draft.Included);
        Assert.Null(draft.Freeze());
    }

    [Fact]
    public void Another_reading_forgets_every_consent_and_freeze_uses_the_current_one()
    {
        var draft = Pears();
        Assert.True(draft.Toggle(1));
        Assert.True(draft.Toggle(2));
        draft.Read(Reading(draft, " 01」"));
        Assert.Equal(0, draft.Included);
        draft.Read(0);
        Assert.Equal(1, draft.Included);
        Assert.False(draft.IsIncluded(1));
        draft.Read(Reading(draft, "原名的「01」"));
        Assert.True(draft.Toggle(0));
        Assert.Equal(new RenamePair[] { new("梨 02.txt", "香梨 02.txt"), new("梨 03.txt", "香梨 03.txt") },
            draft.Freeze()!.Value.Pairs);
        draft.Read(0);
        Assert.Null(draft.Freeze());
    }

    [Fact]
    public void A_changed_extension_still_needs_consent_after_a_reading_is_chosen()
    {
        var draft = Pears("香梨 01.md");
        draft.Read(Reading(draft, "原名的「01」"));
        Assert.Equal(0, draft.Included);
        Assert.All(Enumerable.Range(0, draft.Count), i =>
        {
            Assert.Equal(RenameCertainty.Unsure, draft[i].Certainty);
            Assert.True(draft.CanInclude(i));
        });
    }

    [Fact]
    public void A_single_reading_offers_no_choice()
    {
        var draft = Draft("new-oak.bin", "oak.bin", "fir.bin");
        Assert.Empty(draft.Readings);
        Assert.Equal(2, draft.Included);
    }

    [Fact]
    public void Preview_honours_cancellation()
    {
        var rows = new[] { Entry("oak.bin"), Entry("fir.bin") };
        var listing = ListingOf(rows);
        Assert.Throws<OperationCanceledException>(() =>
            BatchNames.Preview(listing, new Choice(rows, 0), "blackoak.bin", new CancellationToken(true)));
    }
}

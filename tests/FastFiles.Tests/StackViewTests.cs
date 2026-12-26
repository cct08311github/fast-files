using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public class StackViewTests
{
    private static FileEntry File_(string name, long time) => new(name, 1, time, FileAttributes.Normal);

    // The older version 1.2 was copied later and so has the newest time.
    private static readonly Listing Folder = Listing.Create(
    [
        File_("月結報告 v1.1.docx", 10), File_("月結報告 v1.2.docx", 90), File_("月結報告 v1.3.docx", 40),
        File_("月結報告 v1.3.pdf", 30), File_("月結報告 v1.2.pdf", 20), File_("其他.txt", 5),
    ], new SortOrder(SortColumn.Name, false));

    private static readonly HashSet<string> None = [];

    private static int At(Listing listing, string name)
    {
        for (var i = 0; i < listing.Count; i++) if (listing[i].Name == name) return i;
        throw new ArgumentException(name);
    }

    private static string[] Names(Listing listing, StackView view) => [.. view.Rows.Select(i => listing[i].Name)];

    private static VersionGroups Given(params string[] newestFirst) =>
        new([new VersionStack([.. newestFirst.Select(n => new VersionFile(At(Folder, n), 5, 4, []))], true)], []);

    private static HashSet<string> Closed(VersionGroups groups) =>
        [.. groups.Stacks.Select(s => StackView.KeyOf(Folder, s.Files.Select(f => f.Index)))];

    [Fact]
    public void A_closed_stack_is_one_row_for_the_file_that_is_put_first_whatever_the_times_say()
    {
        var given = Given("月結報告 v1.3.docx", "月結報告 v1.2.docx", "月結報告 v1.1.docx");
        var view = StackView.Arrange(Folder, given, None, Closed(given));
        Assert.Equal(4, view.Rows.Length);
        Assert.True(view.Of(At(Folder, "月結報告 v1.3.docx")) is { Head: true, Open: false, Files: 3, UnclearOrder: true });
        Assert.Equal(0, view.StackOf(At(Folder, "月結報告 v1.1.docx")));
        Assert.Null(view.Of(At(Folder, "月結報告 v1.1.docx")));
    }

    [Fact]
    public void Any_file_of_a_stack_names_it_as_open_and_the_order_stays_as_given()
    {
        var view = StackView.Arrange(Folder, Given("月結報告 v1.3.docx", "月結報告 v1.2.docx", "月結報告 v1.1.docx"),
            new HashSet<string> { "月結報告 v1.1.docx" });
        var names = Names(Folder, view);
        var head = Array.IndexOf(names, "月結報告 v1.3.docx");
        Assert.Equal(["月結報告 v1.3.docx", "月結報告 v1.2.docx", "月結報告 v1.1.docx"], names[head..(head + 3)]);
    }

    [Fact]
    public void A_stack_without_a_firm_verdict_shows_every_member()
    {
        var given = Given("月結報告 v1.3.docx", "月結報告 v1.2.docx", "月結報告 v1.1.docx");
        var view = StackView.Arrange(Folder, given, None);
        Assert.Equal(Folder.Count, view.Rows.Length);
        Assert.True(view.Of(At(Folder, "月結報告 v1.3.docx")) is { Head: true, Open: true, Files: 3 });
    }

    [Fact]
    public void Endings_never_share_a_stack_and_each_stack_opens_alone()
    {
        var groups = Versions.Find(Folder, TestContext.Current.CancellationToken);
        Assert.Equal(2, groups.Stacks.Count);
        Assert.All(groups.Stacks, s => Assert.True(s.Firm));
        var initial = StackView.Arrange(Folder, groups, None);
        Assert.Equal(3, initial.Rows.Length);
        foreach (var group in groups.Stacks)
            Assert.True(initial.Of(group.Shown) is { Head: true, Open: false });
        // Ask to open the pdf stack only, leaving the other closed by hand.
        var closed = Closed(new VersionGroups([.. groups.Stacks.Where(s => Folder[s.Shown].Name.EndsWith(".docx", StringComparison.Ordinal))], []));
        var view = StackView.Arrange(Folder, groups, new HashSet<string> { "月結報告 v1.2.pdf" }, closed);
        var docx = view.StackOf(At(Folder, "月結報告 v1.3.docx"))!.Value;
        var pdf = view.StackOf(At(Folder, "月結報告 v1.3.pdf"))!.Value;
        Assert.NotEqual(docx, pdf);
        Assert.Contains("月結報告 v1.2.pdf", Names(Folder, view));
        Assert.DoesNotContain("月結報告 v1.1.docx", Names(Folder, view));
        Assert.All(view.Members(docx), i => Assert.EndsWith(".docx", Folder[i].Name));
        // docx and pdf are only offered as belonging together.
        Assert.Contains(groups.Suggestions, s => s.Contains(At(Folder, "月結報告 v1.3.docx")) && s.Contains(At(Folder, "月結報告 v1.3.pdf")));
    }

    [Fact]
    public void A_changed_group_waits_for_a_fresh_verdict_before_closing()
    {
        var groups = Versions.Find(Folder, TestContext.Current.CancellationToken);
        var later = Listing.Create([File_("月結報告 v1.3.docx", 40), File_("月結報告 v1.1.docx", 10)],
            new SortOrder(SortColumn.Modified, true));
        var carried = StackView.Carry(groups, Folder, later);
        Assert.False(Assert.Single(carried.Stacks).Firm);
        Assert.Equal(2, StackView.Arrange(later, carried, None).Rows.Length);
        var fresh = Versions.Find(later, TestContext.Current.CancellationToken);
        Assert.True(Assert.Single(fresh.Stacks).Firm);
        Assert.Single(StackView.Arrange(later, fresh, None).Rows);
        var unchanged = StackView.Carry(fresh, later, Folder);
        Assert.True(Assert.Single(unchanged.Stacks).Firm);
    }

    [Fact]
    public void A_directory_replacing_a_file_cannot_be_carried_into_a_stack()
    {
        var groups = Versions.Find(Folder, TestContext.Current.CancellationToken);
        var later = Listing.Create([File_("月結報告 v1.3.docx", 40), File_("月結報告 v1.1.docx", 10),
            new FileEntry("月結報告 v1.2.docx", 0, 90, FileAttributes.Directory)], new SortOrder(SortColumn.Name, false));
        var carried = StackView.Carry(groups, Folder, later);
        var stack = Assert.Single(carried.Stacks);
        Assert.False(stack.Firm);
        Assert.Equal(2, stack.Files.Count);
        var folder = At(later, "月結報告 v1.2.docx");
        Assert.DoesNotContain(carried.Suggestions, group => group.Contains(folder));
        var view = StackView.Arrange(later, carried, None);
        Assert.Null(view.StackOf(folder));
        Assert.Equal(later.Count, view.Rows.Length);
        Assert.Equal(later.Count, StackView.Arrange(later, groups, None).Rows.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_incomplete_firm_stack_shows_both_remaining_files(bool directory)
    {
        var listing = Listing.Create([File_("說明 v1.txt", 1), File_("說明 v2.txt", 2),
            new FileEntry("目錄", 0, 0, FileAttributes.Directory)], new SortOrder(SortColumn.Name, false));
        var fresh = Versions.Find(listing, TestContext.Current.CancellationToken);
        var stack = Assert.Single(fresh.Stacks);
        Assert.True(stack.Firm);
        Assert.Equal(2, stack.Files.Count);
        var missing = new VersionFile(directory ? At(listing, "目錄") : 99, 0, 0, []);
        var incomplete = stack with { Files = [.. stack.Files, missing] };
        var view = StackView.Arrange(listing, new VersionGroups([incomplete], []), None);
        Assert.Equal(listing.Count, view.Rows.Length);
        Assert.All(stack.Files, file => Assert.True(view.Of(file.Index) is { Open: true, Files: 2 }));
        Assert.Null(view.StackOf(missing.Index));
    }

    [Fact]
    public void Groups_are_carried_to_another_reading_by_the_names()
    {
        var groups = Given("月結報告 v1.3.docx", "月結報告 v1.2.docx", "月結報告 v1.1.docx");
        var later = Listing.Create([File_("新.txt", 100), File_("月結報告 v1.3.docx", 40), File_("月結報告 v1.1.docx", 10)], new SortOrder(SortColumn.Modified, true));
        var carried = StackView.Carry(groups, Folder, later);
        Assert.Equal(["月結報告 v1.3.docx", "月結報告 v1.1.docx"], Assert.Single(carried.Stacks).Files.Select(f => later[f.Index].Name));
        var gone = Listing.Create([File_("月結報告 v1.1.docx", 10)], new SortOrder(SortColumn.Name, false));
        Assert.Empty(StackView.Carry(groups, Folder, gone).Stacks);
    }

    [Fact]
    public void A_mark_inside_a_closed_stack_is_counted_and_never_chosen()
    {
        var given = Given("月結報告 v1.3.docx", "月結報告 v1.1.docx");
        var view = StackView.Arrange(Folder, given, None, Closed(given));
        var marks = new MarkSet();
        marks.Add(Folder[At(Folder, "月結報告 v1.3.docx")]);
        marks.Add(Folder[At(Folder, "月結報告 v1.1.docx")]);
        var choice = marks.Choose(view.Rows.Select(i => Folder[i]), null);
        Assert.Equal(["月結報告 v1.3.docx"], choice.Items.Select(e => e.Name));
        Assert.Equal(1, choice.Hidden);
    }

    [Fact]
    public void Groups_that_do_not_fit_hide_nothing()
    {
        var groups = new VersionGroups([new VersionStack([new VersionFile(99, 0, 0, []), new VersionFile(0, 0, 0, [])], false)], []);
        Assert.Equal(Folder.Count, StackView.Arrange(Folder, groups, None).Rows.Length);
    }
}

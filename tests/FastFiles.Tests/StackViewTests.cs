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
    public void Endings_never_share_a_stack_and_each_stack_opens_alone()
    {
        var groups = Versions.Find(Folder, TestContext.Current.CancellationToken);
        Assert.Equal(2, groups.Stacks.Count);
        // The pdf stack is left open, the other closed by hand.
        var closed = Closed(new VersionGroups([.. groups.Stacks.Where(s => Folder[s.Shown].Name.EndsWith(".docx", StringComparison.Ordinal))], []));
        var view = StackView.Arrange(Folder, groups, None, closed);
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

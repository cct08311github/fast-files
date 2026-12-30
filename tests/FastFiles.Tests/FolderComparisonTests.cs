using FastFiles.Core;
using Xunit;
using Input = FastFiles.Tests.FileComparisonTests.Input;
using static FastFiles.Core.FolderComparison;

namespace FastFiles.Tests;

public sealed class FolderComparisonTests
{
    private const string A = @"C:\wood", B = @"D:\stone";
    private static Listing List(string folder, params FileEntry[] entries) =>
        Listing.Create(entries, new(SortColumn.Unsorted, false), true, folder: folder);
    private static FileEntry RowOf(string name, long size = 3) => new Input(name, size, 1).Entry;
    private static Input? Unexpected(string folder, string name) => throw new InvalidOperationException();
    private sealed class Sink(Action<Progress> report) : IProgress<Progress>
    {
        public void Report(Progress value) => report(value);
    }

    [Theory]
    [InlineData(@"C:\wood")]
    [InlineData(@"c:\WOOD\")]
    [InlineData("c:/wood")]
    [InlineData(@"\\host\wood")]
    [InlineData(@"\\?\D:\stone")]
    [InlineData(@"D:\stone\..")]
    [InlineData("D:stone")]
    public void Invalid_or_repeated_folder_is_not_a_comparison(string second)
    {
        var file = RowOf("oak");
        Assert.Equal(State.Unavailable, Compare(List(A, file), List(second, file), default, null, Unexpected).Status);
    }

    [Fact]
    public void Both_listings_must_be_complete_and_not_have_a_problem()
    {
        var file = RowOf("oak");
        var ok = List(A, file);
        var damaged = Listing.Create([file], default, true, "busy", B);
        foreach (var bad in new[] { List(B, file).AsEarlier(), damaged, Listing.Empty })
        {
            Assert.Equal(State.Unavailable, Compare(ok, bad, default, null, Unexpected).Status);
            Assert.Equal(State.Unavailable, Compare(bad, ok, default, null, Unexpected).Status);
        }
    }

    [Fact]
    public void Every_spelling_is_accounted_for_once_and_neither_ambiguous_side_is_opened()
    {
        var left = List(A, RowOf("A"), RowOf("a"), RowOf("birch"), RowOf("CEDAR"), RowOf("oak"), RowOf("palm"));
        var right = List(B, RowOf("ash"), RowOf("oak"), RowOf("A"), RowOf("cedar"), RowOf("OAK"));
        var result = Compare(left, right, default, null, Unexpected);
        Assert.Equal(State.Complete, result.Status);
        Assert.Equal(new Row[] {
            new(0, null, Kind.Ambiguous), new(1, null, Kind.Ambiguous), new(2, null, Kind.LeftOnly),
            new(3, 3, Kind.CaseConflict), new(4, null, Kind.Ambiguous), new(5, null, Kind.LeftOnly),
            new(null, 0, Kind.RightOnly), new(null, 1, Kind.Ambiguous), new(null, 2, Kind.Ambiguous),
            new(null, 4, Kind.Ambiguous)
        }, result.Rows.ToArray());
    }

    [Fact]
    public void Neither_folders_nor_unsupported_names_or_types_are_ever_read()
    {
        static FileEntry Folder(string name) => RowOf(name) with { Attributes = FileAttributes.Directory };
        var result = Compare(List(A, Folder("ash"), Folder("tree"), RowOf("link") with { Attributes = FileAttributes.ReparsePoint },
            RowOf("one") with { Attributes = FileAttributes.Offline }, RowOf("con.txt"), RowOf("leaf:x")),
            List(B, Folder("ash"), Folder("other"), RowOf("link"), RowOf("tree"), RowOf("leaf:x")), default, null, Unexpected);
        Assert.Equal(State.Complete, result.Status);
        Assert.Equal([Kind.Directory, Kind.TypeConflict, Kind.Unsupported, Kind.Unsupported,
            Kind.Unsupported, Kind.Unsupported, Kind.Directory], result.Rows.Select(r => r.Difference).ToArray());
    }

    [Theory]
    [InlineData("empty", Kind.EqualMainStream, null)]
    [InlineData("same file", Kind.SameFile, null)]
    [InlineData("same id on another disk", Kind.Unverified, null)]
    [InlineData("equal", Kind.EqualMainStream, null)]
    [InlineData("prefix", Kind.DifferentMainStream, 65536L)]
    [InlineData("last byte", Kind.DifferentMainStream, 65536L)]
    [InlineData("changed", Kind.Unverified, null)]
    [InlineData("lost path", Kind.Unverified, null)]
    [InlineData("close", Kind.Unverified, null)]
    [InlineData("short", Kind.Unverified, null)]
    [InlineData("denied", Kind.Unverified, null)]
    public void Same_name_uses_two_held_objects_and_keeps_an_error_local_to_its_row(string test, Kind kind, long? difference)
    {
        long size = test == "empty" ? 0 : 65537;
        var a = new Input("oak", size, 1) { MaxRead = 117, ChangeAt = test == "changed" ? 2 : 0 };
        var b = new Input("oak", test == "prefix" ? 65536 : size, test.StartsWith("same", StringComparison.Ordinal) ? 1u : 2u)
        {
            DifferentAt = test == "last byte" ? 65536 : -1,
            MissingAt = test == "lost path" ? 2 : 0,
            MaxRead = test == "short" ? 0 : 103,
            FailClose = test == "close",
        };
        if (test == "same id on another disk") b.Device = @"\Device\HarddiskVolume5";
        var where = new List<string>();
        var result = Compare(List(A, a.Entry, RowOf("birch")), List(B, RowOf("ash"), b.Entry), default, null,
            (folder, name) =>
            {
                Assert.Equal("oak", name);
                where.Add(folder);
                if (folder == A) return a;
                Assert.False(a.Closed);
                if (test == "denied") throw new UnauthorizedAccessException();
                return b;
            });
        Assert.Equal(State.Complete, result.Status);
        Assert.Equal(new Row[] { new(0, 1, kind, difference), new(1, null, Kind.LeftOnly), new(null, 0, Kind.RightOnly) },
            result.Rows.ToArray());
        Assert.Equal([A, B], where);
        Assert.True(a.Closed);
        Assert.Equal(test != "denied", b.Closed);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("opening")]
    [InlineData("reading")]
    [InlineData("report")]
    public void Cancellation_discards_even_earlier_rows_and_closes_the_pair(string when)
    {
        using var stop = new CancellationTokenSource();
        var a = new Input("oak", 131073, 1);
        var b = new Input("oak", 131073, 2);
        if (when == "before") stop.Cancel();
        if (when == "reading") b.OnRead = _ => stop.Cancel();
        var result = Compare(List(A, RowOf("birch"), a.Entry), List(B, b.Entry), stop.Token,
            new Sink(p => { if (when == "report" && p.Checked == p.Total) stop.Cancel(); }), (folder, _) =>
            {
                if (when == "opening") stop.Cancel();
                return folder == A ? a : b;
            });
        Assert.Equal(State.Cancelled, result.Status);
        Assert.Empty(result.Rows);
        Assert.Equal(when != "before", a.Closed);
        Assert.Equal(when is "reading" or "report", b.Closed);
    }

    [Fact]
    public void Memory_and_progress_are_bounded_and_a_truncated_folder_never_looks_complete()
    {
        var rows = Enumerable.Range(0, Limit).Select(i => RowOf($"leaf{i}")).ToArray();
        var left = List(A, rows);
        var progress = new List<Progress>();
        var result = Compare(left, List(B), default, new Sink(progress.Add), Unexpected);
        Assert.Equal(State.Complete, result.Status);
        Assert.Equal(Limit, result.Rows.Length);
        Assert.InRange(progress.Count, 1, 102);
        Assert.Equal(new(Limit, Limit), progress[^1]);
        var tooMany = Compare(left, List(B, rows[0]), default, null, Unexpected);
        Assert.Equal(State.TooMany, tooMany.Status);
        Assert.Empty(tooMany.Rows);
    }
}

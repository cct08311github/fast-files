using FastFiles.Core;
using Xunit;
using Input = FastFiles.Tests.FileComparisonTests.Input;
using static FastFiles.Core.ContentSearch;

namespace FastFiles.Tests;

public sealed class ContentSearchTests
{
    private const string Root = @"C:\Grove";
    private static Listing List(params FileEntry[] rows) => Listing.Create(rows, default, true, folder: Root);

    private sealed class Sink(Action<Progress> report) : IProgress<Progress>
    {
        public void Report(Progress value) => report(value);
    }

    [Fact]
    public void Search_returns_only_the_first_offset_per_file_in_the_exact_listing_and_closes_before_the_next_open()
    {
        var first = new Input("amber", 65541, 7) { DifferentAt = 65536, MaxRead = 173 };
        var later = new Input("willow", 11, 9) { DifferentAt = 4 };
        var empty = new Input("birch", 0, 8);
        var other = new Input("cedar", 1024, 10);
        var all = new[] { first, empty, other, later };
        var listing = List(later.Entry, first.Entry, other.Entry, empty.Entry);
        var events = new List<Progress>();
        var index = 0;
        var result = Find(listing, "STS", LiteralEncoding.Utf8, default, new Sink(events.Add), (path, name) =>
        {
            Assert.Equal(Root, path);
            Assert.All(all.Take(index), input => Assert.True(input.Closed));
            Assert.Equal(all[index].Entry.Name, name);
            return all[index++];
        });
        Assert.Equal((State.Complete, 4, 0), (result.Status, result.Checked, result.Skipped));
        Assert.Equal([new Hit(0, 65535), new Hit(3, 3)], result.Hits.ToArray());
        Assert.Equal(Enumerable.Range(0, 5).Select(i => new Progress(i, 4)), events);
        Assert.All(all, item =>
        {
            Assert.True(item.Closed);
            Assert.Equal((2, 2), (item.Checks, item.PathChecks));
            Assert.InRange(item.LargestRequest, 1, 65536);
        });
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("problem")]
    [InlineData("missing")]
    [InlineData("network")]
    [InlineData("unsupported")]
    public void Do_not_open_anything_in_a_listing_that_cannot_be_verified(string problem)
    {
        var listing = Listing.Create([new Input("oak", 1, 1).Entry], default, problem != "stale",
            problem == "problem" ? "unavailable" : null,
            problem switch { "missing" => null, "network" => @"\\grove\forest", "unsupported" => "C:grove", _ => Root });
        var result = Find(listing, "S", LiteralEncoding.Utf8, default, null, open: (_, _) => throw new InvalidOperationException());
        Assert.Equal(State.Unavailable, result.Status);
        Assert.True(result.Hits.IsDefaultOrEmpty);
    }

    [Theory]
    [InlineData("", (int)LiteralEncoding.Utf8)]
    [InlineData("S", 19)]
    public void No_open_for_an_invalid_query(string text, int encoding)
    {
        var result = Find(List(new Input("oak", 1, 1).Entry), text, (LiteralEncoding)encoding, default, null,
            open: (_, _) => throw new InvalidOperationException());
        Assert.Equal(State.InvalidQuery, result.Status);
        Assert.Empty(result.Hits);
    }

    [Fact]
    public void Skip_case_twins_even_with_directories_and_do_not_touch_links_or_placeholders()
    {
        var file = new Input("acorn", 7, 1);
        var entry = file.Entry;
        var listing = List(entry, entry with { Name = "maple" }, entry with { Name = "MAPLE" },
            entry with { Name = "oak" }, entry with { Name = "Oak", Attributes = FileAttributes.Directory },
            entry with { Name = "ash", Attributes = FileAttributes.Offline },
            entry with { Name = "fir", Attributes = FileAttributes.ReparsePoint },
            entry with { Name = "elm", Attributes = (FileAttributes)0x0040_0000 },
            entry with { Name = "cedar", Created = 0 }, entry with { Name = "birch", Size = -1 });
        var result = Find(listing, "S", LiteralEncoding.Utf8, default, null, open: (path, name) =>
        {
            Assert.Equal((Root, "acorn"), (path, name));
            return file;
        });
        Assert.Equal((State.Complete, 1, 8), (result.Status, result.Checked, result.Skipped));
        Assert.Equal("acorn", listing[Assert.Single(result.Hits).Index].Name);
    }

    [Theory]
    [InlineData("no open")]
    [InlineData("access")]
    [InlineData("io")]
    [InlineData("read")]
    [InlineData("shorter")]
    [InlineData("longer")]
    [InlineData("path before")]
    [InlineData("path after")]
    [InlineData("changed")]
    [InlineData("unidentified")]
    [InlineData("close")]
    [InlineData("stale and close")]
    public void Failures_and_late_changes_count_once_and_cannot_publish_a_hit(string failure)
    {
        var suspect = new Input("amber", 80, 1)
        {
            FailAt = failure == "read" ? 0 : -1,
            MissingAt = failure switch { "path before" => 1, "path after" => 2, _ => 0 },
            ChangeAt = failure is "changed" or "stale and close" ? 2 : 0,
            FailClose = failure is "close" or "stale and close",
            Length = failure switch { "shorter" => 79, "longer" => 81, _ => 80 },
        };
        if (failure == "unidentified") suspect.Stamp = null;
        var other = new Input("oak", 1, 2);
        var result = Find(List(other.Entry, suspect.Entry), "S", LiteralEncoding.Utf8, default, null, open: (_, name) =>
            name == other.Entry.Name ? other : failure switch
            {
                "no open" => null,
                "access" => throw new UnauthorizedAccessException(),
                "io" => throw new IOException(),
                _ => suspect,
            });
        Assert.Equal((State.Complete, 1, 1), (result.Status, result.Checked, result.Skipped));
        Assert.Equal(new Hit(1, 0), Assert.Single(result.Hits));
        Assert.True(other.Closed);
        Assert.Equal(failure is not ("no open" or "access" or "io"), suspect.Closed);
    }

    [Theory]
    [InlineData("start")]
    [InlineData("acquire")]
    [InlineData("read")]
    [InlineData("error")]
    [InlineData("progress")]
    [InlineData("end")]
    public void Cancellation_discards_all_hits_and_releases_every_open_input(string when)
    {
        using var stop = new CancellationTokenSource();
        var first = new Input("ash", 8, 1);
        var last = new Input("oak", 80000, 2);
        if (when == "start") stop.Cancel();
        if (when == "read") last.OnRead = _ => stop.Cancel();
        var sink = new Sink(p =>
        {
            if (when == "progress" && p.Visited == 1 || when == "end" && p.Visited == p.Total) stop.Cancel();
        });
        var result = Find(List(first.Entry, last.Entry), "S", LiteralEncoding.Utf8, stop.Token, sink, (_, name) =>
        {
            if (name == first.Entry.Name) return first;
            if (when is "acquire" or "error") stop.Cancel();
            if (when == "error") throw new IOException();
            return last;
        });
        Assert.Equal((State.Cancelled, 0, 0), (result.Status, result.Checked, result.Skipped));
        Assert.Empty(result.Hits);
        Assert.Equal(when != "start", first.Closed);
        Assert.Equal(when is "acquire" or "read" or "end", last.Closed);
        if (when == "acquire") Assert.Equal(0, last.Checks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_hit_limit_allows_counting_trailing_directories_and_unsupported_entries(bool anotherFile)
    {
        var sample = new Input("test", 1, 1).Entry;
        var rows = Enumerable.Range(0, HitLimit).Select(i => sample with { Name = $"leaf{i}" }).ToList();
        rows.Add(sample with { Name = "forest", Attributes = FileAttributes.Directory });
        rows.Add(sample with { Name = "pine", Attributes = FileAttributes.ReparsePoint });
        if (anotherFile) rows.Add(sample with { Name = "tree" });
        var opened = 0;
        var result = Find(List([.. rows]), "S", LiteralEncoding.Utf8, default, null, (_, name) =>
            new Input(name, 1, (uint)++opened));
        Assert.Equal(anotherFile ? State.Limited : State.Complete, result.Status);
        Assert.Equal((HitLimit, HitLimit, HitLimit, 1), (result.Hits.Length, opened, result.Checked, result.Skipped));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_exact_limit_is_complete_only_if_the_listing_ends_there(bool extra)
    {
        var sample = new Input("test", 1, 1).Entry;
        var rows = Enumerable.Range(0, HitLimit + (extra ? 1 : 0)).Select(i => sample with { Name = $"leaf{i}" }).ToArray();
        var opened = 0;
        var reports = new List<Progress>();
        var result = Find(List(rows), "S", LiteralEncoding.Utf8, default, new Sink(reports.Add), (_, name) =>
            new Input(name, 1, (uint)++opened));
        Assert.Equal(extra ? State.Limited : State.Complete, result.Status);
        Assert.Equal((HitLimit, HitLimit, HitLimit, 0), (result.Hits.Length, opened, result.Checked, result.Skipped));
        Assert.Equal(new Hit(HitLimit - 1, 0), result.Hits[^1]);
        Assert.InRange(reports.Count, 1, 101);
        Assert.Equal(!extra, reports[^1].Visited == rows.Length);
    }
}

using FastFiles.Core;
using Xunit;
using Input = FastFiles.Tests.FileComparisonTests.Input;
using static FastFiles.Core.DuplicateFiles;

namespace FastFiles.Tests;

public sealed class DuplicateFilesTests
{
    private const string Root = @"C:\Grove";
    private static Listing List(params FileEntry[] items) =>
        Listing.Create(items, new(SortColumn.Unsorted, false), true, folder: Root);

    private sealed class Sink(Action<Progress> report) : IProgress<Progress>
    {
        public void Report(Progress value) => report(value);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void The_scan_limit_never_claims_a_complete_search_when_a_candidate_is_left_out(int extra)
    {
        var rows = new FileEntry[FileLimit + extra];
        var template = new Input("seed", 1, 1).Entry;
        for (int i = 0; i < rows.Length; i++) rows[i] = template with { Name = $"seed{i}", Size = i };
        // Exactly one file for each size. None needs to be opened.
        var progress = new List<Progress>();
        var result = Find(List(rows), default, new Sink(progress.Add), (_, _) => throw new InvalidOperationException());
        Assert.Equal(extra == 0 ? State.Complete : State.Limited, result.Status);
        Assert.Equal((FileLimit, 0), (result.Checked, result.Skipped));
        Assert.Empty(result.Groups);
        Assert.InRange(progress.Count, 1, 102);
        Assert.Equal(new(FileLimit, FileLimit, false), progress[^1]);
    }

    [Fact]
    public void Compare_only_size_and_digest_candidates_and_keep_empty_files_separate()
    {
        var inputs = new List<Input>();
        var progress = new List<Progress>();
        long[] sizes = [0, 65537, 0, 1, 65537, 65537, 65537, 0];
        var rows = sizes.Select((size, i) => new Input($"leaf{i}", size, (uint)i + 1).Entry).ToArray();
        var result = Find(List(rows), default, new Sink(progress.Add), (folder, name) =>
        {
            Assert.Equal(Root, folder);
            Assert.InRange(inputs.Count(i => !i.Closed), 0, 1);
            var at = Array.FindIndex(rows, e => e.Name == name);
            Assert.NotEqual(3, at);
            var input = new Input(name, sizes[at], (uint)at + 1) { DifferentAt = at == 5 ? 65536 : -1, MaxRead = 103 };
            inputs.Add(input);
            return input;
        });
        Assert.Equal((State.Complete, 8, 0), (result.Status, result.Checked, result.Skipped));
        Assert.Equal(2, result.Groups.Length);
        Assert.Equal([0, 2, 7], Assert.Single(result.Groups, g => g.Size == 0).Indexes.ToArray());
        Assert.Equal([1, 4, 6], Assert.Single(result.Groups, g => g.Size == 65537).Indexes.ToArray());
        Assert.Equal(13, inputs.Count);
        Assert.Single(inputs, i => i.Entry.Name == "leaf5");
        Assert.All(inputs, i =>
        {
            Assert.True(i.Closed);
            Assert.InRange(i.LargestRequest, 1, 65536);
        });
        Assert.Contains(new Progress(8, 8, false), progress);
        Assert.Equal(new Progress(6, 6, true), progress[^1]);
    }

    [Theory]
    [InlineData("content")]
    [InlineData("stamp")]
    [InlineData("replaced")]
    [InlineData("lost path")]
    [InlineData("unreadable")]
    [InlineData("length")]
    [InlineData("close")]
    [InlineData("new link")]
    [InlineData("missing")]
    [InlineData("access")]
    public void A_digest_is_never_a_verdict_and_late_changes_exclude_the_member(string failure)
    {
        var inputs = new List<Input>();
        var rows = new[] { "a", "b", "c" }.Select((name, i) => new Input(name, 65539, (uint)i + 1).Entry).ToArray();
        var result = Find(List(rows), default, null, (_, name) =>
        {
            var later = inputs.Count >= 3 && name == "b";
            if (later && failure == "access") throw new UnauthorizedAccessException();
            if (later && failure == "missing") return null;
            var input = new Input(name, 65539, later && failure == "replaced" ? 9u : (uint)(name[0] - 'a' + 1))
            {
                DifferentAt = later && failure == "content" ? 65538 : -1,
                FailAt = later && failure == "unreadable" ? 65536 : -1,
                Length = later && failure == "length" ? 65540 : 65539,
                MissingAt = later && failure == "lost path" ? 2 : 0,
                ChangeAt = later && failure == "stamp" ? 2 : 0,
                FailClose = later && failure == "close",
            };
            if (later && failure == "new link") input.Stamp = input.Stamp! with { Links = 2 };
            inputs.Add(input);
            return input;
        });
        Assert.Equal((State.Complete, 2, 1), (result.Status, result.Checked, result.Skipped));
        Assert.Equal([0, 2], Assert.Single(result.Groups).Indexes.ToArray());
        Assert.All(inputs, i => Assert.True(i.Closed));
    }

    [Theory]
    [InlineData("stamp")]
    [InlineData("path")]
    [InlineData("close")]
    [InlineData("identity")]
    public void Losing_the_held_representative_discards_the_whole_group(string failure)
    {
        var inputs = new List<Input>();
        var rows = new[] { "a", "b", "c" }.Select((name, i) => new Input(name, 3, (uint)i + 1).Entry).ToArray();
        var result = Find(List(rows), default, null, (_, name) =>
        {
            var first = inputs.Count == 3;
            var input = new Input(name, 3, first && failure == "identity" ? 44u : (uint)(name[0] - 'a' + 1))
            {
                ChangeAt = first && failure == "stamp" ? 2 : 0,
                MissingAt = first && failure == "path" ? 2 : 0,
                FailClose = first && failure == "close",
            };
            inputs.Add(input);
            return input;
        });
        Assert.Equal((State.Complete, 0, 3), (result.Status, result.Checked, result.Skipped));
        Assert.Empty(result.Groups);
        Assert.All(inputs, i => Assert.True(i.Closed));
    }

    [Theory]
    [InlineData("bad length")]
    [InlineData("reader")]
    [InlineData("changed")]
    [InlineData("close")]
    [InlineData("alias")]
    [InlineData("same identity")]
    public void No_match_for_an_inconclusive_read_or_two_names_of_one_object(string failure)
    {
        var inputs = new List<Input>();
        var result = Find(List(new Input("a", 1, 1).Entry, new Input("b", 1, 2).Entry), default, null, (_, name) =>
        {
            var bad = name == "b";
            var input = new Input(name, 1, !bad || failure == "same identity" ? 1u : 2u)
            {
                ChangeAt = bad && failure == "changed" ? 2 : 0,
                FailAt = bad && failure == "reader" ? 1 : -1,
                Length = bad && failure == "bad length" ? 2 : 1,
                FailClose = bad && failure == "close",
            };
            if (bad && failure == "alias") input.Stamp = input.Stamp! with { Links = 2 };
            inputs.Add(input);
            return input;
        });
        Assert.Empty(result.Groups);
        Assert.Equal((State.Complete, 1, 1), (result.Status, result.Checked, result.Skipped));
        Assert.All(inputs, i => Assert.True(i.Closed));
    }

    [Theory]
    [InlineData("start")]
    [InlineData("hash")]
    [InlineData("confirm")]
    [InlineData("final")]
    public void Cancel_at_either_pass_discards_results_and_releases_inputs(string when)
    {
        using var stop = new CancellationTokenSource();
        if (when == "start") stop.Cancel();
        var rows = new[] { "a", "b", "c" }.Select((name, i) => new Input(name, 3, (uint)i + 1).Entry).ToArray();
        var inputs = new List<Input>();
        var result = Find(List(rows), stop.Token, new Sink(p =>
        {
            if (when == "final" && p.Verifying && p.Visited == p.Count) stop.Cancel();
        }), (_, name) =>
        {
            var input = new Input(name, 3, (uint)(name[0] - 'a' + 1));
            if (when == "hash" && inputs.Count == 1 || when == "confirm" && inputs.Count == 5)
                input.OnRead = _ => stop.Cancel();
            inputs.Add(input);
            return input;
        });
        Assert.Equal(State.Cancelled, result.Status);
        Assert.Empty(result.Groups);
        Assert.All(inputs, input => Assert.True(input.Closed));
    }

    [Fact]
    public void Exclude_ambiguous_names_links_and_stale_lists_before_opening()
    {
        var row = new Input("oak", 15, 1).Entry;
        var listing = List(row, row with { Name = "OAK" }, row with { Name = "fir", Attributes = FileAttributes.ReparsePoint },
            row with { Name = "ash", Attributes = FileAttributes.Directory });
        var result = Find(listing, default, null, (_, _) => throw new InvalidOperationException());
        Assert.Equal((State.Complete, 0, 3), (result.Status, result.Checked, result.Skipped));
        Assert.Empty(result.Groups);
        foreach (var bad in new[] { listing.AsEarlier(), Listing.Create([row], default, true, folder: @"\\grove\wood") })
        {
            var missing = Find(bad, default, null, (_, _) => throw new InvalidOperationException());
            Assert.Equal(State.Unavailable, missing.Status);
            Assert.True(missing.Groups.IsDefaultOrEmpty);
        }
    }
}

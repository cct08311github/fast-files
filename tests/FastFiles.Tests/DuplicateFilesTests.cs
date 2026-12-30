using FastFiles.Core;
using FastFiles.Core.Operations;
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

    // One folder. No progress between the first and the last report of a stage, so that the reports are certain.
    private static Result Find(Listing listing, CancellationToken stop, IProgress<Progress>? progress,
        Func<string, string, FileComparison.IInput?> open) => DuplicateFiles.Find(listing.Folder!, false, progress, stop,
            new DuplicateFiles.Source((_, _, _) => listing, open) { Interval = TimeSpan.FromHours(1) });

    private static string[] Names(Group group) => [.. group.Files.Select(f => f.Entry.Name)];

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void The_scan_limit_never_claims_a_complete_search_when_a_candidate_is_left_out(int extra)
    {
        var rows = new FileEntry[FileLimit + extra];
        var template = new Input("seed", 1, 1).Entry;
        for (int i = 0; i < rows.Length; i++) rows[i] = template with { Name = $"seed{i}", Size = i + 1 };
        // Exactly one file for each size. None needs to be opened.
        var progress = new List<Progress>();
        var result = Find(List(rows), default, new Sink(progress.Add), (_, _) => throw new InvalidOperationException());
        Assert.Equal(extra == 0 ? State.Complete : State.Limited, result.Status);
        Assert.Equal((FileLimit, 0), (result.Counts.Files, result.Counts.Skipped));
        Assert.Empty(result.Groups);
        Assert.InRange(progress.Count, 1, 102);
        Assert.Equal(new(false, 1, FileLimit, 0, 0), progress[^1]);
    }

    [Fact]
    public void Compare_only_size_and_digest_candidates_and_leave_empty_files_out()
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
            Assert.Equal(65537, sizes[at]);
            var input = new Input(name, sizes[at], (uint)at + 1) { DifferentAt = at == 5 ? 65536 : -1, MaxRead = 103 };
            inputs.Add(input);
            return input;
        });
        Assert.Equal((State.Complete, new Counts(1, 5, 0, 3, 0, 0)), (result.Status, result.Counts));
        var group = Assert.Single(result.Groups);
        Assert.Equal(65537, group.Size);
        Assert.Equal(["leaf1", "leaf4", "leaf6"], Names(group));
        Assert.All(group.Files, f => Assert.Equal(Root, f.Folder));
        // The start of four, then all of four, then the three that are still alike.
        Assert.Equal(11, inputs.Count);
        Assert.Equal(2, inputs.Count(i => i.Entry.Name == "leaf5"));
        Assert.All(inputs, i =>
        {
            Assert.True(i.Closed);
            Assert.InRange(i.LargestRequest, 1, 65536);
        });
        Assert.Contains(new Progress(false, 1, 8, 0, 0), progress);
        Assert.Equal(new Progress(true, 1, 8, 11, 11), progress[^1]);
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
    public void A_digest_is_never_a_verdict_and_late_changes_exclude_the_member(string failure) =>
        A_late_change(failure, opens: 6);

    // Between reading the start of a file and reading all of it.
    [Theory]
    [InlineData("stamp")]
    [InlineData("changed between")]
    [InlineData("replaced")]
    [InlineData("lost path")]
    [InlineData("unreadable")]
    [InlineData("length")]
    [InlineData("close")]
    [InlineData("new link")]
    [InlineData("missing")]
    [InlineData("access")]
    public void The_second_read_must_find_the_same_file_as_the_first(string failure) => A_late_change(failure, opens: 3);

    private static void A_late_change(string failure, int opens)
    {
        var inputs = new List<Input>();
        var rows = new[] { "a", "b", "c" }.Select((name, i) => new Input(name, 65539, (uint)i + 1).Entry).ToArray();
        var seen = 0;
        var result = Find(List(rows), default, null, (_, name) =>
        {
            var later = seen++ >= opens && name == "b";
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
            if (later && failure == "changed between") input.Stamp = input.Stamp! with { Changed = input.Stamp.Changed + 1 };
            inputs.Add(input);
            return input;
        });
        Assert.Equal((State.Complete, 2, 1), (result.Status, result.Counts.Files, result.Counts.Skipped));
        Assert.Equal(["a", "c"], Names(Assert.Single(result.Groups)));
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
        Assert.Equal((State.Complete, 0, 3), (result.Status, result.Counts.Files, result.Counts.Skipped));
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
        Assert.Equal((State.Complete, 1, 1), (result.Status, result.Counts.Files, result.Counts.Skipped));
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
            if (when == "final" && p.Comparing && p.Done == p.Total) stop.Cancel();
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
        Assert.Equal((State.Complete, 0, 3), (result.Status, result.Counts.Files, result.Counts.Skipped));
        Assert.Empty(result.Groups);
        foreach (var (bad, state) in new[]
        {
            (listing.AsEarlier(), State.Unavailable),
            (Listing.Create([row], default, true, folder: @"\\grove\wood"), State.LocalOnly),
        })
        {
            var missing = Find(bad, default, null, (_, _) => throw new InvalidOperationException());
            Assert.Equal(state, missing.Status);
            Assert.Empty(missing.Groups);
        }
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("comparison")]
    [InlineData("restore")]
    [InlineData("restore throws")]
    [InlineData("after success")]
    public void A_failed_restore_discards_every_group_even_when_cancelled(string step)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var inputs = new List<Input>();
        var closedAtRestore = -1;
        var listing = List(new Input("a", 3, 1).Entry, new Input("b", 3, 2).Entry);
        var source = new DuplicateFiles.Source((_, _, token) =>
        {
            if (step == "directory") stop.Cancel();
            token.ThrowIfCancellationRequested();
            return listing;
        }, (_, name) =>
        {
            var input = new Input(name, 3, name == "a" ? 1u : 2u);
            if (step == "comparison") input.OnRead = _ => stop.Cancel();
            inputs.Add(input);
            return input;
        })
        {
            DirectoryMode = step == "directory" ? FailRestore : null,
            Mode = FailRestore,
        };
        Progress last = default;
        var result = DuplicateFiles.Find(Root, true, new Sink(value => last = value), stop.Token, source);
        Assert.Equal(step != "after success", stop.IsCancellationRequested);
        if (step == "after success") Assert.Equal(new Progress(true, 1, 2, 4, 4), last);
        Assert.Equal(State.Unavailable, result.Status);
        Assert.Empty(result.Groups);
        Assert.Equal(step switch { "directory" => 0, "comparison" => 1, _ => 4 }, inputs.Count);
        Assert.Equal(inputs.Count, closedAtRestore);
        Assert.All(inputs, input => Assert.True(input.Closed));

        sbyte FailRestore(sbyte value)
        {
            if (value == 2) return 1;
            closedAtRestore = inputs.Count(input => input.Closed);
            if (step is "restore" or "restore throws") stop.Cancel();
            if (step == "restore throws") throw new EntryPointNotFoundException();
            return -1;
        }
    }

    private sealed class Tree
    {
        private readonly Dictionary<string, List<FileEntry>> _folders = new() { [Root] = [] };
        private readonly Dictionary<string, (byte[] Content, uint Number)> _files = [];
        private uint _next;
        public readonly List<string> Opened = [];
        public readonly HashSet<string> Broken = [];

        public string Folder(string parent, string name, FileAttributes attributes = FileAttributes.Directory)
        {
            _folders[parent].Add(new(name, 0, 1, attributes));
            var path = Path.Join(parent, name);
            _folders.TryAdd(path, []);
            return path;
        }

        public void File(string parent, string name, byte[] content)
        {
            _folders[parent].Add(new Bytes(content).Entry(name));
            _files[Path.Join(parent, name)] = (content, ++_next);
        }

        public DuplicateFiles.Source Source => new DuplicateFiles.Source((folder, order, _) =>
            Listing.Create(_folders[folder].ToArray(), order, !Broken.Contains(folder), null, folder), (folder, name) =>
        {
            Opened.Add(name);
            var (content, number) = _files[Path.Join(folder, name)];
            return new Numbered(content, number);
        });

        public Result Find(bool subfolders = true, DuplicateFiles.Source? source = null) =>
            DuplicateFiles.Find(Root, subfolders, null, TestContext.Current.CancellationToken, source ?? Source);
    }

    private sealed class Numbered(byte[] content, uint number) : FileComparison.IInput
    {
        private readonly Bytes _bytes = new(content);
        public string? Device => _bytes.Device;
        public ItemStamp? Inspect() => _bytes.Inspect()! with { Id = new(7, number) };
        public bool PathMatches() => true;
        public bool Read(long offset, Span<byte> into, out int read) => _bytes.Read(offset, into, out read);
        public void Dispose() => _bytes.Dispose();
    }

    private static byte[] Filled(int length, byte value = 1, int last = -1)
    {
        var bytes = new byte[length];
        Array.Fill(bytes, value);
        if (last >= 0) bytes[^1] = (byte)last;
        return bytes;
    }

    [Fact]
    public void Groups_reach_across_folders_and_come_in_the_order_of_what_they_take()
    {
        var tree = new Tree();
        var sub = tree.Folder(Root, "sub");
        var deep = tree.Folder(sub, "deep");
        tree.File(Root, "small b", Filled(9));
        tree.File(sub, "small a", Filled(9));
        tree.File(deep, "small c", Filled(9));
        tree.File(sub, "large 2", Filled(70_000, 2));
        tree.File(Root, "large 1", Filled(70_000, 2));
        // Same size and start as the large ones.
        tree.File(deep, "large 3", Filled(70_000, 2, 3));
        // Two groups that take the same room, ordered by their first path.
        tree.File(sub, "z", Filled(20, 4));
        tree.File(deep, "z", Filled(20, 4));
        tree.File(Root, "y", Filled(20, 5));
        tree.File(deep, "y", Filled(20, 5));
        var result = tree.Find();
        Assert.Equal((State.Complete, new Counts(3, 10, 0, 0, 0, 0)), (result.Status, result.Counts));
        Assert.Equal([70_000, 20, 20, 9], result.Groups.Select(g => g.Size));
        Assert.Equal([70_000, 20, 20, 18], result.Groups.Select(g => g.Extra));
        Assert.Equal(["large 1", "large 2"], Names(result.Groups[0]));
        Assert.Equal([deep, sub], result.Groups[2].Files.Select(f => f.Folder));
        Assert.Equal(["y", "y"], Names(result.Groups[1]));

        var top = tree.Find(subfolders: false);
        Assert.Equal((State.Complete, new Counts(1, 3, 0, 0, 0, 0)), (top.Status, top.Counts));
        Assert.Empty(top.Groups);
    }

    [Fact]
    public void Files_that_differ_at_the_start_are_not_read_to_the_end()
    {
        var tree = new Tree();
        tree.File(Root, "a", Filled(70_000, 1));
        tree.File(Root, "b", Filled(70_000, 2));
        var result = tree.Find();
        Assert.Equal((State.Complete, 2), (result.Status, result.Counts.Files));
        Assert.Equal(["a", "b"], tree.Opened);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Failing_to_restore_a_directory_stops_before_any_comparison(bool readFailed)
    {
        var tree = new Tree();
        tree.File(Root, "a", Filled(5));
        tree.File(Root, "b", Filled(5));
        var first = tree.Folder(Root, "apple");
        tree.Folder(Root, "berry");
        var entered = new List<string>();
        var read = tree.Source.Read;
        Assert.NotNull(read);
        var restores = 0;
        var source = tree.Source with
        {
            DirectoryMode = value => (sbyte)(value == 2 ? 1 : ++restores == 2 ? -1 : 2),
            Read = (folder, order, stop) =>
            {
                entered.Add(folder);
                if (folder == first && readFailed) throw new IOException();
                return read(folder, order, stop);
            },
        };
        var result = tree.Find(source: source);
        Assert.Equal((State.Unavailable, 1), (result.Status, result.Counts.Folders));
        Assert.Empty(result.Groups);
        Assert.Empty(tree.Opened);
        Assert.Equal([Root, first], entered);
        Assert.Equal(2, restores);
    }

    [Fact]
    public void Links_and_unreadable_folders_are_counted_and_limits_are_said()
    {
        var tree = new Tree();
        tree.Folder(Root, "junction", FileAttributes.Directory | FileAttributes.ReparsePoint);
        var broken = tree.Folder(Root, "broken");
        var sub = tree.Folder(Root, "sub");
        tree.Folder(sub, "deeper");
        tree.Broken.Add(broken);
        tree.File(Root, "a", Filled(5));
        tree.File(sub, "a", Filled(5));
        var result = tree.Find();
        Assert.Equal((State.Complete, new Counts(3, 2, 0, 0, 1, 1)), (result.Status, result.Counts));
        Assert.Single(result.Groups);
        foreach (var source in new[] { tree.Source with { Depth = 1 }, tree.Source with { Folders = 3 } })
        {
            var cut = tree.Find(source: source);
            Assert.Equal((State.Limited, 2), (cut.Status, cut.Counts.Folders));
            Assert.Single(cut.Groups);
        }
    }
}

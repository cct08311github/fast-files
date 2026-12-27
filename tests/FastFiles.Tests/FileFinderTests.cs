using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;
using static FastFiles.Core.FileFinder;

namespace FastFiles.Tests;

/// <summary>A file of the content given, as a listing and as an input.</summary>
internal sealed class Bytes(byte[] content) : FileComparison.IInput
{
    public bool Closed { get; private set; }
    public FileEntry Entry(string name) => new(name, content.Length, 638_800_000_000_000_000, FileAttributes.Archive)
        { Created = 638_700_000_000_000_000 };
    public string? Device => @"\Device\HarddiskVolume2";
    public ItemStamp? Inspect() => new ItemStamp(new FileIdentity(7, 1), content.Length, 638_800_000_000_000_000,
        638_800_000_000_000_001, FileAttributes.Archive, 0, 1) { Created = 638_700_000_000_000_000 };
    public bool PathMatches() => true;
    public void Dispose() => Closed = true;

    public bool Read(long offset, Span<byte> into, out int read)
    {
        read = (int)Math.Clamp(content.Length - offset, 0, into.Length);
        if (read > 0) content.AsSpan((int)offset, read).CopyTo(into);
        return true;
    }
}

public sealed class FileFinderTests
{
    private const string Root = @"C:\Grove";

    private sealed class Sink<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class Tree
    {
        private readonly Dictionary<string, List<FileEntry>> _folders = new() { [Root] = [] };
        private readonly Dictionary<string, byte[]> _files = [];
        public readonly HashSet<string> Partial = [], Broken = [], Throwing = [];
        public readonly List<string> Read = [], Opened = [];

        public string Folder(string parent, string name, FileAttributes attributes = FileAttributes.Directory)
        {
            _folders[parent].Add(new(name, 0, 1, attributes));
            var path = Path.Join(parent, name);
            _folders.TryAdd(path, []);
            return path;
        }

        public void File(string parent, string name, string content = "seed") => File(parent, name, System.Text.Encoding.UTF8.GetBytes(content));

        public void File(string parent, string name, byte[] content)
        {
            _folders[parent].Add(new Bytes(content).Entry(name));
            _files[Path.Join(parent, name)] = content;
        }

        public FileFinder.Source Source => new((folder, order, stop) =>
        {
            stop.ThrowIfCancellationRequested();
            Read.Add(folder);
            if (Throwing.Contains(folder)) throw new UnauthorizedAccessException();
            return Listing.Create(_folders[folder].ToArray(), order, !Partial.Contains(folder),
                Broken.Contains(folder) ? "unavailable" : null, folder);
        }, (folder, name) =>
        {
            Opened.Add(name);
            return new Bytes(_files[Path.Join(folder, name)]);
        }) { Interval = TimeSpan.Zero, Slice = Timeout.InfiniteTimeSpan };
    }

    private static (Result Result, List<Found> Found) Run(Tree tree, string? names, string? text = null, bool subfolders = true,
        FileFinder.Source? source = null, string root = Root)
    {
        var found = new List<Found>();
        var result = Find(root, new(names, text is null ? null : TextQuery.Create(text, false), subfolders), default,
            new Sink<Found[]>(found.AddRange), null, TestContext.Current.CancellationToken, source ?? tree.Source);
        return (result, found);
    }

    private static Tree Sample()
    {
        var tree = new Tree();
        var a = tree.Folder(Root, "apple");
        var b = tree.Folder(Root, "berry");
        var deep = tree.Folder(a, "seed box");
        tree.File(Root, "root seed.txt", "nothing");
        tree.File(a, "one.txt", "a SEED here");
        tree.File(deep, "seed.log", "x\r\nseed");
        tree.File(b, "two.txt", "seed");
        return tree;
    }

    [Fact]
    public void Names_of_files_and_folders_are_found_depth_first_in_the_order_of_the_listing()
    {
        var tree = Sample();
        var (result, found) = Run(tree, "SEED");
        Assert.Equal(["root seed.txt", "seed box", "seed.log"], found.Select(f => f.Entry.Name));
        Assert.All(found, f => Assert.Null(f.Hit));
        Assert.Equal(Path.Join(Root, "apple"), found[1].Folder);
        Assert.Equal(new(State.Complete, Limits.None, new(4, 4, 0, 0, 0, 0)), result);
        Assert.Equal([Root, Path.Join(Root, "apple"), Path.Join(Root, "apple", "seed box"), Path.Join(Root, "berry")], tree.Read);
        Assert.Empty(tree.Opened);
    }

    [Fact]
    public void Content_is_found_only_in_files_whose_name_also_matches()
    {
        var tree = Sample();
        var (result, found) = Run(tree, "", "seed");
        Assert.Equal(["one.txt", "seed.log", "two.txt"], found.Select(f => f.Entry.Name));
        Assert.Equal(new TextHit(2, 1, "seed", TextCode.Utf8), found[1].Hit);
        Assert.Equal(new(4, 4, 0, 0, 0, 0), result.Counts);

        var again = Sample();
        var (both, named) = Run(again, "seed", "seed");
        Assert.Equal(["seed.log"], named.Select(f => f.Entry.Name));
        Assert.Equal(["root seed.txt", "seed.log"], again.Opened);
        Assert.Equal((2, 0), (both.Counts.Files, both.Counts.Skipped));
    }

    [Fact]
    public void Without_subfolders_only_the_one_folder_is_read()
    {
        var tree = Sample();
        var (result, found) = Run(tree, "seed", subfolders: false);
        Assert.Equal(["root seed.txt"], found.Select(f => f.Entry.Name));
        Assert.Equal([Root], tree.Read);
        Assert.Equal(new(State.Complete, Limits.None, new(1, 1, 0, 0, 0, 0)), result);
    }

    [Fact]
    public void Links_cloud_folders_and_unclear_names_are_named_but_not_entered()
    {
        var tree = new Tree();
        tree.Folder(Root, "junction", FileAttributes.Directory | FileAttributes.ReparsePoint);
        tree.Folder(Root, "offline", FileAttributes.Directory | FileAttributes.Offline);
        tree.Folder(Root, "recall", FileAttributes.Directory | (FileAttributes)0x0040_0000);
        tree.Folder(Root, "dotted.");
        tree.Folder(Root, "twin");
        tree.Folder(Root, "TWIN");
        tree.Folder(Root, "plain");
        var (result, found) = Run(tree, "n");
        Assert.Equal([Root, Path.Join(Root, "plain")], tree.Read);
        Assert.Equal(6, result.Counts.NotEntered);
        Assert.Equal(["junction", "offline", "plain", "twin", "TWIN"],
            found.Select(f => f.Entry.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ThenByDescending(n => n, StringComparer.Ordinal));
    }

    [Fact]
    public void Folders_that_cannot_be_read_are_counted_and_the_search_goes_on()
    {
        var tree = new Tree();
        foreach (var name in new[] { "partial", "broken", "denied", "fine" })
        {
            var path = tree.Folder(Root, name);
            tree.File(path, "seed");
            if (name == "partial") tree.Partial.Add(path);
            if (name == "broken") tree.Broken.Add(path);
            if (name == "denied") tree.Throwing.Add(path);
        }
        var (result, found) = Run(tree, null, "seed");
        Assert.Equal((State.Complete, 3, 2), (result.Status, result.Counts.Unreadable, result.Counts.Folders));
        Assert.Equal(Path.Join(Root, "fine"), Assert.Single(found).Folder);

        // Content that cannot be read safely at all.
        var (none, nothing) = Run(tree, null, "seed", source: tree.Source with { Open = null });
        if (!OperatingSystem.IsWindows()) Assert.Equal((State.Complete, 5, 0), (none.Status, none.Counts.Unreadable, none.Counts.Folders));
        Assert.Empty(nothing);
    }

    [Fact]
    public void Content_that_is_no_text_or_cannot_be_opened_is_counted()
    {
        var tree = new Tree();
        tree.File(Root, "a.bin", [1, 0, 0, 0, 2, 0, 0, 0]);
        tree.File(Root, "b.txt");
        var (result, found) = Run(tree, null, "seed");
        Assert.Equal(new(1, 1, 1, 1, 0, 0), result.Counts);
        Assert.Single(found);
    }

    // Hits in the second, third and fifth of six files.
    private static Tree Flat()
    {
        var tree = new Tree();
        tree.File(Root, "a", "none");
        tree.File(Root, "b", "seed");
        tree.File(Root, "c", "seed");
        tree.File(Root, "d", [1, 0, 0, 0, 2, 0, 0, 0]);
        tree.File(Root, "e", "seed");
        tree.File(Root, "f", "none");
        tree.Folder(Root, "sub");
        tree.File(Path.Join(Root, "sub"), "g", "seed");
        return tree;
    }

    [Fact]
    public void Parts_of_a_folder_add_up_to_the_whole_and_each_is_reported()
    {
        var (whole, all) = Run(Flat(), null, "seed");
        var tree = Flat();
        var batches = new List<Found[]>();
        var counts = new List<Counts>();
        var parts = Find(Root, new(null, TextQuery.Create("seed", false), true), default, new Sink<Found[]>(batches.Add),
            new Sink<Counts>(counts.Add), default, tree.Source with { Slice = TimeSpan.Zero });
        Assert.Equal(whole, parts);
        Assert.Equal(new(2, 6, 1, 1, 0, 0), parts.Counts);
        Assert.Equal(all, batches.SelectMany(b => b));
        Assert.Equal([1, 1, 1, 1], batches.Select(b => b.Length));
        // One for each of the six files of the root, one for the folder below and the last one.
        Assert.Equal(8, counts.Count);
        Assert.Equal((0, 2), (counts[1].Folders, counts[1].Files));
        Assert.Equal(["a", "b", "c", "d", "e", "f", "g"], tree.Opened);
    }

    [Fact]
    public void Cancellation_between_parts_opens_nothing_more()
    {
        using var stop = new CancellationTokenSource();
        var tree = Flat();
        var result = Find(Root, new(null, TextQuery.Create("seed", false), true), default,
            new Sink<Found[]>(_ => stop.Cancel()), null, stop.Token, tree.Source with { Slice = TimeSpan.Zero });
        Assert.Equal(State.Cancelled, result.Status);
        Assert.Equal(["a", "b"], tree.Opened);
    }

    [Fact]
    public void A_lost_part_keeps_the_earlier_ones_and_counts_the_folder_as_unread()
    {
        var tree = Flat();
        var made = 0;
        var source = tree.Source with
        {
            Slice = TimeSpan.Zero,
            // The third part is read, and then its result is lost.
            Around = part => { var seen = part(); return ++made == 3 ? default : seen; },
        };
        var (result, found) = Run(tree, null, "seed", source: source);
        Assert.Equal(new(State.Complete, Limits.None, new(1, 3, 0, 0, 1, 0)), result);
        Assert.Equal(["b", "g"], found.Select(f => f.Entry.Name));
        Assert.Equal(["a", "b", "c", "g"], tree.Opened);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public void The_hit_limit_holds_where_one_part_ends(int limit, bool more)
    {
        foreach (var slice in new[] { TimeSpan.Zero, Timeout.InfiniteTimeSpan })
        {
            var tree = Flat();
            var (result, found) = Run(tree, null, "seed", source: tree.Source with { Slice = slice, Hits = limit });
            Assert.Equal(more ? (State.Limited, Limits.Hits) : (State.Complete, Limits.None), (result.Status, result.Reached));
            Assert.Equal(limit, found.Count);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("seed")]
    public void The_hit_limit_is_reported_only_when_there_is_more(string? text)
    {
        var tree = Sample();
        var names = text is null ? "seed" : null;
        var (exact, all) = Run(tree, names, text, source: tree.Source with { Hits = 3 });
        Assert.Equal((State.Complete, Limits.None, 3), (exact.Status, exact.Reached, all.Count));

        var (cut, two) = Run(tree, names, text, source: tree.Source with { Hits = 2 });
        Assert.Equal((State.Limited, Limits.Hits, 2), (cut.Status, cut.Reached, two.Count));
    }

    [Fact]
    public void The_folder_limit_stops_and_the_depth_limit_only_leaves_out_what_is_deeper()
    {
        var tree = Sample();
        var (folders, _) = Run(tree, "seed", source: tree.Source with { Folders = 2 });
        Assert.Equal((State.Limited, Limits.Folders, 2), (folders.Status, folders.Reached, folders.Counts.Folders));
        Assert.Equal(2, tree.Read.Count);

        tree = Sample();
        var (all, _) = Run(tree, "seed", source: tree.Source with { Folders = 4, Depth = 2 });
        Assert.Equal(State.Complete, all.Status);

        tree = Sample();
        var (depth, found) = Run(tree, "txt", source: tree.Source with { Depth = 1 });
        Assert.Equal((State.Limited, Limits.Depth), (depth.Status, depth.Reached));
        Assert.Equal(["root seed.txt", "one.txt", "two.txt"], found.Select(f => f.Entry.Name));
    }

    [Fact]
    public void A_deep_tree_needs_no_recursion()
    {
        var tree = new Tree();
        var folder = Root;
        for (var i = 0; i < 200; i++) folder = tree.Folder(folder, "d");
        var (result, found) = Run(tree, "d");
        Assert.Equal((State.Limited, Limits.Depth, 129, 129), (result.Status, result.Reached, result.Counts.Folders, found.Count));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Nothing_to_look_for_is_no_query(string? names)
    {
        var tree = Sample();
        var (result, _) = Run(tree, names);
        Assert.Equal(State.InvalidQuery, result.Status);
        Assert.Empty(tree.Read);
    }

    [Theory]
    [InlineData(@"\\grove\share")]
    [InlineData("relative")]
    public void Content_is_only_searched_on_local_disks(string root)
    {
        var tree = Sample();
        var (result, _) = Run(tree, null, "seed", root: root);
        Assert.Equal(State.LocalOnly, result.Status);
        Assert.Empty(tree.Read);
    }

    [Fact]
    public void Batches_come_once_a_folder_at_most_and_close_ones_are_joined()
    {
        foreach (var (interval, batches, reports) in new[] { (TimeSpan.Zero, 4, 5), (TimeSpan.FromHours(1), 2, 2) })
        {
            var tree = Sample();
            var found = new List<Found[]>();
            var counts = new List<Counts>();
            var result = Find(Root, new("t", null, true), default, new Sink<Found[]>(found.Add), new Sink<Counts>(counts.Add),
                default, tree.Source with { Interval = interval });
            Assert.Equal(State.Complete, result.Status);
            Assert.InRange(found.Count, 1, batches);
            Assert.Equal(reports, counts.Count);
            Assert.Equal(result.Counts, counts[^1]);
            Assert.Equal(3, found.Sum(b => b.Length));
        }
    }

    [Theory]
    [InlineData("start")]
    [InlineData("read")]
    [InlineData("open")]
    [InlineData("found")]
    [InlineData("end")]
    public void Cancellation_stops_without_reading_on(string when)
    {
        using var stop = new CancellationTokenSource();
        var tree = Sample();
        var source = tree.Source;
        var read = source.Read;
        var open = source.Open!;
        source = source with
        {
            Read = (folder, order, token) => { if (when == "read" && folder != Root) stop.Cancel(); return read(folder, order, token); },
            Open = (folder, name) => { if (when == "open") stop.Cancel(); return open(folder, name); },
        };
        if (when == "start") stop.Cancel();
        var reports = 0;
        var result = Find(Root, new(null, TextQuery.Create("seed", false), true), default,
            new Sink<Found[]>(_ => { if (when == "found") stop.Cancel(); }),
            new Sink<Counts>(_ => { if (when == "end" && ++reports == 5) stop.Cancel(); }), stop.Token, source);
        Assert.Equal(State.Cancelled, result.Status);
        Assert.InRange(tree.Read.Count, when == "start" ? 0 : 1, when == "end" ? 4 : 2);
    }
}

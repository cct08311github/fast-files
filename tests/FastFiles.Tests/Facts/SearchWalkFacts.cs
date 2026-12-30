using System.Runtime.Versioning;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

[SupportedOSPlatform("windows")]
public sealed class SearchWalkFacts : WindowsFacts
{
    private sealed class During<T>(Action<T> visit) : IProgress<T>
    {
        public void Report(T value) => visit(value);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("content")]
    [InlineData("duplicates")]
    public void F156_AQueuedDirectoryNowPointingElsewhereIsUnreadable(string search)
    {
        var root = Box.Folder("garden");
        var first = Box.Folder("garden", "ash");
        var next = Box.Folder("garden", "oak");
        var outside = Box.Folder("outside");
        var original = Box.File(root, "a.txt", "seed");
        Box.File(first, "b.txt", "seed");
        var later = Box.File(next, "c.txt", "seed");
        var other = Box.File(outside, "d.txt", "seed");
        var stop = TestContext.Current.CancellationToken;
        var changed = false;

        // Real directory and file reads must always use the Windows mode, even with test settings.
        static sbyte SimulatedMode(sbyte _) => throw new InvalidOperationException("Simulated mode used on disk");

        // Report runs on the search thread. At this point the children of garden have been queued.
        void Replace(int folders)
        {
            if (changed || folders != 1) return;
            Directory.Move(first, first + ".kept");
            Other.Junction(first, outside);
            changed = true;
        }

        if (search == "duplicates")
        {
            var result = DuplicateFiles.Find(root, true, new During<DuplicateFiles.Progress>(p => Replace(p.Folders)), stop,
                DuplicateFiles.Disk with { Interval = TimeSpan.Zero, DirectoryMode = SimulatedMode, Mode = SimulatedMode });
            Expect("unreadable child", "only original and later", result.Counts.ToString(),
                result.Status == DuplicateFiles.State.Complete && result.Counts == new DuplicateFiles.Counts(2, 2, 0, 0, 1, 0));
            var group = Assert.Single(result.Groups);
            Assert.Equal(["a.txt", "c.txt"], group.Files.Select(f => f.Entry.Name).Order(StringComparer.Ordinal));
        }
        else
        {
            var hits = new List<FileFinder.Found>();
            var query = new FileFinder.FindQuery("txt", search == "content" ? TextQuery.Create("seed", false) : null, true);
            var result = FileFinder.Find(root, query, default, new During<FileFinder.Found[]>(hits.AddRange),
                new During<FileFinder.Counts>(p => Replace(p.Folders)), stop,
                FileFinder.Disk with { Interval = TimeSpan.Zero, DirectoryMode = SimulatedMode, Mode = SimulatedMode });
            Expect("unreadable child", "only original and later", result.Counts.ToString(),
                result.Status == FileFinder.State.Complete && result.Counts == new FileFinder.Counts(2, 2, 0, 0, 1, 0));
            Assert.Equal(["a.txt", "c.txt"], hits.Select(f => f.Entry.Name));
            Assert.All(hits, hit => Assert.Equal(search == "content", hit.Hit is not null));
        }
        Assert.True(changed);
        foreach (var folder in new[] { root, first, first + ".kept", next, outside })
            ExpectError("folder released", 0, Other.TryOpen(folder, Native.FileListDirectory, Native.ShareNone));
        foreach (var path in new[] { original, Path.Combine(first + ".kept", "b.txt"), later, other })
            Assert.Equal("seed", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("limit")]
    [InlineData("throw")]
    public void F157_AWalkStoppedBelowTheRootReleasesAllParents(string how)
    {
        var root = Box.Folder("garden");
        var middle = Box.Folder("garden", "ash");
        var last = Box.Folder("garden", "ash", "grove");
        Box.File(last, "seed.txt");
        var limit = how == "limit" ? 2 : FileFinder.FolderLimit;
        foreach (var search in new[] { "name", "content", "duplicates" })
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var visits = 0;
            void Visit(int folders)
            {
                visits = folders;
                if (visits != 2) return;
                if (how == "cancel") stop.Cancel();
                if (how == "throw") throw new InvalidOperationException("stop in progress");
            }

            if (search == "duplicates")
            {
                var source = DuplicateFiles.Disk with { Interval = TimeSpan.Zero, Folders = limit };
                DuplicateFiles.Result Read() => DuplicateFiles.Find(root, true,
                    new During<DuplicateFiles.Progress>(p => Visit(p.Folders)), stop.Token, source);
                if (how == "throw") Assert.Equal("stop in progress", Assert.Throws<InvalidOperationException>(() => Read()).Message);
                else
                {
                    var result = Read();
                    Assert.Equal(how == "cancel" ? DuplicateFiles.State.Cancelled : DuplicateFiles.State.Limited, result.Status);
                    Assert.Empty(result.Groups);
                }
            }
            else
            {
                var source = FileFinder.Disk with { Interval = TimeSpan.Zero, Folders = limit };
                var query = new FileFinder.FindQuery("txt", search == "content" ? TextQuery.Create("content", false) : null, true);
                var hits = new List<FileFinder.Found>();
                FileFinder.Result Read() => FileFinder.Find(root, query, default, new During<FileFinder.Found[]>(hits.AddRange),
                    new During<FileFinder.Counts>(p => Visit(p.Folders)), stop.Token, source);
                if (how == "throw") Assert.Equal("stop in progress", Assert.Throws<InvalidOperationException>(() => Read()).Message);
                else
                {
                    var result = Read();
                    Assert.Equal(how == "cancel" ? FileFinder.State.Cancelled : FileFinder.State.Limited, result.Status);
                    Assert.Equal(how == "limit" ? FileFinder.Limits.Folders : FileFinder.Limits.None, result.Reached);
                }
                Assert.Empty(hits);
            }
            Assert.Equal(2, visits);
            foreach (var (level, folder) in new[] { ("root", root), ("middle", middle), ("last", last) })
                ExpectError($"{search}: {level} released", 0, Other.TryOpen(folder, Native.FileListDirectory, Native.ShareNone));
        }
    }
}

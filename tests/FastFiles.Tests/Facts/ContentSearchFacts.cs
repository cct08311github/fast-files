using System.Runtime.Versioning;
using System.Text;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;
using static FastFiles.Core.ContentSearch;

namespace FastFiles.Tests.Facts;

[SupportedOSPlatform("windows")]
public sealed class ContentSearchFacts : WindowsFacts
{
    private sealed class Sink(Action<Progress> report) : IProgress<Progress>
    {
        public void Report(Progress value) => report(value);
    }

    [Theory]
    [InlineData("Utf8")]
    [InlineData("Utf16Le")]
    [InlineData("Utf16Be")]
    public void F119_OnlyRegularMainStreamsMatchAcrossTheReadBoundary(string kind)
    {
        const string query = "樹𠮷";
        var encoding = Enum.Parse<TextCode>(kind);
        var code = encoding switch
        {
            TextCode.Utf8 => Encoding.UTF8,
            TextCode.Utf16Le => Encoding.Unicode,
            _ => Encoding.BigEndianUnicode,
        };
        const int start = 65534;
        var folder = Box.Folder("meadow");
        var file = Path.Combine(folder, "pine𠮷.dat");
        var word = code.GetBytes(query);
        var filler = code.GetString(code.GetBytes(new string('a', start)), 0, start);
        byte[] bytes = [.. code.GetBytes(filler), .. word, .. word];
        File.WriteAllBytes(file, bytes);
        var empty = Box.File(folder, "ash.bin", "");
        File.WriteAllBytes(empty + ":leaf", word);
        var nested = Directory.CreateDirectory(Path.Combine(folder, "grove"));
        var nestedFile = Path.Combine(nested.FullName, "fir.bin");
        File.WriteAllBytes(nestedFile, word);
        var stop = TestContext.Current.CancellationToken;
        var listing = FolderReader.Read(folder, default, null, stop);
        Assert.True(listing.Complete);
        Assert.Equal(3, listing.Count);
        var result = Find(listing, TextQuery.Create(query, false), stop);
        Expect("search ordinary files only", "one hit in two files", result.Status.ToString(),
            result is { Status: State.Complete, Checked: 2, Skipped: 0, Hits.Length: 1 });
        var hit = Assert.Single(result.Hits);
        Expect("place of the first hit", "verified", "checked",
            hit.Line == 1 && hit.Column == filler.Length + 1 && hit.Code == encoding && listing[hit.Index].Name == Path.GetFileName(file));
        Assert.Equal(bytes, File.ReadAllBytes(file));
        Assert.Empty(File.ReadAllBytes(empty));
        Assert.Equal(word, File.ReadAllBytes(empty + ":leaf"));
        Assert.Equal(word, File.ReadAllBytes(nestedFile));
        foreach (var path in new[] { file, empty, nestedFile })
            ExpectError("released", 0, Other.TryOpen(path, Native.FileWriteData | Native.Delete, Native.ShareNone));
    }

    [Theory]
    [InlineData("writing")]
    [InlineData("renaming")]
    [InlineData("stale")]
    [InlineData("missing")]
    [InlineData("cancel")]
    public void F120_SearchRejectsBusyOrChangedInputsAndReleasesTheThreadOnCancellation(string problem)
    {
        var folder = Box.Folder("meadow");
        var a = Box.File(folder, "ash", "seed");
        var b = Box.File(folder, "birch", "seed");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var listing = FolderReader.Read(folder, default, null, stop.Token);
        Assert.Equal("ash", listing[0].Name);
        if (problem == "stale") File.AppendAllText(b, "s");
        if (problem == "missing")
        {
            var moved = Path.Combine(folder, "fir");
            File.Move(b, moved);
            b = moved;
        }
        var previous = Native.RtlSetThreadPlaceholderCompatibilityMode(1);
        Assert.InRange((int)previous, 0, 2);
        try
        {
            if (problem is "writing" or "renaming")
            {
                var access = problem == "writing" ? Native.FileWriteData : Native.Delete;
                var error = Other.Open(b, access, Other.All, out var handle);
                using (handle)
                {
                    ExpectError("obtain conflicting access", 0, error);
                    Scan();
                }
                var again = Find(listing, TextQuery.Create("seed", false), stop.Token);
                Assert.Equal((State.Complete, 2, 0, 2), (again.Status, again.Checked, again.Skipped, again.Hits.Length));
            }
            else Scan();
            Expect("mode after search", "restored", "checked", Native.RtlSetThreadPlaceholderCompatibilityMode(1) == 1);
        }
        finally { Native.RtlSetThreadPlaceholderCompatibilityMode(previous); }

        Assert.Equal("seed", File.ReadAllText(a));
        Assert.Equal(problem == "stale" ? "seeds" : "seed", File.ReadAllText(b));
        foreach (var path in new[] { a, b })
            ExpectError("released", 0, Other.TryOpen(path, Native.FileWriteData | Native.Delete, Native.ShareNone));

        void Scan()
        {
            var progress = new Sink(p =>
            {
                if (p.Visited != 1) return;
                ExpectError("previous result already closed", 0, Other.TryOpen(a, Native.FileWriteData | Native.Delete, Native.ShareNone));
                if (problem == "cancel") stop.Cancel();
            });
            var result = Find(listing, TextQuery.Create("seed", false), stop.Token, progress);
            if (problem == "cancel")
                Expect("cancelled search", "no observations", result.Status.ToString(),
                    result is { Status: State.Cancelled, Checked: 0, Skipped: 0, Hits.Length: 0 });
            else
            {
                Expect("unavailable input", "reported once", result.Status.ToString(),
                    result is { Status: State.Complete, Checked: 1, Skipped: 1, Hits.Length: 1 });
                Assert.Equal(0, Assert.Single(result.Hits).Index);
            }
        }
    }

    [Fact]
    public void F128_TheFinderWalksRealFoldersWithoutEnteringAJunction()
    {
        var folder = Box.Folder("meadow");
        var outside = Box.Folder("elsewhere");
        Box.File(outside, "seed outside.txt", "seed");
        Box.File(folder, "ash.txt", "a seed in UTF-8 中文");
        var big5 = Path.Combine(folder, "birch.txt");
        File.WriteAllBytes(big5, CodePagesEncodingProvider.Instance.GetEncoding(950)!.GetBytes("中文\r\nseed 許功蓋"));
        var locked = Box.File(folder, "cedar.txt", "seed");
        var nested = Directory.CreateDirectory(Path.Combine(folder, "grove")).FullName;
        Box.File(nested, "fir.txt", "seed");
        Other.Junction(Path.Combine(folder, "link"), outside);
        var stop = TestContext.Current.CancellationToken;
        var found = new List<FileFinder.Found>();
        var sink = new Batches(found.AddRange);

        FileFinder.Result result;
        var error = Other.Open(locked, Native.FileWriteData, Native.ShareNone, out var handle);
        using (handle)
        {
            ExpectError("lock a file", 0, error);
            result = FileFinder.Find(folder, new(null, TextQuery.Create("seed", false), true), default, sink, null, stop);
        }
        var names = string.Join(",", found.Select(f => f.Entry.Name));
        Expect("content below the folder", "ash.txt,birch.txt,fir.txt", names, names == "ash.txt,birch.txt,fir.txt");
        var counts = result.Counts;
        Expect("counts", "2 folders, 3 files, 1 skipped, 1 not entered", counts.ToString(),
            result.Status == FileFinder.State.Complete && counts is { Folders: 2, Files: 3, Skipped: 1, NotText: 0, Unreadable: 0, NotEntered: 1 });
        var second = found.Single(f => f.Entry.Name == "birch.txt").Hit!;
        Expect("Big5 hit", "line 2", second.Line.ToString(), second is { Line: 2, Column: 1, Code: TextCode.Big5 });

        found.Clear();
        // One name that matches, so that a search of names that finds nothing at all does not pass.
        Box.File(nested, "seed inside.txt", "ash");
        var byName = FileFinder.Find(folder, new("seed", null, true), default, sink, null, stop);
        var matched = string.Join(",", found.Select(f => f.Entry.Name));
        Expect("names, none through the junction", "seed inside.txt", matched,
            byName.Status == FileFinder.State.Complete && matched == "seed inside.txt");
        foreach (var path in new[] { big5, locked, Path.Combine(nested, "fir.txt") })
            ExpectError("released", 0, Other.TryOpen(path, Native.FileWriteData | Native.Delete, Native.ShareNone));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F155_SearchReadsTheHeldParentAndRefusesASubstitutedJunction(bool localOnly)
    {
        var folder = Box.Folder("garden");
        var nested = Box.Folder("garden", "grove");
        var branch = Box.File(nested, "枝𠮷.txt", "reed");
        var other = Box.Folder("outside");
        var leaf = Box.File(other, "other.txt", "leaf");
        for (var i = 0; i < 100; i++) Box.File(folder, $"蘋果-{i:D3}.txt");
        var stop = TestContext.Current.CancellationToken;
        var expected = FolderReader.Read(folder, default, null, stop);
        Assert.True(expected.Complete && expected.Count == 101);
        var page = new long[4096 / sizeof(long)];
        Assert.True(PreviewFile.InReadMode(Native.RtlSetThreadPlaceholderCompatibilityMode, () =>
        {
            using var root = WindowsFiles.OpenSearchRoot(folder, localOnly);
            Assert.NotNull(root);
            var list = SearchListing.Read(root, page, folder, default, stop);
            Expect("directory pages", "all names, lengths, attributes and times", $"{list.Count} rows",
                list.Complete && list.Folder == folder && list.Entries.SequenceEqual(expected.Entries));
            using (var child = WindowsFiles.OpenSearchChild(root, "grove", localOnly))
            {
                Assert.NotNull(child);
                var inside = SearchListing.Read(child, page, nested, default, stop);
                Expect("relative child", "one original entry", $"{inside.Count} rows",
                    inside.Complete && inside.Count == 1 && inside[0].Name == Path.GetFileName(branch));
            }
            // Each destination exists. The child call must accept just one component.
            Box.Folder("garden", "grove", "cedar");
            foreach (var path in new[] { @"..\outside", @"grove\..\grove", @"grove\cedar", "grove/cedar" })
            {
                using var escape = WindowsFiles.OpenSearchChild(root, path, localOnly);
                Expect($"refused child {path}", "no handle", escape is null ? "none" : "opened", escape is null);
            }
            Directory.Move(nested, nested + ".kept");
            Other.Junction(nested, other);
            using var redirect = WindowsFiles.OpenSearchChild(root, "grove", localOnly);
            Expect("junction after listing", "no handle", redirect is null ? "none" : "opened", redirect is null);
            return true;
        }, false));
        ExpectError("root released", 0, Other.TryOpen(folder, Native.FileListDirectory, Native.ShareNone));
        ExpectError("child released", 0, Other.TryOpen(nested + ".kept", Native.FileListDirectory, Native.ShareNone));
        Assert.Equal("leaf", File.ReadAllText(leaf));
        Assert.Equal("reed", File.ReadAllText(Path.Combine(nested + ".kept", Path.GetFileName(branch))));
    }

    private sealed class Batches(Action<FileFinder.Found[]> report) : IProgress<FileFinder.Found[]>
    {
        public void Report(FileFinder.Found[] value) => report(value);
    }
}

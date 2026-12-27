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
        var encoding = Enum.Parse<LiteralEncoding>(kind);
        var code = encoding switch
        {
            LiteralEncoding.Utf8 => Encoding.UTF8,
            LiteralEncoding.Utf16Le => Encoding.Unicode,
            _ => Encoding.BigEndianUnicode,
        };
        const int start = 65534;
        var folder = Box.Folder("meadow");
        var file = Path.Combine(folder, "pine𠮷.dat");
        var word = code.GetBytes(query);
        var bytes = new byte[start + 2 * word.Length];
        word.CopyTo(bytes, start);
        word.CopyTo(bytes, start + word.Length);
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
        var result = Find(listing, query, encoding, stop);
        Expect("search ordinary files only", "one hit in two files", result.Status.ToString(),
            result is { Status: State.Complete, Checked: 2, Skipped: 0, Hits.Length: 1 });
        var hit = Assert.Single(result.Hits);
        Expect("first byte of first hit", "verified", "checked", hit.Offset == start && listing[hit.Index].Name == Path.GetFileName(file));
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
                var again = Find(listing, "seed", LiteralEncoding.Utf8, stop.Token);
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
            var result = Find(listing, "seed", LiteralEncoding.Utf8, stop.Token, progress);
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
}

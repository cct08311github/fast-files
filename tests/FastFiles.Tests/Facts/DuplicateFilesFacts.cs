using System.Runtime.Versioning;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;
using static FastFiles.Core.DuplicateFiles;

namespace FastFiles.Tests.Facts;

[SupportedOSPlatform("windows")]
public sealed class DuplicateFilesFacts : WindowsFacts
{
    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    [InlineData(65537)]
    public void F121_DuplicatesUseOnlyTheMainStreamAndNeverCountOtherNamesForOneObject(int length)
    {
        var folder = Box.Folder("orchard");
        var bytes = new byte[length];
        if (length != 0) bytes[^1] = 0x65;
        var a = Path.Combine(folder, "ash.bin");
        var b = Path.Combine(folder, "birch.bin");
        var c = Path.Combine(folder, "cedar.bin");
        var linked = Path.Combine(folder, "elm.bin");
        var alias = Path.Combine(folder, "fir.bin");
        foreach (var path in new[] { a, b, linked }) File.WriteAllBytes(path, bytes);
        File.WriteAllBytes(c, new byte[length == 0 ? 1 : length]);
        File.WriteAllText(b + ":sprout", "garden");
        Other.HardLink(alias, linked);
        var stop = TestContext.Current.CancellationToken;
        Assert.Equal(5, Directory.GetFileSystemEntries(folder).Length);
        // An empty file that is held so that nobody else can open it would be skipped, if it were opened at all.
        Result result;
        using (length == 0 ? new FileStream(a, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
            result = Find(folder, true, null, stop);
        if (length == 0)
        {
            // Empty files are counted, not compared, so none of them is opened or grouped.
            Expect("empty files", "four counted, none compared", result.Status.ToString(),
                result is { Status: State.Complete, Counts: { Files: 1, Empty: 4, Skipped: 0 }, Groups.Length: 0 });
        }
        else
        {
            Expect("distinct objects", "one pair, two aliases skipped", result.Status.ToString(),
                result is { Status: State.Complete, Counts: { Files: 3, Empty: 0, Skipped: 2 }, Groups.Length: 1 });
            var group = Assert.Single(result.Groups);
            Assert.Equal(length, group.Size);
            Assert.Equal(["ash.bin", "birch.bin"], group.Files.Select(f => f.Entry.Name).ToArray());
        }
        Assert.Equal("garden", File.ReadAllText(b + ":sprout"));
        foreach (var path in new[] { a, b, linked, alias }) Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Equal(new byte[length == 0 ? 1 : length], File.ReadAllBytes(c));
        foreach (var path in new[] { a, b, c, linked, alias })
            ExpectError("released", 0, Other.TryOpen(path, Native.FileWriteData | Native.Delete, Native.ShareNone));
    }

    [Theory]
    [InlineData("writer")]
    [InlineData("removed")]
    [InlineData("changed")]
    [InlineData("anchor")]
    [InlineData("cancel")]
    public void F122_DuplicateCandidatesMustStillMatchOnTheSecondPass(string problem)
    {
        var folder = Box.Folder("orchard");
        var a = Box.File(folder, "ash", "seed");
        var b = Box.File(folder, "birch", "seed");
        var c = Box.File(folder, "cedar", "seed");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        bool entered = false;
        FileStream? writer = null;
        Action change = () =>
        {
            Assert.False(entered);
            entered = true;
            switch (problem)
            {
                case "cancel": stop.Cancel(); break;
                case "changed": File.AppendAllText(b, "s"); break;
                case "anchor": File.AppendAllText(a, "s"); break;
                case "removed":
                    var next = Path.Combine(folder, "maple");
                    File.Move(b, next);
                    b = next;
                    break;
                case "writer":
                    writer = new FileStream(b, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    break;
            }
        };
        Result result;
        try { result = Find(folder, true, null, stop.Token, Disk with { Confirming = change }); }
        finally { writer?.Dispose(); }
        Assert.True(entered);
        if (problem == "cancel")
            Expect("cancelled", "nothing published", result.Status.ToString(),
                result is { Status: State.Cancelled, Counts: { Files: 0, Skipped: 0 }, Groups.Length: 0 });
        else if (problem == "anchor")
            Expect("changed reference", "discard whole group", result.Status.ToString(),
                result is { Status: State.Complete, Counts: { Files: 0, Skipped: 3 }, Groups.Length: 0 });
        else
        {
            Expect("unavailable member", "retain checked pair", result.Status.ToString(),
                result is { Status: State.Complete, Counts: { Files: 2, Skipped: 1 }, Groups.Length: 1 });
            Assert.Equal(["ash", "cedar"], Assert.Single(result.Groups).Files.Select(f => f.Entry.Name).ToArray());
        }
        Assert.Equal(problem == "anchor" ? "seeds" : "seed", File.ReadAllText(a));
        Assert.Equal(problem == "changed" ? "seeds" : "seed", File.ReadAllText(b));
        Assert.Equal("seed", File.ReadAllText(c));
        foreach (var path in new[] { a, b, c })
            ExpectError("released", 0, Other.TryOpen(path, Native.FileWriteData | Native.Delete, Native.ShareNone));
    }
}

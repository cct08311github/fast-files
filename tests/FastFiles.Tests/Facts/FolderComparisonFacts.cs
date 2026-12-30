using System.Runtime.Versioning;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;
using static FastFiles.Core.FolderComparison;

namespace FastFiles.Tests.Facts;

[SupportedOSPlatform("windows")]
public sealed class FolderComparisonFacts : WindowsFacts
{
    private sealed class Sink(Action<Progress> send) : IProgress<Progress>
    {
        public void Report(Progress value) => send(value);
    }

    [Fact]
    public void F124_SideBySideObservationsKeepEveryEntryAndDoNotFollowSubfoldersOrCopyFiles()
    {
        var a = Box.Folder("maples");
        var b = Box.Folder("pines");
        var leftOnly = Box.File(a, "ash.txt", "a");
        var rightOnly = Box.File(b, "birch.txt", "b");
        var first = Box.File(a, "fern.txt", "green");
        var second = Box.File(b, "fern.txt", "green");
        File.WriteAllText(first + ":leaf", "gold");
        File.WriteAllText(second + ":leaf", "silver");
        var one = Box.File(a, "seed.bin", "");
        var two = Box.File(b, "seed.bin", "");
        var bytes = new byte[65537];
        File.WriteAllBytes(one, bytes);
        bytes[^1] = 31;
        File.WriteAllBytes(two, bytes);
        var elm = Box.File(a, "elm", "one file");
        var link = Path.Combine(b, "elm");
        Other.HardLink(link, elm);
        var root = Box.File(a, "oak", "trunk");
        var inside = Box.File(Box.Folder("pines", "oak"), "acorn", "inside");
        var twig = Box.File(Box.Folder("maples", "tree"), "twig", "nested");
        Box.Folder("pines", "tree");
        var lower = Box.File(a, "bud", "bud");
        var upper = Box.File(b, "BUD", "bud");
        var stop = TestContext.Current.CancellationToken;
        var left = FolderReader.Read(a, default, null, stop);
        var right = FolderReader.Read(b, new(SortColumn.Size, true), null, stop);
        var result = Compare(left, right, stop);
        Expect("side by side", "8 observations", result.Status.ToString(),
            result is { Status: State.Complete, Rows.Length: 8 });
        Assert.Equal(7, left.Count);
        Assert.Equal(7, right.Count);
        Check("ash.txt", null, Kind.LeftOnly);
        Check(null, "birch.txt", Kind.RightOnly);
        Check("fern.txt", "fern.txt", Kind.EqualMainStream);
        Check("seed.bin", "seed.bin", Kind.DifferentMainStream, 65536);
        Check("elm", "elm", Kind.SameFile);
        Check("oak", "oak", Kind.TypeConflict);
        Check("tree", "tree", Kind.Directory);
        Check("bud", "BUD", Kind.CaseConflict);
        Assert.Equal(7, Directory.GetFileSystemEntries(a).Length);
        Assert.Equal(7, Directory.GetFileSystemEntries(b).Length);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(b, "tree")));
        Assert.Equal("inside", File.ReadAllText(inside));
        Assert.Equal("nested", File.ReadAllText(twig));
        Assert.Equal("trunk", File.ReadAllText(root));
        Assert.Equal("gold", File.ReadAllText(first + ":leaf"));
        Assert.Equal("silver", File.ReadAllText(second + ":leaf"));
        Assert.Equal(bytes, File.ReadAllBytes(two));
        bytes[^1] = 0;
        Assert.Equal(bytes, File.ReadAllBytes(one));
        foreach (var file in new[] { leftOnly, rightOnly, first, second, one, two, elm, link, root, inside, twig, lower, upper })
            ExpectError("released", 0, Other.TryOpen(file, Native.FileWriteData | Native.Delete, Native.ShareNone));

        void Check(string? from, string? to, Kind expected, long? difference = null)
        {
            var row = Assert.Single(result.Rows, r => (r.Left is int i ? left[i].Name : null) == from
                && (r.Right is int j ? right[j].Name : null) == to);
            Assert.Equal(expected, row.Difference);
            Assert.Equal(difference, row.FirstDifference);
        }
    }

    [Theory]
    [InlineData("writer")]
    [InlineData("changed")]
    [InlineData("link")]
    [InlineData("cancel")]
    public void F125_StaleOrUnavailablePairCannotLookEqualDifferentOrMissing(string condition)
    {
        var a = Box.Folder("ridge");
        var b = Box.Folder("brook");
        var from = Box.File(a, "pear", "seed");
        var to = Box.File(b, "pear", "seed");
        var first = Box.File(a, "apple", "fruit");
        var second = Box.File(b, "apple", "fruit");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var left = FolderReader.Read(a, default, null, stop.Token);
        var right = FolderReader.Read(b, default, null, stop.Token);
        Assert.Equal(("apple", "pear"), (left[0].Name, left[1].Name));
        Assert.Equal(("apple", "pear"), (right[0].Name, right[1].Name));
        FileStream? writer = null;
        Result result;
        try
        {
            switch (condition)
            {
                case "writer":
                    writer = new FileStream(to, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    break;
                case "changed": File.AppendAllText(from, "s"); break;
                case "link":
                    File.Move(to, to + ".saved");
                    File.CreateSymbolicLink(to, from);
                    to += ".saved";
                    break;
            }
            result = Compare(left, right, stop.Token, new Sink(p =>
            {
                if (condition == "cancel" && p.Checked == p.Total) stop.Cancel();
            }));
        }
        finally { writer?.Dispose(); }
        if (condition == "cancel")
            Expect("cancel", "all rows discarded", result.Status.ToString(),
                result is { Status: State.Cancelled, Rows.Length: 0 });
        else
        {
            Expect("unconfirmed pair", "one equal and one unverified", result.Status.ToString(),
                result is { Status: State.Complete, Rows.Length: 2 });
            Assert.Equal(new Row(0, 0, Kind.EqualMainStream), result.Rows[0]);
            Assert.Equal(new Row(1, 1, Kind.Unverified), result.Rows[1]);
        }
        Assert.Equal(condition == "changed" ? "seeds" : "seed", File.ReadAllText(from));
        Assert.Equal("seed", File.ReadAllText(to));
        Assert.Equal("fruit", File.ReadAllText(first));
        Assert.Equal("fruit", File.ReadAllText(second));
        foreach (var file in new[] { first, second, from, to })
            ExpectError("released", 0, Other.TryOpen(file, Native.FileWriteData | Native.Delete, Native.ShareNone));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F126_DirectionAndChosenRowsUseAnOrdinaryCopyAndAskAboutExistingNames(bool reverse)
    {
        var a = Box.Folder("hill");
        var b = Box.Folder("river");
        var source = reverse ? b : a;
        var target = reverse ? a : b;
        var old = Box.File(target, "leaf", "old");
        var file = Box.File(source, "leaf", "fresh");
        var other = Box.File(source, "twig", "new");
        var keep = Box.File(target, "seed", "stay");
        File.WriteAllText(file + ":sprout", "green");
        File.WriteAllText(old + ":sprout", "gold");
        var stop = TestContext.Current.CancellationToken;
        var left = FolderReader.Read(a, default, null, stop);
        var right = FolderReader.Read(b, default, null, stop);
        var view = Compare(left, right, stop);
        Assert.Equal(State.Complete, view.Status);
        Assert.Equal(3, view.Rows.Length);
        int[] picks = [IndexOf(reverse ? Kind.RightOnly : Kind.LeftOnly), IndexOf(Kind.DifferentMainStream)];
        var journal = new MemoryJournal();
        var ops = FileOperations.ForWindows(journal);
        var direction = reverse ? Direction.RightToLeft : Direction.LeftToRight;
        var plan = view.PrepareCopy(ops, left, right, direction, picks, stop);
        Assert.NotNull(plan);
        Assert.Equal(OperationKind.Copy, plan.Request.Kind);
        Assert.Equal(["twig", "leaf"], plan.Items.Select(i => i.RelativePath).ToArray());
        Assert.Empty(journal.Records);
        Assert.Equal(2, Directory.GetFileSystemEntries(target).Length);
        Assert.Equal(2, Directory.GetFileSystemEntries(source).Length);
        Assert.Equal("old", File.ReadAllText(old));
        var questions = ops.DecideConflicts(plan);
        Assert.Equal(1, questions.Current!.Number);
        Assert.Throws<InvalidOperationException>(() => questions.Confirm());
        Assert.Equal(Reason.None, questions.Choose(ConflictChoice.KeepBoth, false, "branch"));
        var answers = questions.Confirm();
        var copied = ops.Execute(plan, answers, null, stop);
        Expect("chosen files", "two copies", copied.Items.Count.ToString(),
            copied.Items.Count == 2 && copied.Items.All(item => item.Outcome == Outcome.Done));
        Assert.NotEmpty(journal.Records);
        Assert.Equal("fresh", File.ReadAllText(file));
        Assert.Equal("green", File.ReadAllText(file + ":sprout"));
        Assert.Equal("new", File.ReadAllText(other));
        Assert.Equal("old", File.ReadAllText(old));
        Assert.Equal("gold", File.ReadAllText(old + ":sprout"));
        Assert.Equal("stay", File.ReadAllText(keep));
        var added = Path.Combine(target, "twig");
        var alternate = Path.Combine(target, "branch");
        Assert.Equal("new", File.ReadAllText(added));
        Assert.Equal("fresh", File.ReadAllText(alternate));
        Assert.Equal("green", File.ReadAllText(alternate + ":sprout"));
        Assert.Equal(4, Directory.GetFileSystemEntries(target).Length);
        Assert.Equal(2, Directory.GetFileSystemEntries(source).Length);
        Assert.All(ops.Execute(plan, answers, null, stop).Items, item => Assert.Equal(Reason.NotConfirmed, item.Reason));
        foreach (var path in new[] { old, file, other, keep, added, alternate })
            ExpectError("released", 0, Other.TryOpen(path, Native.FileWriteData | Native.Delete, Native.ShareNone));

        int IndexOf(Kind kind) => view.Rows.IndexOf(Assert.Single(view.Rows, row => row.Difference == kind));
    }

    [Theory]
    [InlineData("source")]
    [InlineData("target")]
    [InlineData("new conflict")]
    public void F127_AnOldComparisonDoesNotSupplyAnAnswerAfterAFileChanges(string reason)
    {
        var a = Box.Folder("north");
        var b = Box.Folder("south");
        var first = Box.File(a, "ash", "tall");
        var second = Box.File(b, "ash", "wide");
        var third = Box.File(a, "birch", "leaf");
        var stop = TestContext.Current.CancellationToken;
        var left = FolderReader.Read(a, default, null, stop);
        var right = FolderReader.Read(b, default, null, stop);
        var view = Compare(left, right, stop);
        Assert.Equal([Kind.DifferentMainStream, Kind.LeftOnly], view.Rows.Select(r => r.Difference));
        var prior = reason == "source" ? first : second;
        string added;
        if (reason == "new conflict") added = Box.File(b, "birch", "wood");
        else
        {
            var created = File.GetCreationTimeUtc(prior);
            var modified = File.GetLastWriteTimeUtc(prior);
            File.Move(prior, prior + ".old");
            added = prior + ".old";
            File.WriteAllText(prior, "mint");
            File.SetCreationTimeUtc(prior, created);
            File.SetLastWriteTimeUtc(prior, modified);
        }
        var journal = new MemoryJournal();
        var ops = FileOperations.ForWindows(journal);
        var plan = view.PrepareCopy(ops, left, right, Direction.LeftToRight, [1, 0], stop);
        Expect("changed before confirmation", "no plan", plan is null ? "refused" : "offered", plan is null);
        Assert.Empty(journal.Records);
        Assert.Equal(reason == "source" ? "mint" : "tall", File.ReadAllText(first));
        Assert.Equal(reason == "target" ? "mint" : "wide", File.ReadAllText(second));
        Assert.Equal("leaf", File.ReadAllText(third));
        Assert.Equal(reason switch { "source" => "tall", "target" => "wide", _ => "wood" }, File.ReadAllText(added));
        foreach (var path in new[] { first, second, third, added })
            ExpectError("released", 0, Other.TryOpen(path, Native.FileWriteData | Native.Delete, Native.ShareNone));
    }
}

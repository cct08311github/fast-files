using System.Runtime.Versioning;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

[SupportedOSPlatform("windows")]
public sealed class DropInspectionFacts : WindowsFacts
{
    private static ExplorerDrop Offer(string folder, params string[] names) =>
        ExplorerDrop.Read(ExplorerDropTests.Files(names.Select(name => Path.Combine(folder, name)).ToArray()))
            ?? throw new InvalidOperationException("Expected ordinary synthetic names.");

    [Theory]
    [InlineData(0)]
    [InlineData(500)]
    public void F95_InspectTheWholeSelectionAndReleaseBothFolders(int others)
    {
        var from = Box.Folder("fruit");
        var to = Box.Folder("basket");
        var a = Box.File(from, "a.bin", "apple");
        var z = Box.File(from, "z.bin", "plum");
        File.WriteAllText(z + ":twig", "leaf");
        // With 500 intervening rows even the 64 KiB page cannot contain the entire directory.
        for (var i = 0; i < others; i++) Box.File(from, $"m-{i:D3}-" + new string('p', 48), "");
        var offer = Offer(from, "z.bin", "a.bin");
        var stop = TestContext.Current.CancellationToken;
        var previous = Native.RtlSetThreadPlaceholderCompatibilityMode(1);
        Assert.InRange((int)previous, 0, 2);
        try
        {
            var checks = new List<int>();
            var observed = DropInspection.Inspect(offer, to, stop, count =>
            {
                checks.Add(count);
                if (count != 2) return;
                var error = Other.Open(z, Native.FileWriteData,
                    Native.ShareRead | Native.ShareWrite | Native.ShareDelete, out var writer);
                using (writer) ExpectError("first main stream while checking the last file", 32, error);
                ExpectError("first file still protected from rename", 32, Other.TryOpen(z, Native.Delete));
                ExpectError("last file protected from rename", 32, Other.TryOpen(a, Native.Delete));
            });
            Assert.Equal(new[] { 0, 1, 2 }, checks);
            Expect("both local ordinary files", "accepted", observed is null ? "refused" : "accepted", observed is not null);
            Assert.NotNull(observed);
            Assert.True(observed.Files.Length == 2);
            Expect("repeat", "still current", "checked", observed.Current(stop));
            Expect("cancellation", "no snapshot", "checked", !observed.Current(new CancellationToken(true)));
            using var late = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var stopped = DropInspection.Inspect(offer, to, late.Token, count =>
            {
                if (count == 1) late.Cancel();
            });
            Expect("cancelled after first open", "no partial result", "checked", late.IsCancellationRequested && stopped is null);
            using (File.Open(a, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                Expect("one file has a writer", "whole batch refused", "checked", DropInspection.Inspect(offer, to, stop) is null);
            Expect("thread mode", "restored", "checked", Native.RtlSetThreadPlaceholderCompatibilityMode(1) == 1);
            var outer = Hold(Box.Root);
            using (var first = Child(outer, "fruit", Native.Delete | Native.FileReadAttributes))
            using (var second = Child(outer, "basket", Native.Delete | Native.FileReadAttributes))
                Expect("parents released", "same independent IDs and rename access", "checked",
                    Stamp(first).Id.IsSameAs(observed.Source.Stamp.Id) && Stamp(second).Id.IsSameAs(observed.Target.Stamp.Id));
            var parent = Hold(from);
            using (var first = Child(parent, "z.bin", Native.Delete | Native.FileReadAttributes))
            using (var second = Child(parent, "a.bin", Native.Delete | Native.FileReadAttributes))
                Expect("both files released", "IDs in drop order with rename access", "checked",
                    Stamp(first).Id.IsSameAs(observed.Files[0].Id) && Stamp(second).Id.IsSameAs(observed.Files[1].Id));
            Expect("untouched source and destination", "both files, stream and empty destination", "checked",
                File.ReadAllText(a) == "apple" && File.ReadAllText(z) == "plum" && File.ReadAllText(z + ":twig") == "leaf"
                && !Directory.EnumerateFileSystemEntries(to).Any());
        }
        finally { Native.RtlSetThreadPlaceholderCompatibilityMode(previous); }
    }

    [Theory]
    [InlineData("file")]
    [InlineData("source")]
    [InlineData("target")]
    public void F96_IdenticalPathsCannotStandInForTheObservedObjects(string replace)
    {
        var from = Box.Folder("fruit");
        var to = Box.Folder("basket");
        var file = Box.File(from, "leaf.bin", "mint");
        var stop = TestContext.Current.CancellationToken;
        var offer = Offer(from, "leaf.bin");
        var observed = DropInspection.Inspect(offer, to, stop);
        Assert.NotNull(observed);
        var old = Path.Combine(Box.Root, "old");
        if (replace == "file")
        {
            File.Move(file, old);
            Box.File(from, "leaf.bin", "plum");
            File.SetCreationTimeUtc(file, new DateTime(observed.Files[0].Created, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(file, new DateTime(observed.Files[0].Modified, DateTimeKind.Utc));
            // Moving and making a file changed the folder; with its times back only the file itself differs.
            Directory.SetCreationTimeUtc(from, new DateTime(observed.Source.Stamp.Created, DateTimeKind.Utc));
            Directory.SetLastWriteTimeUtc(from, new DateTime(observed.Source.Stamp.Modified, DateTimeKind.Utc));
        }
        else
        {
            var folder = replace == "target" ? to : from;
            Directory.Move(folder, old);
            Directory.CreateDirectory(folder);
            if (replace == "source") File.Move(Path.Combine(old, "leaf.bin"), file);
            var recorded = replace == "target" ? observed.Target.Stamp : observed.Source.Stamp;
            Directory.SetCreationTimeUtc(folder, new DateTime(recorded.Created, DateTimeKind.Utc));
            Directory.SetLastWriteTimeUtc(folder, new DateTime(recorded.Modified, DateTimeKind.Utc));
        }
        var next = DropInspection.Inspect(offer, to, stop);
        Assert.NotNull(next);
        Expect("identity change", "only the replaced object changed identity", "checked",
            next.Source.Stamp.Id.IsSameAs(observed.Source.Stamp.Id) == (replace != "source")
            && next.Target.Stamp.Id.IsSameAs(observed.Target.Stamp.Id) == (replace != "target")
            && next.Files[0].Id.IsSameAs(observed.Files[0].Id) == (replace != "file"));
        if (replace != "file")
        {
            var before = replace == "target" ? observed.Target : observed.Source;
            var after = replace == "target" ? next.Target : next.Source;
            Expect("replacement folder times", "unchanged", "checked",
                before.Stamp.Created == after.Stamp.Created && before.Stamp.Modified == after.Stamp.Modified);
            var onlyId = before with { Stamp = before.Stamp with { Id = after.Stamp.Id } };
            Expect("only the ID changed", "different object", "checked", !before.SameObject(onlyId));
        }
        Expect("same visible file attributes", "size and times match", "checked",
            observed.Files[0].Size == next.Files[0].Size && observed.Files[0].Created == next.Files[0].Created
            && observed.Files[0].Modified == next.Files[0].Modified && observed.Files[0].Attributes == next.Files[0].Attributes);
        Expect("stale inspection", "refused while fresh one is current", "checked", !observed.Current(stop) && next.Current(stop));
        Expect("original preserved", "unchanged and no copy", "checked",
            File.ReadAllText(replace == "file" ? old : file) == "mint" && !Directory.EnumerateFileSystemEntries(to).Any());
    }

    [Fact]
    public void F97_RefuseAliasesAndRedirectionsAtEitherEnd()
    {
        var from = Box.Folder("fruit");
        var to = Box.Folder("basket");
        var file = Box.File(from, "leaf.bin", "mint");
        var stop = TestContext.Current.CancellationToken;
        var offer = Offer(from, "leaf.bin");
        Assert.NotNull(DropInspection.Inspect(offer, to, stop));
        var alias = Path.Combine(Box.Root, "alias");
        Other.Junction(alias, from);
        var redirected = Path.Combine(Box.Root, "redirected");
        Other.Junction(redirected, to);
        File.CreateSymbolicLink(Path.Combine(from, "link.bin"), file);
        var probe = Box.Folder("probe");
        Box.File(Box.Folder("probe", "fruit"), "leaf.bin", "mint");
        Box.Folder("probe", "basket");
        var substituted = Keep(new Subst(probe));
        var share = Share(probe);
        var mapped = Keep(new MappedDrive(share.Unc));
        foreach (var (kind, root) in new[] { ("substituted", substituted.Drive), ("mapped", mapped.Drive) })
        {
            Assert.True(File.ReadAllText(root + @"\fruit\leaf.bin") == "mint" && Directory.Exists(root + @"\basket"));
            Refused(kind + " source", Offer(root + @"\fruit", "leaf.bin"), to);
            Refused(kind + " destination", offer, root + @"\basket");
        }
        Refused("source junction", Offer(alias, "leaf.bin"), to);
        Refused("destination junction", offer, redirected);
        Refused("partial list with link", Offer(from, "leaf.bin", "link.bin"), to);
        Refused("different spelling", Offer(from, "LEAF.bin"), to);
        Refused("missing row", Offer(from, "none.bin", "leaf.bin"), to);
        Refused("trailing separator", offer, to + @"\");
        Refused("wrong separator", offer, to.Replace('\\', '/'));
        Assert.NotNull(DropInspection.Inspect(offer, to, stop));
        var calls = 0;
        void Unexpected(int count)
        {
            calls++;
            Assert.Fail("Unexpected disk access.");
        }
        Assert.Null(DropInspection.Inspect(offer, from, stop, Unexpected));
        Assert.Null(DropInspection.Inspect(offer, @"\\host\share", stop, Unexpected));
        Assert.Null(DropInspection.Inspect(offer, to, new CancellationToken(true), Unexpected));
        Assert.Equal(0, calls);
        Other.HardLink(Path.Combine(Box.Root, "also.bin"), file);
        Refused("another link", offer, to);
        var twin = Path.Combine(from, "twin.bin");
        Other.HardLink(twin, file);
        var journal = new MemoryJournal();
        var blocked = FileOperations.ForWindows(journal).PrepareDrop(ExplorerDropTests.Files(file, twin), to, stop);
        Expect("two names for one object", "whole batch refused before any operation", "checked",
            blocked is null && journal.Records.Count == 0 && File.ReadAllText(twin) == "mint");
        foreach (var path in new[] { file, twin, from, to })
            ExpectError("released after refusing both names", 0, Other.TryOpen(path, Native.Delete));
        Expect("untouched folders", "original file and no copy", "checked",
            File.ReadAllText(file) == "mint" && !Directory.EnumerateFileSystemEntries(to).Any());

        void Refused(string what, ExplorerDrop files, string target) =>
            Expect(what, "no inspection", "checked", DropInspection.Inspect(files, target, stop) is null);
    }
}

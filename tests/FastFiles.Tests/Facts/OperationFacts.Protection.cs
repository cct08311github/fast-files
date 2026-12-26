using FastFiles.Core.Operations;
using Xunit;
using RemovalProof = FastFiles.Core.Operations.ReplaceProof.RemovalProof;

namespace FastFiles.Tests.Facts;

// Check the rights and sharing on the handles to be used for keeping the older of two files.
public sealed partial class OperationFacts
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F62_KeepTheNameUntilAnExclusiveNonReplacingRename(bool share)
    {
        var (local, seen) = Place(share);
        var folder = Hold(seen);
        var path = Box.File(local, "cedar.txt", "cedar");
        var aside = Path.Combine(local, "birch.txt");
        var occupied = Box.File(local, "oak.txt", "oak");
        const string extra = ":leaf";
        byte[] bytes = [17, 20, 24];
        File.WriteAllBytes(path + extra, bytes);
        FileIdentity initial;
        bool renamed;
        // A guard that allows another delete handle need not hold a name. Observe without replacing anything.
        using (var shared = Child(folder, "cedar.txt", ForGuard, ShareOfGuard))
        {
            initial = Stamp(shared).Id;
            Assert.True(initial.IsKnown);
            var error = Other.Move(path, aside);
            Note("independent rename with delete shared", $"error {error}");
            renamed = error == 0;
            var current = renamed ? "birch.txt" : "cedar.txt";
            ExpectNames("name while delete is shared", local, current, "oak.txt");
            using var moved = Child(folder, current, Native.FileReadAttributes);
            Assert.True(initial.IsSameAs(Stamp(moved).Id));
        }
        if (renamed) File.Move(aside, path);
        using (var held = Child(folder, "cedar.txt", ForGuard | Native.FileReadData, Native.ShareRead))
        {
            Assert.True(initial.IsSameAs(Stamp(held).Id));
            ExpectError("second delete handle", 32, Other.TryOpen(path, Native.Delete));
            ExpectError("second writer", 32, Other.TryOpen(path, Native.FileWriteData));
            var other = Other.Move(path, aside);
            ExpectError("independent rename refused while held", 32, other);
            Assert.NotEqual(0, other);
            ExpectNames("name held", local, "cedar.txt", "oak.txt");
            var collision = WindowsFiles.Rename(held, null, "oak.txt", RenameMode.KeepExisting);
            Expect("occupied", "name taken", Status(collision), FsError.OfStatus(collision).Kind == FsKind.NameTaken);
            Assert.Equal("oak", File.ReadAllText(occupied));
            ExpectStatus("move aside", NtStatus.Success, WindowsFiles.Rename(held, null, "birch.txt", RenameMode.KeepExisting));
            using (var moved = Child(folder, "birch.txt", Native.FileReadAttributes))
                Assert.True(initial.IsSameAs(Stamp(moved).Id));
            ExpectNames("original moved", local, "birch.txt", "oak.txt");
            ExpectStatus("restore", NtStatus.Success, WindowsFiles.Rename(held, null, "cedar.txt", RenameMode.KeepExisting));
        }
        ExpectError("independent rename after release", 0, Other.Move(path, aside));
        ExpectError("independent restoration", 0, Other.Move(aside, path));
        ExpectNames("same two files", local, "cedar.txt", "oak.txt");
        Assert.Equal("oak", File.ReadAllText(occupied));
        Assert.Equal("cedar", File.ReadAllText(path));
        Assert.Equal(bytes, File.ReadAllBytes(path + extra));
        using var back = Child(folder, "cedar.txt", Native.FileReadAttributes);
        Assert.True(initial.IsSameAs(Stamp(back).Id));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void F63_AProofAndAnAdditionalStream(bool share, bool onCopy)
    {
        var (local, seen) = Place(share);
        var folder = HeldFolder(seen);
        var path = Box.File(local, "willow.bin", "willow");
        var copyPath = Path.Combine(local, "willow.tmp");
        byte[] first = [5, 8, 9], second = [21, 34, 55];
        File.WriteAllBytes(path + ":first", first);
        File.Copy(path, copyPath);
        var extra = (onCopy ? copyPath : path) + ":second";
        const uint access = ForGuard | Native.FileReadData;
        var handle = Child(((WindowsFileSystem.Held)folder).Handle, "willow.bin", access, Native.ShareRead);
        var added = false;
        using (var source = new WindowsFileSystem.Held(handle, access, Native.ShareRead))
        using (var copy = Item(folder, "willow.tmp", Use.Finish))
        {
            var before = Stamp(source, Files);
            CheckStreams(source, false);
            CheckStreams(copy, false);
            Assert.True(Files.Flush(copy).Ok);
            var (proof, reason) = RemovalProof.Compare(Files, source, before, copy, true, default, null, default);
            using (proof)
            {
                Assert.Equal(Reason.None, reason);
                Assert.NotNull(proof);
                Assert.True(proof.IsFor(source, copy));
                FileStream? write;
                try { write = new FileStream(extra, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); }
                catch (IOException error) when ((error.HResult & 0xffff) == 32) { write = null; }
                if (write is not null)
                {
                    using (write) write.Write(second);
                    added = true;
                }
                Note("new stream while the checked streams are held", added ? "written" : "sharing violation");
                var valid = proof.IsFor(source, copy);
                CheckStreams(source, added && !onCopy);
                CheckStreams(copy, added && onCopy);
                Expect("proof after the attempt", added ? "retired" : "valid", valid ? "valid" : "retired", valid != added);
                if (added) Assert.False(proof.IsFor(source, copy));
            }
        }
        ExpectNames("both files retained", local, "willow.bin", "willow.tmp");
        foreach (var file in new[] { path, copyPath })
        {
            Assert.Equal("willow", File.ReadAllText(file));
            Assert.Equal(first, File.ReadAllBytes(file + ":first"));
        }
        if (added) Assert.Equal(second, File.ReadAllBytes(extra));
        var here = HeldFolder(local);
        using var left = Item(here, "willow.bin", Use.Read);
        using var right = Item(here, "willow.tmp", Use.Read);
        Assert.False(Stamp(left, Files).Id.MayBeSameAs(Stamp(right, Files).Id));
        CheckStreams(left, added && !onCopy);
        CheckStreams(right, added && onCopy);

        void CheckStreams(IHeld file, bool two)
        {
            Assert.True(Files.Streams(file, out var found).Ok);
            var expected = new List<NamedStream> { new(":first:$DATA", first.Length) };
            if (two) expected.Add(new(":second:$DATA", second.Length));
            Assert.Equal(expected, found.OrderBy(s => s.Name, StringComparer.Ordinal));
        }
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using FastFiles.Core;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace FastFiles.Tests.Facts;

// What the comparison of a copy with its source rests on.
public sealed partial class OperationFacts
{
    private static readonly WindowsFileSystem Files = new();

    private IHeld HeldFolder(string path)
    {
        var error = Files.HoldFolder(path, out var folder);
        Assert.True(error.Ok, $"Could not hold {path}: error {error.Code}");
        return Keep(folder!);
    }

    private IHeld Item(IHeld folder, string name, Use use)
    {
        var error = Files.Open(folder, name, use, out var item);
        Assert.True(error.Ok, $"Could not open \"{name}\": error {error.Code}");
        return Keep(item!);
    }

    // Read past the cache into a buffer as that asks for. Null with the error when it does not work.
    private static (byte[]? Bytes, int Error) PastCache(IHeld file, string stream = "")
    {
        var error = Files.OpenContent(file, stream, true, false, out var content);
        if (!error.Ok) return (null, error.Code);
        using (content)
        {
            var all = GC.AllocateUninitializedArray<byte>((1 << 20) + 4096, pinned: true);
            var buffer = all.AsSpan((int)(-Marshal.UnsafeAddrOfPinnedArrayElement(all, 0) & 4095), 1 << 20);
            using var bytes = new MemoryStream();
            while (true)
            {
                error = content!.Read(bytes.Length, buffer, out var read);
                if (!error.Ok) return (null, error.Code);
                bytes.Write(buffer[..read]);
                // Past the end of a file of an odd length nothing more may be asked for.
                if (read < buffer.Length) return (bytes.ToArray(), 0);
            }
        }
    }

    [Fact]
    public void F47_WhetherAFileIsOnAServerIsAskedFromTheHandle()
    {
        var local = Box.Folder("where");
        Box.File(local, "a.txt");
        var share = Share(Box.Root);
        var mapped = Keep(new MappedDrive(share.Unc));
        var subst = Keep(new Subst(Box.Root));
        foreach (var (way, folder, server) in new[]
        {
            ("disk", local, false), ("subst drive", subst.Drive + @"\where", false),
            ("UNC path", share.Of(local), true), ("mapped drive", mapped.Drive + @"\where", true),
        })
        {
            var seen = Stamp(Item(HeldFolder(folder), "a.txt", Use.Look), Files).Id.OnServer;
            Expect($"on a server by {way}", $"{server}", $"{seen}", seen == server);
        }
    }

    private static ItemStamp Stamp(IHeld item, IFileSystem files)
    {
        var error = files.Stamp(item, out var stamp);
        Assert.True(error.Ok, $"No stamp: error {error.Code}");
        return stamp!;
    }

    [Theory]
    [InlineData("fat32")]
    [InlineData("exfat")]
    public void F163_TwoHandlesWithoutIdsNeedExclusiveAccessToWriteTheCopy(string kind)
    {
        const string other = "birch.bin";
        var (local, seen) = Storage(kind);
        var source = Path.Combine(local, Alder);
        var copy = Path.Combine(local, other);
        var data = Payload(163, 65537);
        File.WriteAllBytes(source, data);
        File.WriteAllBytes(copy, data);
        using var folder = HeldFolder(seen);
        using (var original = Item(folder, Alder, Use.Read))
        {
            var stamp = Stamp(original, Files);
            Expect("source identity", "local, both numbers missing", $"{stamp.Id}", !stamp.Id.OnServer && stamp.Id == default);
            foreach (var name in new[] { Alder, other })
            {
                using var second = Item(folder, name, Use.Read);
                Assert.NotSame(original, second);
                var id = Stamp(second, Files).Id;
                Expect($"identity of {name}", "local, both numbers missing", $"{id}", !id.OnServer && id == default);
                var (refused, why) = ReplaceProof.RemovalProof.Compare(Files, original, stamp, second, true, default, null, default);
                refused?.Dispose();
                Expect($"second reader of {name}", "no proof, UnknownIdentity", $"{why}",
                    refused is null && why == Reason.UnknownIdentity);
                ExpectError($"write to {name} while held", 32, Other.TryOpen(Path.Combine(local, name), Native.FileWriteData));
            }
            var open = Files.Open(folder, Alder, Use.Finish, out var writer);
            writer?.Dispose();
            Expect("second open for writing on the same file", "InUse", $"{open.Kind}", writer is null && open.Kind == FsKind.InUse);
            using var finish = Item(folder, other, Use.Finish);
            var (proof, reason) = ReplaceProof.RemovalProof.Compare(Files, original, stamp, finish, true, default, null, default);
            using (proof)
                Expect("separate writable copy", "valid proof", $"{reason}", reason == Reason.None && proof?.IsFor(original, finish) == true);
        }
        ExpectError("source released", 0, Other.TryOpen(source, Native.FileWriteData, 0));
        ExpectError("copy released", 0, Other.TryOpen(copy, Native.FileWriteData, 0));
        ExpectNames("both files", local, Alder, other);
        ExpectContent("source unchanged", source, data);
        ExpectContent("copy unchanged", copy, data);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void F164_AWritableViewOfANamedStreamAfterPlacementKeepsBothFiles(bool source)
    {
        var from = Box.Folder("from");
        var (local, seen) = Storage("ntfs");
        var original = Path.Combine(from, Alder);
        var placed = Path.Combine(local, Alder);
        var main = Payload(164, 65537);
        byte[] extra = [3, 5, 7];
        File.WriteAllBytes(original, main);
        File.WriteAllBytes(original + ":bud", extra);
        var calls = new Faulty(Files, _journal);
        _operations = new FileOperations(calls, _journal);
        Mapping? view = null;
        calls.Meanwhile = _ =>
        {
            if (view is null && _journal.Records.LastOrDefault()?.Step == JournalStep.Committed)
                view = new Mapping((source ? original : placed) + ":bud");
        };
        try
        {
            var (_, item) = Transfer(Moving(from, seen, Alder));
            Assert.NotNull(view);
            ExpectResult(item, Outcome.Unknown, Reason.InUse);
            Assert.Null(item.Undo);
            Assert.Null(item.TempLeft);
            Assert.False(item.NotRecorded);
            Assert.DoesNotContain("Delete", calls.Names);
            Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed], _journal.Records.Select(r => r.Step));
            // Show that the view really was writable without changing any byte during the comparison.
            view.Write(0, [11]);
        }
        finally { view?.Dispose(); }
        ExpectNames("source kept", from, Alder);
        ExpectNames("no temporary name", local, Alder);
        ExpectContent("source", original, main);
        ExpectContent("copy", placed, main);
        ExpectContent("source stream", original + ":bud", source ? [11, 5, 7] : extra);
        ExpectContent("copy stream", placed + ":bud", source ? extra : [11, 5, 7]);
        foreach (var path in new[] { original, placed })
            ExpectError("named stream released", 0, Other.TryOpen(path + ":bud", Native.FileWriteData, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F48_ReadingPastTheCacheGivesTheContent(bool share)
    {
        var (local, seen) = Place(share);
        var folder = HeldFolder(seen);
        foreach (var length in new[] { 0, 1, 4095, 4096, 4097, (1 << 20) + 3 })
        {
            var content = new byte[length];
            new Random(length).NextBytes(content);
            File.WriteAllBytes(Path.Combine(local, $"{length}.bin"), content);
            var (read, error) = PastCache(Item(folder, $"{length}.bin", Use.Read));
            Expect($"{length} bytes", "equal", read is null ? $"error {error}" : read.AsSpan().SequenceEqual(content) ? "equal" : $"{read.Length} other bytes",
                read is not null && read.AsSpan().SequenceEqual(content));
        }
        var file = Path.Combine(local, "streams.bin");
        File.WriteAllText(file, "main");
        var stream = new byte[5000];
        new Random(7).NextBytes(stream);
        File.WriteAllBytes(file + ":extra", stream);
        var (named, failed) = PastCache(Item(folder, "streams.bin", Use.Read), ":extra:$DATA");
        Expect("a named stream of 5000 bytes", "equal", named is null ? $"error {failed}" : named.AsSpan().SequenceEqual(stream) ? "equal" : $"{named.Length} other bytes",
            named is not null && named.AsSpan().SequenceEqual(stream));

        var large = new byte[64 << 20];
        new Random(8).NextBytes(large);
        File.WriteAllBytes(Path.Combine(local, "large.bin"), large);
        var held = Item(folder, "large.bin", Use.Read);
        var time = Stopwatch.StartNew();
        var (back, not) = PastCache(held);
        Note("reading 64 MB back past the cache", back is null ? $"error {not}" : $"{time.ElapsedMilliseconds} ms");
        Expect("64 MB read past the cache", "equal",
            back is null ? $"error {not}" : back.AsSpan().SequenceEqual(large) ? "equal" : $"{back.Length} other bytes",
            back is not null && back.AsSpan().SequenceEqual(large));
        // The control: when it gives the same as above, equal content is no proof that the flag reads past the cache.
        time.Restart();
        var through = File.ReadAllBytes(Path.Combine(seen, "large.bin"));
        Note("control, the same 64 MB read through the cache at the same moment",
            $"{(through.AsSpan().SequenceEqual(large) ? "equal as well" : "other bytes")}, {time.ElapsedMilliseconds} ms");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F49_ReadingPastTheCacheSeesALaterChange(bool share)
    {
        var (local, seen) = Place(share);
        var content = new byte[1 << 20];
        new Random(9).NextBytes(content);
        var file = Path.Combine(local, "a.bin");
        File.WriteAllBytes(file, content);
        // Held so that others may still write, which is what a server that ignores sharing comes to.
        var held = Item(HeldFolder(seen), "a.bin", Use.ReadShared);
        var opened = Files.OpenContent(held, "", true, false, out var unbuffered);
        Assert.True(opened.Ok, $"Opening past the cache failed: {opened.Code}");
        using (unbuffered)
        {
            var block = GC.AllocateUninitializedArray<byte>(8192, pinned: true);
            var aligned = block.AsSpan((int)(-Marshal.UnsafeAddrOfPinnedArrayElement(block, 0) & 4095), 4096);
            ExpectError("unaligned length past the cache", 87, unbuffered!.Read(0, aligned[..4095], out _).Code);
            ExpectError("unaligned offset past the cache", 87, unbuffered.Read(1, aligned, out _).Code);
        }
        var first = File.ReadAllBytes(Path.Combine(seen, "a.bin"));
        using (var writer = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            writer.Position = 1000;
            writer.Write("changed"u8);
        }
        var now = File.ReadAllBytes(file);
        var (again, error) = PastCache(held);
        var cached = File.ReadAllBytes(Path.Combine(seen, "a.bin"));
        // When the control sees the new content as well, what follows is no proof that the flag reads past the cache.
        Note("control, a reading through the cache at the same moment",
            cached.AsSpan().SequenceEqual(now) ? "the new content as well, so the next line proves nothing about the flag"
                : cached.AsSpan().SequenceEqual(content) ? "still the old content" : "other content");
        Expect("the first reading was of the old content", "yes", first.AsSpan().SequenceEqual(content) ? "yes" : "no", first.AsSpan().SequenceEqual(content));
        Expect("the second reading past the cache", "the new content",
            again is null ? $"error {error}" : again.AsSpan().SequenceEqual(now) ? "the new content" : "other content",
            again is not null && again.AsSpan().SequenceEqual(now));
    }

    private sealed class Silent : ICopyWatch
    {
        public bool Called;
        public bool Cancelling => false;
        public bool Started(ItemStamp source, ItemStamp copy, string copyPath, string folderPath, IHeld borrowedCopy) => Called = true;
        public bool StreamStarted(ItemStamp? source) => true;
        public bool Progress(long bytes) => true;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F50_ASourceHeldForRemovalCanBeCopiedReadBackAndRemoved(bool share)
    {
        var (local, seen) = Place(share);
        var from = Directory.CreateDirectory(Path.Combine(local, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Combine(local, "to")).FullName;
        var file = Box.File(from, "a.txt", "the content");
        File.WriteAllText(file + ":extra", "more");
        var (source, target) = (HeldFolder(Path.Combine(seen, "from")), HeldFolder(Path.Combine(seen, "to")));
        // Read and delete, sharing only reading: what the source of a move is held with.
        var status = WindowsFiles.Open(((WindowsFileSystem.Held)source).Handle, "a.txt",
            Native.FileReadData | Native.FileReadAttributes | Native.ReadControl | Native.Delete, Native.ShareRead, out var handle);
        ExpectStatus("opening the source for reading and removing", 0, status);
        var held = Keep(new WindowsFileSystem.Held(handle));

        // What the destination handle of the running copy allows, to know whether it could serve for cleaning up.
        SafeFileHandle? duplicate = null;
        var seenHandle = "no handle was shown";
        WindowsFiles.CopyHandle = copy =>
        {
            if (!DuplicateHandle(-1, copy, -1, out var made, 0, false, 2)) // DUPLICATE_SAME_ACCESS
            {
                seenHandle = $"not duplicated: error {Marshal.GetLastPInvokeError()}";
                return;
            }
            duplicate = made;
            // "Do not delete" changes nothing and still asks for the right to delete.
            byte no = 0;
            seenHandle = SetDisposition(made, ref no) ? "duplicated, may delete" : $"duplicated, no right to delete: error {Marshal.GetLastPInvokeError()}";
        };
        // The duplicate is let go of whatever fails, so that the first failure is not hidden by a file still open.
        FsError copied;
        try
        {
            try { copied = Files.Copy(source, "a.txt", target, "b.txt", new Silent()); }
            finally { WindowsFiles.CopyHandle = null; }
            Note("the destination handle shown by the copy", seenHandle);
            if (duplicate is not null)
            {
                var finished = Files.Open(target, "b.txt", Use.Finish, out var finishing);
                finishing?.Dispose();
                Note("opening the copy to finish it while the duplicate is open", finished.Ok ? "done" : $"error {finished.Code}");
            }
        }
        finally { duplicate?.Dispose(); }
        Expect("copy while the source is held", "done", copied.Ok ? "done" : $"error {copied.Code}", copied.Ok);
        var (back, error) = PastCache(held);
        Expect("reading the held source once more", "the content",
            back is null ? $"error {error}" : System.Text.Encoding.UTF8.GetString(back), back is not null && back.AsSpan().SequenceEqual("the content"u8));
        var removed = Files.Delete(held);
        Expect("removing it through the same handle", "done", removed.Ok ? "done" : $"error {removed.Code}", removed.Ok);
        held.Dispose();
        ExpectNames("source afterwards", from);
        ExpectNames("target afterwards", to, "b.txt");
    }

    [Fact]
    public unsafe void F51_ATimeThatIsNoDateDoesNotSpoilAListing()
    {
        var local = Box.Folder("times");
        Box.File(local, "broken.txt");
        Box.File(local, "whole.txt");
        using (var file = Child(Hold(local), "broken.txt", Native.FileWriteAttributes))
        {
            var basic = new Native.BasicInfo { CreationTime = long.MaxValue - 1000, LastWriteTime = long.MaxValue - 1000 };
            var set = Native.SetFileInformationByHandle(file, Native.FileBasicInfo, &basic, (uint)sizeof(Native.BasicInfo));
            Expect("setting a time that is no date", "done", set ? "done" : $"error {Marshal.GetLastPInvokeError()}", set);
        }
        var listing = FolderReader.Read(local, new SortOrder(SortColumn.Name, false), null, default);
        var entries = Enumerable.Range(0, listing.Count).Select(i => listing[i]).ToList();
        var seen = string.Join(" ", entries.Select(e => $"{e.Name}: written {e.Modified}, created {e.Created}."));
        Expect("the folder", "complete, 2 entries", $"{(listing.Complete ? "complete" : listing.Problem)}, {listing.Count} entries: {seen}",
            listing.Complete && listing.Count == 2 && entries.Single(e => e.Name == "broken.txt") is { Modified: 0, Created: 0 });
    }

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateHandle(nint fromProcess, SafeFileHandle handle, nint toProcess, out SafeFileHandle duplicate,
        uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);

    private static bool SetDisposition(SafeFileHandle handle, ref byte delete)
    {
        const int fileDispositionInfo = 4;
        return SetFileInformationByHandle(handle, fileDispositionInfo, ref delete, 1);
    }

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref byte information, uint size);
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using FastFiles.Core.Operations;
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
        var error = Files.OpenContent(file, stream, true, out var content);
        if (!error.Ok) return (null, error.Code);
        using (content)
        {
            var all = GC.AllocateUninitializedArray<byte>((1 << 20) + 4096, pinned: true);
            var buffer = all.AsSpan((int)(-Marshal.UnsafeAddrOfPinnedArrayElement(all, 0) & 4095), 1 << 20);
            using var bytes = new MemoryStream();
            while (true)
            {
                error = content!.Read(buffer, out var read);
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
        var first = File.ReadAllBytes(Path.Combine(seen, "a.bin"));
        using (var writer = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            writer.Position = 1000;
            writer.Write("changed"u8);
        }
        var now = File.ReadAllBytes(file);
        var (again, error) = PastCache(held);
        Expect("the first reading was of the old content", "yes", first.AsSpan().SequenceEqual(content) ? "yes" : "no", first.AsSpan().SequenceEqual(content));
        Expect("the second reading past the cache", "the new content",
            again is null ? $"error {error}" : again.AsSpan().SequenceEqual(now) ? "the new content" : "other content",
            again is not null && again.AsSpan().SequenceEqual(now));
    }

    private sealed class Silent : ICopyWatch
    {
        public bool Started(ItemStamp source, ItemStamp copy, string copyPath) => true;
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
        FsError copied;
        try { copied = Files.Copy(source, "a.txt", target, "b.txt", new Silent()); }
        finally { WindowsFiles.CopyHandle = null; }
        Note("the destination handle shown by the copy", seenHandle);
        if (duplicate is not null)
        {
            var finished = Files.Open(target, "b.txt", Use.Finish, out var finishing);
            finishing?.Dispose();
            Note("opening the copy to finish it while the duplicate is open", finished.Ok ? "done" : $"error {finished.Code}");
            duplicate.Dispose();
        }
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

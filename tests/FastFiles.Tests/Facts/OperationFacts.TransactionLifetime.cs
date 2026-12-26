using System.Diagnostics;
using System.Runtime.InteropServices;
using FastFiles.Core.Operations;
using Microsoft.Win32.SafeHandles;
using Xunit;
using RemovalProof = FastFiles.Core.Operations.ReplaceProof.RemovalProof;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    // Two independent transactions. Nothing is marked for deletion and neither transaction is committed.
    [Fact]
    public void F71_WriterAccessAfterComparisonBeforeAndAfterClosingTheFiles()
    {
        const string leaf = "maple.bin", extra = ":bud";
        const uint access = ForGuard | Native.FileReadData | Native.FileWriteAttributes;
        const uint flags = Native.OpenReparsePoint | 0x0010_0000;
        const uint createNew = 1, openExisting = 3;
        byte[] data = [1, 3, 7, 11], named = [13, 17, 23];
        var disk = Keep(new TestDisk(Box, "ntfs", 512));
        var host = HeldFolder(Box.Folder("source"));
        var mounted = HeldFolder(Directory.CreateDirectory(Path.Combine(disk.Root, "target")).FullName);
        var from = Prepare(host);
        var to = Prepare(mounted);
        Assert.NotEqual(from.Stamp.Id.Volume, to.Stamp.Id.Volume);

        var failures = new List<Exception>();
        Observe(Compare);
        Observe(() => Check("source", host, from.Path, from.Stamp));
        Observe(() => Check("copy", mounted, to.Path, to.Stamp));
        if (failures.Count != 0) throw new AggregateException(failures);

        void Observe(Action check)
        {
            try { check(); }
            catch (Exception error) { failures.Add(error); }
        }

        void Compare()
        {
            const uint timeout = 30_000;
            var started = Stopwatch.GetTimestamp();
            using var first = CreateTransaction(0, 0, 0, 0, 0, timeout, 0);
            using var second = CreateTransaction(0, 0, 0, 0, 0, timeout, 0);
            try
            {
                Assert.False(first.IsInvalid || second.IsInvalid);
                using (var source = Open(from.Path, first))
                using (var copy = Open(to.Path, second))
                {
                    var before = Stamp(source, Files);
                    Assert.True(from.Stamp.Id.IsSameAs(before.Id));
                    Assert.True(to.Stamp.Id.IsSameAs(Stamp(copy, Files).Id));
                    var (proof, why) = RemovalProof.Compare(Files, source, before, copy, true, default, null, default);
                    using (proof)
                    {
                        Assert.Equal(Reason.None, why);
                        Assert.NotNull(proof);
                        Assert.True(proof.IsFor(source, copy));
                        Guarded("source", from.Path);
                        Guarded("copy", to.Path);
                        Assert.True(proof.IsFor(source, copy));
                    }
                    Assert.False(proof.IsFor(source, copy));
                }
                // OPEN_EXISTING only. A successful open must neither truncate nor add a stream.
                Closed("source", from.Path);
                Closed("copy", to.Path);
            }
            finally
            {
                Observe(() => RollBack("copy", to.Path, second));
                Observe(() => RollBack("source", from.Path, first));
                // An automatic timeout could otherwise be mistaken for the effect of closing a file.
                var elapsed = Stopwatch.GetElapsedTime(started);
                Expect("through both rollbacks", "inside transaction timeout", $"{elapsed.TotalMilliseconds:F1} ms",
                    elapsed < TimeSpan.FromMilliseconds(timeout));
            }
        }

        void RollBack(string side, string path, SafeFileHandle transaction)
        {
            if (transaction.IsInvalid) return;
            var ok = RollbackTransaction(transaction);
            var error = ok ? 0 : Marshal.GetLastPInvokeError();
            Expect($"{side} rollback", "success", $"error {error}", ok);
            if (!ok) return;
            // Check before the transaction handle closes, then again after both handles close.
            ExpectError($"{side} main immediately after rollback", 0, Writer(path));
            ExpectError($"{side} named immediately after rollback", 0, Writer(path + extra));
        }

        static WindowsFileSystem.Held Open(string path, SafeFileHandle transaction)
        {
            var handle = CreateFileTransactedW(path, access, Native.ShareRead, 0, openExisting, flags, 0, transaction, 0, 0);
            if (!handle.IsInvalid) return new WindowsFileSystem.Held(handle, access, Native.ShareRead);
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new InvalidOperationException($"Could not open the transacted file, error {error}");
        }

        static int Writer(string path, uint disposition = openExisting)
        {
            using var writer = OpenStreamWriter(path, Native.FileWriteData, Other.All, 0, disposition, flags, 0);
            if (!writer.IsInvalid) return 0;
            var error = Marshal.GetLastPInvokeError();
            Assert.NotEqual(0, error);
            return error;
        }

        void Guarded(string side, string path)
        {
            ExpectError($"{side} main during proof", 32, Writer(path));
            ExpectError($"{side} existing stream during proof", 32, Writer(path + extra));
            ExpectError($"{side} new stream during proof", 32, Writer(path + ":twig", createNew));
        }

        void Closed(string side, string path)
        {
            foreach (var suffix in new[] { "", extra })
            {
                var error = Writer(path + suffix);
                var observed = error switch { 0 => "writable", 32 => "sharing violation", _ => "unexpected" };
                Expect($"{side}{suffix} closed, before rollback", "writable or sharing violation",
                    $"{observed}, error {error}", error is 0 or 32);
            }
        }

        (string Path, ItemStamp Stamp) Prepare(IHeld folder)
        {
            Assert.True(Files.FileSystem(folder, out var system).Ok);
            Assert.Equal("NTFS", system, ignoreCase: true);
            var path = WindowsFiles.Join(FinalPath(((WindowsFileSystem.Held)folder).Handle), leaf);
            Create(path, data);
            Create(path + extra, named);
            ExpectError("main writable before", 0, Writer(path));
            ExpectError("named writable before", 0, Writer(path + extra));
            using var file = Item(folder, leaf, Use.Read);
            var stamp = Stamp(file, Files);
            Assert.True(stamp.Id.IsKnown && !stamp.Id.OnServer && stamp.Id.Volume == Stamp(folder, Files).Id.Volume);
            Assert.True(stamp is { IsFolder: false, ReparseTag: 0, Links: 1 });
            return (path, stamp);
        }

        static void Create(string path, byte[] bytes)
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            stream.Write(bytes);
            stream.Flush(true);
        }

        void Check(string side, IHeld folder, string path, ItemStamp before)
        {
            ExpectError($"{side} main after transaction handles closed", 0, Writer(path));
            ExpectError($"{side} named after transaction handles closed", 0, Writer(path + extra));
            using var file = Item(folder, leaf, Use.Read);
            var after = Stamp(file, Files);
            Expect($"{side} original identity, length and times after rollback", "unchanged",
                $"same stamp {after == before}", after == before);
            Assert.Equal(before, after);
            Assert.True(Files.Streams(file, out var streams).Ok);
            Assert.Equal(new NamedStream(extra + ":$DATA", named.LongLength), Assert.Single(streams));
            Assert.Equal(data, File.ReadAllBytes(path));
            Assert.Equal(named, File.ReadAllBytes(path + extra));
        }
    }
}

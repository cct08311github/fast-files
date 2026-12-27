using System.Runtime.InteropServices;
using FastFiles.Core.Operations;
using Microsoft.Win32.SafeHandles;
using Xunit;
using RemovalProof = FastFiles.Core.Operations.ReplaceProof.RemovalProof;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    // Only disposable files. One transaction protects both sides, even after closing the files.
    // Keep the placed copy OUTSIDE the transaction so that a rollback leaves both files.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void F72_OneLocalTransactionAcrossTheTwoVolumes(bool fromDisk, bool commit)
    {
        var disk = Keep(new TestDisk(Box, "ntfs", 512));
        var mounted = Directory.CreateDirectory(Path.Combine(disk.Root, "data")).FullName;
        var local = Box.Folder("local");
        var (from, to) = fromDisk ? (mounted, local) : (local, mounted);
        using var start = HeldFolder(from);
        using var target = HeldFolder(to);
        const string name = "pine.bin", temp = "pine.tmp";
        var original = LocalName(start, name);
        var placed = LocalName(target, name);
        var data = new byte[(1 << 20) + 71];
        var bud = new byte[513];
        var random = new Random(72);
        random.NextBytes(data);
        random.NextBytes(bud);
        NewStream(original, data);
        NewStream(original + ":bud", bud);
        var before = Check(start);
        Assert.NotEqual(before.Id.Volume, Stamp(target, Files).Id.Volume);
        FileIdentity made = default;

        CheckNameControls(original);
        CheckNameControls(placed);
        WithTransaction(commit, transaction =>
        {
            using (var source = InTransaction(original, transaction))
            {
                Assert.Equal(before, Stamp(source, Files));
                var watch = new ObservedCopy(before, temp);
                Require("copy with the original still open", Files.Copy(start, name, target, temp, watch));
                made = watch.Made;
                Assert.True(made.IsKnown && !made.OnServer && !before.Id.MayBeSameAs(made));
                Assert.Equal(Stamp(target, Files).Id.Volume, made.Volume);
                using (var finish = Item(target, temp, Use.Finish))
                {
                    Assert.True(made.IsSameAs(Stamp(finish, Files).Id));
                    Require("flush temp", Files.Flush(finish));
                    Require("place without replacing", Files.Rename(finish, null, name));
                    Require("flush after rename", Files.Flush(finish));
                }
                using var copy = InTransaction(placed, transaction);
                Assert.True(made.IsSameAs(Stamp(copy, Files).Id));
                Assert.Equal(before, Stamp(source, Files));
                long compared = 0;
                var (proof, why) = RemovalProof.Compare(Files, source, before, copy, true, default,
                    new Heard(p => compared = p.Bytes), default);
                using (proof)
                {
                    Assert.Equal(Reason.None, why);
                    Assert.NotNull(proof);
                    Assert.Equal(data.LongLength + bud.LongLength, compared);
                    RejectWriters("source before marking", original);
                    RejectWriters("copy before marking", placed);
                    Assert.True(FileOperations.MayRemoveSourceAfterCopy(FileOperations.Writers.From(default),
                        proof, source, copy));
                    // No other operation on this source handle after setting its disposition.
                    Require("mark the compared original by handle", Files.Delete(source));
                }
            }

            RejectWriters("source after close", original);
            RejectWriters("copy after close", placed);
        });

        ExpectNames("only the placed copy", to, name);
        var after = Check(target);
        Assert.True(made.IsSameAs(after.Id));
        if (commit)
        {
            ExpectNames("source after commit", from);
            var missing = Files.Open(start, name, Use.Look, out var unexpected);
            using (unexpected)
            {
                // Open relative to the held folder returns the original NT status, not GetLastError.
                ExpectStatus("independent lookup of original", NtStatus.ObjectNameNotFound, unchecked((uint)missing.Code));
                Assert.Equal(FsKind.NotFound, missing.Kind);
                Assert.Null(unexpected);
            }
            ExpectError("Win32 lookup of original", 2, Other.TryOpen(original, Native.FileReadAttributes));
        }
        else
        {
            ExpectNames("source after rollback", from, name);
            Assert.Equal(before, Check(start));
        }

        void Require(string step, FsError error)
        {
            Expect(step, "success", $"error {error.Code}", error.Ok);
            Assert.True(error.Ok);
        }

        ItemStamp Check(IHeld parent)
        {
            using var item = Item(parent, name, Use.Read);
            var stamp = Stamp(item, Files);
            Assert.True(stamp.Id.IsKnown && !stamp.Id.OnServer && stamp.Id.Volume == Stamp(parent, Files).Id.Volume);
            Assert.True(stamp is { IsFolder: false, ReparseTag: 0, Links: 1 });
            Assert.True(Files.Streams(item, out var streams).Ok);
            Assert.Equal(new NamedStream(":bud:$DATA", bud.LongLength), Assert.Single(streams));
            var (main, first) = PastCache(item);
            var (named, second) = PastCache(item, ":bud:$DATA");
            Assert.Equal(0, first);
            Assert.Equal(0, second);
            Assert.Equal(data, main);
            Assert.Equal(bud, named);
            return stamp;
        }
    }

    // A writer can lose its last file and section handles while a view can still change the bytes.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void F73_AWritableViewMustPreventAnAuthoritativeComparison(bool onCopy, bool named)
    {
        using var folder = HeldFolder(Box.Folder("views"));
        var sourcePath = LocalName(folder, "acorn.bin");
        var copyPath = LocalName(folder, "acorn.tmp");
        foreach (var file in new[] { sourcePath, copyPath })
        {
            NewStream(file, [2, 3, 5, 7]);
            NewStream(file + ":bud", [11, 13, 17, 19]);
        }
        var path = (onCopy ? copyPath : sourcePath) + (named ? ":bud" : "");
        WithTransaction(false, transaction =>
        {
            using var source = InTransaction(sourcePath, transaction);
            using var copy = InTransaction(copyPath, transaction);
            var (proof, why) = RemovalProof.Compare(Files, source, Stamp(source, Files), copy, true,
                default, null, default);
            using (proof)
            {
                Expect("unmapped control", "valid proof", $"{why}, proof {proof is not null}",
                    why == Reason.None && proof is not null && proof.IsFor(source, copy));
                Assert.NotNull(proof);
                Assert.True(proof.IsFor(source, copy));
            }
        });
        using (var view = new Mapping(path))
        {
            WithTransaction(false, transaction =>
            {
                using var source = TryInTransaction(sourcePath, transaction, out var first);
                using var copy = TryInTransaction(copyPath, transaction, out var second);
                ExpectError("other side of the pair", 0, onCopy ? first : second);
                if (source is null || copy is null)
                {
                    var denied = onCopy ? second : first;
                    Expect("refused at mapped file open", "writer conflict", $"error {denied}", denied is 32 or 6800);
                }
                else
                {
                    var (proof, why) = RemovalProof.Compare(Files, source, Stamp(source, Files), copy, true,
                        default, null, default);
                    using (proof)
                    {
                        Expect("refused at comparison while mapped", "writer conflict, no proof", $"{why}, proof {proof is not null}",
                            why == Reason.InUse && proof is null);
                    }
                }
            });
            view.Write(0, [29]);
        }
        var actual = File.ReadAllBytes(path);
        Assert.Equal(named ? new byte[] { 29, 13, 17, 19 } : [29, 3, 5, 7], actual);
    }

    private static void NewStream(string path, byte[] data)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        output.Write(data);
        output.Flush(true);
    }

    private static string LocalName(IHeld folder, string name)
    {
        var id = Stamp(folder, Files).Id;
        Assert.True(id.IsKnown && !id.OnServer);
        Assert.True(Files.FileSystem(folder, out var system).Ok);
        Assert.Equal("NTFS", system, ignoreCase: true);
        return WindowsFiles.Join(FinalPath(((WindowsFileSystem.Held)folder).Handle), name);
    }

    private static SafeFileHandle LocalTransaction(uint timeout = 60_000)
    {
        const uint doNotPromote = 1;
        var transaction = CreateTransaction(0, 0, doNotPromote, 0, 0, timeout, 0);
        if (!transaction.IsInvalid) return transaction;
        var error = Marshal.GetLastPInvokeError();
        transaction.Dispose();
        throw new InvalidOperationException($"No local transaction, error {error}");
    }

    private void WithTransaction(bool commit, Action<SafeFileHandle> action)
    {
        using var transaction = LocalTransaction();
        try
        {
            action(transaction); // All file handles have to close before the transaction ends.
            var ok = commit ? CommitTransaction(transaction) : RollbackTransaction(transaction);
            var error = ok ? 0 : Marshal.GetLastPInvokeError();
            Expect(commit ? "commit" : "rollback", "success", $"error {error}", ok);
            Assert.True(ok);
        }
        catch (Exception failure)
        {
            if (!RollbackTransaction(transaction))
                throw new AggregateException(failure,
                    new InvalidOperationException($"Cleanup rollback failed, error {Marshal.GetLastPInvokeError()}"));
            throw;
        }
    }

    private static void CheckNameControls(string path)
    {
        var test = path + ".control";
        NewStream(test, [1]);
        Assert.Equal(0, Other.TryOpen(test, Native.Delete));
        Assert.Equal(0, Other.Move(test, test + ".moved"));
        Assert.Equal(0, Other.DeleteFile(test + ".moved"));
    }

    private static WindowsFileSystem.Held? TryInTransaction(string path, SafeFileHandle transaction, out int error)
    {
        const uint access = ForGuard | Native.FileReadData | Native.FileWriteAttributes;
        const uint flags = Native.OpenReparsePoint | 0x0010_0000;
        var file = CreateFileTransactedW(path, access, Native.ShareRead, 0, 3, flags, 0, transaction, 0, 0);
        error = file.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
        if (!file.IsInvalid) return new WindowsFileSystem.Held(file, access, Native.ShareRead);
        file.Dispose();
        Assert.NotEqual(0, error);
        return null;
    }

    private static WindowsFileSystem.Held InTransaction(string path, SafeFileHandle transaction) =>
        TryInTransaction(path, transaction, out var error)
        ?? throw new InvalidOperationException($"Transacted open failed, error {error}");

    private void RejectWriters(string step, string path)
    {
        foreach (var suffix in new[] { "", ":bud", ":twig" })
        {
            using var attempt = OpenStreamWriter(path + suffix, Native.FileWriteData, Other.All, 0,
                suffix == ":twig" ? 1u : 3u, Native.OpenReparsePoint | 0x0010_0000, 0);
            var error = attempt.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
            Denied(suffix, error);
        }
        Denied(" DELETE access", Other.TryOpen(path, Native.Delete));
        Denied(" rename", Other.Move(path, path + ".moved"));
        Denied(" delete", Other.DeleteFile(path));

        void Denied(string operation, int error)
        {
            Expect(step + operation, "writer conflict", $"error {error}", error is 32 or 6800);
            Assert.True(error is 32 or 6800);
        }
    }

    [LibraryImport("KtmW32", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CommitTransaction(SafeFileHandle transaction);
}

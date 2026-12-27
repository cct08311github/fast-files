using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Microsoft.Win32.SafeHandles;
using Xunit;
using Held = FastFiles.Core.Operations.WindowsFileSystem.Held;
using RemovalProof = FastFiles.Core.Operations.ReplaceProof.RemovalProof;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    public enum ReplaceEnd
    {
        Commit, Rollback, CancelDuringComparison, CancelBeforeMark, CancelAfterMark, WrongMain, WrongNamed,
    }

    private sealed record MoveFixture(ItemStamp Stamp, DaclSnapshot Permissions, byte[] Main, byte[] Bud, byte[]? Leaf = null);

    // The prepared copy is durable outside the transaction. Only a new proof on the very same two
    // handles, after the replacing rename, can authorize marking the disposable source for removal.
    [Theory]
    [InlineData(false, ReplaceEnd.Commit)]
    [InlineData(true, ReplaceEnd.Commit)]
    [InlineData(false, ReplaceEnd.Rollback)]
    [InlineData(true, ReplaceEnd.Rollback)]
    [InlineData(false, ReplaceEnd.CancelDuringComparison)]
    [InlineData(true, ReplaceEnd.CancelDuringComparison)]
    [InlineData(false, ReplaceEnd.CancelBeforeMark)]
    [InlineData(true, ReplaceEnd.CancelBeforeMark)]
    [InlineData(false, ReplaceEnd.CancelAfterMark)]
    [InlineData(true, ReplaceEnd.CancelAfterMark)]
    [InlineData(false, ReplaceEnd.WrongMain)]
    [InlineData(true, ReplaceEnd.WrongMain)]
    [InlineData(false, ReplaceEnd.WrongNamed)]
    [InlineData(true, ReplaceEnd.WrongNamed)]
    public void F83_CompareTheRenamedObjectAgainBeforeRemovingTheSource(bool fromDisk, ReplaceEnd end) =>
        ExerciseReplacement(fromDisk, end, copyOnly: false);

    [Theory]
    [InlineData(ReplaceEnd.Commit)]
    [InlineData(ReplaceEnd.Rollback)]
    [InlineData(ReplaceEnd.CancelDuringComparison)]
    [InlineData(ReplaceEnd.CancelBeforeMark)]
    [InlineData(ReplaceEnd.CancelAfterMark)]
    [InlineData(ReplaceEnd.WrongMain)]
    [InlineData(ReplaceEnd.WrongNamed)]
    public void F86_ReplacingOnOneVolumeAlsoRequiresAFreshComparison(ReplaceEnd end) =>
        ExerciseReplacement(null, end, copyOnly: false);

    [Theory]
    [InlineData(null, ReplaceEnd.Commit)]
    [InlineData(null, ReplaceEnd.Rollback)]
    [InlineData(false, ReplaceEnd.Commit)]
    [InlineData(false, ReplaceEnd.Rollback)]
    [InlineData(true, ReplaceEnd.Commit)]
    [InlineData(true, ReplaceEnd.Rollback)]
    public void F87_CheckTheSourceAfterAReplacingCopy(bool? fromDisk, ReplaceEnd end) =>
        ExerciseReplacement(fromDisk, end, copyOnly: true);

    // A null direction uses two local folders, otherwise use a disposable VHD and a local folder.
    private void ExerciseReplacement(bool? fromDisk, ReplaceEnd end, bool copyOnly)
    {
        var local = Box.Folder("local");
        var second = fromDisk is null ? Box.Folder("second")
            : Directory.CreateDirectory(Path.Combine(Keep(new TestDisk(Box, "ntfs", 512)).Root, "files")).FullName;
        var (from, to) = fromDisk == true ? (second, local) : (local, second);
        using var start = (Held)HeldFolder(from);
        using var target = (Held)HeldFolder(to);
        const string name = "elm.bin", temp = "elm.tmp", other = "other.bin";
        var sourcePath = LocalName(start, name);
        var oldPath = LocalName(target, name);
        var prepared = LocalName(target, temp);
        if (fromDisk is null) Assert.Equal(Stamp(start, Files).Id.Volume, Stamp(target, Files).Id.Volume);
        else Assert.NotEqual(Stamp(start, Files).Id.Volume, Stamp(target, Files).Id.Volume);

        var data = new byte[(1 << 20) + 17];
        var bud = new byte[5001];
        var random = new Random(83);
        random.NextBytes(data);
        random.NextBytes(bud);
        var bytes = data.LongLength + bud.LongLength;
        var before = Make(start, name, data, bud, 1);
        var original = Make(target, name, [3, 5, 7], [11, 13], 2, [17, 19, 23]);
        var left = Make(start, other, [29, 31], [37], 3);
        var right = Make(target, other, [41], [43, 47], 4);
        Assert.False(before.Stamp.Id.MayBeSameAs(original.Stamp.Id));
        Assert.True(original.Permissions.Protected);
        Assert.False(original.Permissions.Matches(before.Permissions));
        var made = Prepare();
        CheckAt(target, temp, made);
        foreach (var path in new[] { sourcePath, oldPath, prepared }) Probe(path, locked: false);

        using var stop = new CancellationTokenSource();
        var markAttempts = 0;
        // WithTransaction is told in advance to roll back every non-commit case. After cancellation we
        // check the explicit rollback and the files it restored. Product cancellation policy is out of scope.
        var commit = end == ReplaceEnd.Commit;
        try
        {
            WithTransaction(commit, transaction =>
            {
                ReplaceAndCheck(transaction);
                var expectedMarks = !copyOnly && end is (ReplaceEnd.Commit or ReplaceEnd.Rollback or ReplaceEnd.CancelAfterMark) ? 1 : 0;
                Expect("source mark attempts", $"{expectedMarks}", $"{markAttempts}", markAttempts == expectedMarks);
                Assert.Equal(expectedMarks, markAttempts);
                Assert.Equal(end is ReplaceEnd.CancelDuringComparison or ReplaceEnd.CancelBeforeMark or ReplaceEnd.CancelAfterMark,
                    stop.IsCancellationRequested);
                // All transaction file and stream handles have closed. The outside view still has all three files.
                foreach (var path in new[] { sourcePath, oldPath, prepared }) Probe(path, locked: true);
                Assert.Equal(Pending, OutcomeOf(transaction));
                if (commit) stop.Token.ThrowIfCancellationRequested();
            });
        }
        catch (Exception failure)
        {
            // A rejected comparison or lost lock must remain a failure even if rollback preserved every byte.
            try { VerifyEnd(false); }
            catch (Exception state) { throw new AggregateException(failure, state); }
            throw;
        }
        VerifyEnd(commit);

        MoveFixture Prepare()
        {
            using var source = (Held)Item(start, name, Use.ReadForMove);
            using var guard = (Held)Item(target, name, Use.ReadForMove);
            Check(source, before);
            Check(guard, original);
            var watch = new ObservedCopy(before.Stamp, temp);
            Require("prepare independent copy", Files.Copy(start, name, target, temp, watch));
            using var finish = (Held)Item(target, temp, Use.Finish);
            var initial = Stamp(finish, Files);
            Assert.True(watch.Made.IsSameAs(initial.Id) && !watch.Made.OnServer && !initial.Id.OnServer);
            Assert.True(PermissionPair.CanMatch(original.Stamp, initial));
            Assert.False(before.Stamp.Id.MayBeSameAs(initial.Id));
            var stamp = before.Stamp;
            Require("set times", Files.SetBasic(finish, stamp.Attributes, stamp.Modified, copyOnly ? 0 : stamp.Created));
            Require("flush contents", Files.Flush(finish));
            using (var reader = Child(target.Handle, temp, Native.FileReadAttributes | Native.ReadControl))
            {
                Assert.True(initial.Id.IsSameAs(Stamp(reader).Id));
                Assert.False(original.Permissions.Matches(ReadDacl(reader)));
            }
            Assert.Equal(new FsError(FsKind.Other), Files.MatchPermissions(guard, finish, false));
            Require("apply guarded permissions", Files.MatchPermissions(guard, finish, true));
            Require("flush prepared file", Files.Flush(finish));
            Require("verify permissions without writing", Files.MatchPermissions(guard, finish, false));
            var result = Stamp(finish, Files);
            Assert.True(watch.Made.IsSameAs(result.Id) && !result.Id.OnServer);
            var created = copyOnly ? initial.Created : stamp.Created;
            Assert.Equal(stamp with { Id = result.Id, Created = created, Changed = result.Changed }, result);
            Check(source, before);
            Check(guard, original);
            return new(result, original.Permissions, data, bud);
        }

        void ReplaceAndCheck(SafeFileHandle transaction)
        {
            using var source = TryInTransaction(sourcePath, transaction, out var error);
            Assert.Equal(0, error);
            Assert.NotNull(source);
            var writers = FileOperations.Writers.From(FsError.OfWin32(error));
            using var ready = InTransaction(prepared, transaction);
            using var old = InTransaction(oldPath, transaction);
            Check(source, before);
            Check(ready, made);
            Check(old, original);
            Require("source lock", TransactionLock.Check(transaction, source.Handle));
            Require("prepared lock", TransactionLock.Check(transaction, ready.Handle));
            Require("old lock", TransactionLock.Check(transaction, old.Handle));
            foreach (var path in new[] { sourcePath, oldPath, prepared }) Probe(path, locked: true);

            using var retirement = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            long compared = 0;
            var initial = copyOnly ? default : RemovalProof.Compare(Files, source, before.Stamp, ready, true,
                default, new Heard(p => compared = p.Bytes), retirement.Token);
            using var first = copyOnly
                ? ReplaceProof.WithoutComparing(Files, source, before.Stamp, ready, retirement.Token)
                : initial.Proof;
            if (copyOnly)
            {
                Expect("copy proof", "no removal authority", first?.GetType().Name ?? "unavailable",
                    first is not null and not RemovalProof);
                Assert.IsType<ReplaceProof>(first);
            }
            else
            {
                Expect("before rename", "complete", $"{initial.Why}, {compared} bytes",
                    initial.Why == Reason.None && first is not null && compared == bytes);
                Assert.Equal(Reason.None, initial.Why);
                Assert.Equal(bytes, compared);
            }
            Assert.NotNull(first);
            Check(old, original);
            Require("old lock before closing", TransactionLock.Check(transaction, old.Handle));
            old.Dispose();
            Probe(oldPath, locked: true);
            Assert.True(before.Permissions.Matches(ReadDacl(source.Handle)));
            Assert.True(made.Permissions.Matches(ReadDacl(ready.Handle)));
            Require("source lock before rename", TransactionLock.Check(transaction, source.Handle));
            Require("prepared lock before rename", TransactionLock.Check(transaction, ready.Handle));
            Assert.Equal(Pending, OutcomeOf(transaction));
            Assert.Equal(ConflictChoice.Overwrite,
                FileOperations.BeforeReplacing(ConflictChoice.Overwrite, writers, first, source, ready));
            var status = WindowsFiles.Rename(ready.Handle, null, name, RenameMode.Replace);
            ExpectStatus("classic replacing rename", NtStatus.Success, status);
            Assert.Equal(NtStatus.Success, status);

            // Disposing the first proof would close ready. Retire it unconditionally, even when NTFS
            // defers the change time. Keep it and its readers alive until the second check has finished.
            retirement.Cancel();
            Assert.False(first.IsFor(source, ready));
            if (!copyOnly)
                Assert.False(FileOperations.MayRemoveSourceAfterCopy(writers, Assert.IsType<RemovalProof>(first), source, ready));
            Assert.False(first.Released);
            Assert.False(stop.IsCancellationRequested);
            var renamed = Stamp(ready, Files);
            Note("rename on held copy", $"change time differs {renamed.Changed != made.Stamp.Changed}");
            Assert.True(made.Stamp.Id.IsSameAs(renamed.Id));
            Assert.Equal(made.Stamp with { Changed = renamed.Changed }, renamed);
            Require("renamed lock", TransactionLock.Check(transaction, ready.Handle));
            Require("original source lock", TransactionLock.Check(transaction, source.Handle));

            if (copyOnly)
            {
                Check(source, before);
                Check(ready, made with { Stamp = renamed });
                Require("renamed copy path", Files.FinalPath(ready, out var copyPath));
                Expect("copy placed", "destination", copyPath == oldPath ? "destination" : "other", copyPath == oldPath);
                Assert.True(copyPath == oldPath);
                return;
            }
            long rechecked = 0;
            var cancellationReported = false;
            var progress = new Heard(p =>
            {
                if (p.Phase == OperationPhase.Cancelling) cancellationReported = true;
                if (p.Phase != OperationPhase.Comparing) return;
                rechecked = p.Bytes;
                if (end == ReplaceEnd.CancelDuringComparison && rechecked > 0 && rechecked < bytes) stop.Cancel();
            });
            // Only the second comparison sees the altered read buffer. No file or stream length changes.
            var wrong = end is ReplaceEnd.WrongMain or ReplaceEnd.WrongNamed;
            var injected = 0;
            IFileSystem readback = Files;
            if (wrong)
            {
                var selected = end == ReplaceEnd.WrongMain ? "" : ":bud:$DATA";
                readback = new Faulty(Files, _journal)
                {
                    WrongFirstBit = (file, stream) =>
                    {
                        if (!ReferenceEquals(file, ready) || stream != selected) return false;
                        injected++;
                        return true;
                    },
                };
            }
            var repeated = RemovalProof.Compare(readback, source, before.Stamp, ready, true, default, progress, stop.Token);
            using var fresh = repeated.Proof;
            if (wrong)
            {
                var matched = end == ReplaceEnd.WrongMain ? 0L : data.LongLength;
                Expect("one wrong bit after rename", "contents differ, no proof",
                    $"{injected} injections, {repeated.Why}, {rechecked} bytes matched, proof {fresh is not null}",
                    injected == 1 && repeated.Why == Reason.ContentsDiffer && fresh is null && rechecked == matched);
                Assert.Equal(1, injected);
                Assert.Equal(Reason.ContentsDiffer, repeated.Why);
                Assert.Null(fresh);
                Assert.Equal(matched, rechecked);
                Assert.False(stop.IsCancellationRequested || cancellationReported);
                Check(source, before);
                Check(ready, made with { Stamp = renamed });
                return;
            }
            var interrupted = end == ReplaceEnd.CancelDuringComparison;
            Expect("after rename", interrupted ? "cancelled partway, no proof" : "new complete proof",
                $"{repeated.Why}, {rechecked} of {bytes} bytes, proof {fresh is not null}",
                interrupted ? repeated.Why == Reason.Cancelled && fresh is null && rechecked > 0 && rechecked < bytes
                    : repeated.Why == Reason.None && fresh is not null && !ReferenceEquals(first, fresh) && rechecked == bytes);
            if (interrupted)
            {
                Assert.True(stop.IsCancellationRequested && cancellationReported);
                Assert.InRange(rechecked, 1L, bytes - 1);
                Assert.Null(fresh);
                Assert.Equal(Reason.Cancelled, repeated.Why);
                return;
            }
            Assert.Equal(Reason.None, repeated.Why);
            Assert.NotNull(fresh);
            Assert.NotSame(first, fresh);
            Assert.Equal(bytes, rechecked);
            Assert.False(cancellationReported);
            Check(source, before);
            Check(ready, made with { Stamp = renamed });
            var atDestination = Files.FinalPath(ready, out var current);
            Require("query renamed handle", atDestination);
            var placed = current.Equals(oldPath, StringComparison.Ordinal);
            Expect("name on the same held copy", "destination",
                placed ? "destination" : current == prepared ? "temporary" : "other", placed);
            Assert.True(placed);
            Assert.True(fresh.IsFor(source, ready));
            if (end == ReplaceEnd.CancelBeforeMark)
            {
                stop.Cancel();
                Assert.False(FileOperations.MayRemoveSourceAfterCopy(writers, fresh, source, ready));
                return;
            }

            Require("destination lock before marking", TransactionLock.Check(transaction, ready.Handle));
            Require("source lock before marking", TransactionLock.Check(transaction, source.Handle));
            Assert.Equal(Pending, OutcomeOf(transaction));
            Assert.True(FileOperations.MayRemoveSourceAfterCopy(writers, fresh, source, ready));
            stop.Token.ThrowIfCancellationRequested();
            markAttempts++;
            Require("mark compared source by handle", Files.Delete(source));
            if (end == ReplaceEnd.CancelAfterMark)
            {
                stop.Cancel();
                // As in F75, cancellation invalidates the proof without querying the marked handle.
                Assert.False(fresh.IsFor(source, ready));
            }
        }

        void VerifyEnd(bool committed)
        {
            CheckAt(start, other, left);
            CheckAt(target, other, right);
            if (committed)
            {
                if (copyOnly)
                {
                    ExpectNames("source after copy", from, name, other);
                    CheckAt(start, name, before);
                    Probe(sourcePath, locked: false);
                }
                else
                {
                    ExpectNames("source after commit", from, other);
                    Missing(start, name, sourcePath);
                }
                ExpectNames("destination after commit", to, name, other);
                Missing(target, temp, prepared);
                CheckAt(target, name, made, renamed: true);
            }
            else
            {
                ExpectNames("source after rollback", from, name, other);
                ExpectNames("destination after rollback", to, name, temp, other);
                CheckAt(start, name, before);
                CheckAt(target, name, original);
                CheckAt(target, temp, made);
                Probe(sourcePath, locked: false);
                Probe(prepared, locked: false);
            }
            Probe(oldPath, locked: false);
        }

        void Missing(Held folder, string leaf, string path)
        {
            var missing = Files.Open(folder, leaf, Use.Look, out var unexpected);
            using (unexpected)
            {
                Assert.Equal(FsKind.NotFound, missing.Kind);
                Assert.Equal(NtStatus.ObjectNameNotFound, unchecked((uint)missing.Code));
                Assert.Null(unexpected);
            }
            Assert.Equal(2, Other.TryOpen(path, Native.FileReadAttributes));
        }

        MoveFixture Make(Held folder, string leaf, byte[] main, byte[] named, int day, byte[]? extra = null)
        {
            var path = LocalName(folder, leaf);
            NewStream(path, main);
            NewStream(path + ":bud", named);
            if (extra is not null) NewStream(path + ":leaf", extra);
            var created = new DateTime(2024, 4, day, 8, 9, 10, DateTimeKind.Utc).AddTicks(19);
            var modified = created.AddDays(7).AddTicks(23);
            File.SetCreationTimeUtc(path, created);
            File.SetLastWriteTimeUtc(path, modified);
            if (extra is not null) RestrictFixture(Path.Combine(to, name), true);
            using var held = (Held)Item(folder, leaf, Use.Read);
            var stamp = Stamp(held, Files);
            Assert.Equal(Stamp(folder, Files).Id.Volume, stamp.Id.Volume);
            Assert.Equal(created.Ticks, stamp.Created);
            Assert.Equal(modified.Ticks, stamp.Modified);
            var sample = new MoveFixture(stamp, ReadDacl(held.Handle), main, named, extra);
            Check(held, sample);
            return sample;
        }

        void CheckAt(Held folder, string leaf, MoveFixture sample, bool renamed = false)
        {
            using var held = (Held)Item(folder, leaf, Use.Read);
            Check(held, sample, renamed);
        }

        static void Check(Held held, MoveFixture sample, bool renamed = false)
        {
            var stamp = Stamp(held, Files);
            Assert.True(PermissionPair.PlainFile(stamp) && !stamp.Id.OnServer);
            Assert.True(sample.Stamp.Id.IsSameAs(stamp.Id));
            Assert.True(stamp.Changed > ItemStamp.Ticks(0));
            Assert.Equal(renamed ? sample.Stamp with { Changed = stamp.Changed } : sample.Stamp, stamp);
            Assert.True(sample.Permissions.Matches(ReadDacl(held.Handle)));
            Assert.Equal(sample.Main.LongLength, stamp.Size);
            Assert.True(Files.Streams(held, out var streams).Ok);
            Assert.Equal(sample.Leaf is null ? 1 : 2, streams.Count);
            Read("", sample.Main);
            Read(":bud:$DATA", sample.Bud);
            if (sample.Leaf is { } extra) Read(":leaf:$DATA", extra);

            void Read(string stream, byte[] expected)
            {
                if (stream.Length > 0) Assert.Contains(new NamedStream(stream, expected.LongLength), streams);
                var (actual, error) = PastCache(held, stream);
                Assert.Equal(0, error);
                Assert.Equal(expected, actual);
            }
        }

        // OPEN_EXISTING only. A failed exclusion check must not itself rename, delete or write anything.
        void Probe(string path, bool locked)
        {
            var side = path == sourcePath ? "source" : path == oldPath ? "destination" : "temporary";
            Test(path, Native.FileWriteData);
            Test(path + ":bud", Native.FileWriteData);
            Test(path, Native.Delete);
            Test(path, Native.FileReadAttributes | Native.ReadControl | Native.WriteDac);

            void Test(string file, uint rights)
            {
                var error = Other.TryOpen(file, rights);
                var ok = locked ? error is 32 or 6800 : error == 0;
                var item = file == path ? side : side + " stream";
                if (!ok) Expect($"{item} access {rights:X}", locked ? "conflict" : "available", $"error {error}", false);
                Assert.True(ok, $"{item}, expected lock {locked}, rights {rights:X}, error {error}");
            }
        }

        void Require(string step, FsError error)
        {
            Expect(step, "success", $"{error.Kind}, error {error.Code}", error.Ok);
            Assert.True(error.Ok);
        }
    }
}

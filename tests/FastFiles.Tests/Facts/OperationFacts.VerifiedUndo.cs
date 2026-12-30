using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    public enum AtUndo { Plain, KeepBoth, OriginalNameTaken, DestinationReplaced, WrongMain, WrongNamed }

    [Theory]
    [InlineData(false, AtUndo.Plain)]
    [InlineData(true, AtUndo.Plain)]
    [InlineData(false, AtUndo.KeepBoth)]
    [InlineData(true, AtUndo.KeepBoth)]
    [InlineData(false, AtUndo.OriginalNameTaken)]
    [InlineData(true, AtUndo.OriginalNameTaken)]
    [InlineData(false, AtUndo.DestinationReplaced)]
    [InlineData(true, AtUndo.DestinationReplaced)]
    [InlineData(false, AtUndo.WrongMain)]
    [InlineData(true, AtUndo.WrongMain)]
    [InlineData(false, AtUndo.WrongNamed)]
    [InlineData(true, AtUndo.WrongNamed)]
    public void F81_UndoReturnsOnlyTheVerifiedFileOnce(bool fromDisk, AtUndo when)
    {
        const string name = "alder.bin", spare = "alder (2).bin", parked = "aside.bin";
        var disk = Keep(new TestDisk(Box, "ntfs", 512));
        var mounted = Directory.CreateDirectory(Path.Combine(disk.Root, "files")).FullName;
        var host = Box.Folder("host");
        var (from, to) = fromDisk ? (mounted, host) : (host, mounted);
        using var start = HeldFolder(from);
        using var target = HeldFolder(to);
        var a = Stamp(start, Files).Id;
        var b = Stamp(target, Files).Id;
        Assert.True(a.IsKnown && b.IsKnown && !a.OnServer && !b.OnServer && a.Volume != b.Volume);
        var keepBoth = when is AtUndo.KeepBoth or AtUndo.OriginalNameTaken;
        var placed = keepBoth ? spare : name;
        var main = new byte[(1 << 20) + 81];
        var bud = new byte[5001];
        var random = new Random(81);
        random.NextBytes(main);
        random.NextBytes(bud);
        byte[] old = [7, 11, 13], oldBud = [17, 19], other = [23, 29], otherBud = [31, 37, 41];

        var original = Create(start, name, main, bud);
        var existing = keepBoth ? Create(target, name, old, oldBud) : null;
        ExpectNames("before move, source", from, name);
        ExpectNames("before move, destination", to, keepBoth ? [name] : []);
        var plan = Operations.PrepareVerifiedMove(Moving(from, to, name), default);
        var planned = Assert.Single(plan.Items);
        Expect("move plan", "eligible", $"{planned.Refused}", planned.Refused == Reason.None);
        Assert.Equal(Reason.None, planned.Refused);
        CheckStamp(original, planned.Source);
        Assert.Equal(keepBoth, planned.Conflict is not null);
        var choices = new Dictionary<int, ConflictChoice>();
        if (keepBoth) choices.Add(planned.Number, ConflictChoice.KeepBoth);
        var forward = Operations.Execute(plan, Answers.ForPlan(plan, choices), null, default);
        var moved = Result("forward", forward, Outcome.Done, Reason.None);
        Assert.Equal(plan.Id, forward.Id);
        Assert.Equal(keepBoth ? spare : null, moved.AlternateName);
        var undo = moved.Undo;
        Assert.NotNull(undo);
        Assert.Equal((OperationKind.Move, name, placed), (undo.Kind, undo.SourceName, undo.TargetName));
        Assert.True(undo.SourceFolder.Id.IsSameAs(a) && undo.TargetFolder.Id.IsSameAs(b));
        ExpectNames("after move, source", from);
        Absent(start, name);
        ExpectNames("after move, destination", to, keepBoth ? [name, spare] : [name]);
        var copied = Verify(target, placed, main, bud);
        Assert.False(original.Id.MayBeSameAs(copied.Id));
        Assert.Equal((original.Created, original.Modified), (copied.Created, copied.Modified));
        CheckStamp(copied, undo.Result);
        CheckExisting();
        Journal(0, forward.Id, undo.SourceFolder, name, original, undo.TargetFolder, placed, copied);
        var before = _journal.Records.Count;

        // The alternate spelling in the original directory is unrelated to the reverse move.
        var unrelated = keepBoth ? Create(start, spare, other, otherBud) : null;
        ItemStamp? occupant = null, aside = null;
        if (when == AtUndo.OriginalNameTaken)
            occupant = Create(start, name, old, otherBud);
        if (when == AtUndo.DestinationReplaced)
        {
            // Another program replaces the destination after the move. Keep both objects for inspection.
            aside = MoveAside(target, placed, copied, main, bud);
            other = [.. main];
            otherBud = [.. bud];
            other[^1] ^= 1;
            otherBud[^1] ^= 1;
            Create(target, placed, other, otherBud);
            var replacement = LocalName(target, placed);
            File.SetCreationTimeUtc(replacement, new DateTime(copied.Created, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(replacement, new DateTime(copied.Modified, DateTimeKind.Utc));
            occupant = Verify(target, placed, other, otherBud);
            Assert.Equal((copied.Size, copied.Created, copied.Modified), (occupant.Size, occupant.Created, occupant.Modified));
            Assert.False(copied.Id.MayBeSameAs(occupant.Id));
        }

        if (when is AtUndo.WrongMain or AtUndo.WrongNamed)
        {
            // Corrupt the read buffer only on the newly written return copy.
            var injected = 0;
            var faults = new Faulty(Files, _journal)
            {
                WrongFirstBit = (file, stream) =>
                {
                    if (stream != (when == AtUndo.WrongMain ? "" : ":bud:$DATA")
                        || Stamp(file, Files).Id.Volume != a.Volume) return false;
                    injected++;
                    return true;
                },
            };
            var failed = new FileOperations(faults, _journal).Undo(undo, default);
            var mismatch = Result("undo readback mismatch", failed, Outcome.Unknown, Reason.ContentsDiffer);
            Assert.Null(mismatch.Undo);
            Assert.Equal(1, injected);
            Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed],
                _journal.Records.Skip(before).Select(row => row.Step).ToArray());
            ExpectNames("retained", to, placed);
            ExpectNames("return copy", from, name);
            CheckStamp(copied, Verify(target, placed, main, bud));
            var retained = Verify(start, name, main, bud);
            Result("replay after mismatch", Operations.Undo(undo, default), Outcome.Refused, Reason.SourceChanged);
            CheckStamp(copied, Verify(target, placed, main, bud));
            CheckStamp(retained, Verify(start, name, main, bud));
            return;
        }

        var reason = when switch
        {
            AtUndo.OriginalNameTaken => Reason.NameTaken,
            AtUndo.DestinationReplaced => Reason.SourceChanged,
            _ => Reason.None,
        };
        var reverse = Operations.Undo(undo, default);
        var result = Result("undo", reverse, reason == Reason.None ? Outcome.Done : Outcome.Refused, reason);
        Assert.Null(result.Undo);
        Assert.Null(result.AlternateName);
        ItemStamp? restored = null;
        if (reason == Reason.None)
        {
            Assert.NotEqual(forward.Id, reverse.Id);
            restored = Verify(start, name, main, bud);
            Assert.Equal((original.Created, original.Modified), (restored.Created, restored.Modified));
            Assert.False(copied.Id.MayBeSameAs(restored.Id));
            Journal(before, reverse.Id, undo.TargetFolder, placed, copied, undo.SourceFolder, name, restored);
            Assert.NotEqual(_journal.Records[0].Attempt, _journal.Records[before].Attempt);
        }
        else Assert.Equal(before, _journal.Records.Count);
        CheckEnd(false);

        // Free the occupied name without deleting its owner. Even now a copy of the spent ticket must fail.
        if (when == AtUndo.OriginalNameTaken)
            aside = MoveAside(start, name, occupant!, old, otherBud);
        var count = _journal.Records.Count;
        var replay = Result("replay", Operations.Undo(undo with { }, default), Outcome.Refused, Reason.SourceChanged);
        Assert.Null(replay.Undo);
        Assert.Equal(count, _journal.Records.Count);
        CheckEnd(true);

        void CheckEnd(bool replayed)
        {
            CheckExisting();
            if (keepBoth) CheckStamp(unrelated, Verify(start, spare, other, otherBud));
            if (when == AtUndo.OriginalNameTaken)
            {
                ExpectNames("occupied source", from, spare, replayed ? parked : name);
                ExpectNames("both destination files", to, name, spare);
                CheckStamp(copied, Verify(target, placed, main, bud));
                if (replayed) Absent(start, name);
                CheckStamp(replayed ? aside : occupant, Verify(start, replayed ? parked : name, old, otherBud));
            }
            else if (when == AtUndo.DestinationReplaced)
            {
                ExpectNames("no restoration", from);
                Absent(start, name);
                ExpectNames("replacement and moved file", to, name, parked);
                CheckStamp(occupant, Verify(target, name, other, otherBud));
                CheckStamp(aside, Verify(target, parked, main, bud));
            }
            else
            {
                ExpectNames("restored names", from, keepBoth ? [name, spare] : [name]);
                ExpectNames("remaining destination names", to, keepBoth ? [name] : []);
                Absent(target, placed);
                CheckStamp(restored, Verify(start, name, main, bud));
            }
        }

        void CheckExisting()
        {
            if (keepBoth) CheckStamp(existing, Verify(target, name, old, oldBud));
        }

        // Do not include the actual volume serial number or file ID in a failure message.
        static void CheckStamp(ItemStamp? expected, ItemStamp? actual) =>
            Assert.True(expected is not null && actual is { Id.OnServer: false } && expected == actual);

        ItemResult Result(string phase, OperationResult operation, Outcome outcome, Reason why)
        {
            var item = Assert.Single(operation.Items);
            ExpectItem(phase, outcome, why, operation);
            Assert.Equal((outcome, why, false), (item.Outcome, item.Reason, item.NotRecorded));
            Assert.Null(item.TempLeft);
            return item;
        }

        void Journal(int offset, Guid operation, FolderRef sourceFolder, string sourceName, ItemStamp source,
            FolderRef targetFolder, string targetName, ItemStamp destination)
        {
            var records = _journal.Records.Skip(offset).ToArray();
            Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed,
                JournalStep.SourceRemoved, JournalStep.Finished], records.Select(r => r.Step).ToArray());
            Assert.NotEqual(Guid.Empty, records[0].Attempt);
            Assert.All(records, r =>
            {
                Assert.Equal((operation, records[0].Attempt), (r.Operation, r.Attempt));
                Assert.True(r.SourceFolder == sourceFolder && r.TargetFolder == targetFolder);
                Assert.Equal((sourceName, targetName), (r.SourceName, r.TargetName));
                CheckStamp(source, r.Source);
                Assert.False(r.SameVolume || r.DidReplace);
                Assert.Null(r.Replaced);
            });
            CheckStamp(destination, records[^1].Result);
        }

        void Absent(IHeld parent, string leaf)
        {
            var error = Files.Open(parent, leaf, Use.Look, out var unexpected);
            using (unexpected)
            {
                ExpectStatus("removed name", NtStatus.ObjectNameNotFound, unchecked((uint)error.Code));
                Assert.Equal(FsKind.NotFound, error.Kind);
                Assert.Null(unexpected);
            }
            ExpectError("removed name, Win32", 2, Other.TryOpen(LocalName(parent, leaf), Native.FileReadAttributes));
        }

        ItemStamp MoveAside(IHeld parent, string leaf, ItemStamp beforeMove, byte[] bytes, byte[] stream)
        {
            CheckStamp(beforeMove, Verify(parent, leaf, bytes, stream));
            var error = Other.Move(LocalName(parent, leaf), LocalName(parent, parked));
            ExpectError("move aside without replacement", 0, error);
            Assert.Equal(0, error);
            Absent(parent, leaf);
            var after = Verify(parent, parked, bytes, stream);
            Assert.True(beforeMove.Id.IsSameAs(after.Id));
            return after;
        }

        ItemStamp Create(IHeld parent, string leaf, byte[] bytes, byte[] stream)
        {
            var path = LocalName(parent, leaf);
            NewStream(path, bytes);
            NewStream(path + ":bud", stream);
            return Verify(parent, leaf, bytes, stream);
        }

        ItemStamp Verify(IHeld parent, string leaf, byte[] bytes, byte[] stream)
        {
            using var file = Item(parent, leaf, Use.Read);
            var stamp = Stamp(file, Files);
            Assert.True(stamp.Id.IsKnown && !stamp.Id.OnServer && stamp.Id.Volume == Stamp(parent, Files).Id.Volume);
            Assert.True(stamp is { IsFolder: false, ReparseTag: 0, Links: 1 });
            Assert.Equal(bytes.LongLength, stamp.Size);
            Assert.True(Files.Streams(file, out var streams).Ok);
            Assert.Equal(new NamedStream(":bud:$DATA", stream.LongLength), Assert.Single(streams));
            var (body, first) = PastCache(file);
            var (extra, second) = PastCache(file, ":bud:$DATA");
            Assert.Equal((0, 0), (first, second));
            Assert.Equal(bytes, body);
            Assert.Equal(stream, extra);
            return stamp;
        }
    }
}

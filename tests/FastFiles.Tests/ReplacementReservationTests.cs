using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;
using RemovalProof = FastFiles.Core.Operations.ReplaceProof.RemovalProof;

namespace FastFiles.Tests;

public sealed class ReplacementReservationTests : IDisposable
{
    private readonly List<Trio> _made = [];

    private Trio Made(bool across = true, bool streams = true)
    {
        var trio = new Trio(across, streams);
        _made.Add(trio);
        return trio;
    }

    // Checked here and not where a trio is disposed: an assertion there would hide why its test failed.
    public void Dispose() => Assert.All(_made, t =>
    {
        Assert.Equal(0, t.Disk.OpenHandles);
        Assert.Equal(0, t.Disk.ReservedFiles);
    });

    private const string Name = "oak.bin", Existing = "Oak.bin", Temp = "oak.tmp", Bud = ":bud:$DATA";

    private sealed class Trio : IDisposable
    {
        public readonly FakeFiles Disk = new();
        public readonly FakeFiles.Node Source, Copy, Old;
        public readonly IHeld From, To, First, Second;
        public readonly ITransferTransaction Transaction;
        public readonly string Target;
        public readonly ItemStamp Before;
        private readonly SortedDictionary<string, string> _snapshot;

        public Trio(bool across = true, bool streams = true)
        {
            Disk.AddFolder(@"C:\", "from");
            if (across) Disk.AddVolume(@"D:\", 2);
            Target = Disk.AddFolder(across ? @"D:\" : @"C:\", "to").Path;
            Source = Disk.AddFile(@"C:\from", Name, "new");
            Copy = Disk.AddFile(Target, Temp, "new");
            Old = Disk.AddFile(Target, Existing, "old");
            if (streams)
            {
                Source.Streams[Bud] = [1, 3];
                Copy.Streams[Bud] = [1, 3];
                Old.Streams[":leaf:$DATA"] = [5, 7, 11];
            }
            Old.Protected = Copy.Protected = true;
            Old.Access = FakeFiles.Everyone(0, 7);
            Copy.Access = Old.Access! with { Owner = "different owner" };
            _snapshot = Disk.Snapshot();
            Assert.True(Disk.HoldFolder(@"C:\from", out var from).Ok);
            From = from!;
            Assert.True(Disk.HoldFolder(Target, out var to).Ok);
            To = to!;
            Assert.True(Disk.BeginTransfer(out var transfer).Ok);
            Transaction = transfer!;
            Assert.True(Transaction.OpenSource(From, Name, out var first).Ok);
            First = first!;
            Assert.True(Transaction.OpenCopy(To, Temp, out var second).Ok);
            Second = second!;
            Assert.True(Disk.Stamp(First, out var before).Ok);
            Before = before!;
        }

        public IHeld OpenOld()
        {
            Assert.True(Transaction.OpenOriginal(To, Existing, out var item).Ok);
            return item!;
        }

        public RemovalProof Compare()
        {
            var (proof, why) = RemovalProof.Compare(Disk, First, Before, Second, true, default, null, default);
            Assert.Equal(Reason.None, why);
            Assert.NotNull(proof);
            return proof;
        }

        public ReplaceProof Check()
        {
            var proof = ReplaceProof.WithoutComparing(Disk, First, Before, Second, default);
            Assert.NotNull(proof);
            return proof;
        }

        public void Outside()
        {
            Assert.Equal(_snapshot, Disk.Snapshot());
            Assert.Same(Source, Disk.Find(@"C:\from\" + Name));
            Assert.Same(Old, Disk.Find(Target + @"\" + Existing));
            Assert.Same(Copy, Disk.Find(Target + @"\" + Temp));
        }

        public void Protected()
        {
            Outside();
            Assert.Equal(3, Disk.ReservedFiles);
            foreach (var node in new[] { Source, Copy, Old })
            {
                Assert.False(Disk.MayWrite(node.Path));
                Assert.False(Disk.MayWrite(node.Path, ":new:$DATA"));
                Assert.False(FakeFiles.Allows(node, FakeFiles.Right.Delete));
            }
        }

        public void Dispose()
        {
            Second.Dispose();
            First.Dispose();
            Transaction.Dispose();
            To.Dispose();
            From.Dispose();
        }
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("different id")]
    [InlineData("new link")]
    [InlineData("new permissions")]
    [InlineData("unprotected")]
    [InlineData("name")]
    [InlineData("not locked")]
    [InlineData("failed read")]
    [InlineData("different file")]
    public void RecheckTheActualPlacedFileAndPermissionsAfterCommit(string change)
    {
        using var t = Made();
        using var old = t.OpenOld();
        using var proof = t.Check();
        Assert.True(t.Transaction.Replace(t.First, t.Second, old, proof, moving: false).Ok);
        Assert.False(t.Transaction.VerifyReplacement(t.Second).Ok);
        proof.Dispose();
        t.First.Dispose();
        Assert.True(t.Transaction.Commit().Ok);
        var access = change == "not locked" ? Use.Look : Use.Read;
        var folder = change == "different file" ? t.From : t.To;
        Assert.True(t.Disk.Open(folder, Existing, access, out var placed).Ok);
        using (placed)
        {
            switch (change)
            {
                case "unchanged": break;
                case "different id": t.Copy.Id++; break;
                case "new link": t.Copy.Body.Links++; break;
                case "new permissions": t.Copy.Access = FakeFiles.Everyone(0, 3); break;
                case "unprotected": t.Copy.Protected = false; break;
                case "name": t.Copy.Name = "elm.bin"; break;
                case "failed read": t.Disk.AtTransfer = point =>
                    point == TransferPoint.VerifyReplacement ? new(FsKind.AccessDenied) : default; break;
            }
            Assert.Equal(change == "unchanged", t.Transaction.VerifyReplacement(placed!).Ok);
        }
        Assert.False(t.Transaction.Commit().Ok);
        Assert.False(t.Transaction.Rollback().Ok);
        Assert.Equal(0, t.Disk.ReservedFiles);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void AStagedRenameIsVisibleOnlyThroughTheCopyHandle(bool across, bool moving, bool commit)
    {
        using var t = Made(across);
        using var old = t.OpenOld();
        t.Protected();
        var rights = t.Old.Access;
        var copyRights = t.Copy.Access;
        var oldPath = t.Old.Path;
        var tempPath = t.Copy.Path;
        var version = t.Second.ComparisonVersion;
        Assert.True(t.Disk.Stamp(t.Second, out var before).Ok);
        using var initial = moving ? t.Compare() : t.Check();
        Assert.True(t.Transaction.Replace(t.First, t.Second, old, initial, moving).Ok);
        Assert.False(old.KeepsWritersOut);
        Assert.False(initial.IsFor(t.First, t.Second));
        Assert.Equal(version + 1, t.Second.ComparisonVersion);
        Assert.True(t.Disk.Stamp(t.Second, out var after).Ok);
        Assert.Equal(before, after); // A change time alone cannot distinguish the proofs.
        Assert.True(t.Disk.FinalPath(t.Second, out var staged).Ok);
        Assert.Equal(oldPath, staged);
        t.Protected();
        using (var fresh = t.Compare())
        {
            Assert.True(fresh.IsFor(t.First, t.Second));
            if (moving) Assert.False(t.Transaction.MarkRemoval(t.First, t.Second, (RemovalProof)initial).Ok);
            Assert.Equal(moving, t.Transaction.MarkRemoval(t.First, t.Second, fresh).Ok);
        }
        initial.Dispose();
        t.First.Dispose();
        t.Protected();
        if (commit)
        {
            Assert.True(t.Transaction.Commit().Ok);
            Assert.Same(t.Copy, t.Disk.Find(oldPath));
            Assert.Equal(Existing, t.Copy.Name);
            Assert.Null(t.Disk.Find(tempPath));
            Assert.Equal(0u, t.Old.Links);
            Assert.Equal(1u, t.Copy.Links);
            Assert.Equal("new", t.Disk.Text(t.Copy));
            Assert.Equal(Bud, Assert.Single(t.Copy.Streams).Key);
            Assert.Equal(t.Source.Streams[Bud], t.Copy.Streams[Bud]);
            if (moving) Assert.Null(t.Disk.Find(t.Source.Path));
            else Assert.Same(t.Source, t.Disk.Find(t.Source.Path));
            Assert.Equal(moving, t.Transaction.VerifyAbsent().Ok);
        }
        else
        {
            Assert.True(t.Transaction.Rollback().Ok);
            t.Outside();
            Assert.False(t.Transaction.VerifyAbsent().Ok);
        }
        Assert.Same(rights, t.Old.Access);
        Assert.Same(copyRights, t.Copy.Access);
        Assert.True(t.Old.Protected && t.Copy.Protected);
        Assert.False(t.Transaction.Commit().Ok);
        Assert.Equal(0, t.Disk.ReservedFiles);
    }

    [Theory]
    [InlineData("other folder")]
    [InlineData("second handle")]
    [InlineData("different spelling")]
    [InlineData("busy")]
    [InlineData("injected")]
    public void AFaultOpeningTheOriginalCannotBecomeAPlainMove(string fault)
    {
        using var t = Made();
        Assert.True(t.Disk.HoldFolder(t.Target, out var alternate).Ok);
        using var different = alternate!;
        var parent = fault switch { "other folder" => t.From, "second handle" => different, _ => t.To };
        if (fault == "busy") t.Disk.WritableViews.Add(t.Old.Body);
        if (fault == "injected")
            t.Disk.AtTransfer = point => point == TransferPoint.OpenOriginal ? new(FsKind.InUse, 6800) : default;
        Assert.False(t.Transaction.OpenOriginal(parent, fault == "different spelling" ? Name : Existing, out var item).Ok);
        Assert.Null(item);
        Assert.Equal(2, t.Disk.ReservedFiles);
        using var proof = t.Compare();
        Assert.False(t.Transaction.MarkRemoval(t.First, t.Second, proof).Ok);
        proof.Dispose();
        t.First.Dispose();
        Assert.False(t.Transaction.Commit().Ok);
        t.Outside();
    }

    [Theory]
    [InlineData("swapped pair")]
    [InlineData("other handle")]
    [InlineData("source link")]
    [InlineData("copy link")]
    [InlineData("old link")]
    [InlineData("entries")]
    [InlineData("protection")]
    [InlineData("unavailable")]
    [InlineData("closed")]
    [InlineData("no comparison")]
    public void NoSubstitutionsOrIncompletePermissions(string fault)
    {
        using var t = Made();
        using var old = t.OpenOld();
        using var proof = fault == "no comparison" ? t.Check() : t.Compare();
        switch (fault)
        {
            case "source link": t.Disk.HardLink(t.Source.Parent!.Path, "alias", t.Source); break;
            case "copy link": t.Disk.HardLink(t.Target, "alias", t.Copy); break;
            case "old link": t.Disk.HardLink(t.Target, "alias", t.Old); break;
            case "entries": t.Copy.Access = FakeFiles.Everyone(0, 1); break;
            case "protection": t.Copy.Protected = false; break;
            case "unavailable": t.Old.Access = null; break;
            case "closed": old.Dispose(); break;
        }
        var before = t.Disk.Snapshot();
        var swapped = fault == "swapped pair";
        Assert.False(t.Transaction.Replace(swapped ? t.Second : t.First, swapped ? t.First : t.Second,
            fault == "other handle" ? t.First : old, proof, true).Ok);
        Assert.Equal(0, t.Second.ComparisonVersion);
        Assert.DoesNotContain(TransferPoint.Replaced, t.Disk.TransferCalls);
        Assert.Equal(before, t.Disk.Snapshot());
    }

    [Fact]
    public void TwoProofsFromBeforeTheRenameStillDoNotAuthorizeRemoval()
    {
        using var t = Made();
        using var old = t.OpenOld();
        using var first = t.Compare();
        using var other = t.Compare();
        Assert.False(t.Transaction.MarkRemoval(t.First, t.Second, other).Ok);
        Assert.True(t.Transaction.Replace(t.First, t.Second, old, first, true).Ok);
        Assert.False(other.IsFor(t.First, t.Second));
        Assert.False(t.Transaction.MarkRemoval(t.First, t.Second, other).Ok);
        other.Dispose();
        first.Dispose();
        t.First.Dispose();
        Assert.False(t.Transaction.Commit().Ok);
        t.Outside();
    }

    [Theory]
    [InlineData("first")]
    [InlineData("second")]
    [InlineData("source")]
    [InlineData("stream")]
    public void ClosingTheFilesAloneCannotReleaseTheProofs(string open)
    {
        using var t = Made(streams: false);
        using var old = t.OpenOld();
        using var first = t.Compare();
        Assert.True(t.Transaction.Replace(t.First, t.Second, old, first, true).Ok);
        using var second = t.Compare();
        Assert.True(t.Transaction.MarkRemoval(t.First, t.Second, second).Ok);
        IContent? reader = null;
        if (open == "stream") Assert.True(t.Disk.OpenContent(t.Second, "", false, true, out reader).Ok);
        using (reader)
        {
            if (open != "first") first.Dispose();
            if (open != "second") second.Dispose();
            if (open != "source") t.First.Dispose();
            Assert.False(t.Transaction.Commit().Ok);
            t.Outside();
        }
    }

    [Theory]
    [InlineData(TransferPoint.Replace)]
    [InlineData(TransferPoint.Replaced)]
    public void EitherFailureOfTheRenameCanBeRolledBack(TransferPoint fail)
    {
        using var t = Made();
        using var old = t.OpenOld();
        using var proof = t.Check();
        t.Disk.AtTransfer = point => point == fail ? new(FsKind.ConnectionLost, 59) : default;
        Assert.Equal(59, t.Transaction.Replace(t.First, t.Second, old, proof, false).Code);
        Assert.Equal(fail == TransferPoint.Replaced ? 1 : 0, t.Second.ComparisonVersion);
        t.Protected();
        old.Dispose();
        proof.Dispose();
        t.First.Dispose();
        Assert.True(t.Transaction.Rollback().Ok);
        t.Outside();
        Assert.Equal(0, t.Disk.ReservedFiles);
    }

    [Fact]
    public void ACopyProofWithoutStreamHandlesMustStillBeReleased()
    {
        using var t = Made(streams: false);
        using var old = t.OpenOld();
        using var proof = t.Check();
        Assert.True(t.Transaction.Replace(t.First, t.Second, old, proof, false).Ok);
        t.First.Dispose();
        t.Second.Dispose();
        Assert.Empty(t.Source.Open);
        Assert.Empty(t.Copy.Open);
        Assert.False(proof.Released);
        Assert.False(t.Transaction.Commit().Ok);
        proof.Dispose();
        Assert.False(t.Transaction.Commit().Ok);
        t.Outside();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AChangeDuringCloseOrAfterTheRenameBlocksPublication(bool after)
    {
        using var t = Made();
        using var old = t.OpenOld();
        using var proof = t.Check();
        if (!after) ((FakeFiles.Handle)old).OnClose = () => t.Old.Protected = false;
        Assert.Equal(after, t.Transaction.Replace(t.First, t.Second, old, proof, false).Ok);
        proof.Dispose();
        t.First.Dispose();
        if (after) t.Old.Id++;
        Assert.False(t.Transaction.Commit().Ok);
        t.Outside();
    }

    [Fact]
    public void LosingTheCopyRenameReplyMustPreventCommitEvenWithAllTheHandlesClosed()
    {
        using var t = Made();
        using var old = t.OpenOld();
        using var initial = t.Check();
        t.Disk.AtTransfer = point => point == TransferPoint.Replaced ? new(FsKind.ConnectionLost, 59) : default;
        Assert.Equal(59, t.Transaction.Replace(t.First, t.Second, old, initial, moving: false).Code);
        initial.Dispose();
        t.First.Dispose();
        Assert.Empty(t.Source.Open);
        Assert.Empty(t.Copy.Open);
        Assert.Empty(t.Old.Open);
        Assert.True(initial.Released);
        Assert.False(t.Transaction.Commit().Ok);
        Assert.DoesNotContain(TransferPoint.Committed, t.Disk.TransferCalls);
        t.Outside();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void TheProofMustBelongToTheVersionSeenAtTheBeginning(bool checkingContents, bool source)
    {
        using var t = Made();
        var acted = false;
        var fault = new Faulty(t.Disk, new MemoryJournal());
        fault.Meanwhile = _ =>
        {
            if (acted || fault.Names[^1] != "CheckHandle") return;
            acted = true;
            ((FakeFiles.Handle)(source ? t.First : t.Second)).ComparisonVersion++;
        };
        if (checkingContents)
        {
            var (proof, why) = RemovalProof.Compare(fault, t.First, t.Before, t.Second, true, default, null, default);
            Assert.Null(proof);
            Assert.Equal(Reason.VerificationLost, why);
        }
        else Assert.Null(ReplaceProof.WithoutComparing(fault, t.First, t.Before, t.Second, default));
        Assert.True(acted);
        Assert.True(t.First.KeepsWritersOut && t.Second.KeepsWritersOut);
        t.Outside();
    }

    [Theory]
    [InlineData(TransferPoint.Replaced)]
    [InlineData(TransferPoint.Marked)]
    [InlineData(TransferPoint.Commit)]
    [InlineData(TransferPoint.Committed)]
    public void ALostAnswerNeverAllowsASecondAttempt(TransferPoint fail)
    {
        using var t = Made();
        using var old = t.OpenOld();
        using var initial = t.Compare();
        t.Disk.AtTransfer = point => point == fail ? new(FsKind.ConnectionLost, 59) : default;
        var rename = t.Transaction.Replace(t.First, t.Second, old, initial, true);
        Assert.Equal(fail != TransferPoint.Replaced, rename.Ok);
        if (rename.Ok)
        {
            using var fresh = t.Compare();
            Assert.Equal(fail != TransferPoint.Marked, t.Transaction.MarkRemoval(t.First, t.Second, fresh).Ok);
        }
        initial.Dispose();
        t.First.Dispose();
        Assert.False(t.Transaction.Commit().Ok);
        Assert.False(t.Transaction.Commit().Ok);
        Assert.Single(t.Disk.TransferCalls, p => p == TransferPoint.Commit);
        Assert.False(t.Transaction.VerifyAbsent().Ok);
        if (fail == TransferPoint.Committed)
        {
            Assert.Same(t.Copy, t.Disk.Find(t.Old.Path));
            Assert.Null(t.Disk.Find(t.Source.Path));
        }
        else t.Outside();
    }
}

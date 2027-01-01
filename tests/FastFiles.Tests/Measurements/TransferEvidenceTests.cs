using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Measurements;

public sealed class TransferEvidenceTests
{
    [Theory]
    [InlineData(11, "whole", "old", false)]
    [InlineData(12, "whole", "new", false)]
    [InlineData(13, "whole", "other", false)]
    [InlineData(0, "missing", "missing", true)]
    [InlineData(0, "PARTIAL", "PARTIAL", true)]
    [InlineData(0, "unreadable(0x01)", "unreadable(0x01)", true)]
    public void OnlyTheExpectedGenerationCanConfirmSuccess(int generation, string what, string expected, bool unsafeOnFailure)
    {
        var target = new Seen(generation, what).Target(wanted: 12, old: 11);
        Assert.Equal(expected, target);
        Assert.Equal(unsafeOnFailure, TransferEvidence.Unsafe(target, "-", true, false));
        Assert.Equal(expected != "new", TransferEvidence.Unsafe(target, "-", true, false, success: true));
    }

    [Fact]
    public void ANewNameCanBeMissingOnlyWhenTheCallFailedAndTheSourceRemains()
    {
        Assert.False(TransferEvidence.Unsafe("missing", "whole", false, true));
        Assert.True(TransferEvidence.Unsafe("missing", "none", false, true));
        Assert.True(TransferEvidence.Unsafe("missing", "whole", false, true, success: true));
        Assert.True(TransferEvidence.Unsafe("other", "none", false, true));
        Assert.False(TransferEvidence.Unsafe("new", "none", false, true, success: true));
    }

    [Theory]
    [InlineData(13, false, "; the edit is kept")]
    [InlineData(12, true, "; the edit is lost in the accepted gap")]
    [InlineData(12, false, "; the edit is lost")]
    [InlineData(11, true, "; edit outcome unknown")]
    public void AnEditInTheGapHasItsOwnOutcome(int generation, bool inGap, string expected)
    {
        Assert.Equal(expected, new Seen(generation, "whole").EditNote(13, 12, inGap));
    }

    [Theory]
    [InlineData("hold")]
    [InlineData("open guard")]
    [InlineData("open temp")]
    [InlineData("rename")]
    [InlineData("flush")]
    public void FailureTimingIsFixedBeforeCleanup(string stage)
    {
        var removing = false;
        var failure = new TransferFailure(stage, 5, removing);
        removing = true;
        Assert.False(failure.Interrupted);
        Assert.True(new TransferFailure(stage, 5, removing).Interrupted);
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(1, 0, true)]
    [InlineData(0, 1, true)]
    public void OtherVolumesStillNeedAnInterruption(int renames, int flushes, bool expected) =>
        Assert.Equal(expected, Count(false, renames, flushes).Enough);

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(1, 0, false)]
    [InlineData(41, 0, false)]
    [InlineData(58, 1, false)]
    [InlineData(60, 0, true)]
    [InlineData(59, 1, true)]
    [InlineData(0, 60, true)]
    public void EachNtfsVariantNeedsSixtyInterruptions(int renames, int flushes, bool expected)
    {
        var measured = Count(true, renames, flushes);
        Assert.Equal(renames, measured.Renames);
        Assert.Equal(flushes, measured.Flushes);
        Assert.Equal(expected, measured.Enough);
        Assert.False(new DenseInterruptions(true).Enough);
    }

    private static DenseInterruptions Count(bool ntfs, int renames, int flushes)
    {
        var measured = new DenseInterruptions(ntfs);
        for (var i = 0; i < renames; i++) Assert.True(measured.Record(new("rename", 0xC000026E, true), true));
        for (var i = 0; i < flushes; i++) Assert.True(measured.Record(new("flush", 21, true), true));
        return measured;
    }

    [Fact]
    public void EarlierOrUnrelatedFailuresCannotCompleteTheMeasurement()
    {
        var measured = Count(true, 59, 0);
        Assert.False(measured.Record(new("rename", 0xC000026E, false), true));
        Assert.False(measured.Record(new("flush", 21, false), true));
        Assert.False(measured.Record(new("open guard", 0xC000026E, true), true));
        Assert.False(measured.Record(new("rename", 0xC0000022, true), true));
        Assert.False(measured.Record(new("flush", 5, true), true));
        Assert.False(measured.Record(new("rename", 0xC000026E, true), false));
        Assert.False(measured.Record(new("flush", 21, true), false));
        Assert.False(measured.Enough);
        Assert.Equal(59, measured.Count);
    }

    [Fact]
    public void TheVirtualDiskTypeMustMatchTheTestImage()
    {
        Assert.Equal(2u, TransferEvidence.DeviceId("disk-1.vhd"));
        Assert.Equal(3u, TransferEvidence.DeviceId("disk-2.vhdx"));
        Assert.Equal(3u, TransferEvidence.DeviceId("disk-3.VHDX"));
        Assert.Throws<InvalidOperationException>(() => TransferEvidence.DeviceId("disk-4.vhdx.tmp"));
        Assert.Throws<InvalidOperationException>(() => TransferEvidence.DeviceId("disk-5"));
    }

    [Theory]
    [InlineData(39, 10, 1, false)]
    [InlineData(40, 0, 1, false)]
    [InlineData(40, 10, 0, false)]
    [InlineData(40, 10, 1, true)]
    public void ClosingsAloneCannotVerifyTheShare(int closings, int renamed, int affected, bool expected) =>
        Assert.Equal(expected, TransferEvidence.ShareMeasured(closings, renamed, affected));

    [Theory]
    [InlineData("open guard", 0, 1, false)]
    [InlineData("open temp", 0, 1, false)]
    [InlineData("rename", 0, 0, false)]
    [InlineData("rename", 20, 20, false)]
    [InlineData("rename", 0, 1, true)]
    [InlineData("flush", 3, 4, true)]
    public void AClosureMustAffectThisOpenFolder(string stage, int opened, int failed, bool expected) =>
        Assert.Equal(expected, new TransferFailure(stage, 5, false, failed).Affected(opened));

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void TheErrorMayArriveBeforeTheClosingThreadGetsItsReply(bool closed, int affected)
    {
        var events = new ShareClosures();
        var opened = events.Finished;
        events.Begin();
        var failure = new TransferFailure("rename", 5, false, events.Started);
        events.End(closed);
        // A later successful close cannot take credit for an earlier failure.
        events.Begin();
        events.End(true);
        events.Observe(failure, opened);
        Assert.Equal(affected, events.Affected);
    }

    [Theory]
    [InlineData(12, 0, "missing", true)]
    [InlineData(10, 12, "whole", false)]
    [InlineData(10, 0, "missing", null)]
    [InlineData(10, 13, "whole", null)]
    [InlineData(11, 12, "whole", null)]
    [InlineData(12, 12, "whole", null)]
    [InlineData(12, 0, "unreadable", null)]
    [InlineData(0, 12, "whole", null)]
    public void TheReplyNeedsBothNamesAndTheLastConfirmedGeneration(int found, int temp, string state, bool? renamed)
    {
        var result = new ReadBack(new(found, found == 0 ? "missing" : "whole"), new(temp, state));
        var reply = result.Resolve(12, 10);
        Assert.Equal(renamed, reply.Renamed);
        Assert.Equal(renamed.HasValue ? 13 : null, reply.Next);
    }

    [Fact]
    public void ASecondLookIsReadOnlyAndBounded()
    {
        var calls = 0;
        var unclear = new ReadBack(new(0, "unreadable"), new(0, "missing"));
        var certain = new ReadBack(new(12, "whole"), new(0, "missing"));
        Assert.Equal(certain, ReadBack.Check(() => ++calls == 1 ? unclear : certain, 12, 10));
        Assert.Equal(2, calls);
        calls = 0;
        Assert.Equal(unclear, ReadBack.Check(() => { calls++; return unclear; }, 12, 10));
        Assert.Equal(2, calls);
        calls = 0;
        var partial = new ReadBack(new(0, "PARTIAL"), new(0, "missing"));
        Assert.Equal(partial, ReadBack.Check(() => ++calls == 1 ? partial : certain, 12, 10));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(15, 0)]
    [InlineData(10, 15)]
    public void AnUnrelatedWholeFileIsNotErasedByASecondLook(int target, int temp)
    {
        var unexpected = new ReadBack(new(target, "whole"), new(temp, temp == 0 ? "missing" : "whole"));
        var calls = 0;
        var found = ReadBack.Check(() => ++calls == 1 ? unexpected : new(new(12, "whole"), new(0, "missing")), 12, 10);
        Assert.Equal(unexpected, found);
        Assert.Equal(1, calls);
        Assert.Null(found.Resolve(12, 10).Renamed);
    }

    [Fact]
    public void AFlushErrorCannotUndoAnAcknowledgedRename()
    {
        var old = new ReadBack(new(10, "whole"), new(12, "whole"));
        Assert.Null(old.Resolve(12, 10, "flush").Next);
        Assert.Null(old.Resolve(12, 10, "open temp").Next);
        var current = new ReadBack(new(12, "whole"), new(0, "missing"));
        Assert.True(current.Resolve(12, 10, "flush").Renamed);
    }

    [Fact]
    public void AWholeTempMustStillBeTheExpectedGeneration()
    {
        Assert.Equal("whole", new Seen(12, "whole").Temp(12));
        Assert.Equal("other", new Seen(11, "whole").Temp(12));
        Assert.Equal("none", new Seen(0, "missing").Temp(12));
    }

    [Theory]
    [InlineData(NtStatus.Success, true)]
    [InlineData(NtStatus.InvalidInfoClass, true)]
    [InlineData(NtStatus.InvalidParameter, true)]
    [InlineData(NtStatus.NotSupported, true)]
    [InlineData(NtStatus.AccessDenied, false)]
    [InlineData(NtStatus.SharingViolation, false)]
    [InlineData(0x103u, false)]
    public void OnlyDefiniteSupportAnswersCanBeCached(uint status, bool expected) =>
        Assert.Equal(expected, TransferEvidence.DefiniteSupport(status));

    [Fact]
    public void LaterCleanupRunsEvenIfAnEarlierStepFailed()
    {
        var first = new IOException();
        List<int> steps = [];
        var error = Assert.Throws<IOException>(() => TransferEvidence.Finish(
            () => { steps.Add(1); throw first; },
            () => steps.Add(2),
            () => { steps.Add(3); throw new InvalidOperationException(); },
            () => steps.Add(4)));
        Assert.Same(first, error);
        Assert.Equal([1, 2, 3, 4], steps);
    }

    [Theory]
    [InlineData(false, 0, false)]
    [InlineData(true, 0, true)]
    [InlineData(true, 4, true)]
    [InlineData(true, 5, false)]
    public void RecreationRequiresAnIsolatedDiskAndARemainingAttempt(bool isolated, int previous, bool expected) =>
        Assert.Equal(expected, TransferEvidence.CanRecreate(isolated, previous));

    [Theory]
    [InlineData("unverified", "-", "-", false)]
    [InlineData("unreadable(0x01)", "whole", "-", false)]
    [InlineData("old", "unreadable(0x02)", "-", false)]
    [InlineData("new", "none", "unreadable(0x03)", false)]
    [InlineData("old", "none", "-", true)]
    public void ARecoveredFixtureCannotVerifyAnEarlierRound(string target, string temp, string source, bool unknown)
    {
        var status = new Verification();
        Assert.False(status.Record(target, temp, source, unknown));
        Assert.True(status.Record("new", "none", "-", false));
        Assert.Equal(1, status.Unverified);
        Assert.Throws<InvalidOperationException>(status.RequireComplete);
    }

    [Fact]
    public void DamageIsAnObservedOutcomeEvenWhenItIsUnsafe()
    {
        var status = new Verification();
        Assert.True(status.Record("PARTIAL", "whole", "-", false));
        Assert.True(TransferEvidence.Unsafe("PARTIAL", "-", true, false));
        status.RequireComplete();
    }

    [Fact]
    public void AnObserverCannotFinishEarlyOrPassWithoutAWholeRead()
    {
        var window = new Observation(TimeSpan.FromTicks(2));
        Assert.True(window.Continue(false, TimeSpan.Zero));
        window.Read(15, 16, 1);
        window.Read(16, 16, 0);
        Assert.Equal(2, window.Partial);
        Assert.False(window.Continue(true, TimeSpan.FromTicks(1)));
        Assert.False(window.Complete);

        var timed = new Observation(TimeSpan.FromTicks(2));
        timed.Read(16, 16, 1);
        Assert.False(timed.Complete);
        Assert.False(timed.Continue(false, TimeSpan.FromTicks(2)));
        Assert.True(timed.TimedOut);
        Assert.False(timed.Complete);

        var finished = new Observation(TimeSpan.FromTicks(2));
        finished.Read(16, 16, 1);
        Assert.False(finished.Continue(true, TimeSpan.FromTicks(1)));
        Assert.True(finished.Complete);
    }
}

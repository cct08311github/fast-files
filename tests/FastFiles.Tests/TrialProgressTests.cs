using FastFiles.Core.Operations;
using FastFiles.Tests.Facts;
using Xunit;

namespace FastFiles.Tests;

public sealed class TrialProgressTests
{
    private const uint Recycle = 0x80;
    private const int Abort = unchecked((int)0x80004004);

    [Fact]
    public void OneCompletePairOfCallbacksIsUsableOnce()
    {
        var before = 0;
        var after = 0;
        var sink = new TrialProgress(item =>
        {
            before++;
            return item == 1 ? RecycleDecision.Allowed : RecycleDecision.Refused;
        }, (item, created) =>
        {
            after++;
            return item == 1 && created == 2;
        });
        Assert.Equal(0, sink.StartOperations());
        Assert.Equal(0, sink.PreDeleteItem(Recycle | 0x20, 1));
        Assert.Equal(0, sink.PostDeleteItem(Recycle, 1, 0, 2));
        Assert.Equal(0, sink.FinishOperations(0));
        var evidence = sink.Retire();
        Assert.True(evidence.CallbacksInOrder && evidence.Decision == RecycleDecision.Allowed
            && evidence.Item == 0 && evidence.Target == RecycleTarget.Verified && evidence.Finish == 0);
        Assert.Equal(RecycleOutcome.Unknown, evidence.Outcome);
        Assert.Equal(Abort, sink.PreDeleteItem(Recycle, 1));
        Assert.Equal(Abort, sink.PostDeleteItem(Recycle, 1, 0, 2));
        Assert.Equal(1, before);
        Assert.Equal(1, after);
    }

    [Fact]
    public void MissingFlagNeverCallsTheCodeThatReleasesTheFile()
    {
        var released = false;
        var sink = new TrialProgress(_ =>
        {
            released = true;
            return RecycleDecision.Allowed;
        }, (_, _) => false);
        Assert.Equal(0, sink.StartOperations());
        Assert.Equal(Abort, sink.PreDeleteItem(~Recycle, 1));
        Assert.Equal(0, sink.FinishOperations(Abort));
        Assert.False(released);
        Assert.Equal(RecycleDecision.Refused, sink.Retire().Decision);
    }

    [Fact]
    public void OutOfOrderOrUnexpectedOperationsInvalidateTheCheck()
    {
        static TrialProgress Make() => new(_ => RecycleDecision.Allowed, (_, _) => true);
        var early = Make();
        Assert.Equal(Abort, early.PreDeleteItem(Recycle, 1));
        Assert.Equal(Abort, early.StartOperations());
        foreach (var attempt in new Func<TrialProgress, int>[]
        {
            x => x.StartOperations(), x => x.PreDeleteItem(Recycle, 0),
            x => x.PostDeleteItem(Recycle, 1, 0, 2), x => x.PreMoveItem(0, 1, 2, 3),
            x => x.PreNewItem(0, 1, 2), x => x.PreCopyItem(0, 1, 2, 3), x => x.PreRenameItem(0, 1, 2),
        })
        {
            var sink = Make();
            Assert.Equal(0, sink.StartOperations());
            Assert.Equal(Abort, attempt(sink));
            Assert.Equal(Abort, sink.PreDeleteItem(Recycle, 1));
            Assert.False(sink.Retire().CallbacksInOrder);
        }
        var duplicate = Make();
        Assert.Equal(0, duplicate.StartOperations());
        Assert.Equal(0, duplicate.PreDeleteItem(Recycle, 1));
        Assert.Equal(Abort, duplicate.PreDeleteItem(Recycle, 1));
        Assert.False(duplicate.Retire().CallbacksInOrder);
    }

    [Fact]
    public void ReentryOrExceptionMustNotApproveTheOuterCall()
    {
        TrialProgress? nested = null;
        nested = new(_ =>
        {
            nested!.PreDeleteItem(Recycle, 1);
            return RecycleDecision.Allowed;
        }, (_, _) => false);
        var throws = new TrialProgress(_ => throw new InvalidOperationException(), (_, _) => true);
        foreach (var sink in new[] { nested, throws })
        {
            Assert.Equal(0, sink.StartOperations());
            Assert.Equal(Abort, sink.PreDeleteItem(Recycle, 1));
            Assert.False(sink.Retire().CallbacksInOrder);
        }
    }

    [Fact]
    public void AnItemErrorASkipOrANullTargetCannotVerifyARecycledItem()
    {
        foreach (var result in new[] { -1, 0, 1, 0x00270005 })
        {
            var sink = new TrialProgress(_ => RecycleDecision.Allowed, (_, _) => throw new InvalidOperationException());
            Assert.Equal(0, sink.StartOperations());
            Assert.Equal(0, sink.PreDeleteItem(Recycle, 1));
            Assert.Equal(0, sink.PostDeleteItem(Recycle, 1, result, result == 0 ? 0 : 2));
            Assert.Equal(0, sink.FinishOperations(0));
            var report = sink.Retire();
            Assert.True(report.CallbacksInOrder && report.Item == result);
            Assert.Equal(result == 0 ? RecycleTarget.None : RecycleTarget.Unverified, report.Target);
        }
    }
}

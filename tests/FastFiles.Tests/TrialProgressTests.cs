using FastFiles.Core.Operations;
using FastFiles.Tests.Facts;
using Xunit;

namespace FastFiles.Tests;

public sealed class TrialProgressTests
{
    private const uint Recycle = 0x80;
    private const int Abort = unchecked((int)0x80004004);

    private static void Start(TrialProgress sink)
    {
        sink.BeginPerform();
        var result = sink.StartOperations();
        Assert.Equal(0, result);
    }

    [Fact]
    public void AnEarlyCallbackOrASecondAttemptPreventsPerform()
    {
        foreach (var early in new[] { true, false })
        {
            var sink = new TrialProgress(_ => RecycleDecision.Allowed, (_, _) => false);
            if (early) Assert.Equal(Abort, sink.StartOperations());
            else sink.BeginPerform();
            Assert.Throws<InvalidOperationException>(sink.BeginPerform);
            Assert.Equal(Abort, sink.StartOperations());
            Assert.Equal(Abort, sink.PreDeleteItem(Recycle, 1));
            Assert.False(sink.Retire().CallbacksInOrder);
        }
    }

    [Fact]
    public void QueueingDoesNotAuthorizeReleasingTheFile()
    {
        var released = false;
        var sink = new TrialProgress(_ =>
        {
            released = true;
            return RecycleDecision.Allowed;
        }, (_, _) => true);
        var start = sink.StartOperations();
        var pre = sink.PreDeleteItem(Recycle, 1);
        Assert.False(released);
        Assert.Equal(Abort, start);
        Assert.Equal(Abort, pre);
        Assert.False(sink.Retire().CallbacksInOrder);
    }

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
        Start(sink);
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
        Assert.Equal(Recycle | 0x20, sink.PreFlags);
        Assert.Equal(Recycle, sink.PostFlags);
        Assert.Null(sink.CallbackFailure);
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
        Start(sink);
        Assert.Equal(Abort, sink.PreDeleteItem(~Recycle, 1));
        Assert.Equal(0, sink.FinishOperations(Abort));
        Assert.False(released);
        Assert.Equal(RecycleDecision.Refused, sink.Retire().Decision);
        Assert.Equal(~Recycle, sink.PreFlags);
        Assert.Null(sink.PostFlags);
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
            Start(sink);
            Assert.Equal(Abort, attempt(sink));
            Assert.Equal(Abort, sink.PreDeleteItem(Recycle, 1));
            Assert.False(sink.Retire().CallbacksInOrder);
        }
        var duplicate = Make();
        Start(duplicate);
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
        var error = new InvalidOperationException();
        var throws = new TrialProgress(_ => throw error, (_, _) => true);
        foreach (var sink in new[] { nested, throws })
        {
            Start(sink);
            Assert.Equal(Abort, sink.PreDeleteItem(Recycle, 1));
            Assert.False(sink.Retire().CallbacksInOrder);
        }
        Assert.Null(nested.CallbackFailure);
        Assert.Equal(error.HResult, throws.CallbackFailure);
    }

    [Fact]
    public void DeferredItemDoesNotGrantAnotherAttemptOrTakeAnotherResult()
    {
        const int pending = 0x0027000B;
        var approved = 0;
        foreach (var pre in new[] { true, false })
        {
            var sink = new TrialProgress(_ => { approved++; return RecycleDecision.Allowed; },
                (_, _) => throw new InvalidOperationException());
            Start(sink);
            Assert.Equal(0, sink.PreDeleteItem(Recycle, 1));
            Assert.Equal(0, sink.PostDeleteItem(Recycle, 1, pending, 0));
            Assert.Null(sink.FirstRejection);
            if (pre) Assert.Equal(Abort, sink.PreDeleteItem(Recycle, 1));
            else Assert.Equal(Abort, sink.PostDeleteItem(Recycle, 1, Abort, 0));
            Assert.Equal(Abort, sink.FinishOperations(0));
            Assert.Equal(Abort, sink.PostDeleteItem(Recycle, 1, 0, 0));
            Assert.Equal(pre ? TrialCallback.PreDelete : TrialCallback.PostDelete, sink.FirstRejection?.Kind);
            Assert.Equal(pre ? (int?)null : Abort, sink.FirstRejection?.Result);
            var observed = sink.Retire();
            Assert.Equal(pending, observed.Item);
            Assert.False(observed.CallbacksInOrder);
            Assert.True(observed.UnexpectedDeleteWithoutTarget);
            Assert.Equal(RecycleOutcome.Unknown, observed.Outcome);
            Assert.Equal(RecycleOutcome.PossiblePermanentDeletion,
                (observed with { Source = RecycleSource.Missing }).Outcome);
        }
        Assert.Equal(2, approved);
    }

    [Fact]
    public void ASecondSuccessWithoutAnObjectCannotHideBehindTheFirstReport()
    {
        var sink = new TrialProgress(_ => RecycleDecision.Allowed, (_, _) => true);
        Start(sink);
        Assert.Equal(0, sink.PreDeleteItem(Recycle, 1));
        Assert.Equal(0, sink.PostDeleteItem(Recycle, 1, 0, 2));
        Assert.Equal(0, sink.FinishOperations(0));
        Assert.Equal(Abort, sink.PostDeleteItem(Recycle, 1, 0, 0));
        var last = sink.Retire() with { Source = RecycleSource.Missing };
        Assert.False(last.CallbacksInOrder);
        Assert.Equal(RecycleTarget.Verified, last.Target);
        Assert.Equal(RecycleOutcome.PossiblePermanentDeletion, last.Outcome);
    }

    [Fact]
    public void ACallbackCannotFinishVerificationAfterTheCheckHasEnded()
    {
        TrialProgress? sink = null;
        sink = new(_ => RecycleDecision.Allowed, (_, _) =>
        {
            sink!.Retire();
            return true;
        });
        Start(sink);
        Assert.Equal(0, sink.PreDeleteItem(Recycle, 1));
        Assert.Equal(Abort, sink.PostDeleteItem(Recycle, 1, 0, 2));
        var last = sink.Retire();
        Assert.False(last.CallbacksInOrder);
        Assert.Equal(RecycleTarget.Unverified, last.Target);
    }

    [Fact]
    public void EvenAnExceptionAfterTheDeletePreservesTheWarningAndCannotSubmitTwice()
    {
        var notices = 0;
        var inspected = 0;
        var submitted = 0;
        var sink = new TrialProgress(_ => RecycleDecision.Allowed, (_, _) => false);
        var failure = new IOException();
        TrialCompletion Run()
        {
            submitted++;
            Start(sink);
            Assert.Equal(0, sink.PreDeleteItem(Recycle, 1));
            Assert.Equal(0, sink.PostDeleteItem(Recycle, 1, 0, 0));
            sink.Stop();
            throw failure;
        }
        RecycleReport Observe() => sink.Observe(Run, () =>
        {
            inspected++;
            return RecycleSource.Missing;
        }, () => notices++);
        Assert.Same(failure, Assert.Throws<IOException>(() => Observe()));
        Assert.Throws<InvalidOperationException>(() => Observe());
        Assert.Equal((1, 1, 1), (submitted, inspected, notices));
    }

    [Fact]
    public void OnlySuccessWithoutAnObjectAndAMissingSourceProducesTheWarning()
    {
        foreach (var source in Enum.GetValues<RecycleSource>())
        foreach (var result in new[] { 0, 1, -1, 0x00270005 })
        foreach (var target in new nint[] { 0, 2 })
        {
            var sink = new TrialProgress(_ => RecycleDecision.Allowed, (_, _) => true);
            var notices = 0;
            var report = sink.Observe(() =>
            {
                Start(sink);
                Assert.Equal(0, sink.PreDeleteItem(Recycle, 1));
                Assert.Equal(0, sink.PostDeleteItem(Recycle, 1, result, target));
                Assert.Equal(0, sink.FinishOperations(0));
                sink.Stop();
                return new(0, null);
            }, () => source, () => notices++);
            var warn = source == RecycleSource.Missing && result == 0 && target == 0;
            Assert.Equal(warn ? 1 : 0, notices);
            Assert.Equal(warn ? RecycleOutcome.PossiblePermanentDeletion : RecycleOutcome.Unknown, report.Outcome);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACallbackDuringCleanupCanStillInvalidateAnOtherwiseCompleteResult(bool late)
    {
        var sink = new TrialProgress(_ => RecycleDecision.Allowed, (_, _) => true);
        var report = sink.Observe(() =>
        {
            Start(sink);
            Assert.Equal(0, sink.PreDeleteItem(Recycle, 1));
            Assert.Equal(0, sink.PostDeleteItem(Recycle, 1, 0, 2));
            Assert.Equal(0, sink.FinishOperations(0));
            sink.Stop();
            if (late) Assert.Equal(Abort, sink.UpdateProgress(1, 1));
            return new(0, false);
        }, () => RecycleSource.Missing, () => Assert.Fail("Unexpected warning"));
        Assert.Equal(late ? RecycleOutcome.Unknown : RecycleOutcome.Recycled, report.Outcome);
    }

    [Theory]
    [InlineData("progress")]
    [InlineData("finish")]
    [InlineData("second target")]
    [InlineData("no target")]
    public void ACallbackDuringTheSourceCheckInvalidatesTheEarlierSuccess(string late)
    {
        var sink = new TrialProgress(_ => RecycleDecision.Allowed, (_, _) => true);
        var inspections = 0;
        var notices = 0;
        var report = sink.Observe(() =>
        {
            Start(sink);
            Assert.Equal(0, sink.PreDeleteItem(Recycle, 1));
            Assert.Equal(0, sink.PostDeleteItem(Recycle, 1, 0, 2));
            Assert.Equal(0, sink.FinishOperations(0));
            return new(0, false);
        }, () =>
        {
            inspections++;
            Assert.Equal(Abort, late switch
            {
                "progress" => sink.UpdateProgress(1, 1),
                "finish" => sink.FinishOperations(Abort),
                "second target" => sink.PostDeleteItem(Recycle, 1, 0, 3),
                "no target" => sink.PostDeleteItem(Recycle, 1, 0, 0),
                _ => throw new InvalidOperationException(),
            });
            return RecycleSource.Missing;
        }, () => notices++);
        Assert.Equal(1, inspections);
        Assert.Equal(RecycleTarget.Verified, report.Target);
        Assert.Equal(0, report.Finish);
        Assert.Equal(late == "no target" ? RecycleOutcome.PossiblePermanentDeletion : RecycleOutcome.Unknown, report.Outcome);
        Assert.Equal(late == "no target" ? 1 : 0, notices);
        Assert.False(report.CallbacksInOrder);
    }

    [Fact]
    public void LookingAtAnUnchangedSourceCannotHideALateCallbackAfterCancellation()
    {
        var sink = new TrialProgress(_ => RecycleDecision.Cancelled, (_, _) => false);
        var report = sink.Observe(() =>
        {
            Start(sink);
            Assert.Equal(Abort, sink.PreDeleteItem(Recycle, 1));
            Assert.Equal(0, sink.FinishOperations(Abort));
            return new(Abort, true);
        }, () =>
        {
            Assert.Equal(Abort, sink.PostDeleteItem(Recycle, 1, 0, 0));
            return RecycleSource.Unchanged;
        }, () => Assert.Fail("An unchanged source does not justify a warning."));
        Assert.Equal(RecycleOutcome.Unknown, report.Outcome);
        Assert.True(report.UnexpectedDeleteWithoutTarget);
        Assert.Null(report.Item);
    }

    [Fact]
    public void ARejectedItemWithNoObjectIsNotEvidenceOfDeletionUnlessItReportedSuccess()
    {
        foreach (var code in new[] { -1, 1, 0x00270005 })
        {
            var sink = new TrialProgress(_ => RecycleDecision.Allowed, (_, _) => false);
            Assert.Equal(Abort, sink.PostDeleteItem(Recycle, 1, code, 0));
            var report = sink.Retire() with { Source = RecycleSource.Missing };
            Assert.False(report.ReportedDeleteWithoutTarget);
            Assert.Equal(RecycleOutcome.Unknown, report.Outcome);
        }
    }

    [Fact]
    public void ACallbackAfterCancellationOrRefusalStillReportsAPossiblePermanentDeletion()
    {
        foreach (var decision in new[] { RecycleDecision.Cancelled, RecycleDecision.Refused })
        {
            var notices = 0;
            var sink = new TrialProgress(_ => decision, (_, _) => throw new InvalidOperationException());
            var report = sink.Observe(() =>
            {
                Start(sink);
                Assert.Equal(Abort, sink.PreDeleteItem(Recycle, 1));
                Assert.Equal(0, sink.PostDeleteItem(Recycle, 1, 0, 0));
                Assert.Equal(0, sink.FinishOperations(Abort));
                return new(Abort, true);
            }, () => RecycleSource.Missing, () => notices++);
            Assert.Equal(1, notices);
            Assert.Equal(RecycleOutcome.PossiblePermanentDeletion, report.Outcome);
        }
    }

    [Fact]
    public void AnItemErrorASkipOrANullTargetCannotVerifyARecycledItem()
    {
        foreach (var result in new[] { -1, 0, 1, 0x00270005 })
        {
            var sink = new TrialProgress(_ => RecycleDecision.Allowed, (_, _) => throw new InvalidOperationException());
            Start(sink);
            Assert.Equal(0, sink.PreDeleteItem(Recycle, 1));
            Assert.Equal(0, sink.PostDeleteItem(Recycle, 1, result, result == 0 ? 0 : 2));
            Assert.Equal(0, sink.FinishOperations(0));
            var report = sink.Retire();
            Assert.True(report.CallbacksInOrder && report.Item == result);
            Assert.Equal(result == 0 ? RecycleTarget.None : RecycleTarget.Unverified, report.Target);
        }
    }
}

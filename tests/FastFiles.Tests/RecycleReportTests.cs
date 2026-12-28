using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests;

public sealed class RecycleReportTests
{
    private static readonly RecycleReport Success = new()
    {
        Decision = RecycleDecision.Allowed, CallbacksInOrder = true, Item = 0, Finish = 0, Perform = 0,
        Aborted = false, Source = RecycleSource.Missing, Target = RecycleTarget.Verified,
    };
    private static readonly RecycleReport Stayed = Success with
    {
        Source = RecycleSource.Unchanged, Target = RecycleTarget.None, Item = null,
    };

    [Fact]
    public void EveryObservationIsRequiredForSuccess()
    {
        Assert.Equal(RecycleOutcome.Recycled, Success.Outcome);
        RecycleReport[] uncertain =
        [
            default, Success with { Decision = RecycleDecision.Unknown }, Success with { WarningDeclined = true },
            Success with { Decision = RecycleDecision.Cancelled }, Success with { Decision = RecycleDecision.Refused },
            Success with { CallbacksInOrder = false }, Success with { Aborted = null }, Success with { Aborted = true },
            Success with { Source = RecycleSource.Unknown }, Success with { Source = RecycleSource.Unchanged },
            Success with { Source = RecycleSource.Changed }, Success with { Target = RecycleTarget.Unknown },
            Success with { Target = RecycleTarget.Unverified }, Stayed, Stayed with { Item = 0 },
        ];
        Assert.All(uncertain, x => Assert.Equal(RecycleOutcome.Unknown, x.Outcome));
        foreach (var code in new int?[] { null, -1, 1, 0x00270005, 0x0027000A, unchecked((int)0x80270000) })
        {
            Assert.Equal(RecycleOutcome.Unknown, (Success with { Perform = code }).Outcome);
            Assert.Equal(RecycleOutcome.Unknown, (Success with { Item = code }).Outcome);
            Assert.Equal(RecycleOutcome.Unknown, (Success with { Finish = code }).Outcome);
        }
    }

    [Fact]
    public void AWarningDoesNotDependOnOverallSuccess()
    {
        var danger = Success with { Target = RecycleTarget.None };
        Assert.Equal(RecycleOutcome.PossiblePermanentDeletion, danger.Outcome);
        Assert.Equal(RecycleOutcome.PossiblePermanentDeletion, (danger with
        {
            Finish = -1, Perform = -1, Aborted = true, Decision = RecycleDecision.Cancelled,
        }).Outcome);
        Assert.Equal(RecycleOutcome.PossiblePermanentDeletion, (danger with { Aborted = null }).Outcome);
        Assert.Equal(RecycleOutcome.Unknown, (danger with { Item = null }).Outcome);
        Assert.Equal(RecycleOutcome.Unknown, (danger with { Item = -1 }).Outcome);
        Assert.Equal(RecycleOutcome.Unknown, (danger with { Source = RecycleSource.Unknown }).Outcome);
        Assert.Equal(RecycleOutcome.Unknown, (danger with { Source = RecycleSource.Changed }).Outcome);
    }

    [Fact]
    public void AContradictoryDeleteSignalNeverProvesSuccessSkipOrCancellation()
    {
        foreach (var first in new[] { Success, Stayed with { Item = 0x00270005 }, Stayed with { WarningDeclined = true, Aborted = true } })
        {
            var conflict = first with { UnexpectedDeleteWithoutTarget = true };
            Assert.Equal(RecycleOutcome.PossiblePermanentDeletion, (conflict with { Source = RecycleSource.Missing }).Outcome);
            foreach (var source in new[] { RecycleSource.Unchanged, RecycleSource.Changed, RecycleSource.Unknown })
                Assert.Equal(RecycleOutcome.Unknown, (conflict with { Source = source }).Outcome);
        }
    }

    [Fact]
    public void SkippedCancelledAndFailedAllRequireAnUnchangedSource()
    {
        const int ignored = 0x00270005;
        var skipped = Stayed with { Item = ignored };
        var cancelled = Stayed with { Decision = RecycleDecision.Cancelled, Aborted = true, Perform = -1 };
        var failed = Stayed with { Item = -1 };
        Assert.Equal(RecycleOutcome.Skipped, skipped.Outcome);
        Assert.Equal(RecycleOutcome.Cancelled, cancelled.Outcome);
        Assert.Equal(RecycleOutcome.Failed, failed.Outcome);
        Assert.Equal(RecycleOutcome.Unknown, (skipped with { Aborted = true }).Outcome);
        Assert.Equal(RecycleOutcome.Unknown, (Stayed with { Item = 1 }).Outcome);
        Assert.Equal(RecycleOutcome.Unknown, (Stayed with { Aborted = true }).Outcome);
        Assert.Equal(RecycleOutcome.Unknown, (Stayed with { WarningDeclined = true }).Outcome);
        Assert.Equal(RecycleOutcome.Cancelled, (Stayed with { WarningDeclined = true, Aborted = true }).Outcome);
        Assert.Equal(RecycleOutcome.Failed, (Stayed with { Decision = RecycleDecision.Refused }).Outcome);
        foreach (var code in new[] { unchecked((int)0x800704C7), unchecked((int)0x80270000), unchecked((int)0x80270001) })
        {
            Assert.Equal(RecycleOutcome.Cancelled, (Stayed with { Item = code }).Outcome);
            Assert.Equal(RecycleOutcome.Cancelled, (Stayed with { Finish = code }).Outcome);
            Assert.Equal(RecycleOutcome.Cancelled, (Stayed with { Perform = code }).Outcome);
        }
        foreach (var result in new[] { skipped, cancelled, failed })
        {
            Assert.Equal(RecycleOutcome.Unknown, (result with { Source = RecycleSource.Missing }).Outcome);
            Assert.Equal(RecycleOutcome.Unknown, (result with { Source = RecycleSource.Changed }).Outcome);
            Assert.Equal(RecycleOutcome.Unknown, (result with { Source = RecycleSource.Unknown }).Outcome);
            Assert.Equal(RecycleOutcome.Unknown, (result with { Target = RecycleTarget.Unverified }).Outcome);
            Assert.Equal(RecycleOutcome.Unknown, (result with { Target = RecycleTarget.Verified }).Outcome);
            Assert.Equal(RecycleOutcome.Unknown, (result with { Aborted = null }).Outcome);
        }
    }
}

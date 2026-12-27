using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    public enum StopTransfer { AbortBeforeMark, TimeoutAfterMark, ReadersStillOpen }

    [Theory]
    [InlineData(StopTransfer.AbortBeforeMark)]
    [InlineData(StopTransfer.TimeoutAfterMark)]
    [InlineData(StopTransfer.ReadersStillOpen)]
    public void F80_InterruptedTransfersCannotBeCommitted(StopTransfer when)
    {
        var pair = PreparePair();
        using var handle = LocalTransaction(when == StopTransfer.TimeoutAfterMark ? 20_000u : 60_000u);
        using var transfer = new WindowsFileSystem.Transfer(handle);
        Assert.True(transfer.OpenSource(pair.From, PairName, out var first).Ok);
        using (var source = first!)
        {
            Assert.True(transfer.OpenCopy(pair.To, PairName, out var second).Ok);
            using var copy = second!;
            using var proof = CheckPair(pair, source, copy, default);
            Assert.False(Files.Delete(source).Ok);
            Assert.False(Files.Rename(copy, null, "pear.bin").Ok);
            Assert.False(transfer.MarkRemoval(copy, source, proof).Ok);
            if (when != StopTransfer.AbortBeforeMark)
            {
                Assert.True(transfer.MarkRemoval(source, copy, proof).Ok);
                if (when == StopTransfer.ReadersStillOpen)
                {
                    source.Dispose();
                    copy.Dispose();
                    Assert.False(proof.Released);
                    Assert.False(transfer.Commit().Ok);
                    Assert.Equal(Pending, OutcomeOf(handle));
                }
            }
            else
            {
                Assert.True(RollbackTransaction(handle));
                Assert.Equal(FsKind.ProofLost, transfer.MarkRemoval(source, copy, proof).Kind);
            }
        }
        if (when == StopTransfer.TimeoutAfterMark)
        {
            Assert.True(SpinWait.SpinUntil(() => OutcomeOf(handle) == Aborted, TimeSpan.FromSeconds(60)));
            var commit = transfer.Commit();
            Expect("commit after timeout", "refused", $"error {commit.Code}", !commit.Ok);
            Assert.False(commit.Ok);
            Assert.False(transfer.Rollback().Ok); // Never issue a second request after a lost commit response.
        }
        else
        {
            var rollback = transfer.Rollback();
            Expect("explicit rollback", "confirmed", $"error {rollback.Code}", rollback.Ok);
            Assert.True(rollback.Ok);
        }
        Assert.False(transfer.Commit().Ok);
        Assert.False(transfer.VerifyAbsent().Ok);
        Assert.Equal(Aborted, OutcomeOf(handle));
        VerifyPairFile(pair.From, pair.Before);
        VerifyPairFile(pair.To, pair.Placed);
    }
}

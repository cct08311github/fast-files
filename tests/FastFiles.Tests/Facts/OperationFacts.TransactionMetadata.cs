using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    [Fact]
    public void F78_TheFileSystemConfirmsTheLockOwnerOnBothVolumes()
    {
        var pair = PreparePair();
        using (var transaction = LocalTransaction())
        {
            using var other = LocalTransaction();
            using (var ordinary = (WindowsFileSystem.Held)Item(pair.From, PairName, Use.Read))
            {
                var unlocked = TransactionLock.Check(transaction, ordinary.Handle);
                Expect("ordinary file", "not locked by this transaction", $"error {unlocked.Code}", !unlocked.Ok);
            }
            using var source = InTransaction(pair.Source, transaction);
            using var copy = InTransaction(pair.Copy, transaction);
            foreach (var (side, file) in new[] { ("source", source), ("copy", copy) })
            {
                var held = TransactionLock.Check(transaction, file.Handle);
                var unrelated = TransactionLock.Check(other, file.Handle);
                Expect(side + " belongs to the current transaction", "yes", $"error {held.Code}", held.Ok);
                Expect(side + " rejects another active transaction", "yes", $"accepted {unrelated.Ok}",
                    !unrelated.Ok && unrelated.Code == 0);
            }
            Assert.True(RollbackTransaction(other));
            Assert.False(TransactionLock.Check(other, source.Handle).Ok);
            other.Dispose();
            Assert.Equal(FsError.OfWin32(6), TransactionLock.Check(other, source.Handle));
            Assert.True(RollbackTransaction(transaction));
            Assert.False(TransactionLock.Check(transaction, source.Handle).Ok);
            Assert.False(TransactionLock.Check(transaction, copy.Handle).Ok);
            copy.Dispose();
            Assert.Equal(FsError.OfWin32(6), TransactionLock.Check(transaction, copy.Handle));
            using var invalid = new Microsoft.Win32.SafeHandles.SafeFileHandle(0, ownsHandle: false);
            Assert.Equal(FsError.OfWin32(6), TransactionLock.Check(transaction, invalid));
            Assert.Equal(FsError.OfWin32(6), TransactionLock.Check(invalid, source.Handle));
        }

        VerifyPairFile(pair.From, pair.Before);
        VerifyPairFile(pair.To, pair.Placed);
    }
}

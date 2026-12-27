using System.Runtime.InteropServices;
using FastFiles.Core.Operations;
using Microsoft.Win32.SafeHandles;
using Xunit;
using RemovalProof = FastFiles.Core.Operations.ReplaceProof.RemovalProof;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    public enum Interruption { CancelBeforeMark, CancelAfterMark, Expire, Close }

    // Interrupt real requests on disposable data after comparison. A stale request cannot be committed later.
    [Theory]
    [InlineData(Interruption.CancelBeforeMark)]
    [InlineData(Interruption.CancelAfterMark)]
    [InlineData(Interruption.Expire)]
    [InlineData(Interruption.Close)]
    public void F75_InterruptedRemovalLeavesBothFiles(Interruption interruption)
    {
        var pair = PreparePair();
        using var stop = new CancellationTokenSource();
        // Start the expiry interval after all setup, including mounting the other volume.
        using var transaction = LocalTransaction(interruption == Interruption.Expire ? 10_000u : 60_000u);
        using (var source = InTransaction(pair.Source, transaction))
        using (var copy = InTransaction(pair.Copy, transaction))
        using (var proof = CheckPair(pair, source, copy, stop.Token))
        {
            Assert.Equal(Pending, OutcomeOf(transaction));
            var writers = FileOperations.Writers.From(default);
            Assert.True(FileOperations.MayRemoveSourceAfterCopy(writers, proof, source, copy));
            if (interruption != Interruption.CancelBeforeMark)
                Assert.True(Files.Delete(source).Ok);
            if (interruption is Interruption.CancelBeforeMark or Interruption.CancelAfterMark)
            {
                stop.Cancel();
                // Cancellation invalidates the proof before any handle is queried again.
                Assert.False(proof.IsFor(source, copy));
                Assert.False(FileOperations.MayRemoveSourceAfterCopy(writers, proof, source, copy));
            }
        }
        Assert.Equal(Pending, OutcomeOf(transaction));
        if (interruption == Interruption.Close)
        {
            transaction.Dispose();
            // An implicit rollback need not be finished by the time CloseHandle returns.
            Assert.True(SpinWait.SpinUntil(() => Other.TryOpen(pair.Source, Native.FileWriteData) == 0
                && Other.TryOpen(pair.Copy, Native.FileWriteData) == 0, TimeSpan.FromSeconds(30)));
        }
        else
        {
            if (interruption == Interruption.Expire)
                Assert.True(SpinWait.SpinUntil(() => OutcomeOf(transaction) == Aborted, TimeSpan.FromSeconds(30)));
            else
            {
                Assert.True(stop.IsCancellationRequested);
                Assert.True(RollbackTransaction(transaction));
            }
            Assert.Equal(Aborted, OutcomeOf(transaction));
            var committed = CommitTransaction(transaction);
            var error = committed ? 0 : Marshal.GetLastPInvokeError();
            Expect("commit an aborted transaction", "refused", $"error {error}", !committed && error != 0);
            Assert.False(committed);
            Assert.Equal(Aborted, OutcomeOf(transaction));
        }

        VerifyPairFile(pair.From, pair.Before);
        VerifyPairFile(pair.To, pair.Placed);
        ExpectError("source writable again", 0, Other.TryOpen(pair.Source, Native.FileWriteData));
        ExpectError("copy writable again", 0, Other.TryOpen(pair.Copy, Native.FileWriteData));
    }

    // The reader shares deletion. Its handle is not proof that the name has disappeared.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F76_AnotherReaderKeepsTheOldObjectOpen(bool named)
    {
        var pair = PreparePair();
        var read = Other.Open(pair.Source + (named ? ":bud" : ""), Native.FileReadData, Other.All, out var reader);
        using (reader)
        {
            Assert.Equal(0, read);
            using var transaction = LocalTransaction();
            using (var source = InTransaction(pair.Source, transaction))
            using (var copy = InTransaction(pair.Copy, transaction))
            using (var proof = CheckPair(pair, source, copy, default))
            {
                Assert.True(FileOperations.MayRemoveSourceAfterCopy(FileOperations.Writers.From(default), proof, source, copy));
                Assert.True(Files.Delete(source).Ok);
            }
            Assert.True(CommitTransaction(transaction));
            Assert.Equal(Committed, OutcomeOf(transaction));
            var error = Files.Open(pair.From, PairName, Use.Look, out var reopened);
            using (reopened)
            {
                var code = unchecked((uint)error.Code);
                Expect("source lookup while reader remains", "absent or pending deletion", Status(code),
                    (code is NtStatus.ObjectNameNotFound or NtStatus.DeletePending) && reopened is null);
            }
            var contents = new byte[16];
            var count = RandomAccess.Read(reader, contents, 0);
            Assert.Equal(PairBytes(named), contents[..count]);
            VerifyPairFile(pair.To, pair.Placed);
        }

        var missing = Files.Open(pair.From, PairName, Use.Look, out var unexpected);
        using (unexpected)
        {
            ExpectStatus("original after last reader", NtStatus.ObjectNameNotFound, unchecked((uint)missing.Code));
            Assert.Null(unexpected);
        }
        ExpectError("original after last reader, Win32", 2, Other.TryOpen(pair.Source, Native.FileReadAttributes));
        VerifyPairFile(pair.To, pair.Placed);
    }

    private const string PairName = "linden.bin";
    private static byte[] PairBytes(bool named) => named ? [31, 37, 41] : [2, 3, 5, 7, 11];

    private sealed record PairFiles(IHeld From, IHeld To, string Source, string Copy, ItemStamp Before, ItemStamp Placed);

    private PairFiles PreparePair()
    {
        var disk = Keep(new TestDisk(Box, "ntfs", 512));
        var from = HeldFolder(Box.Folder("source"));
        var to = HeldFolder(Directory.CreateDirectory(Path.Combine(disk.Root, "target")).FullName);
        var source = LocalName(from, PairName);
        var copy = LocalName(to, PairName);
        foreach (var path in new[] { source, copy })
        {
            NewStream(path, PairBytes(false));
            NewStream(path + ":bud", PairBytes(true));
        }
        ItemStamp Before(IHeld folder)
        {
            using var item = Item(folder, PairName, Use.Read);
            var stamp = Stamp(item, Files);
            Assert.True(stamp.Id.IsKnown && !stamp.Id.OnServer && stamp.Links == 1 && stamp.ReparseTag == 0);
            Assert.Equal(Stamp(folder, Files).Id.Volume, stamp.Id.Volume);
            return stamp;
        }
        var pair = new PairFiles(from, to, source, copy, Before(from), Before(to));
        Assert.NotEqual(pair.Before.Id.Volume, pair.Placed.Id.Volume);
        return pair;
    }

    private static RemovalProof CheckPair(PairFiles pair, IHeld source, IHeld copy, CancellationToken stop)
    {
        Assert.Equal(pair.Before, Stamp(source, Files));
        Assert.Equal(pair.Placed, Stamp(copy, Files));
        var (proof, why) = RemovalProof.Compare(Files, source, pair.Before, copy, true, default, null, stop);
        Assert.Equal(Reason.None, why);
        Assert.NotNull(proof);
        return proof;
    }

    private void VerifyPairFile(IHeld parent, ItemStamp expected)
    {
        using var item = Item(parent, PairName, Use.Read);
        Assert.Equal(expected, Stamp(item, Files));
        Assert.True(Files.Streams(item, out var streams).Ok);
        Assert.Equal(new NamedStream(":bud:$DATA", PairBytes(true).Length), Assert.Single(streams));
        foreach (var named in new[] { false, true })
        {
            var (data, error) = PastCache(item, named ? ":bud:$DATA" : "");
            Assert.Equal(0, error);
            Assert.Equal(PairBytes(named), data);
        }
    }

    // TRANSACTION_OUTCOME in winnt.h.
    private const uint Pending = 1, Committed = 2, Aborted = 3;

    private static uint OutcomeOf(SafeFileHandle transaction)
    {
        if (GetTransactionInformation(transaction, out var outcome, 0, 0, 0, 0, 0)) return outcome;
        throw new InvalidOperationException($"Cannot query the transaction, error {Marshal.GetLastPInvokeError()}");
    }

    [LibraryImport("KtmW32", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTransactionInformation(SafeFileHandle transaction, out uint outcome,
        nint isolation, nint flags, nint timeout, uint length, nint description);
}

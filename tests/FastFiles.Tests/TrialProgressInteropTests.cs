using System.Runtime.InteropServices.Marshalling;
using FastFiles.Core.Operations;
using FastFiles.Tests.Facts;
using Xunit;

namespace FastFiles.Tests;

// Exercise our generated wrapper as a native caller would. Slot numbers follow
// IFileOperationProgressSinkVtbl in ShObjIdl_core.h, including the three IUnknown slots.
public sealed unsafe class TrialProgressInteropTests
{
    private const int Abort = unchecked((int)0x80004004);
    private const uint Recycle = 0x80;

    private static void Invoke(TrialProgress sink, Action<nint> call)
    {
        var original = ComInterfaceMarshaller<ITrialProgress>.ConvertToUnmanaged(sink);
        Assert.True(original != null);
        nint ptr = 0;
        try
        {
            var iid = new Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2");
            var query = (delegate* unmanaged[Stdcall]<void*, Guid*, nint*, int>)(*(nint**)original)[0];
            Assert.Equal(0, query(original, &iid, &ptr));
            Assert.NotEqual(0, ptr);
            call(ptr);
        }
        finally
        {
            if (ptr != 0)
            {
                var release = (delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)ptr)[2];
                release(ptr);
            }
            ComInterfaceMarshaller<ITrialProgress>.Free(original);
        }
    }

    private static int Start(nint ptr) => ((delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)ptr)[3])(ptr);
    private static int Finish(nint ptr, int hr) =>
        ((delegate* unmanaged[Stdcall]<nint, int, int>)(*(nint**)ptr)[4])(ptr, hr);
    private static int Before(nint ptr, uint flags, nint item) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, nint, int>)(*(nint**)ptr)[11])(ptr, flags, item);
    private static int After(nint ptr, nint item, int result, nint target) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, nint, int, nint, int>)(*(nint**)ptr)[12])(
            ptr, Recycle, item, result, target);

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0x00270005, 0)]
    [InlineData(unchecked((int)0x80070005), unchecked((int)0x80004005))]
    public void ItemAndOverallResultsKeepTheirSignAndPosition(int result, int finish)
    {
        // Opaque tokens only. Keep high bits set to detect truncation on 64-bit targets.
        var source = nint.MaxValue - 37;
        var target = result == 0 ? nint.MaxValue - 79 : 0;
        var sink = new TrialProgress(item => item == source ? RecycleDecision.Allowed : RecycleDecision.Refused,
            (item, created) => item == source && created == target);
        var report = sink.Observe(() =>
        {
            Invoke(sink, ptr =>
            {
                sink.BeginPerform();
                Assert.Equal(0, Start(ptr));
                var update = (delegate* unmanaged[Stdcall]<nint, uint, uint, int>)(*(nint**)ptr)[15];
                Assert.Equal(0, update(ptr, 2, 1));
                Assert.Equal(0, Before(ptr, 0x80000000 | Recycle, source));
                Assert.Equal(0, After(ptr, source, result, target));
                Assert.Equal(0, Finish(ptr, finish));
                sink.Stop();
            });
            return new TrialCompletion(0, false);
        }, () => result == 0 ? RecycleSource.Missing : RecycleSource.Unchanged, () => Assert.Fail());

        Assert.Equal(result, report.Item);
        Assert.Equal(finish, report.Finish);
        Assert.Equal(result switch
        {
            0 => RecycleOutcome.Recycled,
            > 0 => RecycleOutcome.Skipped,
            _ => RecycleOutcome.Failed,
        }, report.Outcome);
    }

    [Theory]
    [InlineData(0u, false)]
    [InlineData(Recycle, false)]
    [InlineData(Recycle, true)]
    public void MissingFlagCancellationOrExceptionReturnsAbort(uint flags, bool throws)
    {
        var calls = 0;
        var sink = new TrialProgress(_ =>
        {
            ++calls;
            return throws ? throw new InvalidOperationException() : RecycleDecision.Cancelled;
        }, (_, _) => false);
        Invoke(sink, ptr =>
        {
            sink.BeginPerform();
            Assert.Equal(0, Start(ptr));
            Assert.Equal(Abort, Before(ptr, flags, 7));
        });
        Assert.Equal(flags == 0 ? 0 : 1, calls);
        Assert.NotEqual(RecycleDecision.Allowed, sink.Retire().Decision);
    }

    [Fact]
    public void AnUnexpectedMovePreventsTheDelete()
    {
        var released = false;
        var sink = new TrialProgress(_ => { released = true; return RecycleDecision.Allowed; }, (_, _) => false);
        Invoke(sink, ptr =>
        {
            sink.BeginPerform();
            Assert.Equal(0, Start(ptr));
            var move = (delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint, int>)(*(nint**)ptr)[7];
            Assert.Equal(Abort, move(ptr, Recycle, 7, 8, 0));
            Assert.Equal(Abort, Before(ptr, Recycle, 7));
        });
        Assert.False(released);
        Assert.False(sink.Retire().CallbacksInOrder);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-1)]
    public void TheLastSourceCheckIncludesRejectedNativeNotifications(int code)
    {
        var sink = new TrialProgress(_ => RecycleDecision.Allowed, (_, _) => true);
        var notices = 0;
        Invoke(sink, ptr =>
        {
            var report = sink.Observe(() =>
            {
                sink.BeginPerform();
                Assert.Equal(0, Start(ptr));
                Assert.Equal(0, Before(ptr, Recycle, 7));
                Assert.Equal(0, After(ptr, 7, 0, 8));
                Assert.Equal(0, Finish(ptr, 0));
                sink.Stop();
                return new(0, false);
            }, () =>
            {
                Assert.Equal(Abort, After(ptr, 7, code, 0));
                return RecycleSource.Missing;
            }, () => notices++);
            Assert.Equal(code == 0 ? RecycleOutcome.PossiblePermanentDeletion : RecycleOutcome.Unknown, report.Outcome);
            Assert.Equal(0, report.Item);
            Assert.Equal(RecycleTarget.Verified, report.Target);
            Assert.False(report.CallbacksInOrder);
        });
        Assert.Equal(code == 0 ? 1 : 0, notices);
    }

    [Fact]
    public void ACallbackAfterStopStillReportsPossibleLoss()
    {
        var sink = new TrialProgress(_ => RecycleDecision.Allowed, (_, _) => true);
        var warned = false;
        var report = sink.Observe(() =>
        {
            Invoke(sink, ptr =>
            {
                sink.BeginPerform();
                Assert.Equal(0, Start(ptr));
                Assert.Equal(0, Before(ptr, Recycle, 7));
                Assert.Equal(0, After(ptr, 7, 0, 8));
                Assert.Equal(0, Finish(ptr, 0));
                sink.Stop();
                Assert.Equal(Abort, After(ptr, 7, 0, 0));
            });
            return new TrialCompletion(0, false);
        }, () => RecycleSource.Missing, () => warned = true);
        Assert.True(warned);
        Assert.Equal(RecycleOutcome.PossiblePermanentDeletion, report.Outcome);
    }
}

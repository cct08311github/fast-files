using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed partial class ReplacementTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void OldContentChangedWhileAwaitingConfirmation(bool moving, bool named)
    {
        _disk.AddFile(_to, "another.bin", "untouched");
        var plan = Plan(moving);
        Assert.Equal(0, _disk.OpenHandles);
        var bytes = named ? _old.Streams[Previous] : _old.Data;
        bytes[^1] ^= 1;
        Assert.True(_disk.LookAt(_final, out var now).Ok);
        Assert.Equal(plan.Items[0].Conflict!.Target, now);
        var before = _disk.Snapshot();
        var rights = _old.Access;
        var files = new Faulty(_disk, _journal);

        var result = Run(plan, engine: new(files, files));

        Assert.Equal((Outcome.Refused, Reason.TargetChanged, 0), (result.Outcome, result.Reason, result.WindowsError));
        Assert.Same(rights, _old.Access);
        Assert.True(_old.Protected);
        CheckUnchanged(before, files, result);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("cancelled read")]
    [InlineData("busy")]
    [InlineData("short")]
    [InlineData("length")]
    public void AnIncompleteOldStreamStopsBeforeTheFirstWrite(string fault)
    {
        var before = _disk.Snapshot();
        var why = fault switch
        {
            "cancel" or "cancelled read" => Reason.Cancelled,
            "busy" => Reason.InUse,
            _ => Reason.TargetChanged,
        };
        foreach (var preparing in new[] { true, false })
        {
            var plan = preparing ? null : Plan();
            using var stop = new CancellationTokenSource();
            var files = new Faulty(_disk, _journal);
            var engine = new FileOperations(files, files);
            var hit = false;
            files.Meanwhile = _ =>
            {
                if (hit || files.Names[^1] != "Read" || !_old.Open.Any(h => h.Stream == Previous)) return;
                hit = true;
                switch (fault)
                {
                    case "cancel": stop.Cancel(); break;
                    case "cancelled read": files.CancelCall = call => call == "Read"; break;
                    case "busy": files.Busy = call => call == "Read"; break;
                    case "short": _disk.ReadsAtMost = 0; break;
                    case "length": files.HandleSizeDifference = 1; break;
                }
            };
            if (plan is null)
            {
                OperationPlan Prepare() => engine.PrepareInteractive(new(OperationKind.Move,
                    _disk.Choose(From, Name), _to, null), stop.Token);
                if (fault == "cancel") Assert.Throws<OperationCanceledException>(() => Prepare());
                else
                {
                    var item = Assert.Single(Prepare().Items);
                    Assert.Equal(Reason.None, item.Refused);
                    Assert.False(item.Conflict!.MayOverwrite);
                    Assert.Equal(why, item.Conflict.WhyNot);
                    Assert.True(item.ReplacedDigest.IsDefault);
                }
                CheckUnchanged(before, files);
            }
            else
            {
                var result = Run(plan, stop.Token, engine: engine);
                var outcome = why == Reason.Cancelled ? Outcome.Cancelled : Outcome.Refused;
                var code = fault switch { "busy" => 32, "cancelled read" => 1235, _ => 0 };
                Assert.Equal((outcome, why, code), (result.Outcome, result.Reason, result.WindowsError));
                CheckUnchanged(before, files, result);
            }
            Assert.True(hit);
            _disk.ReadsAtMost = int.MaxValue;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OldStreamsAreReadToTheEndAndStayHeldWhileTheNewCopyIsCompared(bool changed)
    {
        const string empty = ":blank:$DATA", large = ":large:$DATA";
        _old.Data = [];
        _old.Streams[empty] = [];
        _old.Streams[large] = new byte[1024 * 1024 + 17];
        var plan = Plan(moving: false);
        var otherOrder = _old.Streams.Reverse().ToArray();
        _old.Streams.Clear();
        foreach (var (key, bytes) in otherOrder) _old.Streams.Add(key, bytes);
        if (changed) _old.Streams[large][^1] ^= 1;
        var before = _disk.Snapshot();
        _disk.ReadsAtMost = 503;
        bool? protectedStreams = null;
        var files = new Faulty(_disk, _journal)
        {
            OpeningContent = (_, _) =>
            {
                if (_journal.Records.LastOrDefault()?.Step == JournalStep.TempComplete)
                    protectedStreams = !_disk.MayWrite(_final) && _old.Streams.Keys.All(key => !_disk.MayWrite(_final, key));
            },
        };
        var result = Run(plan, engine: new(files, files));
        if (changed)
        {
            Assert.Null(protectedStreams);
            Assert.Equal((Outcome.Refused, Reason.TargetChanged), (result.Outcome, result.Reason));
            CheckUnchanged(before, files, result);
        }
        else
        {
            Assert.True(protectedStreams);
            Assert.Equal(Outcome.Done, result.Outcome);
            Assert.Equal(_source.Data, _disk.Find(_final)!.Data);
            Assert.Equal(_source.Streams[Bud], _disk.Find(_final)!.Streams[Bud]);
        }
    }

    [Fact]
    public void TheOldServerFileIsReadPastTheCacheWhilePlanningAndAgainAfterConfirmation()
    {
        _disk.MakeServer(_to);
        _old.Data = new byte[4096 + 17];
        _disk.ReadsAtMost = 4096;
        var files = new Faulty(_disk, _journal);
        var engine = new FileOperations(files, files);
        var plan = engine.PrepareInteractive(new(OperationKind.Copy, _disk.Choose(From, Name), _to, null), default);
        Assert.Contains("OpenContent past cache", files.Names);
        _disk.Cached[_old] = [.. _old.Data];
        _old.Data[^1] ^= 1;
        var before = _disk.Snapshot();
        files = new Faulty(_disk, _journal);
        var result = Run(plan, engine: new(files, files));
        Assert.Contains("OpenContent past cache", files.Names);
        Assert.Equal((Outcome.Refused, Reason.TargetChanged), (result.Outcome, result.Reason));
        CheckUnchanged(before, files, result);
    }

    private void CheckUnchanged(SortedDictionary<string, string> before, Faulty files, ItemResult? result = null)
    {
        Assert.Equal(before, _disk.Snapshot());
        Assert.Same(_old, _disk.Find(_final));
        Assert.Same(_source, _disk.Find(Start));
        Assert.Empty(_disk.Changes);
        Assert.Empty(_journal.Records);
        Assert.DoesNotContain(files.Names, call => call is "CreateAnchor" or "Copy" or "Replace" or "Delete");
        Assert.Equal(0, _disk.OpenHandles);
        if (result is null) return;
        Assert.Null(result.TempLeft);
        Assert.False(result.NotRecorded);
    }
}

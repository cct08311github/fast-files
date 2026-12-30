using System.Diagnostics;
using Xunit;

namespace FastFiles.Tests.Measurements;

public sealed partial class PlainTransferMeasurement
{
    /// <summary>The disk under a share is removed while files are renamed through the share.</summary>
    [Fact]
    public void ServerDiskRemoved()
    {
        if (!Place.IsSmb || Place.Disk is null)
        {
            Line("-", "I4 server disk removed", "not run: needs a share on a virtual disk", "-", "-", "-", "");
            Assert.Skip("Needs a share on a virtual disk.");
        }
        const int wanted = 40;
        const string scenario = "I4 server disk removed";
        var random = new Random(19);
        foreach (var mode in Modes())
        {
            var (rounds, interrupted, early, behind, missing, withTemp, partial, recreated, reshared) = (0, 0, 0, 0, 0, 0, 0, 0, 0);
            for (var watch = Stopwatch.StartNew(); interrupted < wanted && watch.Elapsed < TimeSpan.FromMinutes(5);)
            {
                rounds++;
                var (local, seen, storm) = PrepareRound(mode, scenario, $"i4-{mode}-{rounds}", ref recreated);
                using (var started = new ManualResetEventSlim())
                {
                    var worker = new Thread(() =>
                    {
                        RunStorm(storm, seen, mode, true, started);
                        storm.FailedBeforeRemoval = storm.Failed is not null && !storm.Removing;
                    }) { IsBackground = true };
                    var wait = TimeSpan.FromMilliseconds(random.NextDouble() * 100);
                    Place.Disk!.Detach(() =>
                    {
                        worker.Start();
                        Assert.True(started.Wait(30_000), "The renames did not start.");
                        for (var delay = Stopwatch.StartNew(); delay.Elapsed < wait;) Thread.SpinWait(100);
                        storm.Removing = true;
                    });
                    Assert.True(worker.Join(90_000), "The renames did not end.");
                }
                Place.Disk!.Attach();
                Assert.True(storm.Broken is null, $"The renames broke: {storm.Broken}");

                var left = Examine(local, storm);
                if (storm.FailedBeforeRemoval) early++;
                else if (storm.Failed is not null) interrupted++;
                if (left.Behind) behind++;
                if (left.Missing) missing++;
                else if (!left.Whole) partial++;
                if (left.Missing && left.Temp == "whole") withTemp++;
                Line(Name(mode), scenario, storm.Failed ?? "ran to the end, not interrupted", left.Target, left.Temp, "-",
                    $"round {rounds}, {left.Note}", Unsafe(left.Target, "-", true, false));
                RemoveRound(mode, scenario, local);
                try
                {
                    if (Place.Reshare()) reshared++;
                }
                catch (InvalidOperationException e)
                {
                    Line(Name(mode), scenario, "no share again, disk made anew", "-", "-", "-", $"round {rounds}: 0x{e.HResult:X8}");
                    Assert.True(++recreated <= 5, "The share is lost again and again.");
                    Place.Recreate();
                }
            }
            Line(Name(mode), scenario + " rounds", $"{rounds} rounds", "-", "-", "-",
                $"interrupted {interrupted}, failed before the removal {early}, behind the confirmed {behind}, missing {missing}, "
                + $"missing with a whole temp {withTemp}, partial {partial}, volumes made anew {recreated}, shares made anew {reshared}"
                + (interrupted < wanted ? $", NOT REACHED: {wanted} interrupted rounds" : ""));
            Assert.True(interrupted > 0, "No round was interrupted.");
        }
    }
}

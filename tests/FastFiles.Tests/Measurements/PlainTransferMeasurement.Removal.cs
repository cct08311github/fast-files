using System.Diagnostics;
using FastFiles.Core;
using FastFiles.Core.Operations;
using FastFiles.Tests.Facts;
using Xunit;

namespace FastFiles.Tests.Measurements;

public sealed partial class PlainTransferMeasurement
{
    private const int Temps = 150;

    private sealed class Storm
    {
        public int First, Confirmed, Attempted;
        public string? Failed;
        public Exception? Broken;
    }

    private static string StormName(int generation) => $"storm-{generation}.tmp";

    /// <summary>Makes the target and the whole, flushed temps of the generations after it.</summary>
    private Storm PrepareStorm(string folder)
    {
        var random = new Random(_generation);
        var storm = new Storm { First = NextGeneration() };
        storm.Confirmed = storm.Attempted = storm.First;
        Content.Write(Path.Combine(folder, "target.bin"), storm.First, 8192);
        for (var i = 0; i < Temps; i++)
        {
            var generation = NextGeneration();
            Content.Write(Path.Combine(folder, StormName(generation)), generation, random.Next(4096, 65_537));
        }
        return storm;
    }

    /// <summary>One rename of the storm: the guard as the mode has it, the rename, the flush. Null when all went well.</summary>
    private string? RenameOnce(IHeld folder, int generation, Mode mode, bool flush, out bool renamed)
    {
        renamed = false;
        var status = OpenGuard(Of(folder), "target.bin", mode, out var guard);
        using (guard)
        {
            if (!NtStatus.Ok(status)) return "open guard " + Hex(status);
            if (mode == Mode.Classic) guard.Dispose();
            var error = _files.Open(folder, StormName(generation), Use.Finish, out var temp);
            using (temp)
            {
                if (!error.Ok) return $"open temp 0x{error.Code:X8}";
                status = WindowsFiles.Rename(Of(temp!), null, "target.bin",
                    mode == Mode.Classic ? RenameMode.Replace : RenameMode.ReplaceOpen);
                if (!NtStatus.Ok(status)) return "rename " + Hex(status);
                renamed = true;
                if (!flush) return null;
                error = _files.Flush(temp!);
                return error.Ok ? null : $"flush error {error.Code}";
            }
        }
    }

    private void RunStorm(Storm storm, string folder, Mode mode, bool flush, ManualResetEventSlim started)
    {
        try
        {
            var error = _files.HoldFolder(folder, out var held);
            using (held)
            {
                started.Set();
                if (!error.Ok)
                {
                    storm.Failed = $"hold 0x{error.Code:X8}";
                    return;
                }
                for (var generation = storm.First + 1; generation <= storm.First + Temps; generation++)
                {
                    Volatile.Write(ref storm.Attempted, generation);
                    storm.Failed = RenameOnce(held!, generation, mode, flush, out _);
                    if (storm.Failed is not null) return;
                    Volatile.Write(ref storm.Confirmed, generation);
                }
            }
        }
        catch (Exception e) { storm.Broken = e; }
        finally { started.Set(); }
    }

    private void NeedsDisk(string scenario)
    {
        if (Place.IsVhd) return;
        Line("-", scenario, "not run: needs a virtual disk", "-", "-", "-", "");
        Assert.Skip("Needs a virtual disk.");
    }

    [Fact]
    public void SurpriseRemovalStorm()
    {
        NeedsDisk("I1 removal during renames");
        var random = new Random(7);
        foreach (var mode in Modes())
            foreach (var (variant, flush, rounds) in new[] { ("flush", true, 40), ("noflush", false, 20) })
            {
                var (interrupted, behind, missing, partial, recreated) = (0, 0, 0, 0, 0);
                for (var round = 1; round <= rounds; round++)
                {
                    var name = $"i1-{mode}-{variant}-{round}";
                    string folder;
                    Storm storm;
                    try
                    {
                        folder = Place.Folder(name).Local;
                        storm = PrepareStorm(folder);
                        Place.Disk!.Flush();
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        Line(Name(mode), $"I1 {variant}", "volume unusable, made anew", "-", "-", "-", $"round {round}: 0x{e.HResult:X8}");
                        Assert.True(++recreated <= 5, "The volume is unusable again and again.");
                        Place.Recreate();
                        folder = Place.Folder(name).Local;
                        storm = PrepareStorm(folder);
                        Place.Disk!.Flush();
                    }

                    using (var started = new ManualResetEventSlim())
                    {
                        var worker = new Thread(() => RunStorm(storm, folder, mode, flush, started)) { IsBackground = true };
                        var wait = TimeSpan.FromMilliseconds(random.NextDouble() * 40);
                        Place.Disk!.Detach(() =>
                        {
                            worker.Start();
                            Assert.True(started.Wait(30_000), "The renames did not start.");
                            // Sleep is far too coarse for this.
                            for (var watch = Stopwatch.StartNew(); watch.Elapsed < wait;) Thread.SpinWait(100);
                        });
                        Assert.True(worker.Join(30_000), "The renames did not end.");
                    }
                    Place.Disk!.Attach();
                    Assert.True(storm.Broken is null, $"The renames broke: {storm.Broken}");

                    var seen = Classify(Path.Combine(folder, "target.bin"));
                    var target = !seen.Whole ? seen.What : seen.Generation >= storm.Confirmed ? "new" : "old";
                    var temp = TempColumn(folder, StormName(storm.Attempted));
                    if (storm.Failed is not null) interrupted++;
                    if (seen.Whole && seen.Generation < storm.Confirmed) behind++;
                    if (seen.What == "missing") missing++;
                    else if (!seen.Whole) partial++;
                    Line(Name(mode), $"I1 {variant}", storm.Failed ?? "ran to the end, not interrupted", target, temp, "-",
                        $"round {round}, target generation {(seen.Whole ? seen.Generation - storm.First : -1)}, confirmed "
                        + $"{storm.Confirmed - storm.First}, attempted {storm.Attempted - storm.First}"
                        + (seen.Whole && seen.Generation < storm.Confirmed ? ", BEHIND" : ""), Unsafe(target, "-", true, false));
                    try { Directory.Delete(folder, true); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        Line(Name(mode), $"I1 {variant}", "folder not removed", "-", "-", "-", $"round {round}: 0x{e.HResult:X8}");
                    }
                }
                Line(Name(mode), $"I1 {variant} rounds", $"{rounds} rounds", "-", "-", "-",
                    $"interrupted {interrupted}, behind the confirmed {behind}, missing {missing}, partial {partial}, volumes made anew {recreated}");
                Assert.True(interrupted > 0, "No round was interrupted.");
            }
        CheckDisk();
    }

    private void CheckDisk()
    {
        string call, output;
        try
        {
            output = Run.Program("chkdsk.exe", [Place.Disk!.VolumeName.TrimEnd('\\')]);
            call = "exit 0";
        }
        catch (InvalidOperationException e)
        {
            output = e.Message;
            call = "failed";
        }
        var told = string.Join(" / ", output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(l => new[] { "error", "problem", "corrupt", "found", "failed" }.Any(w => l.Contains(w, StringComparison.OrdinalIgnoreCase))));
        // The volume name is of no use to a reader.
        told = told.Replace(Place.Disk!.VolumeName.TrimEnd('\\'), "<volume>", StringComparison.OrdinalIgnoreCase).Replace('|', '/');
        Line("-", "I1 chkdsk, read only", call, "-", "-", "-", told.Length > 800 ? told[..800] : told);
    }

    [Fact]
    public void SurpriseRemovalAfterMove()
    {
        NeedsDisk("I2 removal after a move");
        var mode = Working();
        foreach (var (scenario, ontoDisk, rounds) in new[]
        {
            ("I2 removed after a move onto the disk", true, 25), ("I2 removed after a move off the disk", false, 10),
        })
            for (var round = 1; round <= rounds; round++)
            {
                var pair = Move($"i2-{ontoDisk}-{round}", toEnv: ontoDisk, existing: true);
                Place.Disk!.Flush();
                var removed = false;
                var done = Attempt(pair, mode, new()
                {
                    Move = true,
                    AfterRemove = () =>
                    {
                        Place.Disk!.Detach();
                        removed = true;
                    },
                });
                Assert.True(removed, $"The disk was never removed: {done.Call}");
                Place.Disk!.Attach();
                var back = !ontoDisk && File.Exists(pair.From.Path);
                Report(pair, mode, scenario, done, $"round {round}" + (back ? ", the source came back" : ""), move: true);
            }
    }
}

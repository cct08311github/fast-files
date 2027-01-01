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
        public required int FileCount { get; init; }
        public int First, Confirmed, Attempted;
        public TransferFailure? Failed;
        public Exception? Broken;
        /// <summary>Set right before the disk is removed, so that an earlier failure is not taken for the removal.</summary>
        public volatile bool Removing;
        public string Result => Failed is { } error
            ? (error.Interrupted ? "" : "failed before removal: ") + error
            : "ran to the end, not interrupted";
        /// <summary>When the tight loop of the dense variants began, and how long it ran.</summary>
        public long Began;
        public TimeSpan Took;
    }

    /// <summary>A new folder with the files of a storm, all on the disk; a new disk when the old one is of no more use.</summary>
    private (string Local, string Seen, Storm Storm) PrepareRound(Mode mode, string scenario, string name, ref int recreated,
        int fileCount = Temps)
    {
        try { return Prepare(name); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Line(Name(mode), scenario, "volume unusable", "-", "-", "-", $"{name}: 0x{e.HResult:X8}");
            Recreate(ref recreated);
            return Prepare(name);
        }

        (string, string, Storm) Prepare(string folder)
        {
            var (local, seen) = Place.Folder(folder);
            var storm = PrepareStorm(local, fileCount);
            Place.Disk!.Flush();
            return (local, seen, storm);
        }
    }

    private void Recreate(ref int recreated)
    {
        Assert.True(TransferEvidence.CanRecreate(Place.OwnsDisk, recreated),
            "The volume cannot safely be recreated again.");
        recreated++;
        Place.Recreate();
    }

    /// <summary>Never examine or remove a folder after losing its mount. A replacement cannot verify this round.</summary>
    private bool Returned(Mode mode, string scenario, int round, ref int recreated)
    {
        try
        {
            Place.Disk!.Attach();
            return true;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or TimeoutException)
        {
            Line(Name(mode), scenario, "volume not verified", "unverified", "-", "-",
                $"round {round}, attach failed: {e.GetType().Name} 0x{e.HResult:X8}");
            Recreate(ref recreated);
            return false;
        }
    }

    private void RemoveRound(Mode mode, string scenario, string folder)
    {
        try { Directory.Delete(folder, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Line(Name(mode), scenario, "folder not removed", "-", "-", "-", $"0x{e.HResult:X8}");
        }
    }

    /// <summary>What the target holds after the disk is back.</summary>
    private sealed record Left(string Target, string Temp, string Note, bool Whole, bool Behind, bool Missing, bool Unsafe);

    private static Left Examine(string folder, Storm storm, bool verifyRename = false)
    {
        var path = Path.Combine(folder, "target.bin");
        var seen = Classify(path);
        var behind = seen.Whole && seen.Generation < storm.Confirmed;
        var staged = Classify(Path.Combine(folder, StormName(storm.Attempted)));
        var temp = staged.Temp(storm.Attempted);
        var target = seen.Target(storm.Attempted == storm.First ? 0 : storm.Attempted, storm.Confirmed);
        var note = $"target generation {(seen.Whole ? seen.Generation - storm.First : -1)}, confirmed "
            + $"{storm.Confirmed - storm.First}, attempted {storm.Attempted - storm.First}"
            + (behind ? ", BEHIND" : "")
            + (seen.Whole ? "" : $", temp of the attempted generation whole: {(temp == "whole" ? "yes" : "no")}")
            + Damage(path, target, storm.Attempted, storm.Confirmed);
        var unsafeResult = TransferEvidence.Unsafe(target, "-", true, false, storm.Failed is null)
            || target == "other" || temp == "other" || TransferEvidence.Unverified(temp);
        if (verifyRename && storm.Failed is { Stage: "rename" or "flush" } failure
            && new ReadBack(seen, staged).Resolve(storm.Attempted, storm.Confirmed, failure.Stage).Renamed is null)
        {
            unsafeResult = true;
            note += ", the target and temp do not establish the outcome";
        }
        return new(target, temp, note, seen.Whole, behind, seen.What == "missing", unsafeResult);
    }

    private static string StormName(int generation) => $"storm-{generation}.tmp";

    /// <summary>Makes the target and the whole, flushed temps of the generations after it.</summary>
    private Storm PrepareStorm(string folder, int fileCount = Temps)
    {
        var random = new Random(_generation);
        var storm = new Storm { First = NextGeneration(), FileCount = fileCount };
        storm.Confirmed = storm.Attempted = storm.First;
        Content.Write(Path.Combine(folder, "target.bin"), storm.First, 8192);
        for (var i = 0; i < storm.FileCount; i++)
        {
            var generation = NextGeneration();
            Content.Write(Path.Combine(folder, StormName(generation)), generation, random.Next(4096, 65_537));
        }
        return storm;
    }

    /// <summary>One rename of the storm: the guard as the mode has it, the rename, the flush. Null when all went well.</summary>
    private TransferFailure? RenameOnce(IHeld folder, int generation, Mode mode, bool flush, Storm storm,
        ShareClosures? closures = null)
    {
        var status = OpenGuard(Of(folder), "target.bin", mode, out var guard);
        using (guard)
        {
            if (!NtStatus.Ok(status)) return new("open guard", status, storm.Removing);
            if (mode == Mode.Classic) guard.Dispose();
            var error = _files.Open(folder, StormName(generation), Use.Finish, out var temp);
            using (temp)
            {
                if (!error.Ok) return new("open temp", (uint)error.Code, storm.Removing);
                status = WindowsFiles.Rename(Of(temp!), null, "target.bin",
                    mode == Mode.Classic ? RenameMode.Replace : RenameMode.ReplaceOpen);
                if (!NtStatus.Ok(status)) return new("rename", status, storm.Removing, closures?.Started ?? 0);
                if (!flush) return null;
                error = _files.Flush(temp!);
                return error.Ok ? null : new("flush", (uint)error.Code, storm.Removing, closures?.Started ?? 0);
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
                if (!error.Ok)
                {
                    storm.Failed = new("hold", (uint)error.Code, storm.Removing);
                    return;
                }
                started.Set();
                for (var generation = storm.First + 1; generation <= storm.First + storm.FileCount; generation++)
                {
                    Volatile.Write(ref storm.Attempted, generation);
                    storm.Failed = RenameOnce(held!, generation, mode, flush, storm);
                    if (storm.Failed is not null) return;
                    Volatile.Write(ref storm.Confirmed, generation);
                }
            }
        }
        catch (Exception e) { storm.Broken = e; }
        finally { started.Set(); }
    }

    private void InterruptRound(Storm storm, string folder, Mode mode, bool flush, TimeSpan wait, int timeout)
    {
        using var started = new ManualResetEventSlim();
        var worker = new Thread(() => RunStorm(storm, folder, mode, flush, started)) { IsBackground = true };
        var running = false;
        TransferEvidence.Finish(() => Place.Disk!.Detach(() =>
        {
            worker.Start();
            running = true;
            Assert.True(started.Wait(30_000), "The renames did not start.");
            for (var watch = Stopwatch.StartNew(); watch.Elapsed < wait;) Thread.SpinWait(100);
            storm.Removing = true;
        }), () => Assert.True(!running || worker.Join(timeout), "The renames did not end."));
        Assert.True(storm.Broken is null, $"The renames broke: {storm.Broken?.GetType().Name}");
    }

    private void NeedsDisk(string scenario)
    {
        if (Place.IsVhd)
        {
            Assert.True(Place.OwnsDisk, "Removal requires a disk owned by the test.");
            return;
        }
        Line("-", scenario, "not run: needs a virtual disk", "-", "-", "-", "");
        Assert.Skip("Needs a virtual disk.");
    }

    [Fact]
    public void SurpriseRemovalStorm()
    {
        NeedsDisk("I1 removal during renames");
        var random = new Random(7);
        var fileCount = _env == "ntfs" ? Temps * 4 : Temps;
        foreach (var mode in Modes())
            foreach (var (variant, flush, rounds) in new[] { ("flush", true, 40), ("noflush", false, 20) })
            {
                var (interrupted, early, behind, missing, partial, recreated) = (0, 0, 0, 0, 0, 0);
                for (var round = 1; round <= rounds; round++)
                {
                    var (folder, _, storm) = PrepareRound(mode, $"I1 {variant}", $"i1-{mode}-{variant}-{round}", ref recreated,
                        fileCount);

                    InterruptRound(storm, folder, mode, flush, TimeSpan.FromMilliseconds(random.NextDouble() * 40), 30_000);
                    if (!Returned(mode, $"I1 {variant}", round, ref recreated)) continue;

                    var left = Examine(folder, storm);
                    if (storm.Failed is { Interrupted: false }) early++;
                    else if (storm.Failed is not null) interrupted++;
                    if (left.Behind) behind++;
                    if (left.Missing) missing++;
                    else if (!left.Whole) partial++;
                    Line(Name(mode), $"I1 {variant}", storm.Result, left.Target, left.Temp, "-",
                        $"round {round}, {left.Note}", left.Unsafe);
                    RemoveRound(mode, $"I1 {variant}", folder);
                }
                Line(Name(mode), $"I1 {variant} rounds", $"{rounds} rounds", "-", "-", "-",
                    $"interrupted {interrupted}, failed before the removal {early}, behind the confirmed {behind}, "
                    + $"missing {missing}, partial {partial}, volumes made anew {recreated}");
                Assert.True(interrupted > 0, "No round was interrupted.");
            }
        var gaps = DenseStorms();
        CheckDisk();
        Assert.Empty(gaps);
        if (_env == "ntfs") Assert.Equal(0, _unsafe);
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
        var recreated = 0;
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
                if (!Returned(mode, scenario, round, ref recreated)) continue;
                var back = !ontoDisk && File.Exists(pair.From.Path);
                Report(pair, mode, scenario, done, $"round {round}" + (back ? ", the source came back" : ""), move: true);
            }
    }
}

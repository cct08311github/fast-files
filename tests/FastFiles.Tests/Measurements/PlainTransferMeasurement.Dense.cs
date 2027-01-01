using System.Diagnostics;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace FastFiles.Tests.Measurements;

public sealed partial class PlainTransferMeasurement
{
    /// <summary>
    /// Renames with as little between them as can be, so that a removal is likely to fall inside one: every temp is
    /// opened beforehand, with the rights of <see cref="Use.Finish"/>, and there is no guard. A classic replace refuses
    /// a target that is open, so there the handle of the file that now is the target is closed before the next rename.
    /// The posix replace shares delete and keeps every handle. All that is left is closed after <paramref name="release"/>.
    /// </summary>
    private void RunDense(Storm storm, string folder, Mode mode, bool flush, ManualResetEventSlim release)
    {
        var temps = new List<SafeFileHandle>(storm.FileCount);
        IHeld? held = null;
        try
        {
            var error = _files.HoldFolder(folder, out held);
            if (!error.Ok) throw new IOException($"Could not hold the folder: 0x{error.Code:X8}");
            const uint finish = Native.FileWriteData | Native.FileWriteAttributes | Native.FileReadAttributes | Native.Delete;
            var share = mode == Mode.Classic ? Native.ShareRead : Native.ShareRead | Native.ShareDelete;
            for (var i = 1; i <= storm.FileCount; i++)
            {
                var status = WindowsFiles.Open(Of(held!), StormName(storm.First + i), finish, share, out var temp,
                    options: Native.WriteThrough);
                temps.Add(temp);
                if (!NtStatus.Ok(status)) throw new IOException($"Could not open a temp: {Hex(status)}");
            }
            var rename = mode == Mode.Classic ? RenameMode.Replace : RenameMode.ReplaceOpen;
            var began = Stopwatch.GetTimestamp();
            Volatile.Write(ref storm.Began, began);
            for (var i = 0; i < storm.FileCount && storm.Failed is null; i++)
            {
                if (mode == Mode.Classic && i > 0) temps[i - 1].Dispose();
                var generation = storm.First + 1 + i;
                Volatile.Write(ref storm.Attempted, generation);
                var status = WindowsFiles.Rename(temps[i], null, "target.bin", rename);
                if (!NtStatus.Ok(status)) storm.Failed = new("rename", status, storm.Removing);
                else if (flush && WindowsFiles.Flush(temps[i]) is var no && no != 0)
                    storm.Failed = new("flush", (uint)no, storm.Removing);
                if (storm.Failed is null) Volatile.Write(ref storm.Confirmed, generation);
            }
            storm.Took = Stopwatch.GetElapsedTime(began);
            if (!release.Wait(60_000)) throw new TimeoutException("The handles were never released.");
        }
        catch (Exception e) { storm.Broken = e; }
        finally
        {
            temps.ForEach(t => t.Dispose());
            held?.Dispose();
        }
    }

    /// <summary>The I1 variants "dense-flush" and "dense".</summary>
    private List<string> DenseStorms()
    {
        const int wanted = DenseInterruptions.Wanted;
        var ntfs = _env == "ntfs";
        // On NTFS, removing a disk can take longer than 150 consecutive renames.
        // Keep a longer queue of flushed files and leave time for detach to reach the disk.
        var fileCount = ntfs ? Temps * 8 : Temps;
        var most = ntfs ? 400 : 200;
        var limit = TimeSpan.FromMinutes(ntfs ? 6 : 5);
        var gaps = new List<string>();
        var random = new Random(17);
        var modes = Modes();
        if (ntfs && !modes.Contains(Mode.Posix)) gaps.Add("NTFS POSIX measurements are missing.");
        foreach (var mode in modes)
            foreach (var (variant, flush) in new[] { ("dense-flush", true), ("dense", false) })
            {
                var scenario = "I1 " + variant;
                var recreated = 0;

                // How long a whole batch takes when nothing is removed.
                var (folder, _, storm) = PrepareRound(mode, scenario, $"i1-{mode}-{variant}-0", ref recreated, fileCount);
                using (var release = new ManualResetEventSlim(true)) RunDense(storm, folder, mode, flush, release);
                Assert.True(storm.Broken is null && storm.Failed is null,
                    $"The calibration failed: {storm.Failed} {storm.Broken?.GetType().Name}");
                var whole = storm.Took;
                RemoveRound(mode, scenario, folder);

                var hits = new DenseInterruptions(ntfs);
                var (rounds, early, excluded, behind, missing, withTemp, partial) = (0, 0, 0, 0, 0, 0, 0);
                for (var watch = Stopwatch.StartNew();
                    hits.Count < wanted && rounds < most && watch.Elapsed < limit;)
                {
                    rounds++;
                    (folder, _, storm) = PrepareRound(mode, scenario, $"i1-{mode}-{variant}-{rounds}", ref recreated, fileCount);
                    using (var release = new ManualResetEventSlim())
                    {
                        var (current, path) = (storm, folder);
                        var worker = new Thread(() => RunDense(current, path, mode, flush, release)) { IsBackground = true };
                        var wait = whole * (random.NextDouble() * (ntfs ? 0.25 : 1));
                        var running = false;
                        TransferEvidence.Finish(() => Place.Disk!.Detach(() =>
                        {
                            worker.Start();
                            running = true;
                            var opening = Stopwatch.StartNew();
                            while (Volatile.Read(ref current.Began) == 0 && worker.IsAlive && opening.Elapsed < TimeSpan.FromSeconds(30))
                                Thread.SpinWait(20);
                            var began = Volatile.Read(ref current.Began);
                            Assert.True(began != 0, $"The renames did not start: {current.Broken?.GetType().Name}");
                            while (Stopwatch.GetElapsedTime(began) < wait) Thread.SpinWait(20);
                            current.Removing = true;
                        }), release.Set, () => Assert.True(!running || worker.Join(30_000), "The renames did not end."));
                    }
                    Assert.True(storm.Broken is null, $"The renames broke: {storm.Broken?.GetType().Name}");
                    if (!Returned(mode, scenario, rounds, ref recreated)) continue;

                    var left = Examine(folder, storm, verifyRename: ntfs);
                    var rejected = storm.Failed is { } failure && !hits.Record(failure, !left.Unsafe);
                    if (storm.Failed is { Interrupted: false }) early++;
                    else if (rejected) excluded++;
                    if (left.Behind) behind++;
                    if (left.Missing) missing++;
                    else if (!left.Whole) partial++;
                    if (left.Missing && left.Temp == "whole") withTemp++;
                    if (left.Unsafe || rejected)
                        Line(Name(mode), scenario, storm.Result, left.Target, left.Temp, "-",
                            $"round {rounds}, {left.Note}" + (rejected ? ", interruption excluded" : ""), left.Unsafe);
                    RemoveRound(mode, scenario, folder);
                }
                Line(Name(mode), scenario + " rounds", $"{rounds} rounds", "-", "-", "-",
                    $"interrupted in rename {hits.Renames}, in flush {hits.Flushes}, failed before the removal {early}, behind the confirmed "
                    + $"{behind}, missing {missing}, missing with a whole temp {withTemp}, partial {partial}, volumes made anew "
                    + $"{recreated}, a whole batch took {whole.TotalMilliseconds:F1} ms"
                    + $", files {fileCount}, excluded after removal began {excluded}, effective {hits.Count}/{wanted}"
                    + (hits.Count < wanted ? $", NOT REACHED: {wanted} interrupted rounds" : ""));
                if (!hits.Enough) gaps.Add($"{Name(mode)} {variant}: {hits.Count} interrupted rounds, need {(ntfs ? wanted : 1)}.");
            }
        return gaps;
    }
}

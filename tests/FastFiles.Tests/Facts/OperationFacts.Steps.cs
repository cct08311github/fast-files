using System.Diagnostics;
using FastFiles.Core.Operations;
using Xunit;
using RemovalProof = FastFiles.Core.Operations.ReplaceProof.RemovalProof;

namespace FastFiles.Tests.Facts;

// How a copy and a comparison behave in time, and what the comparison does on real files.
public sealed partial class OperationFacts
{
    private static void WriteRandom(string path, long length, int seed)
    {
        var random = new Random(seed);
        var block = new byte[1 << 20];
        using var file = File.Create(path);
        for (long left = length; left > 0; left -= block.Length)
        {
            random.NextBytes(block);
            file.Write(block, 0, (int)Math.Min(left, block.Length));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void F53_StepsOfARunningCopyAndHowLongItTakesToStop(bool fromShare, bool toShare)
    {
        var local = Box.Folder("steps");
        var share = Share(Box.Root);
        var from = Directory.CreateDirectory(Path.Combine(local, "from")).FullName;
        var source = Path.Combine(from, "a.bin");
        var attempt = 0;
        foreach (var size in new[] { 64, 256 })
        {
            WriteRandom(source, (long)size << 20, size);
            // Never; after the first bytes are reported; shortly after the start, from a thread of its own.
            foreach (var when in new[] { "never", "after the first bytes", "from another thread", "from another thread at the first bytes" })
            {
                // An interrupted copy may stay on disk. Give each attempt its own empty destination.
                var to = Box.Folder("steps", $"to-{++attempt}");
                var plan = Plan(Copying(fromShare ? share.Of(from) : from, toShare ? share.Of(to) : to, "a.bin"));
                using var stop = new CancellationTokenSource();
                var time = Stopwatch.StartNew();
                var reports = new List<(long Bytes, TimeSpan At)>();
                var phases = new List<OperationPhase>();
                TimeSpan? asked = null;
                Thread? other = null;
                var heard = new Heard(p =>
                {
                    phases.Add(p.Phase);
                    if (p.Phase != OperationPhase.Copying) return;
                    reports.Add((p.Bytes, time.Elapsed));
                    if (when == "after the first bytes" && p.Bytes > 0 && asked is null)
                    {
                        asked = time.Elapsed;
                        stop.Cancel();
                    }
                    // The copy waits here until the other thread has asked, so that it cannot end before that.
                    if (when == "from another thread at the first bytes" && p.Bytes > 0 && asked is null)
                    {
                        asked = time.Elapsed;
                        var asking = new Thread(stop.Cancel);
                        asking.Start();
                        asking.Join();
                    }
                    if (when == "from another thread" && other is null)
                    {
                        other = new Thread(() =>
                        {
                            Thread.Sleep(20);
                            asked = time.Elapsed;
                            stop.Cancel();
                        });
                        other.Start();
                    }
                });
                ItemResult item;
                TimeSpan returned;
                // Also when the operation throws: the thread must not cancel a source that is already disposed.
                try
                {
                    item = Operations.Execute(plan, Nothing, heard, stop.Token).Items[0];
                    returned = time.Elapsed;
                }
                finally { other?.Join(); }

                var what = $"{size} MB, cancel {when}";
                var sizes = reports.Select(r => r.Bytes).Distinct().ToList();
                var steps = sizes.Zip(sizes.Skip(1), (a, b) => b - a).ToList();
                if (steps.Count == 1)
                    Note($"{what}: limit of this measurement", "One step alone cannot demonstrate stopping between steps.");
                var moments = reports.Select(r => r.At).Append(returned).ToList();
                var silence = moments.Zip(moments.Skip(1), (a, b) => b - a).DefaultIfEmpty().Max();
                Note($"{what}: steps",
                    $"{steps.Count} steps, {(steps.Count == 0 ? "none" : $"{steps.Min()} to {steps.Max()} bytes")}; "
                    + $"longest without a report {silence.TotalMilliseconds:F0} ms; {returned.TotalMilliseconds:F0} ms in all; {item.Outcome}");
                if (asked is { } at)
                    Note($"{what}: from cancelling to the return", at > returned ? "the copy had returned"
                        : $"{(returned - at).TotalMilliseconds:F0} ms, {reports.Count(r => r.Bytes > 0 && r.At <= at)} reports of bytes before it");
                var done = item is { Outcome: Outcome.Done, Reason: Reason.None };
                var cancelled = item is { Outcome: Outcome.Cancelled, Reason: Reason.Cancelled };
                var observed = $"{item.Outcome}, {item.Reason}";
                if (when == "never")
                    Expect($"{what}: outcome", "Done, None", observed, done);
                else if (when is "after the first bytes" or "from another thread at the first bytes")
                    Expect($"{what}: outcome", "Cancelled", observed, asked.HasValue && cancelled);
                else
                    Expect($"{what}: outcome", "Done or Cancelled", observed, asked.HasValue && (done || cancelled));
                var cancelling = phases.Count(p => p == OperationPhase.Cancelling);
                if (when == "never") Expect($"{what}: no cancellation", "0", $"{cancelling}", cancelling == 0);
                if (item.Outcome == Outcome.Cancelled || cancelling > 0)
                    Expect($"{what}: cancellation is terminal", "once and last", $"{cancelling}, last {phases.LastOrDefault()}",
                        cancelling == 1 && phases[^1] == OperationPhase.Cancelling);
                var length = new FileInfo(source).Length;
                Expect($"{what}: source length", $"{(long)size << 20}", $"{length}", length == (long)size << 20);
                // Only the finished copy may take the final name. A stopped copy can leave no file
                // or just the temporary name reported to the user and still pending in the journal.
                if (item.TempLeft is { } left)
                {
                    var last = _journal.Records.LastOrDefault(r => r.Operation == plan.Id && r.Number == item.Number);
                    Expect($"{what}: reported remainder", "cancelled, pending temporary name", $"{left}, {last?.Step}",
                        cancelled && last is { Step: JournalStep.Intended or JournalStep.TempComplete }
                        && last.TempName == left && left.StartsWith("~ff-", StringComparison.Ordinal)
                        && left.EndsWith(".tmp", StringComparison.Ordinal) && left.Length == 40
                        && Guid.TryParseExact(left.AsSpan(4, 32), "N", out _));
                    ExpectNames($"{what}: target afterwards", to, left);
                }
                else
                {
                    ExpectNames($"{what}: target afterwards", to, done ? ["a.bin"] : []);
                }
            }
            File.Delete(source);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F54_TheComparisonOnRealFilesAndWhatItsProofHolds(bool share)
    {
        var (local, seen) = Place(share);
        var from = Directory.CreateDirectory(Path.Combine(local, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Combine(local, "to")).FullName;
        var (there, target) = (HeldFolder(Path.Combine(seen, "from")), HeldFolder(Path.Combine(seen, "to")));
        var extra = new byte[5000];
        new Random(6).NextBytes(extra);
        foreach (var length in new[] { 0, 1, 4096, 4097, 1 << 20, (3 << 20) + 5 })
        {
            foreach (var changed in new[] { "nothing", "the content", "the stream" })
            {
                if (changed == "the content" && length == 0) continue;
                var name = $"{length}-{changed.Replace(' ', '-')}.bin";
                var (a, b) = (Path.Combine(from, name), Path.Combine(to, name));
                WriteRandom(a, length, length);
                File.WriteAllBytes(a + ":extra", extra);
                File.Copy(a, b);
                if (changed != "nothing")
                {
                    var path = changed == "the stream" ? b + ":extra" : b;
                    var bytes = File.ReadAllBytes(path);
                    bytes[^1] ^= 1;
                    using var writer = new FileStream(path, FileMode.Open, FileAccess.Write);
                    writer.Write(bytes);
                }
                // As the source of a move is held: read and delete, sharing only reading.
                const uint access = Native.FileReadData | Native.FileReadAttributes | Native.ReadControl | Native.Delete;
                var status = WindowsFiles.Open(((WindowsFileSystem.Held)there).Handle, name, access, Native.ShareRead, out var handle);
                ExpectStatus($"{name}: opening the source", 0, status);
                using var source = new WindowsFileSystem.Held(handle, access, Native.ShareRead);
                var opened = Files.Open(target, name, Use.Finish, out var copy);
                Assert.True(opened.Ok, $"Could not open the copy: error {opened.Code}");
                using (copy)
                {
                    var before = Stamp(source, Files);
                    var (proof, why) = RemovalProof.Compare(Files, source, before, copy!, true, default, null, default);
                    var expected = changed == "nothing" ? Reason.None : Reason.ContentsDiffer;
                    Expect($"{name}: comparison", $"{expected}", $"{why}", why == expected && proof is not null == (changed == "nothing"));
                    if (proof is null) continue;
                    using (proof)
                    {
                        Assert.Equal("nothing", changed);
                        Assert.Equal(Reason.None, why);
                        var matches = proof.IsFor(source, copy!);
                        Expect($"{name}: the original handles still match", "yes", matches ? "yes" : "no", matches);
                        Assert.True(matches);
                        ExpectError($"{name}: a writer of the source", 32, Other.TryOpen(Path.Combine(seen, "from", name), Native.FileWriteData));
                        ExpectError($"{name}: a writer of the copy", 32, Other.TryOpen(Path.Combine(seen, "to", name), Native.FileWriteData));
                        ExpectError($"{name}: a writer of the source's named stream", 32, Other.TryOpen(Path.Combine(seen, "from", name) + ":extra", Native.FileWriteData));
                        ExpectError($"{name}: a writer of the copy's named stream", 32, Other.TryOpen(Path.Combine(seen, "to", name) + ":extra", Native.FileWriteData));
                        // A rename may invalidate the proof even if the data did not change.
                        var made = Stamp(copy!, Files);
                        var renamed = Files.Rename(copy!, null, name + ".final");
                        Expect($"{name}: renaming the copy while the proof is held", "done", renamed.Ok ? "done" : $"error {renamed.Code}", renamed.Ok);
                        Assert.True(renamed.Ok);
                        var writers = FileOperations.Writers.From(default);
                        var valid = FileOperations.MayRemoveSourceAfterCopy(writers, proof, source, copy!);
                        Note($"{name}: check after rename", valid ? "still valid" : "another comparison needed");
                        if (valid) RemoveWhileHeld();
                        else
                        {
                            proof.Dispose();
                            using var final = Item(target, name + ".final", Use.Finish);
                            Assert.True(made.Id.IsSameAs(Stamp(final, Files).Id));
                            var (fresh, problem) = RemovalProof.Compare(Files, source, before, final, true, default, null, default);
                            using (fresh)
                            {
                                Assert.True(fresh is not null, $"No proof after rename: {problem}");
                                Assert.True(FileOperations.MayRemoveSourceAfterCopy(writers, fresh, source, final));
                                RemoveWhileHeld();
                            }
                        }

                        void RemoveWhileHeld()
                        {
                            var removed = Files.Delete(source);
                            Expect($"{name}: removing the source while the proof is held", "done", removed.Ok ? "done" : $"error {removed.Code}", removed.Ok);
                        }
                    }
                }
                source.Dispose();
                // A server may defer the last close. An access error is not evidence that the source is gone.
                bool Gone() => Other.TryOpen(a, Native.FileReadAttributes) == 2 && !File.Exists(a);
                var gone = share ? SpinWait.SpinUntil(Gone, TimeSpan.FromSeconds(20)) : Gone();
                Expect($"{name}: the source after all is closed", "gone", gone ? "gone" : "still present or inaccessible", gone);
            }
        }

        // Keep both names this time. The proof releases the copy and the streams. The source belongs to the caller.
        var original = Box.File(from, "release.bin", "original");
        File.WriteAllBytes(original + ":extra", extra);
        File.Copy(original, Path.Combine(to, "release.bin"));
        var heldSource = Item(there, "release.bin", Use.Read);
        var heldCopy = Item(target, "release.bin", Use.Finish);
        var (check, reason) = RemovalProof.Compare(Files, heldSource, Stamp(heldSource, Files), heldCopy, true, default, null, default);
        Assert.True(check is not null, $"No release test proof: {reason}");
        check.Dispose();
        Assert.False(check.IsFor(heldSource, heldCopy));
        var originalSeen = Path.Combine(seen, "from", "release.bin");
        var copySeen = Path.Combine(seen, "to", "release.bin");
        ExpectError("copy writer after releasing the proof", 0, Other.TryOpen(copySeen, Native.FileWriteData));
        ExpectError("copy stream writer after releasing the proof", 0, Other.TryOpen(copySeen + ":extra", Native.FileWriteData));
        ExpectError("source stream writer after releasing the proof", 0, Other.TryOpen(originalSeen + ":extra", Native.FileWriteData));
        ExpectError("source still held by its caller", 32, Other.TryOpen(originalSeen, Native.FileWriteData));
        heldSource.Dispose();
        ExpectError("source writer after releasing the source", 0, Other.TryOpen(originalSeen, Native.FileWriteData));
        foreach (var main in new[] { originalSeen, copySeen })
            foreach (var path in new[] { main, main + ":extra" })
            {
                using (var writer = new FileStream(path, FileMode.Open, FileAccess.Write))
                    writer.Write([10, 11, 12]);
                Assert.Equal(new byte[] { 10, 11, 12 }, File.ReadAllBytes(path)[..3]);
            }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F55_HowLongComparingTakesBesideCopying(bool toShare)
    {
        var local = Box.Folder("times");
        var share = Share(Box.Root);
        // 512 MB, not 1 GB: two copies of it have to fit the runner's disk and time.
        foreach (var (what, count, length) in new[] { ("one file of 512 MB", 1, 512L << 20), ("1000 files of 4 KB", 1000, 4096L) })
        {
            var from = Directory.CreateDirectory(Path.Combine(local, $"from{count}")).FullName;
            var to = Directory.CreateDirectory(Path.Combine(local, $"to{count}")).FullName;
            var seen = toShare ? share.Of(to) : to;
            var names = Enumerable.Range(0, count).Select(i => $"{i:D4}.bin").ToArray();
            for (var i = 0; i < count; i++) WriteRandom(Path.Combine(from, names[i]), length, i);
            var plan = Plan(Copying(from, seen, names));
            var time = Stopwatch.StartNew();
            var result = Operations.Execute(plan, Nothing, null, default);
            var copying = time.Elapsed.TotalMilliseconds;
            var done = result.Items.Count(i => i.Outcome == Outcome.Done);
            Expect($"{what}: every copy finished", $"{count}", $"{done}", done == count);

            var (there, target) = (HeldFolder(from), HeldFolder(seen));
            var proven = 0;
            time.Restart();
            foreach (var name in names)
            {
                Assert.True(Files.Open(there, name, Use.Read, out var source).Ok);
                using (source)
                {
                    Assert.True(Files.Open(target, name, Use.Finish, out var copy).Ok);
                    using (copy)
                    {
                        var (proof, _) = RemovalProof.Compare(Files, source!, Stamp(source!, Files), copy!, true, default, null, default);
                        if (proof is not null) proven++;
                        proof?.Dispose();
                    }
                }
            }
            var comparing = time.Elapsed.TotalMilliseconds;
            Expect($"{what}: every copy was proven", $"{count}", $"{proven}", proven == count);
            // The source was just read by the copy, as it will have been in a move.
            Note(what, $"copy with its flush {copying:F0} ms ({done} done); comparing {comparing:F0} ms ({proven} equal); "
                + $"comparing takes {comparing / Math.Max(1, copying):F2} times as long");
            foreach (var name in names)
            {
                File.Delete(Path.Combine(from, name));
                File.Delete(Path.Combine(to, name));
            }
        }
    }
}

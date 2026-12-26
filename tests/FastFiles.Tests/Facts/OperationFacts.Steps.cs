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
        var to = Directory.CreateDirectory(Path.Combine(local, "to")).FullName;
        var request = () => Copying(fromShare ? share.Of(from) : from, toShare ? share.Of(to) : to, "a.bin");
        var (source, copy) = (Path.Combine(from, "a.bin"), Path.Combine(to, "a.bin"));
        foreach (var size in new[] { 64, 256 })
        {
            WriteRandom(source, (long)size << 20, size);
            // Never; after the first bytes are reported; shortly after the start, from a thread of its own.
            foreach (var when in new[] { "never", "after the first bytes", "from another thread" })
            {
                var plan = Plan(request());
                using var stop = new CancellationTokenSource();
                var time = Stopwatch.StartNew();
                var reports = new List<(long Bytes, TimeSpan At)>();
                TimeSpan? asked = null;
                Thread? other = null;
                var heard = new Heard(p =>
                {
                    if (p.Phase != OperationPhase.Copying) return;
                    reports.Add((p.Bytes, time.Elapsed));
                    if (when == "after the first bytes" && p.Bytes > 0 && asked is null)
                    {
                        asked = time.Elapsed;
                        stop.Cancel();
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
                var item = Operations.Execute(plan, Nothing, heard, stop.Token).Items[0];
                var returned = time.Elapsed;
                other?.Join();

                var what = $"{size} MB, cancel {when}";
                var sizes = reports.Select(r => r.Bytes).Distinct().ToList();
                var steps = sizes.Zip(sizes.Skip(1), (a, b) => b - a).ToList();
                var moments = reports.Select(r => r.At).Append(returned).ToList();
                var silence = moments.Zip(moments.Skip(1), (a, b) => b - a).DefaultIfEmpty().Max();
                Note($"{what}: steps",
                    $"{steps.Count} steps, {(steps.Count == 0 ? "none" : $"{steps.Min()} to {steps.Max()} bytes")}; "
                    + $"longest without a report {silence.TotalMilliseconds:F0} ms; {returned.TotalMilliseconds:F0} ms in all; {item.Outcome}");
                if (asked is { } at)
                    Note($"{what}: from cancelling to the return", at > returned ? "the copy had returned"
                        : $"{(returned - at).TotalMilliseconds:F0} ms, {reports.Count(r => r.Bytes > 0 && r.At <= at)} reports of bytes before it");
                if (when == "after the first bytes")
                    Expect($"{what}: outcome", "Cancelled", $"{item.Outcome}", item.Outcome == Outcome.Cancelled);
                // No temporary file and no anchor stay, and the final name is there only for a copy that is done.
                ExpectNames($"{what}: target afterwards", to, item.Outcome == Outcome.Done ? ["a.bin"] : []);
                File.Delete(copy);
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
        foreach (var length in new[] { 0, 1, 4097, (3 << 20) + 5 })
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
                        var matches = proof.IsFor(source, copy!);
                        Expect($"{name}: the original handles still match", "yes", matches ? "yes" : "no", matches);
                        ExpectError($"{name}: a writer of the source's named stream", 32, Other.TryOpen(Path.Combine(seen, "from", name) + ":extra", Native.FileWriteData));
                        ExpectError($"{name}: a writer of the copy's named stream", 32, Other.TryOpen(Path.Combine(seen, "to", name) + ":extra", Native.FileWriteData));
                        // What a move that replaces does next: rename the copy, and then remove the source, all held.
                        var renamed = Files.Rename(copy!, null, name + ".final");
                        Expect($"{name}: renaming the copy while the proof is held", "done", renamed.Ok ? "done" : $"error {renamed.Code}", renamed.Ok);
                        var removed = Files.Delete(source);
                        Expect($"{name}: removing the source while the proof is held", "done", removed.Ok ? "done" : $"error {removed.Code}", removed.Ok);
                    }
                }
                source.Dispose();
                Expect($"{name}: the source after all is closed", "gone", File.Exists(a) ? "there" : "gone", !File.Exists(a));
            }
        }

        // Without comparing: only for a source that is surely on local NTFS.
        Box.File(from, "plain.txt", "content");
        var plain = Item(there, "plain.txt", Use.Read);
        Box.File(to, "plain.txt", "content");
        var other = Item(target, "plain.txt", Use.Finish);
        using var without = ReplaceProof.WithoutComparing(Files, plain, Stamp(plain, Files), other, default);
        Expect("a proof without comparing", share ? "none" : "given", without is null ? "none" : "given", without is null == share);
        if (!share)
        {
            var reopened = Item(there, "plain.txt", Use.Read);
            Expect("only the held pair", "original only", $"{without?.IsFor(plain, other)}, {without?.IsFor(reopened, other)}",
                without is not null && without.IsFor(plain, other) && !without.IsFor(reopened, other));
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

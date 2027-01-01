using System.Diagnostics;
using FastFiles.Core;
using FastFiles.Core.Operations;
using FastFiles.Tests.Facts;
using Xunit;

namespace FastFiles.Tests.Measurements;

public sealed partial class PlainTransferMeasurement
{
    [Fact]
    public void SameFileTwoNames()
    {
        const string name = "a long source name.bin";
        var (local, seen) = Place.Folder("r8");
        var generation = NextGeneration();
        var path = Path.Combine(local, name);
        Content.Write(path, generation, 5000);
        var spellings = new List<(string How, string Held, string Folder, string Name)>
        {
            ("other case", seen, seen, name.ToUpperInvariant()),
        };
        var shortName = Path.GetFileName(Other.ShortPath(path));
        if (shortName.Length > 0 && !shortName.Equals(name, StringComparison.OrdinalIgnoreCase))
            spellings.Add(("8.3 name", seen, seen, shortName));
        else Line("-", "R8 same file: 8.3 name", "no other spelling here", "-", "-", "-", "");
        using var subst = new Subst(local);
        spellings.Add(("subst drive", seen, subst.Drive + @"\", name));
        try
        {
            Other.HardLink(Path.Combine(local, "second.bin"), path);
            spellings.Add(("hard link", seen, seen, "second.bin"));
        }
        catch (InvalidOperationException e) { Line("-", "R8 same file: hard link", "not supported", "-", "-", "-", e.Message); }
        if (Place.IsSmb)
        {
            spellings.Add(("source by share, target by local path", seen, local, name));
            spellings.Add(("source by local path, target by share", local, seen, name));
        }

        foreach (var mode in Modes())
            foreach (var (how, held, folder, alias) in spellings)
            {
                Assert.True(_files.HoldFolder(held, out var from).Ok, "Could not hold the source folder.");
                using (from)
                {
                    var error = _files.Open(from!, name, Use.ReadForMove, out var source);
                    Assert.True(error.Ok, $"Could not open the source: {error.Code:X8}");
                    using (source)
                    {
                        Assert.True(_files.HoldFolder(folder, out var to).Ok, "Could not hold the other folder.");
                        using (to)
                        {
                            var status = OpenGuard(Of(to!), alias, mode, out var guard);
                            guard.Dispose();
                            var one = WindowsFiles.ReadStamp(Of(source!), out var first) == 0 ? first : null;
                            var looked = WindowsFiles.Open(Of(to!), alias, Native.FileReadAttributes, Other.All, out var item);
                            ItemStamp? two = null;
                            using (item)
                                if (NtStatus.Ok(looked) && WindowsFiles.ReadStamp(item, out var second) == 0) two = second;
                            var target = Classify(path).Target(0, generation);
                            var ids = one is null || two is null ? "ids not read"
                                : $"id known {one.Id.IsKnown} and {two.Id.IsKnown}, same numbers {one.Id == two.Id}";
                            Line(Name(mode), "R8 same file: " + how, "open guard " + Hex(status), target, "none",
                                SourceColumn(path), ids + Damage(path, target, 0, generation),
                                target == "other" || TransferEvidence.Unsafe(target, "whole", true, false));
                        }
                    }
                }
            }
    }

    private sealed class Observed
    {
        public readonly Observation Reads = new(TimeSpan.FromMinutes(3));
        public int Opens, NoName, Pending, OtherErrors;
        public Exception? Failed;
    }

    /// <summary>Opens the name again and again, shares everything and reads it whole.</summary>
    private void Observe(string folder, string name, int size, Observed seen, ManualResetEventSlim ready, ManualResetEventSlim stop)
    {
        try
        {
            Assert.True(_files.HoldFolder(folder, out var held).Ok, "The observer could not hold the folder.");
            using (held)
            {
                var bytes = new byte[size * 2];
                ready.Set();
                var watch = Stopwatch.StartNew();
                while (seen.Reads.Continue(stop.IsSet, watch.Elapsed))
                {
                    var status = WindowsFiles.Open(Of(held!), name, Native.FileReadData | Native.FileReadAttributes, Other.All,
                        out var file);
                    using (file)
                    {
                        seen.Opens++;
                        if (status == NtStatus.ObjectNameNotFound) seen.NoName++;
                        else if (status == NtStatus.DeletePending) seen.Pending++;
                        else if (!NtStatus.Ok(status)) seen.OtherErrors++;
                        else
                        {
                            var (read, error) = Fill(file, 0, bytes);
                            if (error != 0) seen.OtherErrors++;
                            else seen.Reads.Read(read, size, Content.Generation(bytes.AsSpan(0, read)));
                        }
                    }
                }
            }
        }
        catch (Exception e) { seen.Failed = e; }
        finally { ready.Set(); }
    }

    [Fact]
    public void ReplaceWhileObserved()
    {
        const int rounds = 300, size = 16_000;
        foreach (var mode in Modes())
        {
            var pair = Replacement($"r9-{mode}", size);
            var seen = new Observed();
            using var ready = new ManualResetEventSlim();
            using var stop = new ManualResetEventSlim();
            var observer = new Thread(() => Observe(pair.To.Seen, pair.To.Name, size, seen, ready, stop)) { IsBackground = true };
            observer.Start();
            var calls = new Dictionary<string, int>(StringComparer.Ordinal);
            var (refusals, last) = (0, pair.Old);
            var temps = new List<string>();
            try
            {
                Assert.True(ready.Wait(30_000), "The observer did not start.");
                for (var i = 0; i < rounds; i++)
                {
                    var next = NextGeneration();
                    Content.Write(pair.From.Path, next, size);
                    var done = Attempt(pair, mode, new() { Retries = 50 });
                    calls[done.Call] = calls.GetValueOrDefault(done.Call) + 1;
                    refusals += done.Refusals;
                    if (done.Call == "ok") last = next;
                    if (done.Temp is { } temp) temps.Add(temp);
                }
            }
            finally
            {
                stop.Set();
                Assert.True(observer.Join(30_000), "The observer did not end.");
            }
            var reads = seen.Reads;
            var target = Classify(pair.To.Path).Target(last == pair.Old ? 0 : last, pair.Old);
            var left = temps.Select(t => TempColumn(pair.To.Local, t)).Where(t => t != "none").ToList();
            var worst = left.Count == 0 ? "none" : left.Find(TransferEvidence.Unverified) ?? left.Find(t => t != "whole") ?? "whole";
            Line(Name(mode), "R9 observer", string.Join(", ", calls.Select(c => $"{c.Value} x {c.Key}")), target, worst, "-",
                $"opens {seen.Opens}, whole {reads.Whole}, found no name {seen.NoName}, delete pending {seen.Pending}, "
                + $"partial {reads.Partial}, timed out {reads.TimedOut}, observed to end {reads.SawStop}, "
                + $"other errors {seen.OtherErrors}, renames refused and retried {refusals}, temps left {left.Count}"
                + Damage(pair.To.Path, target, 0, last),
                TransferEvidence.Unsafe(target, "-", true, false, success: last != pair.Old)
                || target == "other" || seen.NoName > 0 || reads.Partial > 0, unknown: !reads.Complete);
            Assert.True(seen.Failed is null, $"The observer failed: {seen.Failed?.GetType().Name}");
            Assert.True(reads.Complete, "The observer must read a complete file and remain active until the end.");
        }
    }
}

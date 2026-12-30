using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Measurements;

public sealed partial class PlainTransferMeasurement
{
    [Fact]
    public void ReplaceDiskFull()
    {
        if (!Place.IsVhd)
        {
            Line("-", "R5 disk full", "not run: needs a virtual disk", "-", "-", "-", "");
            Assert.Skip("Needs a virtual disk.");
        }
        // A full ReFS volume can still reject a new folder after the filler has been deleted.
        // Give each measurement its own volume, including the next mode's first measurement.
        var modes = Modes();
        for (var i = 0; i < modes.Length; i++)
        {
            if (i != 0) Place.Recreate();
            var mode = modes[i];
            var pair = Replacement($"r5a-{mode}");
            Content.Write(pair.From.Path, pair.New, 32 << 20);
            var left = Fill(Path.Combine(Place.Local, "filler.bin"), 8 << 20);
            Assert.True(left < 32 << 20, $"The volume was not filled: {left} bytes are free.");
            var done = Attempt(pair, mode, new());
            Report(pair, mode, "R5a the copy does not fit", done, $"free before: {left}");

            Place.Recreate();
            pair = Replacement($"r5b-{mode}");
            var free = -1L;
            var filler = Path.Combine(Place.Local, "filler.bin");
            done = Attempt(pair, mode, new() { BeforeReplace = _ => free = Fill(filler, 0) });
            Report(pair, mode, "R5b full before the rename", done, free < 0 ? "not reached" : $"free at the rename: {free}");
            Assert.True(free >= 0, $"The copy did not reach the rename: {done.Call}");
        }
    }

    private unsafe long Free(string folder)
    {
        Assert.True(_files.HoldFolder(folder, out var held).Ok, "Could not hold the volume.");
        using (held)
        {
            Native.IoStatusBlock io;
            Native.FullSizeInformation size;
            var status = Native.NtQueryVolumeInformationFile(Of(held!), &io, &size, (uint)sizeof(Native.FullSizeInformation),
                Native.FileFsFullSizeInformation);
            Assert.True(NtStatus.Ok(status), $"No free space: {Hex(status)}");
            return size.CallerAvailableBytes;
        }
    }

    /// <summary>
    /// Fills the volume until about <paramref name="leave"/> bytes are free; with 0 to the last byte, by ever smaller
    /// writes. Returns what is free afterwards.
    /// </summary>
    private long Fill(string filler, long leave)
    {
        using (var stream = new FileStream(filler, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite, 1))
        {
            // Most of it at once, without writing it. The file system keeps some back, so ask for less until it fits.
            var free = Free(Place.Local);
            for (long margin = Math.Max(leave, 1 << 20); ; margin *= 2)
                try
                {
                    stream.SetLength(Math.Max(0, free - margin));
                    break;
                }
                catch (IOException) when (margin < free) { }
            if (leave == 0)
            {
                stream.Position = stream.Length;
                foreach (var size in new[] { 1 << 20, 1 << 16, 4096, 512, 1 })
                {
                    var block = new byte[size];
                    new Random(size).NextBytes(block);
                    for (var i = 0; i < 20_000; i++)
                        try
                        {
                            stream.Write(block);
                            stream.Flush(true);
                        }
                        catch (IOException)
                        {
                            stream.Position = stream.Length;
                            break;
                        }
                }
            }
        }
        return Free(Place.Local);
    }

    [Fact]
    public void ReplaceCancelled()
    {
        foreach (var mode in Modes())
        {
            const int size = 64 << 20;
            var pair = Replacement($"r6a-{mode}");
            Content.Write(pair.From.Path, pair.New, size);
            var cancelledAt = 0L;
            var done = Attempt(pair, mode, new()
            {
                Progress = bytes =>
                {
                    if (bytes <= 0 || bytes >= size) return true;
                    cancelledAt = bytes;
                    return false;
                },
            });
            Assert.True(cancelledAt > 0, $"The copy was never cancelled: {done.Call}");
            Report(pair, mode, "R6a cancel during the copy", done, $"cancelled at {cancelledAt} of {size}");

            pair = Replacement($"r6b-{mode}");
            done = Attempt(pair, mode, new() { CancelAfterCopy = true });
            Report(pair, mode, "R6b cancel between copy and rename", done, "nothing removes the temp here");
        }
    }

    /// <summary>What another program does to the target. Says whether it could.</summary>
    private static string Change(Pair pair, string kind, int edit, List<IDisposable> open)
    {
        var path = pair.To.SeenPath;
        try
        {
            switch (kind)
            {
                case "rewritten and closed": Content.Write(path, edit, pair.Size + 100); break;
                case "longer": Content.Write(path, edit, pair.Size + 100); break;
                case "same size": Content.Write(path, edit, pair.Size); break;
                case "deleted": File.Delete(path); break;
                case "swapped":
                    var other = Path.Combine(pair.To.Seen, "other.bin");
                    Content.Write(other, edit, pair.Size);
                    File.Move(path, path + ".away");
                    File.Move(other, path);
                    break;
                case "rewritten, still open":
                    var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                    open.Add(stream);
                    stream.Write(Content.Bytes(edit, pair.Size + 100));
                    stream.Flush(true);
                    break;
                default: throw new ArgumentException(kind);
            }
            return "done";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"refused 0x{e.HResult:X8}"; }
    }

    [Fact]
    public void ReplaceTargetChanged()
    {
        foreach (var mode in Modes())
        {
            var number = 0;
            foreach (var kind in new[] { "rewritten and closed", "swapped", "deleted", "rewritten, still open" })
                Changed(mode, $"r7-{mode}-{number++}", kind, $"R7 in the gap: {kind}", (plan, change) =>
                {
                    if (mode == Mode.Classic) plan.InGap = change;
                    else plan.BeforeReplace = _ => change();
                });
            foreach (var kind in new[] { "longer", "same size", "swapped" })
            {
                Changed(mode, $"r7l-{mode}-{number++}", kind, $"R7 changed after it was listed: {kind}", null);
                Changed(mode, $"r7c-{mode}-{number++}", kind, $"R7 changed during the copy: {kind}",
                    (plan, change) => plan.AfterCopy = change);
            }
        }
    }

    /// <summary>With no place to hook, the change is made before step 1 and step 3 compares with the stamp of before.</summary>
    private void Changed(Mode mode, string name, string kind, string scenario, Action<Plan, Action>? hook)
    {
        var pair = Replacement(name);
        var edit = NextGeneration();
        var open = new List<IDisposable>();
        var changed = "not reached";
        var plan = new Plan();
        void Act() => changed = Change(pair, kind, edit, open);
        if (hook is not null) hook(plan, Act);
        else
        {
            Assert.True(_files.HoldFolder(pair.To.Seen, out var folder).Ok, "Could not hold the folder.");
            using (folder)
            {
                Assert.True(_files.Open(folder!, pair.To.Name, Use.Look, out var item).Ok, "Could not open the target.");
                using (item) Assert.True(_files.Stamp(item!, out plan.Listed).Ok, "No stamp.");
            }
            Act();
        }
        Outcome done;
        try { done = Attempt(pair, mode, plan); }
        finally { open.ForEach(o => o.Dispose()); }
        var seen = Classify(pair.To.Path);
        var fate = changed != "done" || kind == "deleted" ? ""
            : seen.Generation == edit ? "; the edit is kept" : seen.Generation == pair.New ? "; the edit is lost" : "";
        Report(pair, mode, scenario, done, $"change: {changed}; noticed by the stamp: {(done.StampNoticed ? "yes" : "no")}{fate}");
    }
}

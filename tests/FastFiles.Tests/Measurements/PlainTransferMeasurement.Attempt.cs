using FastFiles.Core;
using FastFiles.Core.Operations;
using FastFiles.Tests.Facts;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.Tests.Measurements;

public sealed partial class PlainTransferMeasurement
{
    private const uint GuardAccess = Native.Delete | Native.FileReadData | Native.FileReadAttributes | Native.ReadControl;

    private int _generation;

    private int NextGeneration() => ++_generation;

    /// <summary>A file by its folder, as this computer has it and as the sequence reaches it.</summary>
    private sealed record Spot(string Local, string Seen, string Name)
    {
        public string Path => System.IO.Path.Combine(Local, Name);
        public string SeenPath => System.IO.Path.Combine(Seen, Name);
    }

    /// <summary>A source and a target with their generations.</summary>
    private sealed record Pair(Spot From, Spot To, int Old, int New, bool HadTarget, int Size);

    /// <summary>What happens during one attempt.</summary>
    private sealed class Plan
    {
        public bool Move;
        /// <summary>What the target was like when the user saw it; else what the guard says first.</summary>
        public ItemStamp? Listed;
        /// <summary>The bytes copied so far; false cancels.</summary>
        public Func<long, bool>? Progress;
        public bool CancelAfterCopy;
        public Action? AfterCopy, InGap, BeforeRemove, AfterRemove;
        public Action<Handles>? BeforeReplace;
        public int Retries;
    }

    private sealed record Handles(SafeFileHandle? Guard, SafeFileHandle Temp, SafeFileHandle Folder);

    private sealed class Outcome
    {
        public string Call = "ok";
        public string? Temp;
        public bool StampNoticed, RemovalTried, Removed;
        /// <summary>What a look up of the source name found after the delete and the close.</summary>
        public string Lookup = "-";
        public int Refusals;

        public Outcome Stop(string stage, FsError error)
        {
            Call = $"{stage} {(error.Code < 0 ? $"0x{error.Code:X8}" : $"error {error.Code}")}";
            return this;
        }

        public Outcome Stop(string stage, uint status) => Stop(stage, FsError.OfStatus(status));

        public Outcome Stop(string what)
        {
            Call = what;
            return this;
        }
    }

    private sealed class Watch(Func<long, bool>? progress) : ICopyWatch
    {
        public bool Started(ItemStamp source, ItemStamp copy, string copyPath, string folderPath, IHeld borrowedCopy) => true;
        public bool Cancelling => false;
        public bool StreamStarted(ItemStamp? source) => true;
        public bool Progress(long bytes) => progress?.Invoke(bytes) ?? true;
    }

    private static SafeFileHandle Of(IHeld item) => ((WindowsFileSystem.Held)item).Handle;

    private static uint OpenGuard(SafeFileHandle folder, string name, Mode mode, out SafeFileHandle guard) =>
        WindowsFiles.Open(folder, name, GuardAccess,
            mode == Mode.Classic ? Native.ShareRead : Native.ShareRead | Native.ShareDelete, out guard,
            options: Native.NonDirectoryFile | Native.OpenNoRecall, refuseReparse: true);

    private static string Lookup(SafeFileHandle folder, string name)
    {
        var status = WindowsFiles.Open(folder, name, Native.FileReadAttributes, Other.All, out var item);
        item.Dispose();
        return NtStatus.Ok(status) ? "name still there" : status == NtStatus.ObjectNameNotFound ? "not found"
            : status == NtStatus.DeletePending ? "delete pending" : Hex(status);
    }

    /// <summary>The sequence under test, with primitive calls. Nothing is cleaned up after a failure.</summary>
    private Outcome Attempt(Pair pair, Mode mode, Plan plan)
    {
        var done = new Outcome();
        IHeld? to = null, from = null, source = null, temp = null;
        SafeFileHandle? guard = null;
        try
        {
            // 1. Hold the folders, the source and the target.
            var error = _files.HoldFolder(pair.To.Seen, out to);
            if (!error.Ok) return done.Stop("hold target folder", error);
            error = _files.HoldFolder(pair.From.Seen, out from);
            if (!error.Ok) return done.Stop("hold source folder", error);
            error = _files.Open(from!, pair.From.Name, Use.ReadForMove, out source);
            if (!error.Ok) return done.Stop("open source", error);
            ItemStamp? first = null;
            var status = OpenGuard(Of(to!), pair.To.Name, mode, out var opened);
            if (NtStatus.Ok(status))
            {
                guard = opened;
                error = FsError.OfWin32(WindowsFiles.ReadStamp(guard, out first));
                if (!error.Ok) return done.Stop("stamp target", error);
            }
            else
            {
                opened.Dispose();
                if (status != NtStatus.ObjectNameNotFound) return done.Stop("open guard", status);
            }

            // 2. Copy to a temporary name, flush and compare.
            done.Temp = $"~ff-{Guid.NewGuid():N}.tmp";
            error = _files.Copy(from!, pair.From.Name, to!, done.Temp, new Watch(plan.Progress));
            if (!error.Ok) return done.Stop("copy", error);
            error = _files.Open(to!, done.Temp, Use.Finish, out temp);
            if (!error.Ok) return done.Stop("open temp", error);
            error = _files.Flush(temp!);
            if (!error.Ok) return done.Stop("flush temp", error);
            if (Compare(Of(source!), Of(temp!)) is { } differs) return done.Stop(differs);
            if (plan.CancelAfterCopy) return done.Stop("cancelled after copy");
            plan.AfterCopy?.Invoke();

            // 3. The target is still what it was.
            if (guard is not null)
            {
                error = FsError.OfWin32(WindowsFiles.ReadStamp(guard, out var now));
                if (!error.Ok) return done.Stop("stamp target again", error);
                done.StampNoticed = now != (plan.Listed ?? first);
                if (done.StampNoticed) return done.Stop("target changed");
            }

            // 4. Give the copy the target's name.
            plan.BeforeReplace?.Invoke(new(guard, Of(temp!), Of(to!)));
            var rename = guard is null ? RenameMode.KeepExisting
                : mode == Mode.Classic ? RenameMode.Replace : RenameMode.ReplaceOpen;
            if (mode == Mode.Classic)
            {
                guard?.Dispose();
                guard = null;
                plan.InGap?.Invoke();
            }
            status = WindowsFiles.Rename(Of(temp!), null, pair.To.Name, rename);
            while (status is NtStatus.AccessDenied or NtStatus.SharingViolation && done.Refusals < plan.Retries)
            {
                done.Refusals++;
                Thread.Sleep(1);
                status = WindowsFiles.Rename(Of(temp!), null, pair.To.Name, rename);
            }
            if (!NtStatus.Ok(status)) return done.Stop("rename", status);

            // 5. Flush what now has the name, close, and open it by the name.
            error = _files.Flush(temp!);
            if (!error.Ok) return done.Stop("flush renamed", error);
            temp!.Dispose();
            temp = null;
            guard?.Dispose();
            guard = null;
            status = WindowsFiles.Open(Of(to!), pair.To.Name, Native.FileReadAttributes, Other.All, out var again);
            again.Dispose();
            if (!NtStatus.Ok(status)) return done.Stop("reopen", status);

            // 6. A move removes its source through the handle that was held all along.
            if (!plan.Move) return done;
            plan.BeforeRemove?.Invoke();
            done.RemovalTried = true;
            status = WindowsFiles.Delete(Of(source!));
            source!.Dispose();
            source = null;
            plan.AfterRemove?.Invoke();
            done.Removed = NtStatus.Ok(status);
            done.Lookup = Lookup(Of(from!), pair.From.Name);
            return done.Removed ? done : done.Stop("delete source", status);
        }
        finally
        {
            temp?.Dispose();
            guard?.Dispose();
            source?.Dispose();
            from?.Dispose();
            to?.Dispose();
        }
    }

    /// <summary>Null when the two hold the same bytes, else why not.</summary>
    private static string? Compare(SafeFileHandle source, SafeFileHandle copy)
    {
        var status = WindowsFiles.OpenContent(source, "", false, false, out var one);
        using (one)
        {
            if (!NtStatus.Ok(status)) return "read source " + Hex(status);
            status = WindowsFiles.OpenContent(copy, "", false, false, out var two);
            using (two)
            {
                if (!NtStatus.Ok(status)) return "read temp " + Hex(status);
                var first = new byte[1 << 20];
                var second = new byte[1 << 20];
                for (long at = 0; ;)
                {
                    var (read, error) = Fill(one, at, first);
                    var (other, problem) = Fill(two, at, second);
                    if (error != 0 || problem != 0) return $"compare error {(error != 0 ? error : problem)}";
                    if (!first.AsSpan(0, read).SequenceEqual(second.AsSpan(0, other))) return "compare differs";
                    if (read == 0) return null;
                    at += read;
                }
            }
        }
    }

    private static (int Read, int Error) Fill(SafeFileHandle file, long at, byte[] into)
    {
        var total = 0;
        while (total < into.Length)
        {
            var error = WindowsFiles.Read(file, at + total, into.AsSpan(total), out var read);
            if (error != 0) return (total, error);
            if (read == 0) break;
            total += read;
        }
        return (total, 0);
    }

    /// <summary>A source on the runner's own disk and a target in what is tested.</summary>
    private Pair Replacement(string name, int size = 40_000)
    {
        var from = Place.Box.Folder("from", name);
        var (local, seen) = Place.Folder(name);
        var pair = new Pair(new(from, from, "source.bin"), new(local, seen, "target.bin"), NextGeneration(), NextGeneration(),
            true, size);
        Content.Write(pair.From.Path, pair.New, size);
        Content.Write(pair.To.Path, pair.Old, size);
        return pair;
    }

    private void Report(Pair pair, Mode mode, string scenario, Outcome done, string note = "", bool move = false,
        Seen? observed = null)
    {
        var target = (observed ?? Classify(pair.To.Path)).Target(pair.New, pair.Old);
        var source = move ? SourceColumn(pair.From.Path) : "-";
        var temp = TempColumn(pair.To.Local, done.Temp, pair.New);
        note += Damage(pair.To.Path, target, pair.New, pair.Old);
        Line(Name(mode), scenario, done.Call, target, temp, source, note,
            temp == "other" || TransferEvidence.Unsafe(target, source, pair.HadTarget, move, done.Call == "ok"));
    }
}

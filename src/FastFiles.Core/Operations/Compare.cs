using System.Runtime.InteropServices;

namespace FastFiles.Core.Operations;

/// <summary>
/// That the source of a copy may be taken to be what the copy holds, well enough to put the copy in the place of a
/// file. A <see cref="RemovalProof"/> is also good enough to remove the source. Whoever replaces or removes has to be
/// given one, so that neither can be built without the check, and keeps it until that is done: it holds the streams that
/// were looked at against writers. It is for one source and one copy only.
/// </summary>
internal class ReplaceProof : IDisposable
{
    private readonly IHeld _source, _copy;
    private readonly IReadOnlyList<IContent> _held;

    private protected ReplaceProof(IHeld source, IHeld copy, IReadOnlyList<IContent> held) =>
        (_source, _copy, _held) = (source, copy, held);

    // A stamp, even one with a known ID, cannot attest to holding either file continuously.
    public bool IsFor(IHeld source, IHeld copy) => ReferenceEquals(source, _source) && ReferenceEquals(copy, _copy);

    public void Dispose()
    {
        foreach (var held in _held) held.Dispose();
    }

    /// <summary>
    /// The proof for replacing a file without reading anything back, which only a source on local NTFS has: there the
    /// held handle keeps writers out, and the source stays, so the copy can be made again. Sharing counts for each stream
    /// on its own, so the named streams are held one by one. Null for a source on a server, on FAT, exFAT or anything
    /// that does not say what it is, and on any doubt; then it has to be compared.
    /// </summary>
    public static ReplaceProof? WithoutComparing(IFileSystem files, IHeld source, ItemStamp before, IHeld copy)
    {
        if (before.Id.OnServer || ReferenceEquals(source, copy)) return null;
        var held = new List<IContent>();
        ReplaceProof? proof = null;
        try
        {
            if (!files.Stamp(copy, out var made).Ok || before.Id.MayBeSameAs(made!.Id)) return null;
            if (!files.FileSystem(source, out var name).Ok || !name.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                return null;
            if (!files.Streams(source, out var streams).Ok) return null;
            foreach (var stream in streams)
            {
                var error = files.OpenContent(source, stream.Name, false, true, out var content);
                if (!error.Ok) return null;
                held.Add(content!);
            }
            // Once more, now that they are held: what changed before that would not be seen later.
            if (!files.Streams(source, out var still).Ok || !SameStreams(streams, still)) return null;
            if (!files.Stamp(source, out var now).Ok || !FileOperations.Unchanged(now!, before) || now!.Changed != before.Changed)
                return null;
            return proof = new ReplaceProof(source, copy, held);
        }
        catch (Exception) { return null; }
        finally
        {
            if (proof is null)
                foreach (var content in held) content.Dispose();
        }
    }

    private protected static bool SameStreams(IEnumerable<NamedStream> one, IEnumerable<NamedStream> other) =>
        one.OrderBy(s => s.Name, StringComparer.Ordinal).SequenceEqual(other.OrderBy(s => s.Name, StringComparer.Ordinal));
}

/// <summary>That the source of a copy may be removed. Only comparing the two gives one.</summary>
internal sealed class RemovalProof : ReplaceProof
{
    // Large enough for a server, and a multiple of every sector size, which reading past the cache asks for.
    private const int Chunk = 1 << 20, Sector = 4096;

    private RemovalProof(IHeld source, IHeld copy, IReadOnlyList<IContent> held) : base(source, copy, held) { }

    /// <summary>
    /// Reads the source a second time and compares it byte by byte with the flushed copy, named streams too. A file on a
    /// server is read past the cache of this computer, which only knows what was read or sent; one here through it, which
    /// shows the same pages as a mapping. Then identity, size, times and the list of streams of both are looked at again.
    /// Gives a proof only when all of it holds; every failure and doubt gives the reason instead, and then the source and
    /// any file in the way stay. Named streams of both stay held until the proof is disposed; the content of the copy is
    /// held by the caller's handle, which lets nobody else write.
    /// </summary>
    /// <param name="streamsKept">False when the target keeps no streams, which the user has agreed to.</param>
    /// <param name="so">Where the run stands; the bytes compared are added to it and reported.</param>
    public static (RemovalProof? Proof, Reason Why) Compare(IFileSystem files, IHeld source, ItemStamp before, IHeld copy,
        bool streamsKept, OperationProgress so, IProgress<OperationProgress>? progress, CancellationToken stop,
        TimeProvider? clock = null)
    {
        var held = new List<IContent>();
        RemovalProof? proof = null;
        try
        {
            var error = files.Stamp(copy, out var made);
            if (!error.Ok) return (null, Of(error));
            // A file compared with itself is always equal, and would be removed with its "copy".
            if (before.Id.MayBeSameAs(made!.Id) || ReferenceEquals(source, copy))
                return (null, before.Id.IsKnown && made.Id.IsKnown ? Reason.SameFile : Reason.UnknownIdentity);
            error = files.Streams(source, out var expected);
            if (!error.Ok) return (null, Of(error));
            error = files.Streams(copy, out var found);
            if (!error.Ok) return (null, Of(error));
            var names = (streamsKept ? expected : []).OrderBy(s => s.Name, StringComparer.Ordinal).ToArray();
            if (!SameStreams(names, found)) return (null, Reason.ContentsDiffer);

            long compared = 0;
            void Count(int bytes)
            {
                compared += bytes;
                // What the window does with it can never make two files equal or unequal.
                try
                {
                    progress?.Report(so with
                    {
                        Bytes = so.Bytes + compared, Phase = OperationPhase.Comparing,
                        HeardAt = (clock ?? TimeProvider.System).GetTimestamp(),
                    });
                }
                catch (Exception) { }
            }

            Reason Stream(string name, long size)
            {
                var opened = files.OpenContent(source, name, before.Id.OnServer, true, out var first);
                if (!opened.Ok) return Of(opened);
                held.Add(first!);
                // The caller's handle has the content of the copy open for writing, so only a named stream is held here.
                opened = files.OpenContent(copy, name, made.Id.OnServer, name.Length > 0, out var second);
                if (!opened.Ok) return Of(opened);
                if (name.Length > 0) held.Add(second!);
                try
                {
                    return SameBytes(first!, second!, size, before.Id.OnServer, made.Id.OnServer, Count, stop);
                }
                finally
                {
                    if (name.Length == 0) second!.Dispose();
                }
            }

            var why = Stream("", before.Size);
            foreach (var stream in names)
                if (why == Reason.None) why = Stream(stream.Name, stream.Size);
            if (why != Reason.None) return (null, why);

            error = files.Stamp(source, out var now);
            if (!error.Ok) return (null, Of(error));
            if (!FileOperations.Unchanged(now!, before) || now!.Changed != before.Changed) return (null, Reason.SourceChanged);
            // A stream that was added or grew since the first look is not in what was compared.
            error = files.Streams(source, out var still);
            if (!error.Ok) return (null, Of(error));
            if (!SameStreams(expected, still)) return (null, Reason.SourceChanged);
            error = files.Stamp(copy, out var written);
            if (!error.Ok) return (null, Of(error));
            error = files.Streams(copy, out var kept);
            if (!error.Ok) return (null, Of(error));
            if (written!.Size != before.Size || written.Modified != made.Modified || !SameStreams(found, kept))
                return (null, Reason.ContentsDiffer);
            return (proof = new RemovalProof(source, copy, held), Reason.None);
        }
        catch (Exception) { return (null, Reason.SystemError); }
        finally
        {
            if (proof is null)
                foreach (var content in held) content.Dispose();
        }
    }

    private static Reason Of(FsError error) => error.Kind switch
    {
        FsKind.ConnectionLost => Reason.ConnectionLost,
        // Somebody has a stream open for writing.
        FsKind.InUse => Reason.InUse,
        _ => Reason.SystemError,
    };

    private static Reason SameBytes(IContent first, IContent second, long size, bool firstPast, bool secondPast,
        Action<int> count, CancellationToken stop)
    {
        var length = (int)Math.Clamp((size + Sector - 1) / Sector * Sector, Sector, Chunk);
        var one = Aligned(length);
        var other = Aligned(length);
        for (long at = 0; at < size; at += length)
        {
            if (stop.IsCancellationRequested) return Reason.Cancelled;
            var want = (int)Math.Min(size - at, length);
            var error = Fill(first, at, one, want, firstPast, out var read);
            if (!error.Ok) return Of(error);
            error = Fill(second, at, other, want, secondPast, out var found);
            if (!error.Ok) return Of(error);
            // One of them is shorter or longer than the source was.
            if (read != want || found != want) return Reason.ContentsDiffer;
            if (!one.Span[..want].SequenceEqual(other.Span[..want])) return Reason.ContentsDiffer;
            count(want);
        }
        return Reason.None;
    }

    // A read may give less than was asked. Past the cache the next one has to start on a sector again, so what lies
    // between is read once more; a read that brings nothing new ends it, and the block counts as too short.
    private static FsError Fill(IContent content, long at, Memory<byte> into, int want, bool past, out int got)
    {
        got = 0;
        while (got < want)
        {
            var from = past ? got / Sector * Sector : got;
            var error = content.Read(at + from, into.Span[from..], out var read);
            if (!error.Ok) return error;
            if (from + read <= got) break;
            got = from + read;
        }
        return default;
    }

    // Reading past the cache takes only a buffer whose address is a multiple of the sector size.
    private static Memory<byte> Aligned(int length)
    {
        var all = GC.AllocateUninitializedArray<byte>(length + Sector, pinned: true);
        var skip = (int)(-Marshal.UnsafeAddrOfPinnedArrayElement(all, 0) & (Sector - 1));
        return all.AsMemory(skip, length);
    }
}

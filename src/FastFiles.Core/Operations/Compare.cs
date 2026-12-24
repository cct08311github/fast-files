using System.Runtime.InteropServices;

namespace FastFiles.Core.Operations;

/// <summary>
/// That the source of a copy may be taken to be what the copy holds, well enough to put the copy in the place of a
/// file. A <see cref="RemovalProof"/> is also good enough to remove the source. Whoever replaces or removes has to be
/// given one, so that it cannot be built without the comparison.
/// </summary>
internal class ReplaceProof
{
    private protected ReplaceProof() { }

    /// <summary>A source on this computer is held against writers. Null for one on a server, which must be compared.</summary>
    public static ReplaceProof? WithoutComparing(ItemStamp source) => source.Id.OnServer ? null : new ReplaceProof();
}

/// <summary>That the source of a copy may be removed.</summary>
internal sealed class RemovalProof : ReplaceProof
{
    /// <summary>
    /// A writer through a mapping whose handles are closed may get past the sharing that a copy asks for, and changes
    /// no time. Until a test on Windows shows that it is refused (F47), a source on this computer is compared as well.
    /// </summary>
    public static readonly bool LocalSourcesMustBeCompared = true;

    // Large enough for a server, and a multiple of every sector size, which reading past the cache asks for.
    private const int Chunk = 1 << 20, Sector = 4096;

    private RemovalProof() { }

    /// <summary>Null when the source has to be compared before it is removed.</summary>
    public static new RemovalProof? WithoutComparing(ItemStamp source) =>
        source.Id.OnServer || LocalSourcesMustBeCompared ? null : new RemovalProof();

    /// <summary>
    /// Reads the source a second time and compares it byte by byte with the flushed copy, named streams too; a source on
    /// a server past the cache of this computer, which would only give the first reading again. One on this computer is
    /// read through the cache, which shows the same pages as a mapping. Then identity, size and times are compared with
    /// <paramref name="before"/>. Gives a proof only when all of it holds; every failure and doubt gives the reason
    /// instead, and then the source and any file in the way stay.
    /// </summary>
    /// <param name="streamsKept">False when the target keeps no streams, which the user has agreed to.</param>
    /// <param name="so">Where the run stands; the bytes compared are added to it and reported.</param>
    public static (RemovalProof? Proof, Reason Why) Compare(IFileSystem files, IHeld source, ItemStamp before, IHeld copy,
        bool streamsKept, OperationProgress so, IProgress<OperationProgress>? progress, CancellationToken stop)
    {
        try
        {
            var error = files.Streams(source, out var expected);
            if (!error.Ok) return (null, Of(error));
            error = files.Streams(copy, out var found);
            if (!error.Ok) return (null, Of(error));
            var names = (streamsKept ? expected : []).OrderBy(s => s.Name, StringComparer.Ordinal).ToArray();
            if (!names.SequenceEqual(found.OrderBy(s => s.Name, StringComparer.Ordinal))) return (null, Reason.ContentsDiffer);

            long compared = 0;
            void Count(int bytes)
            {
                compared += bytes;
                // What the window does with it can never make two files equal or unequal.
                try { progress?.Report(so with { Bytes = so.Bytes + compared, Phase = OperationPhase.Comparing }); }
                catch (Exception) { }
            }
            var past = before.Id.OnServer;
            var why = SameBytes(files, source, copy, "", before.Size, past, Count, stop);
            foreach (var stream in names)
                if (why == Reason.None)
                    why = SameBytes(files, source, copy, stream.Name, stream.Size, past, Count, stop);
            if (why != Reason.None) return (null, why);

            error = files.Stamp(source, out var now);
            if (!error.Ok) return (null, Of(error));
            if (!FileOperations.Unchanged(now!, before) || now!.Changed != before.Changed) return (null, Reason.SourceChanged);
            error = files.Stamp(copy, out var written);
            if (!error.Ok) return (null, Of(error));
            return written!.Size == before.Size ? (new RemovalProof(), Reason.None) : (null, Reason.ContentsDiffer);
        }
        catch (Exception) { return (null, Reason.SystemError); }
    }

    private static Reason Of(FsError error) =>
        error.Kind == FsKind.ConnectionLost ? Reason.ConnectionLost : Reason.SystemError;

    private static Reason SameBytes(IFileSystem files, IHeld source, IHeld copy, string stream, long size, bool past,
        Action<int> count, CancellationToken stop)
    {
        var error = files.OpenContent(source, stream, past, out var first);
        using (first)
        {
            if (!error.Ok) return Of(error);
            error = files.OpenContent(copy, stream, false, out var second);
            using (second)
            {
                if (!error.Ok) return Of(error);
                var length = (int)Math.Clamp((size + Sector - 1) / Sector * Sector, Sector, Chunk);
                var one = Aligned(length);
                var other = Aligned(length);
                for (long at = 0; at < size;)
                {
                    if (stop.IsCancellationRequested) return Reason.Cancelled;
                    error = first!.Read(one.Span, out var read);
                    if (!error.Ok) return Of(error);
                    // Shorter or longer than it was.
                    if (read <= 0 || read > size - at) return Reason.ContentsDiffer;
                    for (var done = 0; done < read;)
                    {
                        error = second!.Read(other.Span[done..read], out var more);
                        if (!error.Ok) return Of(error);
                        if (more <= 0) return Reason.ContentsDiffer;
                        done += more;
                    }
                    if (!one.Span[..read].SequenceEqual(other.Span[..read])) return Reason.ContentsDiffer;
                    at += read;
                    count(read);
                }
                // The source is not asked past its end, which reading past the cache would refuse; its stamp is.
                error = second!.Read(other.Span[..Sector], out var rest);
                return !error.Ok ? Of(error) : rest == 0 ? Reason.None : Reason.ContentsDiffer;
            }
        }
    }

    // Reading past the cache takes only a buffer whose address is a multiple of the sector size.
    private static Memory<byte> Aligned(int length)
    {
        var all = GC.AllocateUninitializedArray<byte>(length + Sector, pinned: true);
        var skip = (int)(-Marshal.UnsafeAddrOfPinnedArrayElement(all, 0) & (Sector - 1));
        return all.AsMemory(skip, length);
    }
}

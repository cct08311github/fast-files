using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace FastFiles.Tests.Measurements;

public sealed partial class PlainTransferMeasurement
{
    /// <summary>
    /// Files that say which they are: a header with a magic number, the generation and the length, a body made from the
    /// generation, and the SHA-256 of both. Anything else is a part of a file.
    /// </summary>
    private static class Content
    {
        private const int Magic = 0x3147_4646, Header = 16, Trailer = 32;
        /// <summary>Whole files that have another form, by their SHA-256.</summary>
        private static readonly Dictionary<string, int> Known = new(StringComparer.Ordinal);
        /// <summary>How long each generation was written, to tell what a damaged file holds of it.</summary>
        private static readonly ConcurrentDictionary<int, int> Sizes = new();

        /// <summary>The bytes of a generation as it was last written, or null when it never was.</summary>
        public static byte[]? Written(int generation) => Sizes.TryGetValue(generation, out var size) ? Bytes(generation, size) : null;

        public static byte[] Bytes(int generation, int size)
        {
            var bytes = new byte[Math.Max(size, Header + Trailer)];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, Magic);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), generation);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), bytes.Length);
            new Random(generation).NextBytes(bytes.AsSpan(Header, bytes.Length - Header - Trailer));
            SHA256.HashData(bytes.AsSpan(0, bytes.Length - Trailer), bytes.AsSpan(bytes.Length - Trailer));
            return bytes;
        }

        /// <summary>Makes the file, or rewrites the same file in place, and flushes it.</summary>
        public static void Write(string path, int generation, int size)
        {
            using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete);
            var bytes = Bytes(generation, size);
            Sizes[generation] = bytes.Length;
            stream.Write(bytes);
            stream.SetLength(stream.Position);
            stream.Flush(true);
        }

        public static void Register(byte[] bytes, int generation) => Known[Convert.ToHexString(SHA256.HashData(bytes))] = generation;

        /// <summary>The generation of a whole file, or 0 for anything else.</summary>
        public static int Generation(ReadOnlySpan<byte> bytes)
        {
            if (Known.Count > 0 && Known.TryGetValue(Convert.ToHexString(SHA256.HashData(bytes)), out var known)) return known;
            if (bytes.Length < Header + Trailer || BinaryPrimitives.ReadInt32LittleEndian(bytes) != Magic
                || BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]) != bytes.Length) return 0;
            Span<byte> hash = stackalloc byte[Trailer];
            SHA256.HashData(bytes[..^Trailer], hash);
            return hash.SequenceEqual(bytes[^Trailer..]) ? BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]) : 0;
        }
    }

    /// <summary>What is under a name: the generation of a whole file, or else "PARTIAL", "missing" or "unreadable".</summary>
    private readonly record struct Seen(int Generation, string What)
    {
        public bool Whole => Generation != 0;
    }

    private static Seen Classify(string path)
    {
        try
        {
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = RandomAccess.GetLength(file);
            if (length > 256 << 20) return new(0, "PARTIAL");
            var bytes = new byte[length];
            for (var at = 0; at < bytes.Length;)
            {
                var read = RandomAccess.Read(file, bytes.AsSpan(at), at);
                if (read == 0) return new(0, "PARTIAL");
                at += read;
            }
            var generation = Content.Generation(bytes);
            return new(generation, generation == 0 ? "PARTIAL" : "whole");
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return new(0, "missing"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new(0, $"unreadable(0x{e.HResult:X8})");
        }
    }

    /// <summary>
    /// For a note: nothing unless the file is a part of one; else how long it is and what it holds of the generation
    /// that was being given the name and of the one that was confirmed to have it.
    /// </summary>
    private static string Damage(string path, int attempted, int confirmed)
    {
        if (Classify(path).What != "PARTIAL") return "";
        byte[] bytes;
        try
        {
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = RandomAccess.GetLength(file);
            if (length > 256 << 20) return $"; partial: length {length}";
            bytes = new byte[length];
            for (var at = 0; at < bytes.Length;)
            {
                var read = RandomAccess.Read(file, bytes.AsSpan(at), at);
                if (read == 0) return $"; partial: length {length}, only {at} can be read";
                at += read;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"; partial: not read 0x{e.HResult:X8}"; }
        var told = $"; partial: length {bytes.Length}";
        if (bytes.Length == 0) return told + ", empty";
        if (!bytes.AsSpan().ContainsAnyExcept((byte)0)) return told + ", all zeros";
        var one = Content.Written(attempted);
        var two = Content.Written(confirmed);
        foreach (var (name, whole) in new[] { ("attempted", one), ("confirmed", two) })
            if (whole is not null && bytes.Length < whole.Length && whole.AsSpan(0, bytes.Length).SequenceEqual(bytes))
                return $"{told}, a prefix of the {name} generation of {whole.Length}";
        var (ofAttempted, ofConfirmed, zero, other) = (0, 0, 0, 0);
        for (var at = 0; at < bytes.Length; at += 512)
        {
            var sector = bytes.AsSpan(at, Math.Min(512, bytes.Length - at));
            if (Holds(one, at, sector)) ofAttempted++;
            else if (Holds(two, at, sector)) ofConfirmed++;
            else if (!sector.ContainsAnyExcept((byte)0)) zero++;
            else other++;
        }
        return $"{told}, sectors of 512: {ofAttempted} of the attempted, {ofConfirmed} of the confirmed, {zero} zero, {other} other";

        static bool Holds(byte[]? whole, int at, ReadOnlySpan<byte> sector) =>
            whole is not null && at + sector.Length <= whole.Length && whole.AsSpan(at, sector.Length).SequenceEqual(sector);
    }

    private static string TargetColumn(Seen seen, int wanted) =>
        !seen.Whole ? seen.What : seen.Generation == wanted ? "new" : "old";

    private static string TempColumn(string folder, string? name)
    {
        if (name is null) return "none";
        var seen = Classify(Path.Combine(folder, name));
        return seen.What == "missing" ? "none" : seen.What;
    }

    private static string SourceColumn(string path)
    {
        var seen = Classify(path);
        return seen.What == "missing" ? "none" : seen.What;
    }

    /// <summary>
    /// A target that is not a whole file is unsafe, one that is missing only when there was one. A move is also unsafe
    /// when the source is not whole and the target does not hold it.
    /// </summary>
    private static bool Unsafe(string target, string source, bool hadTarget, bool move) =>
        target == "PARTIAL" || target.StartsWith("unreadable", StringComparison.Ordinal) || (target == "missing" && hadTarget)
        || (move && source != "whole" && target != "new");
}

using System.Buffers.Binary;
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
            stream.Write(Bytes(generation, size));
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

using System.Buffers;
using System.Text;

namespace FastFiles.Core;

public enum LiteralEncoding { Utf8, Utf16Le, Utf16Be }

/// <summary>One exact byte pattern. Each file starts a new search, without decoding or skipping a BOM.</summary>
internal sealed class LiteralBytes
{
    private readonly byte[] _pattern;
    private readonly int[] _prefix;
    private readonly bool _even;

    private LiteralBytes(byte[] pattern, bool even)
    {
        _pattern = pattern;
        _even = even;
        // KMP: on mismatch keep the longest proper prefix which is also a suffix of the bytes already seen.
        _prefix = new int[pattern.Length];
        for (var i = 1; i < pattern.Length; i++) _prefix[i] = Advance(_prefix[i - 1], pattern[i]);
    }

    internal static LiteralBytes? Create(string? text, LiteralEncoding encoding)
    {
        if (text is not { Length: > 0 and <= 1024 } || text.Contains('\0') || !SafeNames.IsWellFormedUtf16(text))
            return null;
        var codec = encoding switch
        {
            LiteralEncoding.Utf8 => Encoding.UTF8,
            LiteralEncoding.Utf16Le => Encoding.Unicode,
            LiteralEncoding.Utf16Be => Encoding.BigEndianUnicode,
            _ => null,
        };
        return codec is null ? null : new LiteralBytes(codec.GetBytes(text), encoding != LiteralEncoding.Utf8);
    }

    private int Advance(int matched, byte value)
    {
        while (matched > 0 && _pattern[matched] != value) matched = _prefix[matched - 1];
        return _pattern[matched] == value ? matched + 1 : 0;
    }

    /// <summary>First zero-based byte offset, or null after an exhaustive search. The caller owns and verifies the input.</summary>
    internal long? Find(FileComparison.IInput input, long length, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (length < 0) throw new IOException();
        var size = (int)Math.Clamp(length, 1, 65536);
        var buffer = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            PreviewFile.ReadBytes read = Read;
            long? found = null;
            long at = 0;
            var matched = 0;
            while (at < length && found is null)
            {
                var block = buffer.AsSpan(0, (int)Math.Min(size, length - at));
                if (!PreviewFile.Fill(at, block, read, stop)) throw new IOException();
                for (var i = 0; i < block.Length; i++)
                {
                    matched = Advance(matched, block[i]);
                    if (matched != _pattern.Length) continue;
                    var start = at + i + 1 - matched;
                    if (!_even || (start & 1) == 0)
                    {
                        found = start;
                        break;
                    }
                    // A rejected odd offset can overlap an aligned match.
                    matched = _prefix[matched - 1];
                }
                at += block.Length;
            }

            // A hit can leave an arbitrarily long tail unread. Confirm both sides of its claimed end.
            if (found.HasValue) Check(length - 1, 1);
            Check(length, 0);
            return found;
        }
        finally
        {
            Array.Clear(buffer);
            ArrayPool<byte>.Shared.Return(buffer);
        }

        void Check(long offset, int expected)
        {
            stop.ThrowIfCancellationRequested();
            if (!Read(offset, buffer.AsSpan(0, 1), out var got) || got != expected) throw new IOException();
        }

        bool Read(long offset, Span<byte> into, out int count)
        {
            bool ok;
            try { ok = input.Read(offset, into, out count); }
            catch (Exception error) when (FileComparison.Unreadable(error))
            {
                // An input exception may include a name or data. Keep only the failure.
                ok = false;
                count = 0;
            }
            stop.ThrowIfCancellationRequested();
            return ok;
        }
    }
}

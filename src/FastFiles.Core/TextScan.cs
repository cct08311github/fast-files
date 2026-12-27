using System.Buffers;
using System.Text;
using System.Text.Unicode;

namespace FastFiles.Core;

/// <summary>How the bytes of a searched file were read.</summary>
public enum TextCode { Utf8, Utf16Le, Utf16Be, Big5 }

/// <summary>The first match in a file. The line and the column (in UTF-16 units) start at 1.</summary>
public sealed record TextHit(long Line, int Column, string Excerpt, TextCode Code);

/// <summary>A text to find in files. Never put it in a message or a report.</summary>
public sealed class TextQuery
{
    public const int Limit = 256;

    internal string Needle { get; }
    internal bool Exact { get; }

    internal TextQuery(string text, bool exact)
    {
        if (!Valid(text)) throw new ArgumentException(null);
        Exact = exact;
        // Folded as names are, one unit for one unit, so a place in the folded text is the same place in the file.
        Needle = exact ? text : FindFolding.Fold(text);
    }

    public static TextQuery? Create(string text, bool exact) => Valid(text) ? new TextQuery(text, exact) : null;

    private static bool Valid(string? text) => text is { Length: > 0 and <= Limit }
        && text.AsSpan().IndexOfAny('\r', '\n', '\0') < 0 && SafeNames.IsWellFormedUtf16(text);
}

// NotText: the content is not text, or its encoding cannot be told, so it may not have been read right.
internal enum TextState { None, Found, NotText }

internal readonly record struct TextScanResult(TextState State, TextHit? Hit = null);

/// <summary>
/// Finds the first match in one untrusted file, decoding it in blocks. BOM first; without one UTF-16 is recognised by
/// where its zero bytes are, then strict UTF-8, and only what is not UTF-8 is read as Big5. A UTF-8 match whose
/// excerpt a wrong byte cuts short is looked for again as Big5, and is kept only if Big5 has none. When Big5 has no
/// match and does not read cleanly either, the file is read once more as UTF-8 with its wrong bytes replaced; without
/// a match that can be trusted there, the file is reported as NotText and never as searched. So is a file that was only
/// guessed to be UTF-16, without a mark, and has no match.
/// </summary>
internal static class TextScan
{
    internal const int BlockSize = 65536, SniffSize = 4096, ExcerptLimit = 160;
    private const int BeforeMatch = 40;

    // Only this instance, so that no other code in the process gets more encodings.
    private static readonly Encoding Big5 = CodePagesEncodingProvider.Instance.GetEncoding(
        950, EncoderFallback.ReplacementFallback, new DecoderReplacementFallback("\uFFFD"))!;

    // What Big5 text does not decode to: the replacement, what cp950 makes of 0xFF, and control characters other than
    // those of plain text. Other private use characters are user defined characters.
    private static readonly SearchValues<char> Doubtful = SearchValues.Create([
        .. Enumerable.Range(0, 0xA0).Select(i => (char)i)
            .Where(c => char.IsControl(c) && c is not ('\t' or '\n' or '\v' or '\f' or '\r' or '\u001A' or '\u001B')),
        '\uFFFD', '\uF8F8']);

    /// <summary>The caller owns and verifies the input. Throws IOException, without details, when it cannot be read.</summary>
    internal static TextScanResult Find(FileComparison.IInput input, long length, TextQuery query, CancellationToken stop,
        int block = BlockSize, ArrayPool<byte>? bytePool = null, ArrayPool<char>? charPool = null)
    {
        stop.ThrowIfCancellationRequested();
        if (length < 0) throw new IOException();
        bytePool ??= ArrayPool<byte>.Shared;
        charPool ??= ArrayPool<char>.Shared;
        var size = (int)Math.Clamp(length, 1, block);
        var head = (int)Math.Min(length, SniffSize);
        // Before a match: the excerpt, and the start of a match that the next block finishes.
        var keep = query.Needle.Length - 1 + ExcerptLimit;
        // A byte never gives more than one unit; the rest is room for what stays and for the excerpt after a match.
        var room = size + 1024;
        byte[]? bytes = null;
        char[]? text = null, folded = null;
        try
        {
            // Up to three bytes of a UTF-8 character wait for the next block.
            bytes = bytePool.Rent(Math.Max(size + 4, head));
            text = charPool.Rent(room);
            folded = query.Exact ? text : charPool.Rent(room);
            PreviewFile.ReadBytes read = Read;

            var (code, skip, strict) = (TextCode.Utf8, 0, true);
            var isText = true;
            if (head > 0)
            {
                if (!PreviewFile.Fill(0, bytes.AsSpan(0, head), read, stop)) throw new IOException();
                if (Sniff(bytes.AsSpan(0, head), length) is { } seen) (code, skip, strict) = seen;
                else isText = false;
            }

            TextHit? found = null, asUtf8 = null;
            long at = 0, line = 1, column = 0;
            int count = 0, carry = 0;
            bool afterReturn = false, invalid = false, cut = false, doubtful = false, lenient = false;
            Decoder? decoder = null;
            while (isText)
            {
                (at, line, column, count, carry, afterReturn, invalid) = (skip, 1, 0, 0, 0, false, false);
                found = null;
                decoder = code switch
                {
                    TextCode.Utf16Le => Encoding.Unicode.GetDecoder(),
                    TextCode.Utf16Be => Encoding.BigEndianUnicode.GetDecoder(),
                    TextCode.Big5 => Big5.GetDecoder(),
                    _ => null,
                };
                while (at < length && !invalid && found is null)
                {
                    var kept = count;
                    Next();
                    if (code == TextCode.Big5 && !doubtful) doubtful = text.AsSpan(kept, count - kept).ContainsAny(Doubtful);
                    if (!query.Exact) FindFolding.Fold(text.AsSpan(kept, count - kept), folded.AsSpan(kept));
                    var from = Math.Max(0, kept - (query.Needle.Length - 1));
                    var match = folded.AsSpan(from, count - from).IndexOf(query.Needle.AsSpan(), StringComparison.Ordinal);
                    if (match >= 0)
                    {
                        found = Hit(from + match);
                        // The first match of the lenient reading cannot be trusted, so no later one is looked for.
                        if (found is null) break;
                    }
                    else if (count > keep) Drop(count - keep);
                }
                // Neither reading is sure: the bytes may be UTF-8 with a few wrong ones.
                if (code == TextCode.Big5 && found is null && asUtf8 is null && doubtful)
                {
                    (code, lenient) = (TextCode.Utf8, true);
                    continue;
                }
                // Not UTF-8 after all: nothing before the first wrong byte, or an ASCII word of a Big5 file with an excerpt
                // that stops there. A wrong byte further on changes nothing, so the size of the blocks does not matter.
                if (!invalid || found is not null && !cut) break;
                (asUtf8, code, strict) = (found, TextCode.Big5, false);
            }
            found ??= asUtf8;

            // Without a mark UTF-16 is a guess, and only a match bears it out.
            var guessed = skip == 0 && code is TextCode.Utf16Le or TextCode.Utf16Be;
            var readable = isText && !(found is null && (lenient || guessed));

            // An answer can leave a long tail unread. Confirm both sides of the claimed end.
            if (found is not null || !readable) Check(length - 1, 1);
            Check(length, 0);
            return !readable ? new(TextState.NotText) : found is null ? default : new(TextState.Found, found);

            void Next()
            {
                stop.ThrowIfCancellationRequested();
                var n = (int)Math.Min(size, length - at);
                if (!PreviewFile.Fill(at, bytes.AsSpan(carry, n), read, stop)) throw new IOException();
                at += n;
                var last = at == length;
                if (decoder is not null)
                {
                    count += decoder.GetChars(bytes.AsSpan(0, n), text.AsSpan(count), last);
                    return;
                }
                var have = carry + n;
                var status = Utf8.ToUtf16(bytes.AsSpan(0, have), text.AsSpan(count), out var used, out var wrote,
                    replaceInvalidSequences: !strict, isFinalBlock: last);
                count += wrote;
                invalid = status == OperationStatus.InvalidData;
                carry = have - used;
                bytes.AsSpan(used, carry).CopyTo(bytes);
            }

            // Leaves text behind, keeping account of the lines in it.
            void Drop(int gone)
            {
                Count(text.AsSpan(0, gone), ref line, ref column, ref afterReturn);
                text.AsSpan(gone, count - gone).CopyTo(text);
                if (!query.Exact) folded.AsSpan(gone, count - gone).CopyTo(folded);
                count -= gone;
            }

            // Null when the lenient reading has a wrong byte in the match or right beside it.
            TextHit? Hit(int match)
            {
                if (match > ExcerptLimit)
                {
                    var gone = match - ExcerptLimit;
                    Drop(gone);
                    match -= gone;
                }
                // At most one block more in real use, also when the line goes on for ever.
                while (at < length && !invalid && count - match < ExcerptLimit
                    && text.AsSpan(match, count - match).IndexOfAny('\r', '\n') < 0) Next();
                if (lenient)
                {
                    // The unit after the match can be in the next block. The second byte of a Big5 character can be
                    // ASCII, and then follows a replacement.
                    var past = match + query.Needle.Length;
                    while (at < length && count <= past) Next();
                    var first = Math.Max(0, match - 1);
                    if (text.AsSpan(first, Math.Min(past + 1, count) - first).Contains('\uFFFD')) return null;
                }

                var (row, before, after) = (line, column, afterReturn);
                Count(text.AsSpan(0, match), ref row, ref before, ref after);

                var lineStart = text.AsSpan(0, match).LastIndexOfAny('\r', '\n') + 1;
                var rest = text.AsSpan(match, count - match).IndexOfAny('\r', '\n');
                var lineEnd = rest < 0 ? count : match + rest;
                var start = Math.Max(lineStart, match - BeforeMatch);
                var end = Math.Min(lineEnd, start + ExcerptLimit);
                cut = invalid && rest < 0 && count < start + ExcerptLimit;
                start = Math.Max(lineStart, Math.Min(start, end - ExcerptLimit));
                if (start < end && char.IsLowSurrogate(text[start])) start++;
                if (end > start && char.IsHighSurrogate(text[end - 1])) end--;
                return new TextHit(row, (int)Math.Min(before + 1, int.MaxValue), new string(text, start, end - start), code);
            }
        }
        finally
        {
            if (bytes is not null) bytePool.Return(bytes, clearArray: true);
            if (text is not null) charPool.Return(text, clearArray: true);
            if (folded is not null && !query.Exact) charPool.Return(folded, clearArray: true);
        }

        void Check(long offset, int expected)
        {
            stop.ThrowIfCancellationRequested();
            Span<byte> one = stackalloc byte[1];
            var ok = Read(offset, one, out var got);
            one.Clear();
            if (!ok || got != expected) throw new IOException();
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

    // CRLF, LF and CR each end one line, also when a CRLF is split between two calls.
    private static void Count(ReadOnlySpan<char> text, ref long line, ref long column, ref bool afterReturn)
    {
        while (!text.IsEmpty)
        {
            var end = text.IndexOfAny('\r', '\n');
            if (end != 0) afterReturn = false;
            if (end < 0)
            {
                column += text.Length;
                return;
            }
            if (text[end] != '\n' || !afterReturn) line++;
            afterReturn = text[end] == '\r';
            column = 0;
            text = text[(end + 1)..];
        }
    }

    // Null for content that is not text.
    private static (TextCode Code, int Skip, bool Strict)? Sniff(ReadOnlySpan<byte> head, long length)
    {
        // UTF-32 is not supported, and its little endian mark starts like that of UTF-16.
        if (head is [0xFF, 0xFE, 0, 0, ..] or [0, 0, 0xFE, 0xFF, ..]) return null;
        if (head is [0xEF, 0xBB, 0xBF, ..]) return (TextCode.Utf8, 3, false);
        if (head is [0xFF, 0xFE, ..]) return (TextCode.Utf16Le, 2, false);
        if (head is [0xFE, 0xFF, ..]) return (TextCode.Utf16Be, 2, false);

        int even = 0, odd = 0;
        for (var i = 0; i < head.Length; i++)
            if (head[i] == 0)
                if ((i & 1) == 0) even++;
                else odd++;
        if (even + odd == 0) return (TextCode.Utf8, 0, true);

        // UTF-16 has a zero in the high byte of spaces, line ends, digits and Latin letters, always on the same side.
        // A few characters have it in the low byte ("一" is U+4E00), so four in five on one side are enough; small
        // 32 bit numbers in binary files put only two in three there. Chinese text has few zeros: one unit in 32 is
        // enough, but two at least, so that one zero at the end of a short text does not count. A file of another kind
        // can pass: it is searched as UTF-16, and without a match there it is NotText.
        int most = Math.Max(even, odd), few = Math.Min(even, odd), units = head.Length / 2;
        if ((length & 1) != 0 || few * 4 > most || !(most == units || most >= 2 && most * 32 >= units)) return null;
        return (odd > even ? TextCode.Utf16Le : TextCode.Utf16Be, 0, false);
    }
}

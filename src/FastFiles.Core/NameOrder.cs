using System.Runtime.InteropServices;

namespace FastFiles.Core;

/// <summary>
/// The order of names. On Windows it is the order of the user's language, with numbers by their value, like in the
/// Explorer. Each name becomes a row of bytes once, so that sorting only compares bytes.
/// </summary>
public static unsafe partial class NameOrder
{
    public static byte[] KeyOf(string name) => OperatingSystem.IsWindows() ? WindowsKey(name) : PlainKey(name);

    public static int Compare(byte[] a, byte[] b) => a.AsSpan().SequenceCompareTo(b);

    private static byte[] WindowsKey(string name)
    {
        const uint sortKey = 0x400, ignoreCase = 0x1, digitsAsNumbers = 0x8, ignoreWidth = 0x20000;
        const uint flags = sortKey | ignoreCase | digitsAsNumbers | ignoreWidth;
        if (name.Length == 0) return [];
        var buffer = stackalloc byte[1024];
        fixed (char* text = name)
        {
            var length = LCMapStringEx(null, flags, text, name.Length, buffer, 1024, 0, 0, 0);
            if (length > 0) return new ReadOnlySpan<byte>(buffer, length).ToArray();
            length = LCMapStringEx(null, flags, text, name.Length, null, 0, 0, 0, 0);
            if (length <= 0) return PlainKey(name);
            var key = new byte[length];
            fixed (byte* target = key) return LCMapStringEx(null, flags, text, name.Length, target, length, 0, 0, 0) > 0 ? key : PlainKey(name);
        }
    }

    /// <summary>Characters by their number, without upper and lower case. A run of digits sorts by its value.</summary>
    internal static byte[] PlainKey(string name)
    {
        var key = new List<byte>(name.Length * 2 + 4);
        for (var i = 0; i < name.Length;)
        {
            if (!char.IsAsciiDigit(name[i]))
            {
                var c = char.ToUpperInvariant(name[i++]);
                key.Add((byte)(c >> 8));
                key.Add((byte)c);
                continue;
            }
            var end = i;
            while (end < name.Length && char.IsAsciiDigit(name[end])) end++;
            while (i < end - 1 && name[i] == '0') i++;
            // Where a digit would be, then how many digits, then the digits.
            key.Add(0);
            key.Add((byte)'0');
            key.Add((byte)Math.Min(255, end - i));
            for (; i < end; i++) key.Add((byte)name[i]);
        }
        return [.. key];
    }

    // The language of the user is a null name.
    [LibraryImport("kernel32")]
    private static partial int LCMapStringEx(char* locale, uint flags, char* source, int sourceLength, byte* target, int targetLength, nint version, nint reserved, nint handle);
}

using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;

namespace FastFiles.Core.Archives;

internal enum ZipNameCoding { Automatic, Oem, Big5, Gbk, ShiftJis, Utf8 }

/// <summary>Turns the bytes of names into text, or into nothing: no character is ever put in place of another.</summary>
internal sealed partial class ZipNames
{
    private const int Utf8Page = 65001;
    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly Encoding? unflagged;

    /// <summary>The coding of the names without the UTF-8 flag; never Automatic.</summary>
    public ZipNameCoding Used { get; }

    private ZipNames(ZipNameCoding used, int page)
    {
        Used = used;
        unflagged = page == Utf8Page ? Strict : Find(page);
    }

    public static ZipNames For(IReadOnlyList<ZipEntry> entries, ZipNameCoding wanted, int oemPage, CancellationToken stop = default)
    {
        if (wanted == ZipNameCoding.Automatic)
        {
            wanted = ZipNameCoding.Utf8;
            for (var i = 0; i < entries.Count; i++)
            {
                stop.ThrowIfCancellationRequested();
                var entry = entries[i];
                if (entry.Utf8Flag || Utf8.IsValid(entry.RawName.Span)) continue;
                wanted = ZipNameCoding.Oem;
                break;
            }
        }
        stop.ThrowIfCancellationRequested();
        return new ZipNames(wanted, wanted switch
        {
            ZipNameCoding.Oem => oemPage,
            ZipNameCoding.Big5 => 950,
            ZipNameCoding.Gbk => 936,
            ZipNameCoding.ShiftJis => 932,
            _ => Utf8Page,
        });
    }

    /// <summary>Null when the name cannot be decoded or holds a character that only a private table gives a meaning.</summary>
    public string? Decode(ZipEntry entry)
    {
        var encoding = entry.Utf8Flag ? Strict : unflagged;
        if (encoding is null) return null;
        string name;
        try { name = encoding.GetString(entry.RawName.Span); }
        catch (DecoderFallbackException) { return null; }
        return Readable(name) ? name : null;
    }

    private static bool Readable(string name) =>
        !name.AsSpan().ContainsAnyInRange('\uE000', '\uF8FF') && SafeNames.IsWellFormedUtf16(name);

    // Apply the same reading and naming rules to each part before writing a UTF-8 path.
    internal static bool CanRestorePart(string name) => Readable(name) && SafeNames.IsNewName(name);

    // Asked directly, so that nothing is registered for the whole program.
    private static Encoding? Find(int page)
    {
        try { return CodePagesEncodingProvider.Instance.GetEncoding(page, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>Splits a decoded name; false if any part is not a name that this program may give. Nothing is mended.</summary>
    public static bool TrySplit(string name, out string[] parts, out bool isFolder)
    {
        isFolder = name is [.., '/' or '\\'];
        parts = (isFolder ? name[..^1] : name).Split('/', '\\');
        return Array.TrueForAll(parts, SafeNames.IsNewName);
    }

    internal static int OemPage() => OperatingSystem.IsWindows() ? (int)Windows.GetOEMCP() : 437;

    private static partial class Windows
    {
        [LibraryImport("kernel32")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static partial uint GetOEMCP();
    }
}

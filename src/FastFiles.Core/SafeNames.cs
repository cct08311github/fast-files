using System.Globalization;

namespace FastFiles.Core;

/// <summary>Rules for names and paths that Windows would understand in another way than they look.</summary>
public static class SafeNames
{
    private static readonly HashSet<string> Programs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".accde", ".ade", ".appinstaller", ".application", ".appref-ms", ".appx", ".appxbundle", ".bat", ".cab", ".cdxml", ".chm",
        ".cmd", ".com", ".cpl", ".diagcab", ".exe", ".gadget", ".hlp", ".hta", ".img", ".inf", ".iso", ".jar", ".jnlp", ".js", ".jse",
        ".library-ms", ".lnk", ".mde", ".msc", ".msi", ".msix", ".msixbundle", ".msp", ".mst", ".msu", ".pif", ".ps1", ".ps1xml",
        ".psd1", ".psm1", ".py", ".pyw", ".pyz", ".pyzw", ".rdp", ".reg", ".scf", ".scr", ".sct", ".search-ms", ".searchconnector-ms",
        ".settingcontent-ms", ".sh", ".theme", ".themepack", ".url", ".vb", ".vbe", ".vbs", ".vhd", ".vhdx", ".website", ".ws", ".wsb",
        ".wsc", ".wsf", ".wsh", ".xbap", ".xlam", ".xll",
    };

    internal static IEnumerable<string> ProgramEndings => Programs;

    /// <summary>
    /// A name as it may be drawn. Marks that turn the direction of text can make a program look like a document ("exe.pdf"),
    /// marks that start a new line cut off what follows them, the ending too, and characters that draw nothing make two
    /// names look alike. Only a recognised emoji keeps its joiners, VS16 and tags. Other variation selectors
    /// must belong to a registered pair. Each box replaces one UTF-16 unit, keeping the positions of
    /// the ending and version marks unchanged.
    /// </summary>
    public static string Shown(string name)
    {
        char[]? shown = null;
        var mayHaveEmoji = name.AsSpan().IndexOfAny('\u200D', '\uFE0F', '\uDB40') >= 0;
        for (var i = 0; i < name.Length; i++)
        {
            if (mayHaveEmoji && Match(name.AsSpan(i), EmojiTable.Nodes, EmojiTable.Root) is var length and > 0)
            {
                i += length - 1;
                continue;
            }
            if (char.IsSurrogatePair(name, i))
            {
                if (HiddenPair(name, i))
                {
                    shown ??= name.ToCharArray();
                    shown[i] = shown[i + 1] = Box;
                }
                i++;
            }
            else if (IsBoxed(name[i]) || Unregistered(name, i)) (shown ??= name.ToCharArray())[i] = Box;
        }
        return shown is null ? name : new string(shown);
    }

    // Keep only the longest complete match. An extra joiner or another tag after it must still be visible.
    private static int Match(ReadOnlySpan<char> text, ReadOnlySpan<ushort> nodes, int node)
    {
        var length = 0;
        for (var i = 0; i < text.Length; i++)
        {
            // The low bit marks a complete sequence. Then come the sorted UTF-16 units and their child offsets.
            var count = nodes[node] >> 1;
            var next = nodes.Slice(node + 1, count).BinarySearch((ushort)text[i]);
            if (next < 0) break;
            node = nodes[node + 1 + count + next];
            if ((nodes[node] & 1) != 0) length = i + 1;
        }
        return length;
    }

    // Check the exact pair. A selector after a selector cannot use the earlier base again.
    private static bool Registered(string name, int at, int width)
    {
        if (at == 0) return false;
        var start = at >= 2 && char.IsSurrogatePair(name, at - 2) ? at - 2 : at - 1;
        var pair = name.AsSpan(start, at + width - start);
        return Match(pair, VariantTable.Nodes, VariantTable.Root) == pair.Length;
    }

    private static bool Unregistered(string name, int at) => name[at] is >= '\uFE00' and < '\uFE0F' && !Registered(name, at, 1);

    private static bool HiddenPair(string name, int at)
    {
        var code = char.ConvertToUtf32(name, at);
        if (code is >= 0xE0100 and <= 0xE01EF) return !Registered(name, at, 2);
        return code is >= 0xE0000 and <= 0xE007F || CharUnicodeInfo.GetUnicodeCategory(code) == UnicodeCategory.Format;
    }

    private const char Box = '\u25A1';

    /// <summary>Marks that turn the direction of text, so that what is read is not what is there.</summary>
    public static bool TurnsText(char c) => c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069' or '\u200E' or '\u200F' or '\u061C';

    /// <summary>
    /// Characters that cannot be seen or that turn the direction of the text, and so can make a name look like
    /// another. Not those that normal names use to shape what is seen: the joiners (U+200C, U+200D, in emoji and
    /// some scripts) and the variation selectors (emoji, and the forms of Chinese characters in names of people).
    /// </summary>
    private static bool IsHidden(char c) =>
        char.IsControl(c) || TurnsText(c) || c is '\u2028' or '\u2029'
            or '\u034F' or '\u115F' or '\u1160' or '\u17B4' or '\u17B5' or >= '\u180B' and <= '\u180F' or '\u2800'
            or >= '\u2060' and <= '\u206F' or '\u3164' or '\uFFA0' or >= '\uFFF0' and <= '\uFFFB'
            || (c is not ('\u200C' or '\u200D') && char.GetUnicodeCategory(c) == UnicodeCategory.Format);

    // Shown as a box although names may hold them.
    private static bool IsBoxed(char c) => IsHidden(c) || c is '\u200C' or '\u200D' or '\uFE0F';

    // For a name that is given: also what draws nothing and takes two halves.
    private static bool HasUnseen(string name)
    {
        for (var i = 0; i < name.Length; i++)
        {
            if (IsHidden(name[i]) || Unregistered(name, i)) return true;
            if (!char.IsSurrogatePair(name, i)) continue;
            if (HiddenPair(name, i)) return true;
            i++;
        }
        return false;
    }

    /// <summary>Everything that draws nothing of its own.</summary>
    private static string Seen(string name)
    {
        var seen = new System.Text.StringBuilder(name.Length);
        foreach (var rune in name.EnumerateRunes())
        {
            var c = rune.Value;
            if (c <= char.MaxValue && (IsBoxed((char)c) || c is >= 0xFE00 and <= 0xFE0F)) continue;
            if (c is >= 0x1BCA0 and <= 0x1BCA3 or >= 0x1D173 and <= 0x1D17A or >= 0xE0000 and <= 0xE0FFF) continue;
            seen.Append(rune.ToString());
        }
        return seen.ToString();
    }

    /// <summary>Whether UTF-8 can carry this text without replacing an unpaired surrogate with U+FFFD.</summary>
    public static bool IsWellFormedUtf16(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i])) continue;
            if (!char.IsSurrogatePair(text, i)) return false;
            i++;
        }
        return true;
    }

    /// <summary>A single name that Windows and a UTF-8 connection can carry as written.</summary>
    public static bool IsReachable(string name) => IsExact(name) && IsOneName(name) && IsWellFormedUtf16(name)
        && name.AsSpan().IndexOfAny("*?\"<>|") < 0;

    /// <summary>The names that stand for one file each in a path, the only ones to hand to Windows or another program.</summary>
    public static string[] Reachable(IEnumerable<string> names) => [.. names.Where(IsReachable)];

    /// <summary>Start of the text element containing this cut in a displayed name.</summary>
    public static int TextBoundary(string name, int cut)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cut);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(cut, name.Length);
        if (cut == 0 || cut == name.Length || name.AsSpan().IndexOfAnyExceptInRange(' ', '~') < 0) return cut;
        for (var at = 0; at < cut;)
        {
            var next = at + StringInfo.GetNextTextElementLength(name.AsSpan(at));
            if (next > cut) return at;
            at = next;
        }
        return cut;
    }

    /// <summary>The ending with its dot, as Windows sees it.</summary>
    public static string EndingOf(string name) => Path.GetExtension(name);

    /// <summary>
    /// True for an ending that a cut name keeps whole where there is room for it. A long one is usually only words after
    /// a dot, but one that can run a program counts however long it is.
    /// </summary>
    public static bool KeepsEnding(string ending) => ending.Length is > 0 and <= 16 || Programs.Contains(ending);

    /// <summary>Whether the extension column may omit the dot and show the ending on its own.</summary>
    public static bool CanSeparateEnding(string name)
    {
        var ending = EndingOf(name);
        if (ending.Length <= 1 || ending.Length == name.Length || !KeepsEnding(ending)) return false;
        var dot = name.Length - ending.Length;
        return (char.IsAscii(name[dot - 1]) || TextBoundary(name, dot) == dot)
            && StringInfo.GetNextTextElementLength(ending.AsSpan()) == 1;
    }

    /// <summary>True for a file that can do something by itself when it is opened.</summary>
    public static bool IsProgram(string name) => IsProgram(name.AsSpan());

    internal static bool IsProgram(ReadOnlySpan<char> name) =>
        Programs.GetAlternateLookup<ReadOnlySpan<char>>().Contains(Path.GetExtension(name));

    private static readonly HashSet<string> Documents = new(StringComparer.OrdinalIgnoreCase)
        { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".csv", ".ppt", ".pptx", ".odt", ".txt", ".rtf", ".msg", ".jpg", ".jpeg", ".png", ".gif", ".zip" };

    /// <summary>A program dressed up as a document, such as "說明.pdf.exe": the one case that is marked as a warning.</summary>
    public static bool IsDisguised(string name) =>
        // What stands before the real ending is judged by what can be seen of it.
        IsProgram(name) && Documents.Contains(Path.GetExtension(Seen(name[..^EndingOf(name).Length]).TrimEnd()));

    /// <summary>
    /// False for names that Windows changes on the way: "a.txt." would open "a.txt", and "nul" is a device.
    /// Such files exist, made by other systems, and must not lead to another file.
    /// </summary>
    public static bool IsExact(string name)
    {
        if (name.Length == 0 || name[^1] is '.' or ' ') return false;
        return !IsDevice(name);
    }

    /// <summary>A name that Windows paths read as a device, such as "NUL" or "com1.txt".</summary>
    public static bool IsDevice(string name)
    {
        var dot = name.IndexOf('.');
        var first = name.AsSpan(0, dot < 0 ? name.Length : dot).TrimEnd(' ');
        // No device name is longer, and most names are.
        if (first.Length is < 3 or > 7) return false;
        var stem = first.ToString().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || stem.Length == 4 && stem[..3] is ("COM" or "LPT") && "0123456789\u00B9\u00B2\u00B3".Contains(stem[3]);
    }

    /// <summary>
    /// True when the name can stand for exactly one item of a folder and nothing else. Odd names that exist, such as
    /// "a.txt." or "NUL", pass: they must stay reachable.
    /// </summary>
    public static bool IsOneName(string name)
    {
        if (name is "" or "." or "..") return false;
        foreach (var c in name)
            if (c is '\\' or '/' or ':' || char.IsControl(c)) return false;
        return true;
    }

    /// <summary>
    /// The strict rule for a name that this program gives to something: nothing that Windows refuses, changes on the
    /// way or reads as a path, a stream or a device.
    /// </summary>
    public static bool IsNewName(string name)
    {
        return name.Length <= 255 && IsReachable(name) && !HasUnseen(name);
    }

    /// <summary>
    /// False for paths to devices, and for web servers: a port or "@SSL" after the server's name, or the share
    /// "DavWWWRoot". Windows would send them a sign-in.
    /// </summary>
    public static bool IsOrdinaryPath(string path)
    {
        var text = path.Replace('/', '\\');
        if (!text.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        var parts = text[2..].Split('\\');
        var share = parts.Skip(1).FirstOrDefault(p => p.Length > 0) ?? "";
        return IsServer(parts[0]) && !IsWebShare(share);
    }

    private static bool IsServer(string name) => name.Length > 0 && name is not ("." or "?") && !name.Contains('@');

    // Windows drops dots and spaces at the end of a name, so those spellings are the same share.
    private static bool IsWebShare(string name) => name.TrimEnd('.', ' ').Equals("DavWWWRoot", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when Windows reads the folder by exactly these names: an absolute path that <see cref="NtPath"/> takes, and,
    /// unless it starts with "\\?\", no part that would be changed on the way.
    /// </summary>
    public static bool IsExactFolder(string path)
    {
        if (NtPath(path) is null) return false;
        return path.StartsWith(@"\\?\", StringComparison.Ordinal)
            || path.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries).All(IsExact);
    }

    /// <summary>
    /// The path for NtCreateFile, without the changes that Windows paths go through, which would turn "a." into "a".
    /// Null for paths that are not absolute or lead to a device or a web server. After "\\?\" only a drive, a volume
    /// id and a server's share are taken, so that no other object of the system can be named. Only backslashes make that
    /// prefix: Windows changes the names after "//?/", so that spelling is refused.
    /// </summary>
    public static string? NtPath(string path)
    {
        var text = path.Replace('/', '\\');
        string rest;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            rest = text[4..];
            if (rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase))
            {
                var parts = rest[4..].Split('\\');
                if (parts.Length < 2 || !IsServer(parts[0]) || parts[1].Length == 0 || IsWebShare(parts[1])) return null;
            }
            else if (!IsDrivePath(rest) && !IsVolumePath(rest)) return null;
        }
        else if (!IsOrdinaryPath(text)) return null;
        else if (text.StartsWith(@"\\", StringComparison.Ordinal)) rest = @"UNC\" + text[2..];
        else if (IsDrivePath(text)) rest = text;
        else return null;
        // The root of a volume needs its last separator, other folders must not have one.
        var trimmed = rest.TrimEnd('\\');
        var root = trimmed is [_, ':'] || trimmed.Length == VolumeNameLength && IsVolumePath(trimmed + '\\');
        return @"\??\" + (root ? trimmed + '\\' : trimmed);
    }

    private static bool IsDrivePath(string text) =>
        text.Length >= 3 && char.IsAsciiLetter(text[0]) && text[1] == ':' && text[2] == '\\';

    private const int VolumeNameLength = 44; // "Volume{", 36 characters of a GUID, "}".

    private static bool IsVolumePath(string text) =>
        text.Length > VolumeNameLength && text.StartsWith("Volume{", StringComparison.OrdinalIgnoreCase)
        && text[VolumeNameLength - 1] == '}' && text[VolumeNameLength] == '\\' && Guid.TryParseExact(text.AsSpan(7, 36), "D", out _);
}

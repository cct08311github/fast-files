namespace FastFiles.Core;

/// <summary>Rules for names and paths that Windows would understand in another way than they look.</summary>
public static class SafeNames
{
    private static readonly HashSet<string> Programs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".appref-ms", ".application", ".appx", ".appxbundle", ".bat", ".cmd", ".chm", ".com", ".cpl", ".exe", ".gadget", ".hta", ".inf", ".iso",
        ".img", ".jar", ".jnlp", ".js", ".jse", ".library-ms", ".lnk", ".msc", ".msi", ".msix", ".msixbundle", ".msp", ".pif", ".ps1", ".psm1", ".py",
        ".pyw", ".rdp", ".reg", ".scf", ".scr", ".search-ms", ".settingcontent-ms", ".sh", ".url", ".vb", ".vbe", ".vbs", ".vhd", ".vhdx", ".wsf", ".wsh",
    };

    internal static IEnumerable<string> ProgramEndings => Programs;

    /// <summary>
    /// A name as it may be drawn. Marks that turn the direction of text can make a program look like a document ("exe.pdf"),
    /// and marks that start a new line cut off what follows them, the ending too. They are shown as a box.
    /// </summary>
    public static string Shown(string name)
    {
        foreach (var c in name)
            if (IsHidden(c)) return string.Concat(name.Select(x => IsHidden(x) ? '\u25A1' : x));
        return name;
    }

    /// <summary>Characters that cannot be seen or that turn the direction of the text, and so can make a name look like another.</summary>
    private static bool IsHidden(char c) =>
        char.IsControl(c) || c is >= '\u2028' and <= '\u202E' or >= '\u2066' and <= '\u2069' or '\u200E' or '\u200F' or '\u061C'
            // Zero width. Not U+200D, which joins the parts of many emoji.
            or '\u200B' or '\u2060' or '\uFEFF';

    /// <summary>The ending with its dot, as Windows sees it.</summary>
    public static string EndingOf(string name) => Path.GetExtension(name);

    /// <summary>
    /// True for an ending that a cut name keeps whole where there is room for it. A long one is usually only words after
    /// a dot, but one that can run a program counts however long it is.
    /// </summary>
    public static bool KeepsEnding(string ending) => ending.Length is > 0 and <= 16 || Programs.Contains(ending);

    /// <summary>True for a file that can do something by itself when it is opened.</summary>
    public static bool IsProgram(string name) => Programs.GetAlternateLookup<ReadOnlySpan<char>>().Contains(Path.GetExtension(name.AsSpan()));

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
        if (name.Length > 255 || !IsOneName(name) || !IsExact(name) || name.AsSpan().IndexOfAny("*?\"<>|") >= 0) return false;
        foreach (var c in name)
            if (IsHidden(c)) return false;
        // Half of a character pair cannot be shown or written elsewhere.
        for (var i = 0; i < name.Length; i++)
        {
            if (!char.IsSurrogate(name[i])) continue;
            if (i + 1 == name.Length || !char.IsSurrogatePair(name[i], name[i + 1])) return false;
            i++;
        }
        return true;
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

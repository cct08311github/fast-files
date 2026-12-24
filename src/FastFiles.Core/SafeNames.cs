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
        static bool IsHidden(char c) =>
            char.IsControl(c) || c is >= '\u2028' and <= '\u202E' or >= '\u2066' and <= '\u2069' or '\u200E' or '\u200F' or '\u061C';
    }

    /// <summary>The ending with its dot, as Windows sees it.</summary>
    public static string EndingOf(string name) => Path.GetExtension(name);

    /// <summary>
    /// True for an ending that a cut name keeps whole where there is room for it. A long one is usually only words after
    /// a dot, but one that can run a program counts however long it is.
    /// </summary>
    public static bool KeepsEnding(string ending) => ending.Length is > 0 and <= 16 || Programs.Contains(ending);

    /// <summary>True for a file that can do something by itself when it is opened.</summary>
    public static bool IsProgram(string name) => Programs.Contains(EndingOf(name));

    /// <summary>
    /// False for names that Windows changes on the way: "a.txt." would open "a.txt", and "nul" is a device.
    /// Such files exist, made by other systems, and must not lead to another file.
    /// </summary>
    public static bool IsExact(string name)
    {
        if (name.Length == 0 || name[^1] is '.' or ' ') return false;
        var stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$")
            && !(stem.Length == 4 && stem[..3] is ("COM" or "LPT") && "0123456789\u00B9\u00B2\u00B3".Contains(stem[3]));
    }

    /// <summary>
    /// False for paths to devices, and for servers with a port ("\\name@80\"): those are web servers, which would get a
    /// sign-in from Windows.
    /// </summary>
    public static bool IsOrdinaryPath(string path)
    {
        var text = path.Replace('/', '\\');
        if (!text.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        var server = text[2..].Split('\\')[0];
        return server.Length > 0 && server is not ("." or "?") && !server.Contains('@');
    }
}

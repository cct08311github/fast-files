using System.Text;

namespace FastFiles.Core;

/// <summary>The hot keys that can be chosen. A short fixed list, so that nobody can take over an everyday key.</summary>
public enum HotKey { Off, CtrlAltSpace, CtrlAltShiftSpace, CtrlAltShiftF }

/// <summary>
/// The few choices that are kept, as "key=value" lines. Never names of files or folders (those of open tabs are in
/// <see cref="Session"/>). Anything that cannot be
/// understood gives the usual choice, so that a damaged file cannot stop the program.
/// </summary>
public sealed record Settings(bool Background = true, HotKey HotKey = HotKey.CtrlAltSpace, bool Told = false, bool Remember = true)
{
    /// <summary>Far more than the program writes; a larger file is not its own and is not read.</summary>
    public const int MostBytes = 4096;

    // Recognise a UTF-8 preamble without switching to a decoder that silently replaces invalid bytes.
    internal static readonly UTF8Encoding StrictUtf8 = new(true, true);

    // What the file says, what the user sees, and MOD_ and VK_ numbers of Windows.
    private static readonly (string Saved, string Shown, uint Modifiers, uint Key)[] Keys =
    [
        ("off", "不使用", 0, 0),
        ("ctrl-alt-space", "Ctrl+Alt+空白鍵", 0x1 | 0x2, 0x20),
        ("ctrl-alt-shift-space", "Ctrl+Alt+Shift+空白鍵", 0x1 | 0x2 | 0x4, 0x20),
        ("ctrl-alt-shift-f", "Ctrl+Alt+Shift+F", 0x1 | 0x2 | 0x4, 0x46),
    ];

    /// <summary>A complete path that does not begin like a path to a server or a device.</summary>
    public static bool IsLocalFull(string path)
    {
        // Windows takes either slash, also mixed.
        var text = path.Replace('/', '\\');
        return !text.StartsWith(@"\\", StringComparison.Ordinal) && !text.StartsWith(@"\??\", StringComparison.Ordinal)
            && Path.IsPathFullyQualified(path);
    }

    /// <summary>
    /// Where the choices are kept below the folder for local program data, or null when that is not a complete local
    /// path: a relative one would put the file wherever the program happens to be.
    /// </summary>
    public static string? FileIn(string folder) => IsLocalFull(folder) ? Path.Combine(folder, "FastFiles", "settings.txt") : null;

    public static string Name(HotKey key) => Keys[(int)key].Shown;

    public static (uint Modifiers, uint Key) Codes(HotKey key) => (Keys[(int)key].Modifiers, Keys[(int)key].Key);

    public static Settings Parse(string text)
    {
        var settings = new Settings();
        if (text.Length > MostBytes) return settings;
        foreach (var line in text.Split('\n'))
        {
            var at = line.IndexOf('=');
            if (at < 0) continue;
            var (name, value) = (line[..at].Trim(), line[(at + 1)..].Trim());
            if (name == "background" && value is "on" or "off") settings = settings with { Background = value == "on" };
            else if (name == "remember" && value is "on" or "off") settings = settings with { Remember = value == "on" };
            else if (name == "told" && value is "yes" or "no") settings = settings with { Told = value == "yes" };
            else if (name == "hotkey" && Array.FindIndex(Keys, k => k.Saved == value) is var key and >= 0) settings = settings with { HotKey = (HotKey)key };
        }
        return settings;
    }

    public string Write() => $"background={(Background ? "on" : "off")}\nhotkey={Keys[(int)HotKey].Saved}\ntold={(Told ? "yes" : "no")}\nremember={(Remember ? "on" : "off")}\n";

    public static Settings Load(string file) => ReadSmall(file, MostBytes) is { } text ? Parse(text) : new Settings();

    /// <summary>There is such a file, but what it says cannot be told.</summary>
    public static bool Unreadable(string file) => File.Exists(file) && ReadSmall(file, MostBytes) is null;

    /// <summary>The whole of a file of this program, or null when it is missing, unreadable or larger than it can be.</summary>
    internal static string? ReadSmall(string file, int most)
    {
        try
        {
            using var stream = File.OpenRead(file);
            if (stream.Length > most) return null;
            using var reader = new StreamReader(stream, StrictUtf8, detectEncodingFromByteOrderMarks: false);
            return reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    public bool TrySave(string file) => TryWrite(file, Write());

    /// <summary>
    /// Writes a new file next to the old one and then puts it in its place, so that there is never half a file.
    /// The only way this library writes. False when Windows refused.
    /// </summary>
    public static bool TryWrite(string file, string text)
    {
        if (!SafeNames.IsWellFormedUtf16(text)) return false;
        var next = $"{file}.{Guid.NewGuid():N}.tmp";
        var created = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
            using (var stream = new FileStream(next, FileMode.CreateNew, FileAccess.Write))
            {
                created = true;
                stream.Write(StrictUtf8.GetBytes(text));
                stream.Flush(true);
            }
            File.Move(next, file, true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (!created) return false;
            try { File.Delete(next); }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }
}

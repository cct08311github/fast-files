namespace FastFiles.Core;

/// <summary>
/// A window that was raised through UAC would start other programs raised as well, so it starts none (docs/programs.md,
/// "A raised FastFiles"). Folders and everything that stays inside this program work as usual.
/// </summary>
public static class Launching
{
    public const string RaisedReason = "以系統管理員權限執行時不開啟檔案，請改用一般方式啟動 FastFiles";

    public const string NoSettingsReason = "這個視窗沒有可改的設定：指定資料夾開啟，或用系統管理員身分執行時，不讀也不改設定。要改請直接開啟 FastFiles。";

    /// <summary>
    /// Why settings cannot be opened, or null when they can. Only the window that stays has them to change.
    /// </summary>
    public static string? NoSettings(string command, bool stays) => command == "tools.settings" && !stays ? NoSettingsReason : null;

    /// <summary>
    /// What a small program is told, one line each: a folder or a name with a line break or a nul in it could be read
    /// as more lines or as another path, so it is refused.
    /// </summary>
    public static string[] Lines(string folder, IReadOnlyList<string> names)
    {
        if (folder.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0 || names.Any(n => !SafeNames.IsOneName(n) || !SafeNames.IsExact(n)))
            throw new InvalidOperationException();
        return [folder, .. names];
    }

    /// <summary>
    /// Whether running this command starts another program. Opening starts one for a file and none for a folder or "[..]".
    /// </summary>
    public static bool StartsProgram(string command, bool onFile) => command switch
    {
        "file.open" => onFile,
        // The menu of Windows and the measurement run small programs; viewing and editing will.
        "file.menu" or "file.view" or "file.edit" or "tools.measure" => true,
        _ => false,
    };

    /// <summary>Why this may not be done, or null when it may.</summary>
    public static string? Refusal(bool raised, string command, bool onFile) => raised && StartsProgram(command, onFile) ? RaisedReason : null;
}

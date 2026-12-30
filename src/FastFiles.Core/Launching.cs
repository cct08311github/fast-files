namespace FastFiles.Core;

/// <summary>
/// A window that was raised through UAC would start other programs raised as well, so it starts none (docs/programs.md,
/// "A raised FastFiles"). It also refuses to read file contents and private journals.
/// </summary>
public static class Launching
{
    public const string RaisedReason = "以系統管理員權限執行時不開啟檔案，請改用一般方式啟動 FastFiles";

    public const string NoSettingsReason = "這個視窗沒有可改的設定：指定資料夾開啟，或用系統管理員身分執行時，不讀也不改設定。要改請直接開啟 FastFiles。";

    /// <summary>
    /// Why settings cannot be opened, or null when they can. Only the window that stays has them to change.
    /// </summary>
    public static string? NoSettings(string command, bool stays) => command == "tools.settings" && !stays ? NoSettingsReason : null;

    // Bounds of the line protocol, in UTF-16 code units and items. The receiver enforces
    // these while reading, before it can allocate an unbounded line or list.
    internal const int FolderLimit = 32_767, NameLimit = 255;
    public const int MenuLimit = 100_000;

    internal static bool CanSendName(string name) => name.Length <= NameLimit && SafeNames.IsReachable(name);

    /// <summary>Only an ordinary, complete folder which Windows will use as written can leave the pane.</summary>
    public static bool CanSendFolder(string folder)
    {
        if (folder.Length > FolderLimit || !SafeNames.IsWellFormedUtf16(folder)
            || !SafeNames.IsOrdinaryPath(folder) || !SafeNames.IsExactFolder(folder))
            return false;
        var windows = folder.Replace('/', '\\');
        if (windows.StartsWith(@"\\", StringComparison.Ordinal) && windows.Split('\\') is not [_, _, _, { Length: > 0 }, ..])
            return false;
        var path = windows.AsSpan();
        if (path.Length >= 2 && path[1] == ':') path = path[2..];
        if (path.IndexOfAny(":*?\"<>|") >= 0) return false;
        foreach (var c in path)
            if (char.IsControl(c)) return false;
        return true;
    }

    /// <summary>One folder and one name per line. Refuse anything that could arrive as a different path.</summary>
    public static string[] Lines(string folder, IReadOnlyList<string> names)
    {
        if (!CanSendFolder(folder) || names.Count is 0 or > MenuLimit) throw new InvalidOperationException();
        // Check the exact snapshot that will be sent, before the helper can receive even its first line.
        string[] lines = [folder, .. names];
        if (lines.Length is < 2 or > MenuLimit + 1) throw new InvalidOperationException();
        for (var i = 1; i < lines.Length; i++)
            if (!CanSendName(lines[i])) throw new InvalidOperationException();
        return lines;
    }

    /// <summary>
    /// Whether running this command starts another program. Opening starts one for a file and none for a folder or "[..]".
    /// </summary>
    public static bool StartsProgram(string command, bool onFile) => command switch
    {
        "file.open" => onFile,
        "file.menu" or "file.edit" or "tools.measure" => true,
        _ => false,
    };

    public static bool IsFileAction(string command) => command is
        "file.copy" or "file.move" or "file.newfolder" or "file.rename" or "file.batchrename"
        or "file.clipcopy" or "file.cut" or "file.paste" or "file.undo" or "file.restore"
        or "folder.compare" or "folder.sync" or "zip.open" or "zip.create";

    public static bool CanReadJournal(bool visible, bool measuring, bool currentProfile, bool open, bool windows) =>
        visible && !measuring && currentProfile && !open && windows;

    /// <summary>Why this may not be done, or null when it may.</summary>
    public static string? Refusal(bool raised, string command, bool onFile) =>
        raised && (command is "file.view" or "file.compare" or "go.search" or "go.duplicates" or "view.quick" or "tools.journal" or "workspace.manage" || IsFileAction(command) || StartsProgram(command, onFile)) ? RaisedReason : null;
}

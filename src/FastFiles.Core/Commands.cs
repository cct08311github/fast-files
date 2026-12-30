namespace FastFiles.Core;

/// <summary>
/// One thing the program can do. The keys are written like "Ctrl+Shift+F3", with the key names of the screen system.
/// </summary>
public sealed record CommandInfo(string Id, string Name, string Group, string[] Keys, bool NotYet = false);

[Flags]
public enum KeyMods { None = 0, Ctrl = 1, Alt = 2, Shift = 4 }

public readonly record struct KeyChord(KeyMods Mods, string Key)
{
    public static KeyChord? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var parts = text.Split('+', StringSplitOptions.TrimEntries);
        var mods = KeyMods.None;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            var mod = parts[i] switch { "Ctrl" => KeyMods.Ctrl, "Alt" => KeyMods.Alt, "Shift" => KeyMods.Shift, _ => KeyMods.None };
            if (mod == KeyMods.None || (mods & mod) != 0) return null;
            mods |= mod;
        }
        var key = parts[^1];
        return key.Length == 0 || key is "Ctrl" or "Alt" or "Shift" ? null : new KeyChord(mods, key);
    }

    public bool IsNumberPad => Key is "Add" or "Subtract" or "Multiply" or "Divide" or "Decimal" or "Separator"
        || Key.StartsWith("NumPad", StringComparison.Ordinal);

    /// <summary>True when pressing it would type into the filter box, so it must never be a command.</summary>
    public bool Types => (Mods & (KeyMods.Ctrl | KeyMods.Alt)) == 0
        && (Key.Length == 1 || Key.StartsWith("Oem", StringComparison.Ordinal)
            || Key.Length == 2 && Key[0] == 'D' && char.IsAsciiDigit(Key[1])
            || Key.StartsWith("NumPad", StringComparison.Ordinal) || Key is "Decimal" or "Separator");

    /// <summary>A key that edits the text of the filter box: while the box has text, it stays with the box.</summary>
    public bool GivesWayToText => Mods == KeyMods.None && Key is "Back" or "Delete" or "Space" || Mods == KeyMods.Ctrl && Key is "A" or "C" or "V" or "X" or "Z";

    /// <summary>As the user reads it.</summary>
    public string Shown
    {
        get
        {
            var key = Key switch
            {
                "Add" => "Num +", "Subtract" => "Num -", "Multiply" => "Num *", "Divide" => "Num /", "OemPlus" => "=", "OemMinus" => "-",
                "Back" => "Backspace", "Return" => "Enter", "Space" => "空白鍵", "Down" => "↓", "OemPipe" or "OemBackslash" => "\\", "Apps" => "選單鍵", "Left" => "←", "Right" => "→", "Up" => "↑", _ => Key,
            };
            return ((Mods & KeyMods.Ctrl) != 0 ? "Ctrl+" : "") + ((Mods & KeyMods.Alt) != 0 ? "Alt+" : "") + ((Mods & KeyMods.Shift) != 0 ? "Shift+" : "") + key;
        }
    }
}

/// <summary>Every command, once. Keyboard, menus, the bars and Ctrl K all come from this list.</summary>
public static class Commands
{
    public static readonly string[] Groups = ["檔案", "選取", "前往", "頁籤", "顯示", "工具"];

    private static CommandInfo C(string id, string name, string group, params string[] keys) => new(id, name, group, keys);
    private static CommandInfo Later(string id, string name, params string[] keys) => new(id, name, "檔案", keys, NotYet: true);

    public static readonly CommandInfo[] All =
    [
        C("file.open", "開啟", "檔案", "Enter"),
        C("file.view", "檢視", "檔案", "F3"),
        C("file.compare", "比對兩個檔案的內容", "檔案"),
        C("folder.compare", "比對兩側資料夾", "檔案", "Shift+F2"),
        C("folder.sync", "同步兩側資料夾", "檔案"),
        C("zip.open", "查看與解壓縮 ZIP", "檔案"),
        C("zip.create", "建立 ZIP", "檔案"),
        Later("file.edit", "編輯", "F4"),
        C("file.copy", "複製", "檔案", "F5"),
        C("file.move", "移動", "檔案", "F6"),
        C("file.newfolder", "新資料夾", "檔案", "F7"),
        Later("file.delete", "刪除", "F8", "Delete"),
        C("file.rename", "改名", "檔案", "F2", "Shift+F6"),
        C("file.batchrename", "批次改名", "檔案", "Ctrl+M"),
        C("file.clipcopy", "複製檔案到剪貼簿", "檔案", "Ctrl+C"),
        C("file.cut", "剪下檔案", "檔案", "Ctrl+X"),
        C("file.paste", "貼上檔案", "檔案", "Ctrl+V"),
        C("file.undo", "復原檔案操作", "檔案", "Ctrl+Z"),
        C("file.restore", "還原保留的資料夾", "檔案"),
        C("file.menu", "Windows 右鍵選單", "檔案", "Apps", "Shift+F10"),
        C("app.quit", "完全結束", "檔案"),

        C("select.toggle", "選取或取消這一項，移到下一項", "選取", "Insert"),
        C("select.space", "選取或取消這一項", "選取", "Space"),
        C("select.pattern", "依條件選取", "選取", "Add", "Ctrl+OemPlus"),
        C("select.unpattern", "依條件取消選取", "選取", "Subtract", "Ctrl+OemMinus"),
        C("select.all", "全部選取", "選取", "Ctrl+A", "Ctrl+Add"),
        C("select.none", "全部取消", "選取", "Ctrl+Shift+A", "Ctrl+Subtract"),
        C("select.invert", "反向選取", "選取", "Multiply", "Ctrl+Shift+I"),
        C("select.ext", "選取相同副檔名", "選取", "Alt+Add", "Alt+OemPlus"),
        C("select.stack", "選取這一疊的全部版本", "選取", "Ctrl+Shift+G"),
        C("select.restore", "還原上一次的選取", "選取", "Divide", "Ctrl+Shift+R"),
        C("select.save", "記住目前選取", "選取", "Ctrl+Shift+S"),
        C("select.recall", "取回記住的選取", "選取", "Ctrl+Shift+E"),
        C("copy.names", "複製檔名", "選取", "Ctrl+Shift+C"),
        C("copy.paths", "複製含路徑檔名", "選取", "Ctrl+Shift+X"),
        C("copy.details", "複製詳細資料", "選取", "Ctrl+Shift+D"),

        C("go.up", "上一層", "前往", "Back", "Alt+Up", "Ctrl+PageUp"),
        C("go.into", "進入游標所在資料夾", "前往", "Ctrl+PageDown"),
        C("go.root", "到最上層", "前往", "Ctrl+OemPipe", "Ctrl+OemBackslash"),
        C("go.history", "最近去過的資料夾", "前往", "Alt+Down"),
        C("go.back", "上一頁", "前往", "Alt+Left"),
        C("go.forward", "下一頁", "前往", "Alt+Right"),
        C("go.refresh", "重新讀取", "前往", "Ctrl+R"),
        C("go.find", "前往路徑、找檔案或指令", "前往", "Ctrl+K", "Ctrl+Shift+P"),
        C("go.search", "搜尋檔案名稱與內容", "前往", "Alt+F7"),
        C("go.duplicates", "找重複檔案", "前往"),
        C("go.desktop", "桌面", "前往"),
        C("go.documents", "文件", "前往"),
        C("go.downloads", "下載", "前往"),
        C("go.home", "使用者資料夾", "前往"),
        C("drive.left", "左窗格磁碟機", "前往", "Alt+F1"),
        C("drive.right", "右窗格磁碟機", "前往", "Alt+F2"),

        C("tab.new", "新頁籤", "頁籤", "Ctrl+T"),
        C("tab.close", "關閉頁籤", "頁籤", "Ctrl+W"),
        C("tab.next", "下一個頁籤", "頁籤", "Ctrl+Tab"),
        C("tab.previous", "上一個頁籤", "頁籤", "Ctrl+Shift+Tab"),
        C("tab.lock", "鎖定或解除頁籤", "頁籤", "Ctrl+Shift+L"),

        C("view.quick", "切換快速預覽", "顯示", "Ctrl+Q"),
        C("view.brief", "簡短清單", "顯示", "Ctrl+F1"),
        C("view.full", "完整清單", "顯示", "Ctrl+F2"),
        C("sort.name", "依名稱排序", "顯示", "Ctrl+F3"),
        C("sort.ext", "依副檔名排序", "顯示", "Ctrl+F4"),
        C("sort.date", "依日期排序", "顯示", "Ctrl+F5"),
        C("sort.size", "依大小排序", "顯示", "Ctrl+F6"),
        C("sort.none", "不排序", "顯示", "Ctrl+F7"),
        C("sort.reverse", "反向排序", "顯示", "Ctrl+Shift+F3"),
        C("show.all", "顯示全部", "顯示", "Ctrl+F10"),
        C("show.programs", "只顯示程式", "顯示", "Ctrl+F11"),
        C("show.custom", "自訂篩選", "顯示", "Ctrl+F12"),
        C("show.selected", "只顯示已選取", "顯示", "Ctrl+Shift+F12"),
        C("view.stack", "展開或收合版本（→／←）", "顯示"),
        C("view.attributes", "顯示或隱藏屬性欄", "顯示"),
        C("view.bar", "顯示或隱藏下方按鍵列", "顯示"),
        C("view.columns", "重設欄寬", "顯示"),
        C("view.rows", "緊密或寬鬆行高", "顯示", "Ctrl+Shift+H"),
        C("view.stacked", "左右或上下排列", "顯示", "Ctrl+Shift+V"),
        C("view.theme", "淺色、深色或跟隨系統", "顯示"),

        C("pane.switch", "換到另一個窗格", "工具", "Tab"),
        C("pane.swap", "左右窗格互換", "工具", "Ctrl+U"),
        C("pane.same", "另一窗格顯示相同資料夾", "工具", "Ctrl+Shift+U"),
        C("workspace.manage", "儲存與切換工作區", "工具"),
        C("tools.settings", "設定", "工具"),
        C("tools.journal", "操作紀錄", "工具"),
        C("tools.measure", "測量這個資料夾", "工具"),
    ];
}

/// <summary>Which command each key runs. Changed keys replace all keys of that command.</summary>
public sealed class Keymap
{
    private readonly Dictionary<KeyChord, CommandInfo> _commands = [];
    private readonly Dictionary<string, KeyChord[]> _keys = [];

    public Keymap(IReadOnlyDictionary<string, string[]>? changed = null)
    {
        var conflicts = new List<(KeyChord, string, string)>();
        foreach (var command in Commands.All)
        {
            var texts = changed is not null && changed.TryGetValue(command.Id, out var own) ? own ?? [] : command.Keys;
            var chords = new List<KeyChord>();
            foreach (var text in texts)
            {
                if (KeyChord.Parse(text) is not { } chord || chord.Types) continue;
                // The first command keeps a key; the settings can show what else wanted it.
                if (_commands.TryGetValue(chord, out var taken))
                {
                    if (taken != command) conflicts.Add((chord, taken.Id, command.Id));
                    continue;
                }
                _commands.Add(chord, command);
                chords.Add(chord);
            }
            _keys[command.Id] = [.. chords];
        }
        Conflicts = conflicts;
    }

    public IReadOnlyList<(KeyChord Chord, string Kept, string Refused)> Conflicts { get; }

    public CommandInfo? Find(KeyChord chord) => _commands.GetValueOrDefault(chord);

    public KeyChord[] KeysOf(string id) => _keys.GetValueOrDefault(id) ?? [];

    /// <summary>The key to print beside a command: one that every keyboard has, when there is one.</summary>
    public string Label(string id)
    {
        var keys = KeysOf(id);
        foreach (var key in keys) if (!key.IsNumberPad) return key.Shown;
        return keys.Length > 0 ? keys[0].Shown : "";
    }
}

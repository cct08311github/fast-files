using System.Text;
using FastFiles.Core;
using FastFiles.Core.Archives;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>
/// The words of the archive windows. For display only; every name of an archive or a disk goes through here before it
/// is drawn. An enum value without words of its own throws, so that a test finds it before a user reads a wrong one.
/// </summary>
internal static class ZipText
{
    internal const string Replaced = "部分字元已替換顯示，請核對原始名稱。";
    internal const string NoOverwrite = "不會覆寫任何既有項目。";
    internal const string OpenFirst = "先解壓縮才能開啟。";
    internal const string AncestorChecked = "上層資料夾已勾選。若要單獨選取，請先取消上層資料夾的勾選。";
    internal const string NothingToUnpack = "沒有可處理的項目。";
    internal const string CodingClears = "改用其他編碼會清除勾選。";
    internal const string Kept = "只保存內容、名稱與修改時間；不保存權限與附加資料。";
    internal const string SourceKept = "來源不會變更。";
    internal const string PackScope = "列完清單後新增的項目不會放進 ZIP。";
    internal const string ZoneNotKept = "ZIP 所在的磁碟區無法保存網路來源標記，解出的檔案不會帶有標記。";
    private const string Journal = "操作紀錄寫入失敗，紀錄可能不完整。";
    private const string Encrypted = "用 EFS 加密的檔案不放進 ZIP，否則內容會變成沒有加密。";
    private const string LocalOnly = "只支援本機固定磁碟的 NTFS。";
    // A name of an archive can be thousands of characters long, and a path of them far longer.
    private const int LongestShown = 600;

    /// <summary>A name or a path as it may be drawn and read aloud, without its middle when it is very long.</summary>
    internal static string Name(string name) => Name(name, out _);

    private static string Name(string name, out bool changed)
    {
        var shown = FolderDifferences.Shown(name);
        changed = shown != name;
        return shown.Length <= LongestShown ? shown : SafeNames.Shortened(shown, LongestShown / 2, LongestShown / 3);
    }

    private static bool Changed(string name) => FolderDifferences.Shown(name) != name;

    // Keep the warning outside the path, on the same line even in a destination picker.
    private static string Place(string path, bool quoted = false)
    {
        var shown = Name(path, out var changed);
        var text = quoted ? $"「{shown}」" : shown;
        return changed ? text + "　" + Replaced : text;
    }

    private static string Quoted(string path) => Place(path, quoted: true);

    private static string Code(int error) => error == 0 ? "" : $"（代碼 0x{error:X8}）";

    internal static string? ChoiceProblem(Choice choice, bool opening)
    {
        if (choice.Items.Length == 0 && choice.SaysLeftOut is { } hidden) return hidden;
        if (opening) return choice.Items is [{ IsFolder: false }] ? null : "請先選取一個 ZIP 檔案。";
        return choice.Items.Length == 0 ? "請先選取項目。" : null;
    }

    internal static string Found(int items) => $"已找到 {items:N0} 個項目";

    internal static string Problem(ZipProblem problem) => problem switch
    {
        ZipProblem.None => "無法開啟這個 ZIP。",
        ZipProblem.NotZip => "這個檔案不是 ZIP。",
        ZipProblem.Damaged => "ZIP 已損壞，無法讀取。",
        ZipProblem.Ambiguous => "ZIP 有兩種以上的讀法，為了安全不開啟。",
        ZipProblem.Split => "這是分割的 ZIP，目前不支援。",
        ZipProblem.TooMany => "項目太多，超過可處理的上限。",
        ZipProblem.DirectoryTooLarge => "ZIP 的目錄太大，超過可處理的上限。",
        ZipProblem.TooDeep => "資料夾層數太深，超過可處理的上限。",
        ZipProblem.Overlapping => "ZIP 裡的項目互相重疊，為了安全不開啟。",
        _ => throw new ArgumentOutOfRangeException(nameof(problem)),
    };

    internal static string Refusal(ZipRefusal refusal) => refusal switch
    {
        ZipRefusal.None => "可以解壓縮。",
        ZipRefusal.Encrypted => "有密碼，目前不支援，請用已安裝的壓縮軟體。",
        ZipRefusal.Method => "壓縮方法不支援。",
        ZipRefusal.Inconsistent => "ZIP 裡的兩份資料不一致，不處理。",
        ZipRefusal.Special => "連結或特殊檔案，不處理。",
        ZipRefusal.Undecodable => "名稱無法解讀，不處理。",
        ZipRefusal.Name => "名稱無法在 Windows 上使用，不處理。",
        ZipRefusal.SameName => "與其他項目的名稱相同或只差大小寫，都不處理。",
        ZipRefusal.FileAndFolder => "同一個名稱既是檔案又是資料夾，不處理。",
        _ => throw new ArgumentOutOfRangeException(nameof(refusal)),
    };

    internal static string Fault(ZipFault fault) => fault switch
    {
        ZipFault.None => "沒有發現內容錯誤。",
        ZipFault.HeadersDiffer => "項目的兩份標頭不一致。",
        ZipFault.Size => "內容大小與宣告的不同。",
        ZipFault.Crc => "內容核對碼（CRC）不符。",
        ZipFault.Data => "壓縮資料已損壞。",
        ZipFault.Surplus => "壓縮資料後面有多餘的內容。",
        ZipFault.Descriptor => "資料後面的紀錄不一致。",
        _ => throw new ArgumentOutOfRangeException(nameof(fault)),
    };

    internal static string OpenFailed(ArchiveOpening opening) => opening.Reason == Reason.None
        ? Problem(opening.Problem)
        : "無法開啟 ZIP。" + OperationText.ReasonText(opening.Reason) + Code(opening.WindowsError);

    internal static string Coding(ZipNameCoding coding) => coding switch
    {
        ZipNameCoding.Automatic => "自動",
        ZipNameCoding.Oem => "系統預設（OEM）",
        ZipNameCoding.Big5 => "Big5",
        ZipNameCoding.Gbk => "GBK",
        ZipNameCoding.ShiftJis => "Shift-JIS",
        ZipNameCoding.Utf8 => "UTF-8",
        _ => throw new ArgumentOutOfRangeException(nameof(coding)),
    };

    /// <summary>A choice of the list of codings; the automatic one says what it took, where that is what is shown.</summary>
    internal static string Choice(ZipNameCoding coding, ZipNameCoding wanted, ZipNameCoding used) =>
        coding == ZipNameCoding.Automatic && wanted == coding ? $"自動（{Coding(used)}）" : Coding(coding);

    internal static string CodingFailed(ZipNameCoding coding, string? problem) =>
        $"無法改用 {Coding(coding)}。{problem}已保留原本的編碼和勾選。";

    internal static string Sort(ZipSort order) => order switch
    {
        ZipSort.Name => "名稱",
        ZipSort.Size => "大小",
        ZipSort.Time => "時間",
        _ => throw new ArgumentOutOfRangeException(nameof(order)),
    };

    /// <summary>What the first column of a row shows.</summary>
    internal static string Mark(ZipMark mark) => mark switch
    {
        ZipMark.None => "",
        ZipMark.Checked => "已勾選",
        ZipMark.Covered => "上層勾選",
        ZipMark.Partial => "部分勾選",
        ZipMark.Refused => "不處理",
        _ => throw new ArgumentOutOfRangeException(nameof(mark)),
    };

    internal static bool Disguised(ZipNode node) => !node.IsFolder && SafeNames.IsDisguised(node.Name);

    /// <summary>The name of a row, with the note of a program dressed as a document.</summary>
    internal static string RowName(ZipNode node) => Name(node.Name) + (Disguised(node) ? SafeNames.DisguisedNote : "");

    private static string Time(ZipNode node) => FolderDifferences.Time(node.ModifiedUtc);

    /// <summary>A row as it is read aloud.</summary>
    internal static string Row(ZipNode node, ZipMark mark, Func<long, string> size)
    {
        var line = new StringBuilder();
        if (Mark(mark) is { Length: > 0 } said) line.Append(said).Append('　');
        line.Append(node.IsFolder ? "資料夾" : "檔案").Append('　').Append(RowName(node)).Append('　').Append(size(node.Size))
            .Append("　修改時間 ").Append(Time(node));
        if (node.Refusal != ZipRefusal.None) line.Append('　').Append(Refusal(node.Refusal));
        return line.ToString();
    }

    /// <summary>What is said below the list about the row that the cursor is on.</summary>
    internal static string Detail(ZipNode node)
    {
        var text = new StringBuilder(RowName(node));
        if (!node.CanExtract) text.Append('\n').Append(Refusal(node.Refusal));
        // A folder can be unpacked although its own entry cannot be used.
        else if (node.Refusal != ZipRefusal.None) text.Append("\n資料夾本身的紀錄：").Append(Refusal(node.Refusal));
        if (Changed(node.Name)) text.Append('\n').Append(Replaced);
        return text.ToString();
    }

    // The source pane's hidden marks are separate from any checks made inside the ZIP.
    internal static string Summary(ZipView view, Func<long, string> size, string? sourceLeftOut = null) =>
        (view.Files == 0 && view.CanUnpack ? "只有資料夾可以解壓縮" : $"{view.Files:N0} 個檔案，展開後 {size(view.Bytes)}")
        + (view.LeftOut > 0 ? $"，{view.LeftOut:N0} 個項目不處理" : "")
        + (sourceLeftOut is null ? "" : "。來源窗格" + sourceLeftOut);

    internal static string CurrentPath(string path) => path.Length == 0 ? "ZIP 的最上層" : "ZIP 裡的 " + Place(path);

    internal static string Checked(ZipView view, Func<long, string> size)
    {
        if (!view.HasChecks) return "";
        var (files, bytes) = view.SelectedTotals;
        // A checked file always counts, even when it has no bytes. With no files, every check is a folder.
        return (files == 0 ? $"已勾選 {view.CheckedCount:N0} 個資料夾，沒有可解出的檔案" : $"已勾選 {files:N0} 個檔案，{size(bytes)}")
            + (view.HasHiddenChecks ? "，也會解壓縮目前未顯示的勾選項目。" : "");
    }

    internal static string Destination(bool other, bool stacked, string folder) =>
        (stacked ? other ? "另一個窗格" : "目前的窗格" : other ? "另一側" : "這一側") + "　" + Place(folder);

    // A path that ends as a program dressed as a document, said as in the file list.
    private static string Item(string path, bool isFolder = false)
    {
        var shown = Name(path, out var changed);
        var note = !isFolder && SafeNames.IsDisguised(path) ? SafeNames.DisguisedNote : "";
        return $"「{shown}」" + note + (changed ? "\n" + Replaced : "");
    }

    internal static string LeftOutItem(ZipLeftOut left) => Refusal(left.Why) + "\n" + Item(left.Name);

    // Unpacking: the question before.

    private static string Join(string folder, string name) => folder.TrimEnd('\\') + '\\' + name;

    internal static string Source(ExtractPlan plan) => "來源　" + Place(Join(plan.Archive.Folder.FinalPath, plan.Archive.Name));

    internal static string NewFolder(ExtractPlan plan) => "新資料夾　" + Place(Join(plan.DisplayFolder ?? plan.TargetPath, plan.Name));

    internal static string Amount(ExtractPlan plan, Func<long, string> size) =>
        (plan is { Refused: Reason.None, Files: 0, Folders: 0 } ? $"只建立新資料夾，0 個檔案，展開後 {size(plan.Bytes)}"
            : $"{plan.Files:N0} 個檔案、{plan.Folders:N0} 個資料夾，展開後 {size(plan.Bytes)}")
        + (plan.LeftOut.Count > 0 ? $"\n{plan.LeftOut.Count:N0} 個項目不處理。" : "");

    internal static string LongPaths(int count) => $"{count:N0} 個項目的完整路徑超過 259 個字元，許多程式打不開。";

    internal static string Refused(ExtractPlan plan, Func<long, string> size) => "無法解壓縮。" + plan.Refused switch
    {
        Reason.NothingSelected => NothingToUnpack,
        Reason.NotSupported => "目的地" + LocalOnly,
        Reason.DiskFull => $"磁碟空間不足：需要 {size(plan.Bytes)}，可用 {size(plan.Free)}。",
        var reason => OperationText.ReasonText(reason),
    } + Code(plan.WindowsError);

    internal static string Expands(long compressed, long bytes, Func<long, string> size) =>
        $"壓縮大小只有 {size(compressed)}，展開後是 {size(bytes)}。\n這可能是刻意用小檔案塞滿磁碟，不確定來源時請取消。";

    // Unpacking: what came of it.

    private static bool Whole(ExtractResult result) => result.Failures.Count == 0;

    private static string ReasonText(Reason reason, int error, bool notRenamed) =>
        notRenamed && (reason == Reason.InUse || reason == Reason.SystemError
            && (error == 5 || (uint)error is NtStatus.AccessDenied or NtStatus.CannotDelete))
            ? "無法改名。請關閉正在使用這些項目的程式，並確認有改名權限。"
            : OperationText.ReasonText(reason);

    internal static string Title(ExtractResult result) => result.Outcome switch
    {
        // Never "done" while something is missing, whatever the engine says.
        ExtractOutcome.Complete => !Whole(result) ? "解壓縮未完成"
            : result.LeftOut.Count > 0 ? "解壓縮完成，有項目未處理" : "解壓縮完成",
        ExtractOutcome.Partial => "解壓縮未完成",
        ExtractOutcome.NotRenamed => Whole(result) ? "已解壓縮，但無法改名" : "解壓縮未完成，也無法改名",
        ExtractOutcome.Cancelled when result.Left is not null => "已取消解壓縮，請核對暫存資料夾",
        ExtractOutcome.Failed when result.Left is not null => "解壓縮未完成，請核對暫存資料夾",
        ExtractOutcome.Cancelled => "已取消解壓縮",
        ExtractOutcome.Refused or ExtractOutcome.Failed => "未解壓縮",
        ExtractOutcome.Unknown => "結果無法確認",
        _ => throw new ArgumentOutOfRangeException(nameof(result)),
    };

    internal static bool Warns(ExtractResult result) => result.Outcome != ExtractOutcome.Complete || !Whole(result)
        || result.LeftOut.Count > 0 || result.NotRecorded || result.Left is not null;

    internal static string Summary(ExtractPlan plan, ExtractResult result, Func<long, string> size)
    {
        var text = new StringBuilder();
        void Add(string line) => text.Append(text.Length > 0 ? "\n" : "").Append(line);
        var made = result.Outcome is ExtractOutcome.Complete or ExtractOutcome.Partial or ExtractOutcome.NotRenamed;
        if (plan.Files == 0 && result is { Outcome: ExtractOutcome.Complete, Location: not null, Files: 0 } && Whole(result))
            Add("已建立資料夾，沒有解出檔案。");
        else if (made) Add($"已解出 {result.Files:N0} 個檔案，{size(result.Bytes)}");
        var unverified = result.Failures.Count(f => f.Verification);
        var missing = result.Failures.Count - unverified;
        if (missing > 0) Add($"{missing:N0} 個項目沒有解出。");
        if (unverified > 0) Add($"{unverified:N0} 個項目無法核對。");
        if (result.LeftOut.Count > 0) Add($"{result.LeftOut.Count:N0} 個項目沒有處理。");
        if (result.Reason != Reason.None && result.Outcome != ExtractOutcome.Cancelled)
            Add("原因：" + (result.Reason == Reason.NotSupported ? "目的地" + LocalOnly
                : ReasonText(result.Reason, result.WindowsError, result.Outcome == ExtractOutcome.NotRenamed)) + Code(result.WindowsError));
        if (result.Location is { } location) Add("位置　" + Quoted(location));
        if (result.Outcome == ExtractOutcome.Unknown)
        {
            Add("目的地資料夾　" + Quoted(plan.TargetPath));
            Add("新資料夾可能已經改名，請先核對實際內容，勿直接重做。");
        }
        if (result.Left is { } left)
            Add((result.Outcome == ExtractOutcome.NotRenamed ? "暫存資料夾留在" : "暫存資料夾可能留在") + Quoted(left));
        else if (result.Location is null && result.Outcome != ExtractOutcome.Unknown)
        {
            Add("目的地資料夾　" + Quoted(plan.TargetPath));
            Add("沒有留下新資料夾。");
        }
        if (result.NotRecorded && result.Reason != Reason.JournalFailed) Add(Journal);
        return text.ToString();
    }

    internal static string Failure(ExtractFailure failure)
    {
        var why = failure.Fault != ZipFault.None ? Fault(failure.Fault)
            : OperationText.ReasonText(failure.Reason) + Code(failure.WindowsError);
        var action = failure.Verification ? "無法核對" : "沒有解出";
        return $"{action}{(failure.IsFolder ? "資料夾" : "檔案")}。{why}\n{Item(failure.Path, failure.IsFolder)}";
    }

    // Packing.

    /// <summary>The name that is offered: of the only item, else of the folder they are in.</summary>
    internal static string DefaultName(string folder, IReadOnlyList<SelectedItem> items)
    {
        string stem;
        if (items is [var only])
            stem = (only.Attributes & FileAttributes.Directory) != 0 || SafeNames.EndingOf(only.Name).Length == only.Name.Length
                ? only.Name : only.Name[..^SafeNames.EndingOf(only.Name).Length];
        else stem = folder.TrimEnd('\\', '/') is var path ? path[(path.LastIndexOfAny(['\\', '/']) + 1)..] : "";
        var name = ArchiveName(stem);
        // What cannot be drawn as it is does not go into a box.
        return NameProblem(stem) is null && NameProblem(name) is null ? name : "壓縮檔.zip";
    }

    internal static string ArchiveName(string typed) =>
        typed.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? typed : typed + ".zip";

    /// <summary>Why what was typed cannot be the name of the archive, or null.</summary>
    internal static string? NameProblem(string typed)
    {
        // Appending the extension must not hide a trailing dot or space in the requested name.
        var stem = typed.AsSpan();
        if (stem.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) stem = stem[..^4];
        if (stem.IsWhiteSpace()) return "請輸入名稱。";
        if (stem[^1] == '.' || char.IsWhiteSpace(stem[^1])) return "名稱不能以點號或空白結尾。";
        var name = ArchiveName(typed);
        if (name.Length > 255) return "名稱太長。";
        return SafeNames.IsNewName(name) && !Changed(name) ? null
            : "這個名稱無法使用。不可包含 \\ / : * ? \" < > | 或看不見的字元，也不可以是裝置名稱。";
    }

    internal static string Sources(PackPlan plan) => "來源資料夾　" + Place(plan.Items.Folder);

    internal static string Target(PackPlan plan) => "ZIP　" + Place(Join(plan.TargetPath, plan.Name));

    internal static string Amount(PackPlan plan, Func<long, string> size) =>
        $"{plan.Files:N0} 個檔案、{plan.Folders:N0} 個資料夾，共 {size(plan.Bytes)}";

    internal static string NotPacked(int count) => $"有 {count:N0} 個項目不會放進 ZIP";

    internal static string Unextractable(int count) =>
        $"有 {count:N0} 個項目的名稱或上層資料夾名稱不適用，FastFiles 無法解出這些項目。請保留來源。";

    private static string Why(Reason reason) => reason switch
    {
        Reason.NotSupported => Encrypted,
        Reason.IncompleteListing => "資料夾無法完整讀取，請核對權限或稍後再試。",
        Reason.InvalidName => "名稱無法可靠指定。",
        _ => OperationText.ReasonText(reason),
    };

    internal static string NotPackedItem(PackLeftOut left) => Why(left.Why) + "\n" + Item(left.Path, left.IsFolder);

    internal static string Refused(PackPlan plan) => "無法建立 ZIP。" + plan.Refused switch
    {
        Reason.NothingSelected => "沒有可放進 ZIP 的項目。",
        Reason.NameTaken => "名稱已被占用，請換一個名稱。",
        // With an item named, a limit of the format or of our own reading was passed.
        Reason.NotSupported when plan.Problem is { } item =>
            "超過 ZIP 可處理的上限（項目數、名稱長度或資料夾層數），出現在" + Quoted(item),
        Reason.NotSupported => "來源與目的地" + LocalOnly,
        var reason => OperationText.ReasonText(reason),
    } + Code(plan.WindowsError);

    private static bool Whole(PackPlan plan) => plan.LeftOut.Count == 0 && plan.Items.SaysLeftOut is null;

    internal static string Title(PackPlan plan, PackResult result) => result.Outcome switch
    {
        PackOutcome.Complete => Whole(plan) ? "已建立 ZIP" : "已建立 ZIP，有項目未放入",
        PackOutcome.NotRenamed => "已建立，但無法改名",
        PackOutcome.Cancelled when result.Left is not null => "已取消建立 ZIP，請核對暫存檔",
        PackOutcome.Refused or PackOutcome.Failed when result.Left is not null => "建立 ZIP 失敗，請核對暫存檔",
        PackOutcome.Cancelled => "已取消，沒有建立 ZIP",
        PackOutcome.Refused or PackOutcome.Failed => "未建立 ZIP",
        PackOutcome.Unknown => "結果無法確認",
        _ => throw new ArgumentOutOfRangeException(nameof(result)),
    };

    internal static bool Warns(PackPlan plan, PackResult result) => result.Outcome != PackOutcome.Complete || !Whole(plan)
        || result.NotRecorded || result.Left is not null || plan.Unextractable > 0;

    internal static string Summary(PackPlan plan, PackResult result, Func<long, string> size)
    {
        var text = new StringBuilder();
        void Add(string line) => text.Append(text.Length > 0 ? "\n" : "").Append(line);
        var made = result.Outcome is PackOutcome.Complete or PackOutcome.NotRenamed;
        if (made) Add($"放入 {result.Files:N0} 個檔案，原大小 {size(result.Bytes)}，ZIP 大小 {size(result.Size)}");
        if (made && plan.Unextractable > 0) Add(Unextractable(plan.Unextractable));
        if (plan.LeftOut.Count > 0) Add($"{plan.LeftOut.Count:N0} 個項目沒有放進 ZIP。");
        if (plan.Items.SaysLeftOut is { } hidden) Add(hidden);
        if (result.Reason != Reason.None && result.Outcome != PackOutcome.Cancelled)
            Add("原因：" + (result.Reason == Reason.NotSupported
                ? result.Item is null ? "來源與目的地" + LocalOnly : Encrypted
                : ReasonText(result.Reason, result.WindowsError, result.Outcome == PackOutcome.NotRenamed)) + Code(result.WindowsError));
        if (result.Item is { } item) Add("出問題的項目　" + Quoted(item));
        if (result.Location is { } location) Add("位置　" + Quoted(location));
        else
        {
            Add("目的地資料夾　" + Quoted(plan.TargetPath));
            if (result.Outcome == PackOutcome.Unknown) Add("ZIP 可能已經改名，請先核對實際內容，勿直接重做。");
        }
        if (result.Left is { } left)
            Add((result.Outcome == PackOutcome.NotRenamed ? "完整的 ZIP 目前名稱是" : "暫存檔可能留在") + Quoted(left));
        if (result.NotRecorded && result.Reason != Reason.JournalFailed) Add(Journal);
        return text.ToString();
    }
}

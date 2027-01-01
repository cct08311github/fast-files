using System.Text;
using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>
/// The words of folder synchronisation. For display only. An enum value without words of its own throws, so that a
/// test finds it before a user reads a wrong one.
/// </summary>
internal static class SyncText
{
    internal const string Cancelled = "已取消掃描，沒有變更任何檔案。";
    internal const string Incomplete = "清單不完整：已到掃描上限，沒看到的部分不會處理。";
    private const string Replaced = "部分字元已替換顯示，請核對原始名稱。";

    internal static string Refusal(SyncRefusal refusal) => refusal switch
    {
        SyncRefusal.None => "無法掃描這兩個資料夾。沒有變更任何檔案。",
        SyncRefusal.Unreadable => "無法讀取資料夾。沒有變更任何檔案。",
        SyncRefusal.NotLocalNtfs => "只支援本機固定磁碟的 NTFS，且路徑不可經過連結或 subst。",
        SyncRefusal.SameFolder => "兩側是同一個資料夾。",
        SyncRefusal.Nested => "其中一個資料夾在另一個裡面。",
        SyncRefusal.ClonedVolumes => "兩個磁碟編號相同，無法分辨。",
        SyncRefusal.RestoreFailed => "無法確認已還原檔案讀取設定，掃描已停止。沒有變更任何檔案。",
        _ => throw new ArgumentOutOfRangeException(nameof(refusal)),
    };

    internal static string Kind(SyncKind kind) => kind switch
    {
        SyncKind.Unverified => "無法核對",
        SyncKind.CreateFolder => "建立資料夾",
        SyncKind.Add => "新增",
        SyncKind.Replace => "覆寫",
        SyncKind.OnlyInTarget => "只在目的地",
        SyncKind.Different => "內容不同",
        SyncKind.NotReplaceable => "不支援覆寫",
        SyncKind.SameFile => "同一個檔案",
        SyncKind.CaseConflict => "大小寫不同",
        SyncKind.TypeConflict => "類型不同",
        SyncKind.Ambiguous => "名稱重複",
        SyncKind.Unsupported => "不支援",
        SyncKind.NameNotCreatable => "名稱無法建立",
        SyncKind.Unreadable => "讀不到",
        SyncKind.ChangedWhileReading => "掃描中已變更",
        SyncKind.TooDeep => "層數太深",
        SyncKind.Temporary => "暫存檔",
        SyncKind.SystemFolder => "系統資料夾",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    internal static string Why(SyncKind kind, Reason whyNot) => kind switch
    {
        SyncKind.Unverified => "無法核對內容或讀取這個資料夾，不處理。",
        SyncKind.CreateFolder => "目的地沒有這個資料夾，勾選後建立。",
        SyncKind.Add => "目的地沒有這個檔案，勾選後複製過去。",
        SyncKind.Replace => "內容不同，勾選後覆寫目的檔。原內容不能復原。",
        SyncKind.OnlyInTarget => "只列出，不會刪除或變更。",
        SyncKind.Different => "兩側內容不同。兩側補齊不覆寫，只列出。",
        SyncKind.NotReplaceable => "內容不同，但無法覆寫。" + OperationText.ReasonText(whyNot),
        SyncKind.SameFile => "兩側是同一個檔案，不處理。",
        SyncKind.CaseConflict => "兩側名稱只有大小寫不同，不處理。",
        SyncKind.TypeConflict => "一側是檔案，另一側是資料夾，不處理。",
        SyncKind.Ambiguous => "有只差大小寫或重複的名稱，無法判斷對應項目。",
        SyncKind.Unsupported => "連結、掛載點、雲端、離線或無法可靠指定的項目，不處理也不進入。",
        SyncKind.NameNotCreatable => "這個名稱無法在目的地建立，連同以下的內容都不處理。",
        SyncKind.Unreadable => "讀不到這個資料夾，連同以下的內容都不處理。",
        SyncKind.ChangedWhileReading => "掃描時項目已變更，不處理。請重新掃描。",
        SyncKind.TooDeep => "超過可掃描的資料夾層數，以下的內容沒有看。",
        SyncKind.Temporary => "FastFiles 的暫存檔名，不處理。",
        SyncKind.SystemFolder => "Windows 的系統資料夾，不處理。",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>The files that were not listed because they are the same.</summary>
    internal static string Same(SyncScan scan) =>
        $"相同 {scan.Same:N0} 個；大小與時間相同、未讀內容 {scan.SameTime:N0} 個。";

    internal static string Nothing(SyncScan scan) => scan.State == SyncState.Limited
        ? "掃描到的部分沒有需要同步的項目。" + Same(scan) + Incomplete
        : "兩側沒有需要同步的項目。" + Same(scan);

    internal static string OverwriteQuestion(int files) => $"要覆寫 {files:N0} 個檔案嗎？";

    internal static string OverwriteNotice(int newer) =>
        (newer > 0 ? $"其中 {newer:N0} 個目的地較新。\n" : "") +
        "原內容不能復原。核對後若有人換入同名檔案、改寫內容或變更附加資料，這些變更也可能被覆寫。";

    internal static string Outcome(SyncOutcome outcome) => outcome switch
    {
        SyncOutcome.Unknown => "結果無法確認",
        SyncOutcome.NotStarted => "未開始",
        SyncOutcome.NotDone => "未處理",
        SyncOutcome.Done => "完成",
        SyncOutcome.DoneWhileOpen => "已複製，但複製時有程式開著",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome)),
    };

    // "Complete" is said only when nothing at all is left to look at.
    private static bool Whole(SyncResult result) => result.Whole && !result.Items.Any(Listed);

    internal static string Title(SyncResult result) =>
        Whole(result) ? "同步完成" : result.Cancelled ? "已取消同步" : "同步未完成";

    /// <summary>Whether the result window names this item.</summary>
    internal static bool Listed(SyncItem item) =>
        item.Outcome != SyncOutcome.Done || item.NotRecorded || item.SourceChangedAfter
        || !string.IsNullOrEmpty(item.Left);

    /// <summary>Whether this item is one to look at before anything else is done.</summary>
    internal static bool Attention(SyncItem item) =>
        item.Outcome is SyncOutcome.Unknown or SyncOutcome.DoneWhileOpen || item.NotRecorded
        || item.SourceChangedAfter || !string.IsNullOrEmpty(item.Left);

    internal static string Summary(SyncScan scan, SyncResult result)
    {
        int done = 0, open = 0, not = 0, waiting = 0, unknown = 0, changed = 0, left = 0;
        foreach (var item in result.Items)
        {
            switch (item.Outcome)
            {
                case SyncOutcome.Done: done++; break;
                case SyncOutcome.DoneWhileOpen: open++; break;
                case SyncOutcome.NotDone: not++; break;
                case SyncOutcome.NotStarted: waiting++; break;
                default: unknown++; break;
            }
            if (item.SourceChangedAfter) changed++;
            if (!string.IsNullOrEmpty(item.Left)) left++;
        }
        var text = new StringBuilder($"共 {result.Items.Count:N0} 項　完成 {done:N0}");
        void Count(int number, SyncOutcome outcome)
        {
            if (number > 0) text.Append($"　{Outcome(outcome)} {number:N0}");
        }
        Count(open, SyncOutcome.DoneWhileOpen);
        Count(not, SyncOutcome.NotDone);
        Count(waiting, SyncOutcome.NotStarted);
        Count(unknown, SyncOutcome.Unknown);
        if (result.Stopped) text.Append("\n停止原因：").Append(OperationText.ReasonText(result.StopReason));
        if (unknown > 0) text.Append("\n請先核對檔案與操作紀錄，勿直接重做。");
        if (changed > 0) text.Append($"\n{changed:N0} 項在複製後來源已變更，請確認兩邊的檔案。");
        if (left > 0) text.Append($"\n{left:N0} 項留下暫存檔或保留資料夾，請查看位置，勿直接刪除。");
        if (scan.State == SyncState.Limited) text.Append('\n').Append(Incomplete);
        if (done + open > 0) text.Append("\n可以再掃描一次核對。");
        return text.ToString();
    }

    internal static string Item(SyncScan scan, SyncItem item, bool stacked)
    {
        var row = scan.Rows[item.Row];
        var text = new StringBuilder(Outcome(item.Outcome)).Append('。');
        // The reason of a finished copy that was made while open is already in its words.
        if (item.Outcome is not (SyncOutcome.Done or SyncOutcome.DoneWhileOpen)) text.Append(OperationText.ReasonText(item.Reason));
        if (item.WindowsError != 0) text.Append($"（代碼 0x{item.WindowsError:X8}）");
        var unrecorded = OperationText.ReasonText(Reason.JournalFailed);
        if (item.NotRecorded && !text.ToString().Contains(unrecorded, StringComparison.Ordinal))
            text.Append('\n').Append(unrecorded);
        var changed = false;
        string Show(string value)
        {
            var shown = FolderDifferences.Shown(value);
            changed |= shown != value;
            return shown;
        }
        text.Append('\n').Append(Kind(row.Kind)).Append("　「").Append(Show(scan.PathOf(item.Row))).Append('」');
        if (row.Kind != SyncKind.CreateFolder && SafeNames.IsDisguised(row.Name)) text.Append(SafeNames.DisguisedNote);
        text.Append("\n目的地　").Append(ComparisonText.Side(!row.ToRight, stacked));
        if (item.SourceChangedAfter) text.Append("\n複製完成後來源已變更。請確認兩邊的檔案，勿直接重做。");
        if (!string.IsNullOrEmpty(item.Left))
            text.Append("\n留下的位置　「").Append(Show(item.Left)).Append("」\n該位置可能已被其他項目使用，勿直接刪除。");
        if (changed) text.Append('\n').Append(Replaced);
        return text.ToString();
    }
}

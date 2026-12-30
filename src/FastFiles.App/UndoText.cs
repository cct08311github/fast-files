using System.Collections.Immutable;
using System.Text;
using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>Keep the displayed order fixed for one dialog. A displayed path is never an instruction.</summary>
internal sealed class UndoText
{
    private readonly UndoHistory _history;
    private readonly bool _restore;
    private readonly ImmutableArray<UndoHistory.Row> _rows;

    public UndoText(UndoHistory history, bool restore)
    {
        _history = history;
        _restore = restore;
        _rows = restore ? history.Retained : history.Batch;
        var available = _rows.Count(row => row.Available);
        if (!restore && history.Next is { } next) Start = Count - 1 - _rows.IndexOf(next);
        Warning = history.Busy || available < Count || (!restore && history.TooLarge)
            || (restore && history.DroppedRetentions > 0);
        string summary, notice;
        if (restore)
        {
            summary = Count == 0 ? "本視窗沒有保留資料夾的紀錄。"
                : available == 0 ? $"共 {Count:N0} 筆保留紀錄，目前僅供查閱。"
                : $"共 {Count:N0} 筆保留紀錄，其中 {available:N0} 筆可嘗試還原。";
            if (history.DroppedRetentions > 0)
                summary += $"\n清單最多顯示 {UndoHistory.RetentionLimit:N0} 筆，另有 {history.DroppedRetentions:N0} 筆較早紀錄未列出。";
            notice = "保留的資料夾與內容不會自動清除。";
        }
        else
        {
            summary = history.TooLarge
                ? $"最近一批完成 {history.CompletedCount:N0} 項，超過 {UndoHistory.BatchLimit:N0} 項的清單上限，整批無法復原。"
                : Count == 0 ? "本視窗目前沒有可供復原的操作。"
                : available == 0 ? $"最近一批完成 {Count:N0} 項，目前都無法復原。"
                : $"最近一批完成 {Count:N0} 項，其中 {available:N0} 項可嘗試復原。";
            notice = "";
        }
        if (history.Busy) notice = "另一項操作正在進行，請關閉視窗，稍後再試。" + notice;
        else if (available > 0)
            notice = (restore ? "一次只還原目前這個資料夾。" : "一次只復原目前顯示的這一項。") + "不會覆寫其他項目。" + notice;
        if (Count > 1) notice += (notice.Length > 0 ? "\n" : "") + "按 Alt+← 或 Alt+→ 瀏覽。";
        if (available > 0 && !history.Busy) notice += "按 Tab 選取按鈕，按空白鍵確認。";
        Summary = summary;
        Notice = notice;
    }

    public string Summary { get; }
    public string Notice { get; }
    public bool Warning { get; }
    public int Count => _rows.Length;
    public int Start { get; }
    private UndoHistory.Row Row(int index) => _rows[_restore ? index : Count - 1 - index];

    // Check again on click. A new batch cannot take the place of the row the user reviewed.
    public UndoHistory.Row? Choice(int index)
    {
        if ((uint)index >= (uint)Count || _history.Busy ||
            _rows != (_restore ? _history.Retained : _history.Batch)) return null;
        var row = Row(index);
        return row.Available && (row.Retention is not null) == _restore ? row : null;
    }

    public bool Attention(int index)
    {
        var row = Row(index);
        return !row.Available || !row.IsFolder && (SafeNames.IsDisguised(row.SourceName) || SafeNames.IsDisguised(row.TargetName));
    }

    public string Detail(int index)
    {
        var row = Row(index);
        var text = new StringBuilder();
        var changed = false;
        if (row.Retention is { } retained)
        {
            text.Append(row.Available ? "將資料夾還原到原位置。若原名已被占用，會停止還原。" : row.RestoreOutcome switch
            {
                Outcome.Unknown => "還原結果不明。請核對以下兩個位置，先不要重試。",
                Outcome.Refused or Outcome.Failed when row.RestoreWindowsError is 5 or unchecked((int)0xC0000022) =>
                    "存取遭拒，無法還原。請核對權限與以下兩個位置。",
                Outcome.Refused => "還原遭拒。無法再次還原，請核對以下兩個位置。",
                Outcome.Failed => "還原失敗。無法再次還原，請核對以下兩個位置。",
                _ => "未確認資料夾的位置。請查看操作紀錄並核對下列位置。",
            });
            if (row.RestoreWindowsError != 0) text.Append($"（代碼 0x{row.RestoreWindowsError:X8}）");
            if (row.LastRetainedPath is { } last)
                Place(row.RestoreOutcome is null && !row.Available ? "可能位置" : "上次保留位置", last);
            Place("原位置", retained.OriginalPath);
        }
        else if (row.RestoreOutcome is { } outcome)
        {
            text.Append(outcome switch
            {
                Outcome.Done when row.Kind == OperationKind.CreateFolder =>
                    "已復原。請到「還原保留的資料夾」或操作紀錄查看保留位置。",
                Outcome.Done => "已復原。",
                Outcome.Refused => "已拒絕復原。請核對檔案和操作紀錄。",
                Outcome.Failed => "復原失敗。請核對檔案和操作紀錄。",
                Outcome.CopiedSourceKept => "復原中止，保留兩份。請核對兩邊的內容。",
                Outcome.Cancelled => "復原已取消。請先核對檔案和操作紀錄。",
                _ => "復原結果不明。請核對檔案和操作紀錄，勿直接重做。",
            });
            if (row.RestoreWindowsError != 0) text.Append($"（代碼 0x{row.RestoreWindowsError:X8}）");
            Place("復原前位置", Join(row.TargetFolder, row.TargetName), row.TargetName);
            if (row.Kind != OperationKind.CreateFolder)
                Place(outcome == Outcome.Done ? "復原時移回的位置" : "預定復原位置", Join(row.SourceFolder, row.SourceName), row.SourceName);
        }
        else if (!row.Available)
        {
            text.Append(row.Kind switch
            {
                OperationKind.Copy => "複製無法復原。FastFiles 不會自動刪除複本。",
                OperationKind.Delete => "這裡無法復原刪除。請查看 Windows 資源回收筒。",
                _ => $"這一項的{OperationText.Verb(row.Kind)}已完成，目前無法復原。",
            });
            if (row.Kind != OperationKind.CreateFolder) Place("原位置", Join(row.SourceFolder, row.SourceName), row.SourceName);
            if (row.Kind != OperationKind.Delete) Place("操作後位置", Join(row.TargetFolder, row.TargetName), row.TargetName);
        }
        else if (row.Kind == OperationKind.CreateFolder)
        {
            text.Append("若這個空資料夾未使用過，會在原處另名保留。之後可還原，保留的資料夾不會自動清除。");
            Place("新建資料夾", Join(row.TargetFolder, row.TargetName));
        }
        else
        {
            text.Append(row.Kind == OperationKind.Move ? "將這一項移回原位置。" : "將這一項改回原名稱。");
            Place("操作後位置", Join(row.TargetFolder, row.TargetName), row.TargetName);
            Place("預定復原位置", Join(row.SourceFolder, row.SourceName), row.SourceName);
        }
        if (changed) text.Append("\n部分字元已替換顯示，請核對原始名稱。");
        return text.ToString();

        static string Join(string? folder, string name) =>
            (string.IsNullOrEmpty(folder) ? "（資料夾未確認）" : folder.TrimEnd('\\', '/') + "\\") + name;

        void Place(string label, string? path, string? leaf = null)
        {
            path ??= "（位置未確認）";
            var shown = SafeNames.Shown(path);
            if (!SafeNames.IsWellFormedUtf16(shown)) shown = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(shown));
            changed |= shown != path;
            text.Append('\n').Append(label).Append("　「").Append(shown).Append('」');
            if (!row.IsFolder && leaf is not null && SafeNames.IsDisguised(leaf))
                text.Append(SafeNames.DisguisedNote);
        }
    }
}

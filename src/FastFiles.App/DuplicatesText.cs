using System.Collections.Immutable;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>The words and rows of the duplicates window. For display only: a result is never used to act on a file.</summary>
internal static class DuplicatesText
{
    internal const string LocalOnly = "找重複檔案目前只支援本機磁碟。";
    internal const string Notice = "內容相同不代表可以刪除，可能有程式或捷徑需要其中一份。附加資料與權限沒有比較。";

    /// <summary>A heading of a group has no File.</summary>
    internal sealed record Row(DuplicateFiles.Group Group, FileFinder.Found? File);

    internal static List<Row> Rows(DuplicateFiles.Result result)
    {
        var rows = new List<Row>();
        foreach (var group in Groups(result))
        {
            rows.Add(new(group, null));
            foreach (var file in group.Files) rows.Add(new(group, new(file.Folder, file.Entry, null)));
        }
        return rows;
    }

    internal static string Line(Row row, string root) => row.File is { } file ? FindText.Line(file, root) : Heading(row.Group);

    internal static string Heading(DuplicateFiles.Group group) =>
        $"{group.Files.Length:N0} 個相同的檔案，每個 {group.Size:N0} 位元組，多出 {group.Extra:N0} 位元組";

    internal static string Progress(DuplicateFiles.Progress progress) => progress.Comparing
        ? $"比較內容 {progress.Done:N0}／{progress.Total:N0}"
        : $"讀取資料夾，看過 {progress.Files:N0} 個檔案、{progress.Folders:N0} 個資料夾";

    /// <summary>Only a search that left nothing out says that it has seen everything.</summary>
    internal static string Done(DuplicateFiles.Result result, bool subfolders)
    {
        switch (result.Status)
        {
            case DuplicateFiles.State.LocalOnly: return LocalOnly;
            case DuplicateFiles.State.Cancelled: return "已停止，沒有結果。";
            case DuplicateFiles.State.Unavailable: return "無法讀取起點資料夾或核對檔案，沒有結果。";
        }
        var counts = result.Counts;
        var groups = Groups(result);
        var all = result.Status == DuplicateFiles.State.Complete
            && counts is { Skipped: 0, Unreadable: 0, NotEntered: 0 };
        var text = groups.Length > 0
            ? $"找到 {groups.Length:N0} 組重複，共 {groups.Sum(g => g.Files.Length):N0} 個檔案，多出 {groups.Sum(g => g.Extra):N0} 位元組。"
            // Something left out could be a copy of something seen.
            : all ? "沒有找到內容相同的檔案。" : "比較過的檔案裡沒有找到內容相同的。";
        text += $"看過 {counts.Files:N0} 個檔案、{counts.Folders:N0} 個資料夾。";
        if (counts.Skipped > 0)
            text += $"另有 {counts.Skipped:N0} 個檔案沒有比較（讀不到、中途變更、離線或另有其他名稱）。";
        if (counts.Unreadable > 0) text += $"{counts.Unreadable:N0} 個資料夾讀不到。";
        if (counts.NotEntered > 0) text += $"{counts.NotEntered:N0} 個連結或特殊資料夾沒有進入。";
        if (counts.Empty > 0) text += $"{counts.Empty:N0} 個空檔案沒有比較。";
        if (result.Status == DuplicateFiles.State.Limited) return text + "已達上限，結果不完整。";
        return all ? text + (subfolders ? "全部看完。" : "這一層全部看完。") : text;
    }

    private static ImmutableArray<DuplicateFiles.Group> Groups(DuplicateFiles.Result result) =>
        result.Groups.IsDefault ? [] : result.Groups;
}

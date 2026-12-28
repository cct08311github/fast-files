using FastFiles.Core;

namespace FastFiles.App;

/// <summary>The words of the find window. For display only: a result is never used to act on a file.</summary>
internal static class FindText
{
    internal const string LocalOnly = "內容搜尋目前只支援本機磁碟，可以只用名稱搜尋。";
    internal const string Listing = "搜尋已結束，正在列出結果。";
    private const string NothingAsked = "請填寫名稱或內容。";

    /// <summary>Why this search cannot start, or null. local says whether the start folder is on a disk here.</summary>
    internal static string? Refusal(string names, string content, bool local)
    {
        if (content.Length == 0) return new NameFilter(names).IsEmpty ? NothingAsked : null;
        if (content.AsSpan().IndexOfAny('\r', '\n') >= 0) return "內容不可含換行。";
        if (content.Length > TextQuery.Limit) return $"內容最多 {TextQuery.Limit} 個字。";
        if (TextQuery.Create(content, false) is null) return "內容含有無法搜尋的字元。";
        return local ? null : LocalOnly;
    }

    internal static string Progress(int found, FileFinder.Counts counts) =>
        $"搜尋中，已找到 {found:N0} 項，看過 {counts.Files:N0} 個檔案、{counts.Folders:N0} 個資料夾";

    /// <summary>Only a search that left nothing out says that it has seen everything.</summary>
    internal static string Done(FileFinder.Result result, int found, bool subfolders)
    {
        if (result.Status == FileFinder.State.InvalidQuery) return NothingAsked;
        if (result.Status == FileFinder.State.LocalOnly) return LocalOnly;
        if (result.Status == FileFinder.State.Unavailable) return "無法讀取起點資料夾，沒有結果。";
        var counts = result.Counts;
        var text = $"找到 {found:N0} 項，看過 {counts.Files:N0} 個檔案、{counts.Folders:N0} 個資料夾。";
        if (counts.Skipped > 0)
            text += $"另有 {counts.Skipped:N0} 個檔案沒有核對內容"
                + (counts.NotText > 0 ? $"（其中 {counts.NotText:N0} 個不是文字檔或編碼無法確定）" : "") + "。";
        if (counts.Unreadable > 0) text += $"{counts.Unreadable:N0} 個資料夾讀不到。";
        if (counts.NotEntered > 0) text += $"{counts.NotEntered:N0} 個連結或特殊資料夾沒有進入。";
        return text + result.Status switch
        {
            FileFinder.State.Cancelled => "已停止，結果不完整。",
            FileFinder.State.Limited => "已達上限，結果不完整。",
            FileFinder.State.RestoreFailed => "無法確認已還原檔案讀取設定，搜尋已停止，結果不完整。",
            _ when counts is { Skipped: 0, Unreadable: 0, NotEntered: 0 } => subfolders ? "全部看完。" : "這一層全部看完。",
            _ => "",
        };
    }

    /// <summary>One row: the name, the folder below the start folder, and the line of a match.</summary>
    internal static string Line(FileFinder.Found found, string root)
    {
        var line = Name(found.Entry);
        if (found.Entry.IsFolder) line += "（資料夾）";
        var below = Path.GetRelativePath(root, found.Folder);
        if (below != ".") line += "　" + FolderDifferences.Shown(below);
        return found.Hit is { } hit ? $"{line}　第 {hit.Line:N0} 行" : line;
    }

    /// <summary>
    /// Everything about one result, and where in that text the match is: the length is 0 when that cannot be told.
    /// wanted and exact are what the content was searched for.
    /// </summary>
    internal static (string Text, int Start, int Length) Detail(FileFinder.Found found, string? wanted, bool exact)
    {
        var (entry, path) = (found.Entry, Path.Combine(found.Folder, found.Entry.Name));
        var shown = FolderDifferences.Shown(path);
        var text = $"完整路徑　{shown}";
        if (!entry.IsFolder && SafeNames.IsDisguised(entry.Name)) text += SafeNames.DisguisedNote;
        text += "\n" + (entry.IsFolder ? "資料夾" : $"大小　{entry.Size:N0} 位元組")
            + $"\n修改時間　{FolderDifferences.Time(entry.Modified)}";
        var changed = shown != path;
        var (start, length) = (0, 0);
        if (found.Hit is { } hit)
        {
            text += $"\n行號　第 {hit.Line:N0} 行\n編碼　{Code(hit.Code)}\n前後文字　";
            // A tab only sets text apart, and would be drawn as a box like the other control characters.
            var excerpt = hit.Excerpt.Replace('\t', ' ');
            var whole = FolderDifferences.Shown(excerpt);
            changed |= whole != excerpt;
            // The excerpt is a piece of the file, so its first match is the first match of the file, if it holds one.
            var at = wanted is not { Length: > 0 } ? -1 : exact ? hit.Excerpt.IndexOf(wanted, StringComparison.Ordinal)
                : FindFolding.Fold(hit.Excerpt).IndexOf(FindFolding.Fold(wanted), StringComparison.Ordinal);
            if (at >= 0)
            {
                var before = FolderDifferences.Shown(excerpt[..at]);
                var match = FolderDifferences.Shown(excerpt.Substring(at, wanted!.Length));
                // Drawn apart, a sequence that is cut could look different. Then nothing is marked.
                if (before + match + FolderDifferences.Shown(excerpt[(at + wanted.Length)..]) == whole)
                    (start, length) = (text.Length + before.Length, match.Length);
            }
            text += whole;
        }
        if (changed) text += "\n部分字元已替換顯示，請核對原始名稱與內容。";
        return (text, start, length);
    }

    private static string Name(FileEntry entry) => FolderDifferences.Shown(entry.Name)
        + (!entry.IsFolder && SafeNames.IsDisguised(entry.Name) ? SafeNames.DisguisedNote : "");

    private static string Code(TextCode code) => code switch
    {
        TextCode.Utf16Le => "UTF-16 LE",
        TextCode.Utf16Be => "UTF-16 BE",
        TextCode.Big5 => "Big5",
        _ => "UTF-8",
    };
}

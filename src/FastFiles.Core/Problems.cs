namespace FastFiles.Core;

public static class Problems
{
    public static string Explain(Exception e) => (e, e.HResult & 0xFFFF) switch
    {
        (UnauthorizedAccessException, _) => "沒有權限讀取這個資料夾。",
        (DirectoryNotFoundException, _) => "找不到這個資料夾，可能已經移走或改名。",
        (_, 53 or 64 or 67 or 121 or 1231) => "連不到伺服器，請檢查網路後再試。",
        (_, 1326 or 86) => "伺服器不接受目前的帳號，請先在檔案總管登入。",
        (_, 21) => "磁碟機沒有就緒。",
        (PathTooLongException, _) => "路徑太長。",
        (ArgumentException or NotSupportedException, _) => "這不是有效的路徑。",
        _ => $"讀取失敗（代碼 {e.HResult:X8}）。",
    };
}

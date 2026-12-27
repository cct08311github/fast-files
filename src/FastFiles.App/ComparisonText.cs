using FastFiles.Core;

namespace FastFiles.App;

/// <summary>Only the observed main streams. Never infer equality from the lengths or from progress.</summary>
internal static class ComparisonText
{
    internal const string Unknown = "無法確認比對結果";
    internal const string Changed = "清單或選取已變更，請重新比對。";

    internal static string Side(bool left, bool stacked) =>
        stacked ? left ? "上窗格" : "下窗格" : left ? "左窗格" : "右窗格";

    internal static string Describe(ComparisonResult result, long a, long b)
    {
        if (a < 0 || b < 0) return Unknown;
        return result switch
        {
            (ComparisonKind.SameFile, null) when a == b => "是同一個檔案",
            (ComparisonKind.Equal, null) when a == b => "內容相同",
            (ComparisonKind.Different, long at) when at >= 0 && at <= Math.Min(a, b) && at < Math.Max(a, b) =>
                $"第一處差異在第 {at + 1:N0} 個位元組",
            (ComparisonKind.Cancelled, null) => "已取消比對",
            _ => Unknown,
        };
    }
}

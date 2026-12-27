using Avalonia;
using Avalonia.Controls;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>Shows measured times, to copy them.</summary>
internal sealed class ResultWindow : Window
{
    public ResultWindow(string text, string? file)
    {
        Title = "測速結果";
        (Width, Height) = (Tokens.ResultWidth, Tokens.ResultHeight);
        FontFamily = Look.Font;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var saved = file is null
            ? "未能儲存完整結果，請複製需要的內容。請檢查儲存權限、磁碟空間及 16 個結果檔是否都存在。"
            : $"結果也存成檔案 {SafeNames.Shown(file)}";
        Content = new TextBox
        {
            Text = $"{text}\n{saved}", IsReadOnly = true, AcceptsReturn = true, FontSize = Tokens.Text, Margin = new Thickness(Tokens.Gap),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        };
    }
}

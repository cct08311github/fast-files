using Avalonia;
using Avalonia.Controls;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>Shows measured times, to copy them.</summary>
internal sealed class ResultWindow : Window
{
    public ResultWindow(string text, string file)
    {
        Title = "測速結果";
        (Width, Height) = (Tokens.ResultWidth, Tokens.ResultHeight);
        FontFamily = Look.Font;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = new TextBox
        {
            Text = $"{text}\n結果也存成檔案：{file}", IsReadOnly = true, AcceptsReturn = true, FontSize = Tokens.Text, Margin = new Thickness(Tokens.Gap),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        };
    }
}

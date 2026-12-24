using Avalonia;
using Avalonia.Controls;

namespace FastFiles.App;

/// <summary>Shows measured times, to copy them.</summary>
internal sealed class ResultWindow : Window
{
    public ResultWindow(string text, string file)
    {
        Title = "測速結果";
        (Width, Height) = (680, 460);
        FontFamily = Look.Font;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = new TextBox
        {
            Text = $"{text}\n結果也存成檔案：{file}", IsReadOnly = true, AcceptsReturn = true, FontSize = 14, Margin = new Thickness(12),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        };
    }
}

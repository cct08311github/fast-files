using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace FastFiles.App;

/// <summary>
/// Says once, by the notification area, that the program still runs. It never takes the keyboard away from what the
/// user is doing, and stays until it is closed, so that no timer is needed.
/// </summary>
internal sealed class NoticeWindow : Window
{
    public NoticeWindow()
    {
        Title = "FastFiles 仍在背景執行";
        Width = 380;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowDecorations = WindowDecorations.None;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        FontFamily = Look.Font;
        var close = new Button { Content = "知道了", HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => Close();
        Content = new Border
        {
            BorderThickness = new Thickness(1.5), BorderBrush = Look.For(Application.Current?.ActualThemeVariant).Accent, Padding = new Thickness(16),
            Child = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = "FastFiles 還在背景執行", FontSize = 15, FontWeight = FontWeight.Bold },
                    new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        Text = "要完全結束：在右下角通知區域的 FastFiles 圖示按右鍵，選「完全結束」（圖示可能收在「^」裡面）。\n\n"
                            + "不想留在背景：再開啟 FastFiles，按右下角的「設定」取消勾選。",
                    },
                    close,
                },
            },
        };
        Opened += (_, _) =>
        {
            if (Screens.Primary is not { } screen) return;
            var size = PixelSize.FromSize(ClientSize, screen.Scaling);
            Position = new PixelPoint(screen.WorkingArea.Right - size.Width - 12, screen.WorkingArea.Bottom - size.Height - 12);
        };
    }
}

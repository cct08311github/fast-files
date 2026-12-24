using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>The two choices about staying in the background, and a way to end the program from the window.</summary>
internal sealed class SettingsWindow : Window
{
    public SettingsWindow(Settings settings, Func<bool, HotKey, string?> choose, Action quit)
    {
        Title = "設定";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        FontFamily = Look.Font;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var stay = new CheckBox { Content = "關閉視窗後留在背景，下次開啟比較快", IsChecked = settings.Background };
        var keys = new ComboBox
        {
            ItemsSource = Enum.GetValues<HotKey>().Select(Settings.Name).ToArray(), SelectedIndex = (int)settings.HotKey, MinWidth = 240,
            IsEnabled = settings.Background,
        };
        stay.IsCheckedChanged += (_, _) => keys.IsEnabled = stay.IsChecked == true;
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Look.For(Application.Current?.ActualThemeVariant).Warning, IsVisible = false };
        var ok = new Button { Content = "確定", IsDefault = true };
        var cancel = new Button { Content = "取消", IsCancel = true };
        var end = new Button { Content = "完全結束 FastFiles" };
        ok.Click += (_, _) =>
        {
            message.Text = choose(stay.IsChecked == true, (HotKey)Math.Max(0, keys.SelectedIndex));
            message.IsVisible = message.Text is not null;
            // Stays open with the reason, so that another key can be chosen.
            if (message.Text is null) Close();
        };
        cancel.Click += (_, _) => Close();
        end.Click += (_, _) => quit();
        var buttons = new DockPanel();
        DockPanel.SetDock(end, Dock.Left);
        buttons.Children.AddRange([end, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok, cancel } }]);
        Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 12,
            Children = { stay, new TextBlock { Text = "叫出視窗的快速鍵" }, keys, message, buttons },
        };
    }
}

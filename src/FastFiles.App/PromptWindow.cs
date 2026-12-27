using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>Asks for one line of text. The result is null when it was cancelled.</summary>
internal sealed class PromptWindow : Window
{
    public PromptWindow(string title, string hint, string value)
    {
        Title = title;
        Width = Tokens.PromptWidth;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        FontFamily = Look.Font;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var text = new TextBox { Text = value };
        var ok = new Button { Content = "確定", IsDefault = true };
        var cancel = new Button { Content = "取消", IsCancel = true };
        AutomationProperties.SetAutomationId(text, "PromptValue");
        AutomationProperties.SetName(text, hint);
        AutomationProperties.SetAutomationId(ok, "PromptOk");
        AutomationProperties.SetAutomationId(cancel, "PromptCancel");
        ok.Click += (_, _) => Close(text.Text ?? "");
        cancel.Click += (_, _) => Close(null);
        Opened += (_, _) =>
        {
            text.Focus();
            text.SelectAll();
        };
        Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(Tokens.Wide), Spacing = Tokens.Gap,
            Children =
            {
                new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap }, text,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = Tokens.Gap, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok, cancel } },
            },
        };
    }
}

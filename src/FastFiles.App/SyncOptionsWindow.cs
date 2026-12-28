using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>Which way, before anything is read. ShowDialog&lt;SyncOptions?&gt; returns null unless a scan was asked for.</summary>
internal sealed class SyncOptionsWindow : OperationWindow
{
    internal SyncOptionsWindow(string left, string right, bool stacked) : base("同步兩側資料夾")
    {
        AutomationProperties.SetAutomationId(this, "SyncOptionsWindow");
        var one = ComparisonText.Side(true, stacked);
        var other = ComparisonText.Side(false, stacked);
        Body.Children.Add(Label("SyncPaths", $"{one}　{FolderDifferences.Shown(left)}\n{other}　{FolderDifferences.Shown(right)}",
            Palette.Ink));
        Body.Children.Add(Label("SyncPromise", "先列出差異，確認後才會變更。不會刪除任何項目。", Palette.Ink, true));
        RadioButton Way(string id, string text)
        {
            var way = new RadioButton { Content = text, GroupName = "SyncDirection" };
            AutomationProperties.SetAutomationId(way, id);
            AutomationProperties.SetName(way, text);
            Body.Children.Add(way);
            return way;
        }
        var toRight = Way("SyncLeftToRight", $"{one} → {other}");
        var toLeft = Way("SyncRightToLeft", $"{other} → {one}");
        var both = Way("SyncBoth", "兩側補齊，不覆寫");
        var readAll = new CheckBox { Content = "逐一核對內容（較慢）" };
        AutomationProperties.SetAutomationId(readAll, "SyncReadAll");
        Body.Children.Add(readAll);
        Body.Children.Add(Label("SyncReadAllHelp", "不勾選時，大小與修改時間都相同的檔案視為相同，不讀內容。", Palette.Quiet));
        SyncDirection Chosen() => toRight.IsChecked == true ? SyncDirection.LeftToRight
            : toLeft.IsChecked == true ? SyncDirection.RightToLeft
            : both.IsChecked == true ? SyncDirection.Both : SyncDirection.Unspecified;
        var start = Press("SyncStart", "開始掃描", () =>
        {
            if (Chosen() is var way and not SyncDirection.Unspecified) Close(new SyncOptions(way, readAll.IsChecked == true));
        });
        start.IsEnabled = false;
        foreach (var way in new[] { toRight, toLeft, both })
            way.IsCheckedChanged += (_, _) => start.IsEnabled = Chosen() != SyncDirection.Unspecified;
        var cancel = Press("SyncCancel", "取消", () => Close(null));
        cancel.IsCancel = true;
        Actions(cancel, start);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(null); }
        }, RoutingStrategies.Tunnel);
    }
}

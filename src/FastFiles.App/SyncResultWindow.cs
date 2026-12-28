using Avalonia.Automation;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>Pure review: this dialog cannot start, resume or repeat an operation.</summary>
internal sealed class SyncResultWindow : OperationWindow
{
    internal SyncResultWindow(SyncScan scan, SyncResult result, bool stacked) : base("同步結果")
    {
        AutomationProperties.SetAutomationId(this, "SyncResultWindow");
        var title = SyncText.Title(result);
        var listed = result.Items.Where(SyncText.Listed).ToArray();
        var ink = title == "同步完成" ? Palette.Ink : Palette.Warning;
        Body.Children.Add(Label("SyncResultTitle", title, ink, true));
        Body.Children.Add(Label("SyncResultSummary", SyncText.Summary(scan, result), ink));
        Browse(listed.Length, i => SyncText.Item(scan, listed[i], stacked), i => SyncText.Attention(listed[i]),
            Math.Max(0, Array.FindIndex(listed, SyncText.Attention)));
        var close = Press("SyncResultClose", "關閉", () => Close());
        close.IsCancel = true;
        Actions(close);
    }
}

using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>Choose an exact snapshot. Viewing, typing or cancelling never changes the underlying session.</summary>
internal sealed class WorkspaceWindow : OperationWindow
{
    internal sealed record Choice(SavedWorkspaces Views, SavedWorkspaces.View? Open = null);

    public WorkspaceWindow(Session current, bool remembers) : base("工作區")
    {
        AutomationProperties.SetAutomationId(this, "WorkspaceWindow");
        var views = current.Workspaces;
        Body.Children.Add(Label("WorkspaceIntro", "記住兩側的資料夾、頁籤順序、鎖定、排序和排列方式。切換時會換掉兩側所有頁籤，清除選取和篩選。", Palette.Ink));
        Body.Children.Add(Label("WorkspaceStorage", remembers
            ? "工作區名稱和資料夾路徑會存在本機的畫面紀錄中。關閉記住頁籤功能會一併清除。"
            : "這個視窗沒有儲存畫面紀錄。工作區只留在這個視窗。結束或重新開啟記住頁籤功能時會清除。", remembers ? Palette.Quiet : Palette.Warning));
        var name = new TextBox { PlaceholderText = "新工作區的名稱" };
        AutomationProperties.SetAutomationId(name, "WorkspaceName");
        AutomationProperties.SetName(name, "新工作區的名稱");
        var hint = Label("WorkspaceHint", "", Palette.Warning);
        AutomationProperties.SetLiveSetting(hint, AutomationLiveSetting.Polite);
        void Hint(string message)
        {
            hint.Text = message;
            hint.IsVisible = message.Length != 0;
        }
        var add = Press("WorkspaceAdd", "儲存目前的頁籤", () =>
        {
            if (views.Add(name.Text ?? "", current) is { } updated) Close(new Choice(updated));
            else
            {
                Hint(views.Items.Length == SavedWorkspaces.Maximum ? $"最多 {SavedWorkspaces.Maximum} 個工作區，請先移除一個。"
                    : "請用未使用的有效檔名，最多 64 個字元。若仍無法新增，請檢查路徑或減少頁籤。");
                name.Focus();
            }
        });
        Body.Children.Add(name);
        Body.Children.Add(add);
        Body.Children.Add(hint);
        Hint("");

        var cancel = Press("WorkspaceCancel", "取消", () => Close(null));
        cancel.IsCancel = true;
        if (views.Items.IsEmpty)
        {
            Body.Children.Add(Label("WorkspaceEmpty", "還沒有工作區。", Palette.Quiet));
            Actions(cancel);
            return;
        }

        var remove = Press("WorkspaceRemove", "移除這筆紀錄");
        var undoRemove = Press("WorkspaceKeep", "保留這筆紀錄");
        var open = Press("WorkspaceOpen", "切換工作區");
        var confirm = Press("WorkspaceConfirm", "確定移除");
        var warning = Label("WorkspaceWarning", "", Palette.Warning);
        Body.Children.Add(warning);
        Body.Children.Add(new WrapPanel { Children = { remove, undoRemove, confirm } });
        var index = 0;
        SavedWorkspaces.View? removing = null;
        void AskRemove(SavedWorkspaces.View? view)
        {
            removing = view;
            confirm.IsVisible = undoRemove.IsVisible = warning.IsVisible = view is not null;
            open.IsEnabled = remove.IsVisible = add.IsEnabled = name.IsEnabled = view is null;
            warning.Text = view is null ? "" : $"移除工作區「{view.Name}」？只移除紀錄，保留資料夾和檔案。";
        }
        Browse(views.Items.Length, i =>
        {
            if (index != i && (open.IsKeyboardFocusWithin || confirm.IsKeyboardFocusWithin)) cancel.Focus();
            index = i;
            AskRemove(null);
            return Description(views.Items[i]);
        }, _ => false);
        int? pressed = null;
        foreach (var button in new[] { open, remove, confirm })
            button.AddHandler(PointerPressedEvent, (_, _) => pressed = index, RoutingStrategies.Tunnel);
        bool Same()
        {
            var same = pressed is null || pressed == index;
            pressed = null;
            if (!same) cancel.Focus();
            return same;
        }
        open.Click += (_, _) =>
        {
            if (Same() && removing is null) Close(new Choice(views, views.Items[index]));
        };
        remove.Click += (_, _) =>
        {
            if (!Same()) return;
            AskRemove(views.Items[index]);
            undoRemove.Focus();
        };
        undoRemove.Click += (_, _) => { AskRemove(null); remove.Focus(); };
        confirm.Click += (_, _) =>
        {
            if (Same() && removing is not null && ReferenceEquals(removing, views.Items[index])
                && views.Remove(removing) is { } kept) Close(new Choice(kept));
        };
        Actions(cancel, open);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && (open.IsKeyboardFocusWithin || confirm.IsKeyboardFocusWithin)) e.Handled = true;
            if (e.Key == Key.Space && (open.IsKeyboardFocusWithin || remove.IsKeyboardFocusWithin
                || confirm.IsKeyboardFocusWithin)) pressed = index;
        }, RoutingStrategies.Tunnel);
    }

    private static string Description(SavedWorkspaces.View view)
    {
        var text = new StringBuilder(view.Name);
        void Pane(string label, SavedPane pane, bool active)
        {
            text.Append('\n').Append(label);
            if (active) text.Append("（使用中）");
            for (var i = 0; i < pane.Tabs.Count; i++)
            {
                var tab = pane.Tabs[i];
                text.Append('\n').Append(i == pane.Active ? "目前　" : "　　　");
                if (tab.Locked) text.Append("鎖定　");
                text.Append(SafeNames.Shown(tab.Folder));
            }
        }
        Pane(view.Stacked ? "上方" : "左側", view.Left, view.ActivePane == 0);
        Pane(view.Stacked ? "下方" : "右側", view.Right, view.ActivePane == 1);
        return text.ToString();
    }
}

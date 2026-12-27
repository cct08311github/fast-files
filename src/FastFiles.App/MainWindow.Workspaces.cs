using Avalonia.Threading;
using FastFiles.Core;

namespace FastFiles.App;

internal sealed partial class MainWindow
{
    private bool _managingWorkspaces;

    private bool CanManageWorkspaces() => !_closed && !_hidden && !_measuring && !_options.Measuring &&
        !_managingWorkspaces && _fileStop is null && !_history.Busy && _dragging is null && !_comparing &&
        !OwnedWindows.Any() && _left.Folder.Length != 0 && _right.Folder.Length != 0;

    private async Task ManageWorkspaces()
    {
        if (!CanManageWorkspaces() || Program.Raised) return;
        _managingWorkspaces = true;
        var store = _store;
        var views = _workspaces;
        var visits = (_left.Visit, _right.Visit);
        var active = _active;
        try
        {
            var before = Capture() with { Workspaces = views };
            var window = new WorkspaceWindow(before, store is not null);
            var choice = await window.ShowDialog<WorkspaceWindow.Choice?>(this);
            // The dialog task may complete inside its close notification. Let ownership and input
            // settle before checking for another dialog. Revalidate both visits after the yield.
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            if (_closed || _hidden || OwnedWindows.Any()) return;
            _active.Filter.Focus();
            if (choice is null) return;
            if (_fileStop is not null || _history.Busy || _comparing || _dragging is not null || _active != active
                || !ReferenceEquals(_store, store) || !ReferenceEquals(_workspaces, views) ||
                visits != (_left.Visit, _right.Visit))
            {
                _active.Note = "畫面已變更，請重新選擇工作區。";
                return;
            }
            if (choice.Open is { } view)
            {
                if (!views.Items.Any(v => ReferenceEquals(v, view))) return;
                // Two new visits even for the same paths. A cached listing must not bring back marks,
                // pending actions, command results, or an in-window cut from the old workspace.
                CloseQuick();
                _paneClipboard.Forget();
                _placeClicks++;
                CancelPress();
                _command.Reset();
                Restore(_left, view.Left, view.Left.Tabs[0].Folder);
                Restore(_right, view.Right, view.Right.Tabs[0].Folder);
                Arrange(view.Stacked);
                Run(_left.ShowTab());
                Run(_right.ShowTab());
                Activate(view.ActivePane == 1 ? _right : _left);
                _active.Filter.Focus();
                TabsChanged();
                return;
            }

            _workspaces = choice.Views;
            var added = _workspaces.Items.Length > views.Items.Length;
            if (store is null)
            {
                _active.Note = added ? "已在這個視窗記住工作區，結束時不會儲存。" : "已移除工作區，資料夾與檔案不受影響。";
                return;
            }
            _save?.Stop();
            var persisted = await store.SaveAndCheck(Capture().Write());
            // A delayed save must never take focus or replace a later operation's status on another visit.
            if (_closed || _hidden || _active != active || visits != (_left.Visit, _right.Visit)
                || _fileStop is not null || OwnedWindows.Any() || !ReferenceEquals(store, _store)
                || !ReferenceEquals(choice.Views, _workspaces)) return;
            _active.Note = !persisted ? "已更新這個視窗，未能確認畫面紀錄已寫入。重新開啟時可能仍顯示舊紀錄。"
                : added ? "已儲存工作區。" : "已移除工作區紀錄，資料夾與檔案不受影響。";
        }
        finally { _managingWorkspaces = false; }
    }
}

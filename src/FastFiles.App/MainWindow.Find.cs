using System.Runtime.InteropServices;
using Avalonia.Controls;
using FastFiles.Core;

namespace FastFiles.App;

internal sealed partial class MainWindow
{
    private const string SideBusy = "主視窗正在處理其他工作，請完成後再試。";

    // Made at the first use, and only one at a time.
    private FindWindow? _find;
    // Workers of side windows that were closed may still be held by a disk.
    private Task _searchesEnding = Task.CompletedTask;

    // The side windows only read and stay open beside this window, so they alone do not hold anything up. Every other
    // window of this one still does.
    private bool DialogOpen => OwnedWindows.Any(window => window is not SideWindow);

    private void ActivateDialog() => OwnedWindows.LastOrDefault(window => window is not SideWindow)?.Activate();

    private bool FindAllowed() => !_closed && !_hidden && !_measuring && !_options.Measuring && _active.Folder.Length > 0;

    private void OpenFind()
    {
        if (!FindAllowed() || Program.Raised) return;
        if (_find is { } open)
        {
            BringBack(open);
            return;
        }
        _find = new FindWindow(_active.Folder, GoToFound, CopyFound, OpenFind);
        ShowSide(_find, () => _find = null);
    }

    private void BringBack(SideWindow open)
    {
        open.Retarget(_active.Folder);
        if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
        open.Activate();
    }

    private void ShowSide(SideWindow window, Action forget)
    {
        window.Closed += (_, _) =>
        {
            _searchesEnding = _searchesEnding.IsCompleted ? window.Idle : Task.WhenAll(_searchesEnding, window.Idle);
            forget();
            if (!_hidden && !_closed) _active.Filter.Focus();
        };
        window.Show(this);
    }

    // A side window is not held back by a dialog of this window, so what it asks for is checked here.
    private bool BusyForSide() => _fileStop is not null || _history.Busy || DialogOpen || _preview is { Quick: false };

    /// <summary>Goes to the folder of a result, and views the file there if asked. Returns why not, or null.</summary>
    private string? GoToFound(FileFinder.Found found, bool view)
    {
        if (_closed || _hidden || _measuring || BusyForSide()) return SideBusy;
        if (WindowState == WindowState.Minimized) WindowState = _stateBefore;
        Activate();
        if (view) Run(ViewFound(found));
        else _ = GoTo(found.Folder, found.Entry.Name, found.Entry.IsFolder);
        return null;
    }

    private async Task ViewFound(FileFinder.Found found)
    {
        var pane = _active;
        var going = GoTo(found.Folder, found.Entry.Name, found.Entry.IsFolder);
        var visit = pane.Visit;
        await going;
        await pane.Settled;
        // Only the file asked for, in the folder asked for, and only if nothing else was done meanwhile.
        if (_closed || _hidden || pane != _active || pane.Visit != visit) return;
        // The user stayed for the file, so why it is not viewed is said.
        if (pane.Folder != found.Folder || pane.List.CurrentEntry?.Name != found.Entry.Name)
        {
            pane.Note ??= "找不到這個檔案，可能已變更。未開啟檢視。";
            return;
        }
        if (BusyForSide())
        {
            pane.Note ??= SideBusy;
            return;
        }
        await ViewFile();
    }

    /// <summary>The full path of a result, under the rules of copying paths from a list. Returns what to say, and whether it failed.</summary>
    private async Task<(string Said, bool Failed)> CopyFound(FileFinder.Found found)
    {
        var path = Path.Combine(found.Folder, found.Entry.Name);
        _paneClipboard.Forget();
        if (!CopyText.IsSafe(path)) return ("路徑含有無法原樣傳送的字元、換行、控制字元或方向符號，為避免貼錯內容，沒有複製。", true);
        try
        {
            await _clipboard.Set(path);
            return ("已複製完整路徑到剪貼簿。", false);
        }
        catch (Exception e) when (e is COMException or TimeoutException)
        {
            Program.Reports?.Report(DiagnosticStage.Clipboard, e);
            return ("剪貼簿正被其他程式使用，請再試一次。", true);
        }
    }
}

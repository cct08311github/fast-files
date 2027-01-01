#if FASTFILES_MEASURE
using System.Runtime.Versioning;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>Only the separate Windows test executable. No file access, path arguments or clipboard.</summary>
[SupportedOSPlatform("windows")]
internal sealed class DropProbeWindow : Window
{
    private readonly Stream _pipe = Console.OpenStandardOutput();
    private readonly DropPad _left, _right;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(60) };
    private int _results;
    private bool _failed, _lifetimeChecked;

    internal DropProbeWindow()
    {
        Title = "FastFiles drop check";
        Width = Tokens.NoticeWidth;
        Height = Tokens.CommandGroup + Tokens.Page * 4;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        CanResize = false;
        _left = Create('L');
        _right = Create('R');
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*") };
        Grid.SetColumn(_right, 1);
        grid.Children.AddRange([_left, _right]);
        Content = grid;
        Opened += (_, _) => _timer.Start();
        _timer.Tick += (_, _) => { _failed = true; Close(); };
        Closing += (_, _) =>
        {
            _timer.Stop();
            _left.Stop();
            _right.Stop();
        };
        Closed += (_, _) =>
        {
            _pipe.WriteByte((byte)(!_failed && _results == 5 && _lifetimeChecked ? '!' : '?'));
            _pipe.Dispose();
        };
    }

    private DropPad Create(char side) => new(
        () => new DropVisit(_ => !_failed && IsVisible, bytes =>
        {
            // Lifetime checks replay stale visits on the owning thread. No such callback is allowed through.
            if (_results >= 5) { _failed = true; return; }
            var marker = bytes is null ? '0' : Match(bytes, false) ? '1' : Match(bytes, true) ? '2' : '?';
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsVisible || _failed) return;
                _pipe.WriteByte((byte)side);
                _pipe.WriteByte((byte)marker);
                _pipe.Flush();
                if (++_results == 5) _ = CheckThenClose();
            });
        }), _ => _failed = true) { Margin = new Thickness(Tokens.Wide) };

    private async Task CheckThenClose()
    {
        try { _lifetimeChecked = Content is Grid grid && await _left.CheckLifetime(grid, _right) && await CheckNotices(); }
        catch (Exception) { _failed = true; }
        if (IsVisible) Close();
    }

    // The actual pane and the text exposed to a screen reader. No provider, clipboard or menu is opened.
    private static async Task<bool> CheckNotices()
    {
        var pane = new PaneView(new ListStyle());
        if (pane.Child is not DockPanel body) return false;
        var label = body.Children.OfType<TextBlock>().Single(t => AutomationProperties.GetAutomationId(t) == "PaneNotice");
        var choice = new Choice([new("leaf", 1, 0, default)], 2);
        var menu = pane.Describe(choice);
        if (!Says(choice.SaysLeftOut)) return false;
        menu.Menu(0);
        var omitted = choice.SaysLeftOut + "有 1 個項目的名稱會被 Windows 當成另一個檔案，沒有放進右鍵選單。";
        if (!Says(omitted)) return false;
        menu.Finish("未完成。");
        if (!Says("未完成。" + omitted)) return false;
        var drag = pane.Describe(choice);
        var copy = pane.Describe(choice);
        drag.Drag(0);
        drag.Finish("無法拖曳這些項目。");
        if (!Says(choice.SaysLeftOut)) return false;
        copy.Copied();
        if (!Says("已複製 1 個名稱到剪貼簿。" + choice.SaysLeftOut)) return false;
        var late = pane.Describe(choice);
        pane.Note = null;
        late.Copied();
        if (!Clear() || !await pane.CheckReading(Says) || !Clear()) return false;

        // Clear the filter without Escape, so the next drag itself must clear the previous notice.
        pane.ShowSample(Listing.Create([choice.Items[0], new("oak", 1, 0, default), new("ash", 1, 0, default)], default));
        pane.List.Marks.All(pane.List.Shown);
        pane.FilterBy("leaf");
        var visible = pane.List.ChooseLater(0).Value;
        if (visible.Items.Length != 1 || visible.Hidden != 2) return false;
        var filtered = pane.Describe(visible);
        filtered.Drag(visible.Items.Length);
        if (!Says(choice.SaysLeftOut)) return false;
        pane.FilterBy("");
        var all = pane.List.ChooseLater(0).Value;
        if (all.Items.Length != 3 || all.Hidden != 0 || !Says(choice.SaysLeftOut)) return false;
        var full = pane.Describe(all);
        if (!Clear()) return false;
        full.Drag(all.Items.Length);
        full.Dispose();
        full.Finish("無法拖曳這些項目。");
        filtered.Finish("無法拖曳這些項目。");
        return Clear();

        bool Clear() => !label.IsVisible && pane.Note is null && string.IsNullOrEmpty(label.Text)
            && string.IsNullOrEmpty(AutomationProperties.GetName(label));
        bool Says(string? text) => label.IsVisible && label.Text == text && AutomationProperties.GetName(label) == text;
    }

    // Compare the fixed fixture verbatim. Never print provider input, even on failure.
    private static bool Match(byte[] bytes, bool several)
    {
        var expected = new byte[128];
        expected[0] = 20;
        expected[16] = 1;
        var names = several ? "C:\\Orchard\\梨.bin\0C:\\Orchard\\青松𠮷.txt\0\0" : "C:\\Orchard\\elm.bin\0\0";
        Encoding.Unicode.GetBytes(names, expected.AsSpan(20));
        return bytes.AsSpan().SequenceEqual(expected);
    }
}

internal sealed partial class PaneView
{
    // Use the same failure path as the reader, with a previously successful listing still visible.
    internal async Task<bool> CheckReading(Func<string, bool> says)
    {
        Folder = @"C:\Grove";
        var previous = Listing.Create([new("leaf", 1, 0, default)], _order, true, folder: Folder);
        Accept(previous, "leaf", true);
        if (!ReadyForFiles || ReadFailed || RefuseMenu()) return false;
        var changes = 0;
        ListingInvalidated += () => changes++;
        _reading.Begin(false);
        var menu = Describe(new Choice([previous[0]], 0));
        menu.Menu(1);
        await ReadingFailed();
        const string warning = "讀取這個資料夾時發生錯誤。目前顯示的是上次的內容。無法拖出項目，請先重新整理。";
        if (changes != 1 || !says(warning) || ReadyForFiles || !ReadFailed
            || Preview() is not { File: null, Problem: "清單讀取失敗，請重新整理後再預覽。" }
            || !ReferenceEquals(previous, List.Listing)) return false;
        menu.Finish("選單已關閉。");
        if (!says(warning + "　選單已關閉。")) return false;
        if (!RefuseMenu() || !says(warning + "　" + PaneReading.CannotMenu)) return false;
        Note = "已複製。";
        if (!says(warning + "　已複製。")) return false;
        Note = null;
        if (!says(warning) || !ReadFailed || ReadyForFiles) return false;

        // A part reached the pane before the failure, while a new order was still pending.
        var partial = Listing.Create([new("oak", 1, 0, default), new("ash", 2, 0, default)],
            new(SortColumn.Name, false), false, folder: Folder);
        _reading.Begin(true);
        Accept(partial, "ash", true);
        _reading.PartShown();
        List.Marks.Add(partial[0]);
        _order = new(SortColumn.Name, true);
        var late = Describe(new Choice([partial[0]], 0));
        Note = "已複製。";
        await ReadingFailed();
        late.Finish("選單已關閉。");
        if (!says("讀取這個資料夾時發生錯誤。目前只顯示這次讀到的部分內容。無法拖出項目，請先重新整理。　已複製。")
            || !Kept("oak")) return false;
        Note = null;

        // A retry without any rows has to keep and reorder the old ones, too.
        _reading.Begin(false);
        _order = new(SortColumn.Name, false);
        if (_reading.Finish(_listing, Listing.Create([], _order, false, "離線。", Folder))) return false;
        await KeepAfterFailure(markEarlier: true);
        if (!says("離線。目前顯示的是上次的內容。無法拖出項目，請先重新整理。") || !Kept("ash")) return false;

        // A small sort finishes immediately, before the read fails. It must already be an earlier snapshot.
        _reading.Begin(false);
        var fresh = Listing.Create(partial.Entries, _order, true, folder: Folder);
        if (!_reading.Finish(_listing, fresh)) return false;
        Accept(fresh, "ash", false);
        if (!ReadyForFiles) return false;
        _reading.Begin(false);
        SetOrder(new(SortColumn.Name, true));
        if (List.Listing.Complete || ReadyForFiles || List.Listing[0].Name != "oak") return false;
        await ReadingFailed();
        if (!says(warning) || !Kept("oak")) return false;

        _reading.Begin(false);
        var empty = Listing.Create([], _order, true, folder: Folder);
        if (!_reading.Finish(_listing, empty)) return false;
        Accept(empty, null, false);
        return ReadyForFiles && !ReadFailed && !RefuseMenu() && List.Listing.Count == 0;

        bool Kept(string first) => !ReadyForFiles && ReadFailed && !List.Listing.Complete
            && List.Listing.Order == Order && List.Listing.Count == 2 && List.Listing[0].Name == first
            && List.CurrentEntry?.Name == "ash" && List.Marks.Contains("ash") && Preview().File is null;
    }
}
#endif

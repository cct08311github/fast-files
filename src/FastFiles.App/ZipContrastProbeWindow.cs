#if FASTFILES_MEASURE
using System.IO.Compression;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FastFiles.Core;
using FastFiles.Core.Archives;

namespace FastFiles.App;

// Only the measurement executable. Exercise the actual virtualised list without changing Windows settings.
internal sealed class ZipContrastProbeWindow : Window
{
    internal ZipContrastProbeWindow()
    {
        Title = "FastFiles ZIP colour check";
        Width = Tokens.NoticeWidth;
        Height = Tokens.Page * 3;
        Opened += (_, _) => Dispatcher.UIThread.Post(() => _ = Check());
    }

    private async Task Check()
    {
        bool passed;
        var before = Look.HighContrast;
        try
        {
            Look.HighContrast = true;
            passed = await ZipWindow.CheckContrast(this);
        }
        catch (Exception) { passed = false; }
        finally { Look.HighContrast = before; }
        using var output = Console.OpenStandardOutput();
        output.Write(passed ? "CHECKED"u8 : "FAILED"u8);
        Close();
    }
}

internal sealed partial class ZipWindow
{
    internal static async Task<bool> CheckContrast(Window owner)
    {
        using var bytes = new MemoryStream();
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in new[] { "a.txt", "b.pdf.cmd", "c.txt", "c.txt" }) archive.CreateEntry(name);
            for (var i = 0; i < RowsShown * 3; i++) archive.CreateEntry($"item{i:D2}.txt");
        }
        var reader = ZipReader.Open(bytes, TimeZoneInfo.Utc, default);
        var (view, _) = ZipView.Read(reader, ZipNameCoding.Automatic, true, default);
        if (view is null || view.Rows.Count != RowsShown * 3 + 4 || view.Rows[0].Name != "a.txt"
            || !ZipText.Disguised(view.Rows[1]) || view.MarkOf(view.Rows[2]) != ZipMark.Refused
            || view.Toggle(view.Rows[0]) != ZipChecking.Done) return false;
        var window = new ZipWindow("sample.zip", view, @"C:\Left", @"C:\Right", false);
        var list = window.Body.Children.OfType<ListBox>().Single();
        var shown = window.ShowDialog<ZipRequest?>(owner);
        try
        {
            foreach (var next in new[] { 0, 1, 2, view.Rows.Count - 1, 0, 1 })
            {
                list.SelectedIndex = next;
                list.ScrollIntoView(next);
                await Dispatcher.UIThread.InvokeAsync(list.UpdateLayout, DispatcherPriority.Background);
                if (!window.IsVisible || list.ContainerFromIndex(next) is not ListBoxItem selected
                    || !window.Matches(selected, true, view.MarkOf(view.Rows[next]))) return false;
                var checkedRows = 0;
                foreach (var container in list.GetRealizedContainers())
                {
                    var index = list.IndexFromContainer(container);
                    if (container is not ListBoxItem item || (uint)index >= (uint)view.Rows.Count
                        || !window.Matches(item, index == next, view.MarkOf(view.Rows[index]))) return false;
                    checkedRows++;
                }
                if (checkedRows < 2 || view.MarkOf(view.Rows[0]) != ZipMark.Checked) return false;
            }
            return window.CheckRowPress(list, view);
        }
        finally
        {
            window.Close(null);
            await shown;
        }
    }

    // Raise events only on this window's own button. No OS input or actual files are needed.
    private bool CheckRowPress(ListBox rows, ZipView view)
    {
        var toggle = Body.Children.OfType<WrapPanel>().SelectMany(panel => panel.Children).OfType<Button>()
            .Single(button => AutomationProperties.GetAutomationId(button) == "ZipToggle");
        using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        var down = new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
        var first = view.Rows[0];
        var second = view.Rows[1];
        rows.SelectedIndex = 0;
        pointer.Capture(toggle);
        toggle.RaiseEvent(new PointerPressedEventArgs(toggle, pointer, toggle, new(1, 1), 1, down, KeyModifiers.None, 1));
        try
        {
            rows.SelectedIndex = 1;
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (view.MarkOf(first) != ZipMark.Checked || view.MarkOf(second) != ZipMark.None) return false;
        }
        finally { pointer.Capture(null); }

        // A cancelled press must not prevent the next direct invocation.
        rows.SelectedIndex = 0;
        pointer.Capture(toggle);
        toggle.RaiseEvent(new PointerPressedEventArgs(toggle, pointer, toggle, new(1, 1), 2, down, KeyModifiers.None, 1));
        pointer.Capture(null);
        rows.SelectedIndex = 1;
        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        return view.MarkOf(first) == ZipMark.Checked && view.MarkOf(second) == ZipMark.Checked;
    }

    private bool Matches(ListBoxItem item, bool selected, ZipMark state)
    {
        if (item.IsSelected != selected || item.Presenter?.Child is not Grid
            { Children: [TextBlock mark, KindIcon icon, TextBlock name, TextBlock size, TextBlock time] } row)
            return false;
        var ink = selected ? Palette.Selected : Palette.Ink;
        return mark.Text == ZipText.Mark(state) && icon.Selected == selected
            && ReferenceEquals(row.Background, selected ? Palette.SelectedRow : Palette.Sheet)
            && ReferenceEquals(mark.Foreground, ink) && ReferenceEquals(name.Foreground, ink)
            && ReferenceEquals(size.Foreground, ink) && ReferenceEquals(time.Foreground, ink);
    }
}
#endif

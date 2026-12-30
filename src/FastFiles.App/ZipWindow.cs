using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FastFiles.Core;
using FastFiles.Core.Archives;

namespace FastFiles.App;

/// <summary>
/// What was asked for in the window of an archive: to unpack the given nodes (null: all), or, where
/// <see cref="Coding"/> is set, only to read the names again in another coding.
/// </summary>
internal sealed record ZipRequest(IReadOnlyList<ZipNode>? Selected, bool ToOther, ZipNameCoding? Coding = null);

/// <summary>
/// The content of an archive, shown like folders. Nothing is unpacked or changed here.
/// ShowDialog&lt;ZipRequest?&gt; returns null when it was only looked at.
/// </summary>
internal sealed partial class ZipWindow : OperationWindow
{
    // The shape of the file list in front of a name, the warning of a program dressed as a document included.
    private sealed class KindIcon : Control
    {
        private readonly FileEntry _entry;
        private readonly Look _look;

        internal KindIcon(ZipNode node, Look look)
        {
            _entry = new(node.Name, node.Size, node.ModifiedUtc, node.IsFolder ? FileAttributes.Directory : FileAttributes.Normal);
            _look = look;
            (Width, Height) = (Tokens.Mark, Tokens.Mark);
            VerticalAlignment = VerticalAlignment.Center;
        }

        internal bool Selected { get; private set; }

        internal void Select(bool selected)
        {
            if (Selected == selected) return;
            Selected = selected;
            InvalidateVisual();
        }

        public override void Render(DrawingContext context) =>
            KindMarks.Draw(context, _look, Selected, _entry, parent: false, stack: false, default, Tokens.Hairline);
    }

    private const int RowsShown = 12;

    internal ZipWindow(string name, ZipView view, string activeFolder, string otherFolder, bool stacked, string? sourceLeftOut,
        string? codingWarning = null)
        : base("ZIP：" + ZipText.Name(name), Tokens.ResultWidth, Tokens.WindowHigh)
    {
        AutomationProperties.SetAutomationId(this, "ZipWindow");
        var title = Label("ZipName", ZipText.Name(name), Palette.Ink, true);
        title.FontFamily = Look.FaceOf(title.Text!).FontFamily;
        var summary = Label("ZipSummary", ZipText.Summary(view, FileList.ShowSize, sourceLeftOut),
            sourceLeftOut is null ? Palette.Quiet : Palette.Warning);
        var path = Label("ZipPath", "", Palette.Ink);
        var detail = Label("ZipDetail", "", Palette.Ink);
        var note = Label("ZipNote", "", Palette.Warning, true);
        AutomationProperties.SetLiveSetting(note, AutomationLiveSetting.Polite);
        var count = Label("ZipChecked", "", Palette.Ink, true);
        var up = Press("ZipUp", "上一層");
        up.Margin = new Thickness(0, 0, Tokens.Gap, 0);
        path.VerticalAlignment = VerticalAlignment.Center;
        var where = new DockPanel();
        DockPanel.SetDock(up, Dock.Left);
        where.Children.AddRange([up, path]);

        var filter = new TextBox { Text = view.Filter, PlaceholderText = "篩選目前資料夾的名稱", MinWidth = Tokens.ChoiceWidth };
        AutomationProperties.SetAutomationId(filter, "ZipFilter");
        AutomationProperties.SetName(filter, "篩選目前資料夾的名稱");
        Palette.Dress(filter, framed: true);
        var tools = new WrapPanel { ItemSpacing = Tokens.Gap, LineSpacing = Tokens.Gap, Children = { filter } };

        var rows = SevenRows();
        var contrast = Look.HighContrast && OperatingSystem.IsWindows();
        if (contrast) rows.Background = Palette.Sheet;
        rows.Height = Tokens.RoomyRow * RowsShown;
        rows.Focusable = true;
        rows.ItemTemplate = new FuncDataTemplate<ZipNode>((node, _) =>
        {
            // Built without one while a row is taken away.
            if (node is null) return new Control();
            var disguised = ZipText.Disguised(node);
            var shown = ZipText.Name(node.Name);
            var state = view.MarkOf(node);
            var mark = new TextBlock { Text = ZipText.Mark(state) };
            if (state == ZipMark.Refused) mark.Foreground = Palette.Warning;
            var icon = new KindIcon(node, Palette);
            // The end of a long name stays in sight, as the real ending is there.
            var words = new TextBlock
            {
                Text = shown, FontFamily = Look.FaceOf(shown).FontFamily, TextTrimming = TextTrimming.PrefixCharacterEllipsis,
            };
            if (disguised) words.Foreground = Palette.Warning;
            var size = new TextBlock { Text = node.IsFolder ? "<DIR>" : FileList.ShowSize(node.Size), TextAlignment = TextAlignment.Right };
            var time = new TextBlock { Text = FileList.ShowTime(node.ModifiedUtc), TextAlignment = TextAlignment.Right };
            var row = new Grid { ColumnDefinitions = Columns() };
            Control[] cells = [mark, icon, words, size, time];
            for (var i = 0; i < cells.Length; i++) Grid.SetColumn(cells[i], i);
            row.Children.AddRange(cells);
            if (contrast) FollowSelection(row, icon, mark, words, size, time);
            return row;
        }, supportsRecycling: false);
        rows.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters = { new Setter(ListBoxItem.PaddingProperty, new Thickness(Tokens.Gap, 0, Tokens.Wide, 0)) },
        });
        AutomationProperties.SetAutomationId(rows, "ZipRows");
        AutomationProperties.SetName(rows, "ZIP 的內容");

        // The headings are the sorting.
        var heading = new Grid { ColumnDefinitions = Columns(), Margin = new Thickness(Tokens.Gap, 0, Tokens.Wide, 0) };
        var sorts = new List<(ZipSort Order, Button Button)>();
        foreach (var (order, column) in ((ZipSort, int)[])[(ZipSort.Name, 2), (ZipSort.Size, 3), (ZipSort.Time, 4)])
        {
            var button = Press("ZipSort" + order, "");
            button.Margin = default;
            button.Padding = new Thickness(Tokens.Tight, 0);
            button.HorizontalAlignment = order == ZipSort.Name ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            Grid.SetColumn(button, column);
            heading.Children.Add(button);
            sorts.Add((order, button));
        }

        var toggle = Press("ZipToggle", "勾選");
        toggle.Margin = default;
        var all = Press("ZipCheckShown", "勾選目前顯示的項目");
        var clear = Press("ZipClear", "清除勾選");
        var choosing = new WrapPanel { LineSpacing = Tokens.Gap, Children = { toggle, all, clear } };

        var target = new ComboBox
        {
            ItemsSource = new[] { ZipText.Destination(true, stacked, otherFolder), ZipText.Destination(false, stacked, activeFolder) },
            SelectedIndex = view.ToOther ? 0 : 1,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsTextSearchEnabled = false,
        };
        AutomationProperties.SetAutomationId(target, "ZipTarget");
        GuardWheel(target);
        AutomationProperties.SetName(target, "解壓縮到");
        target.SelectionChanged += (_, _) => view.ToOther = target.SelectedIndex == 0;

        var unpackAll = Press("ZipUnpackAll", "解壓縮全部", () => Close(new ZipRequest(null, view.ToOther)));
        var unpack = Press("ZipUnpackChecked", "解壓縮勾選的項目", () =>
        {
            if (view.HasChecks) Close(new ZipRequest(view.Selected, view.ToOther));
        });
        unpackAll.IsEnabled = view.CanUnpack;
        var close = Press("ZipClose", "關閉", () => Close(null));
        close.IsCancel = true;

        Body.Children.AddRange([title, summary]);
        if (codingWarning is not null)
            Body.Children.Add(Label("ZipCodingError", codingWarning, Palette.Warning, true));
        ComboBox? coding = null;
        if (view.OfferCoding)
        {
            var codings = Enum.GetValues<ZipNameCoding>();
            var shownAt = Array.IndexOf(codings, view.Wanted);
            coding = new ComboBox
            {
                ItemsSource = codings.Select(value => ZipText.Choice(value, view.Wanted, view.Used)).ToArray(),
                SelectedIndex = shownAt, IsTextSearchEnabled = false,
            };
            AutomationProperties.SetAutomationId(coding, "ZipCoding");
            AutomationProperties.SetName(coding, "名稱編碼。" + ZipText.CodingClears);
            var says = Label("ZipCodingNote", ZipText.CodingClears, Palette.Quiet);
            says.VerticalAlignment = VerticalAlignment.Center;
            tools.Children.AddRange([coding, says]);
            // A changed choice closes the window, so nothing may change it in passing: not an arrow or the wheel on
            // the closed box.
            coding.AddHandler(KeyDownEvent, (_, e) =>
            {
                if (coding.IsDropDownOpen || e.Key is not (Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown)) return;
                e.Handled = true;
                coding.IsDropDownOpen = true;
            }, RoutingStrategies.Tunnel);
            GuardWheel(coding);
            var asked = false;
            void Ask() => Dispatcher.UIThread.Post(() =>
            {
                if (asked || coding.IsDropDownOpen || coding.SelectedIndex < 0 || coding.SelectedIndex == shownAt) return;
                asked = true;
                Close(new ZipRequest(null, view.ToOther, codings[coding.SelectedIndex]));
            });
            coding.SelectionChanged += (_, _) => Ask();
            coding.DropDownClosed += (_, _) => Ask();
        }
        if (!view.CanUnpack) Body.Children.Add(Label("ZipNothing", ZipText.NothingToUnpack, Palette.Warning, true));
        Body.Children.AddRange([where, tools, heading, rows, note, detail, choosing, count,
            Label("ZipTargetLabel", "解壓縮到", Palette.Quiet), target]);

        ZipNode? Current() => rows.SelectedItem as ZipNode;
        void Choices()
        {
            count.Text = ZipText.Checked(view, FileList.ShowSize);
            unpack.IsEnabled = view.HasChecks;
            clear.IsEnabled = view.HasChecks;
            all.IsEnabled = !view.ChildrenCovered && view.Rows.Any(node => node.CanExtract);
        }
        void Display()
        {
            var current = Current();
            if (current is not null) view.Cursor = current;
            var mark = current is null ? ZipMark.Refused : view.MarkOf(current);
            toggle.IsEnabled = mark is not (ZipMark.Refused or ZipMark.Covered);
            toggle.Content = mark switch
            {
                ZipMark.Checked => "取消勾選",
                ZipMark.Covered => "上層已勾選",
                _ => "勾選",
            };
            detail.Text = current is null ? "" : ZipText.Detail(current);
            if (mark == ZipMark.Covered) detail.Text += "\n" + ZipText.AncestorChecked;
            detail.FontFamily = Look.FaceOf(detail.Text).FontFamily;
        }
        // Words and accessible name are changed in place, so that selection, keyboard and scrolling stay.
        void Redraw(Control? container, int index)
        {
            if (container is not ListBoxItem item || rows.ItemsSource is not IReadOnlyList<ZipNode> shown
                || (uint)index >= (uint)shown.Count) return;
            var node = shown[index];
            var mark = view.MarkOf(node);
            if (item.Presenter?.Child is Grid { Children: [TextBlock said, ..] }) said.Text = ZipText.Mark(mark);
            AutomationProperties.SetName(item, ZipText.Row(node, mark, FileList.ShowSize));
        }
        void Refresh()
        {
            foreach (var container in rows.GetRealizedContainers()) Redraw(container, rows.IndexFromContainer(container));
            // The selected row can be kept while out of sight.
            Redraw(rows.ContainerFromIndex(rows.SelectedIndex), rows.SelectedIndex);
            Choices();
            Display();
        }
        rows.ContainerPrepared += (_, e) => Redraw(e.Container, e.Index);
        void Fill()
        {
            var shown = view.Rows;
            var cursor = view.Cursor;
            var at = -1;
            for (var i = 0; cursor is not null && i < shown.Count; i++)
                if (shown[i] == cursor)
                {
                    at = i;
                    break;
                }
            rows.ItemsSource = shown;
            rows.SelectedIndex = at >= 0 ? at : shown.Count > 0 ? 0 : -1;
            if (rows.SelectedIndex >= 0) rows.ScrollIntoView(rows.SelectedIndex);
            path.Text = ZipText.CurrentPath(view.Path);
            path.FontFamily = Look.FaceOf(path.Text).FontFamily;
            up.IsEnabled = view.Folder.Parent is not null;
            foreach (var (order, button) in sorts)
            {
                button.Content = ZipText.Sort(order) + (order != view.Order ? "" : view.Descending ? " ▼" : " ▲");
                AutomationProperties.SetName(button, "依" + ZipText.Sort(order) + "排序"
                    + (order != view.Order ? "" : view.Descending ? "，目前反向" : "，目前正向"));
            }
            Choices();
            Display();
        }
        void FocusRows() => Dispatcher.UIThread.Post(() =>
        {
            if (rows.SelectedIndex >= 0 && rows.ContainerFromIndex(rows.SelectedIndex) is { } item) item.Focus();
            else rows.Focus();
        }, DispatcherPriority.Background);
        void Moved()
        {
            note.Text = "";
            filter.Text = view.Filter;
            Fill();
            FocusRows();
        }
        void Open()
        {
            if (Current() is not { } node) return;
            if (view.Enter(node)) Moved();
            else note.Text = ZipText.OpenFirst;
        }
        void Up()
        {
            if (view.Up()) Moved();
        }
        void Toggle(ZipNode node)
        {
            if (view.Toggle(node) == ZipChecking.AncestorChecked)
            {
                // The row detail already explains the action. Announce the keyboard refusal as well.
                note.Text = "請先取消上層資料夾的勾選。";
                return;
            }
            note.Text = "";
            Refresh();
        }
        foreach (var (order, button) in sorts)
            button.Click += (_, _) =>
            {
                view.Sort(order, order == view.Order && !view.Descending);
                Fill();
            };
        up.Click += (_, _) => Up();
        OnRowClick(toggle, Current, Toggle);
        all.Click += (_, _) =>
        {
            note.Text = view.CheckAllShown() == ZipChecking.AncestorChecked ? ZipText.AncestorChecked : "";
            Refresh();
        };
        clear.Click += (_, _) =>
        {
            view.ClearChecks();
            note.Text = "";
            Refresh();
        };
        rows.SelectionChanged += (_, _) =>
        {
            note.Text = "";
            Display();
        };
        rows.DoubleTapped += (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not null) Open();
        };
        filter.TextChanged += (_, _) =>
        {
            var typed = filter.Text ?? "";
            if (typed == view.Filter) return;
            view.Filter = typed;
            Fill();
        };
        Fill();
        Actions(close, unpackAll, unpack);
        Opened += (_, _) => FocusRows();

        var held = false;
        AddHandler(KeyDownEvent, (_, e) =>
        {
            // Escape closes only the open list, even when the window has a default cancel button.
            if (e.Key == Key.Escape && (target.IsDropDownOpen || coding?.IsDropDownOpen == true))
            {
                e.Handled = true;
                if (target.IsDropDownOpen) target.IsDropDownOpen = false;
                else if (coding is not null) coding.IsDropDownOpen = false;
                return;
            }
            if (target.IsDropDownOpen || coding?.IsDropDownOpen == true) return;
            var inRows = rows.IsKeyboardFocusWithin;
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                if (string.IsNullOrEmpty(filter.Text)) Close(null);
                else
                {
                    filter.Text = view.Filter = "";
                    Fill();
                    FocusRows();
                }
            }
            else if (e.Key == Key.Down && filter.IsKeyboardFocusWithin)
            {
                e.Handled = true;
                FocusRows();
            }
            else if (!inRows || e.KeyModifiers != KeyModifiers.None) return;
            else if (e.Key == Key.Enter) { e.Handled = true; Open(); }
            else if (e.Key == Key.Back) { e.Handled = true; Up(); }
            else if (e.Key == Key.Space)
            {
                e.Handled = true;
                if (held) return;
                held = true;
                if (Current() is { } node) Toggle(node);
            }
        }, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, e) => { if (e.Key == Key.Space) held = false; }, RoutingStrategies.Tunnel);
        Deactivated += (_, _) => held = false;
    }

    // In high contrast a warning uses the same system foreground as the rest of its row.
    // The warning shape and the words on the row remain visible independently of the colour.
    private void FollowSelection(Grid row, KindIcon icon, params TextBlock[] cells)
    {
        ListBoxItem? owner = null;
        row.AttachedToVisualTree += (_, _) =>
        {
            owner = row.FindAncestorOfType<ListBoxItem>();
            if (owner is not null) owner.PropertyChanged += Changed;
            Paint();
        };
        row.DetachedFromVisualTree += (_, _) =>
        {
            if (owner is not null) owner.PropertyChanged -= Changed;
            owner = null;
        };
        void Changed(object? sender, AvaloniaPropertyChangedEventArgs change)
        {
            if (change.Property == ListBoxItem.IsSelectedProperty) Paint();
        }
        void Paint()
        {
            var selected = owner?.IsSelected == true;
            row.Background = selected ? Palette.SelectedRow : Palette.Sheet;
            var ink = Palette.Of(RowColors.Of(RowPart.Text, selected));
            foreach (var cell in cells) cell.Foreground = ink;
            icon.Select(selected);
        }
    }

    // Mark, shape, name, size, time.
    private static ColumnDefinitions Columns() =>
    [
        new(Tokens.CheckedColumn + Tokens.Gap, GridUnitType.Pixel), new(Tokens.MarkColumn, GridUnitType.Pixel),
        new(GridLength.Star), new(Tokens.SizeColumn + Tokens.Gap, GridUnitType.Pixel),
        new(Tokens.DateColumn + Tokens.Page + Tokens.Gap, GridUnitType.Pixel),
    ];
}

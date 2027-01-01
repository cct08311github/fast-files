using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>The notices scroll, but the choices and the way to the next item stay in reach.</summary>
internal abstract class OperationWindow : Window
{
    protected readonly Look Palette = Look.For(Application.Current?.ActualThemeVariant);
    private readonly ScrollViewer _scroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
    };
    private readonly StackPanel _bottom = new() { Spacing = Tokens.Gap, Margin = new Thickness(0, Tokens.Gap, 0, 0) };
    protected readonly StackPanel Body = new() { Spacing = Tokens.Gap };

    protected OperationWindow(string title, double width = Tokens.ResultWidth, double height = Tokens.ResultHeight)
    {
        Title = title;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = Look.Font;
        FontSize = Tokens.Text;
        Background = Palette.Ground;
        Foreground = Palette.Ink;
        if (Screens.Primary is { } screen)
        {
            width = Math.Min(width, screen.WorkingArea.Width / screen.Scaling);
            height = Math.Min(height, screen.WorkingArea.Height / screen.Scaling - Tokens.TitleBar);
        }
        (Width, Height) = (width, height);
        (MinWidth, MinHeight) = (Math.Min(width, Tokens.PromptWidth), Math.Min(height, Tokens.PreviewShort));
        _scroll.Content = Body;
        DockPanel.SetDock(_bottom, Dock.Bottom);
        Content = new DockPanel { Margin = new Thickness(Tokens.Wide), Children = { _bottom, _scroll } };
    }

    protected static TextBlock Label(string id, string text, IBrush ink, bool bold = false)
    {
        var label = new TextBlock
        {
            Text = text, Foreground = ink, TextWrapping = TextWrapping.Wrap, FontSize = Tokens.Text,
            FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
        };
        AutomationProperties.SetAutomationId(label, id);
        return label;
    }

    protected static Button Press(string id, string text, Action? click = null)
    {
        var button = new Button { Content = text, Margin = new Thickness(Tokens.Gap, 0, 0, 0) };
        if (click is not null) button.Click += (_, _) => click();
        AutomationProperties.SetAutomationId(button, id);
        return button;
    }

    // A wheel intended for the page must not change a collapsed choice, even when it has focus.
    protected void GuardWheel(ComboBox choice) =>
        choice.AddHandler(PointerWheelChangedEvent, (_, e) =>
        {
            if (choice.IsDropDownOpen) return;
            e.Handled = true;
            // The page can be taller than a small desktop. Scroll by three rows just as in FileList.
            var top = _scroll.Offset.Y - e.Delta.Y * Tokens.RoomyRow * 3;
            _scroll.Offset = new Vector(0, Math.Clamp(top, 0, Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height)));
        }, RoutingStrategies.Tunnel);

    // A press belongs to the row that was shown then. The button may also be invoked without a press.
    protected void OnRowClick<T>(Button button, Func<T?> current, Action<T> choose, Action? changed = null)
        where T : class
    {
        var press = new RowPress<T>();
        button.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(button).Properties.IsLeftButtonPressed) press.PointerDown(current(), e.Pointer.Id);
        }, RoutingStrategies.Tunnel);
        // Button.OnPointerReleased raises Click synchronously before the bubble handler, even when
        // the button handles the release. Explicit capture can outlive the release.
        button.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left) press.PointerEnded(e.Pointer.Id);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        button.PointerCaptureLost += (_, e) => press.PointerEnded(e.Pointer.Id);
        button.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Space) press.SpaceDown(current());
        }, RoutingStrategies.Tunnel);
        // Let the button deliver its click first. Releasing outside, or moving focus, can cancel it.
        AddHandler(KeyUpEvent, (_, e) =>
        {
            if (e.Key == Key.Space) press.SpaceEnded();
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        button.LostFocus += (_, _) => press.SpaceEnded();
        button.Click += (_, _) =>
        {
            var row = current();
            if (button.IsEffectivelyEnabled && row is not null && press.Matches(row)) choose(row);
            else changed?.Invoke();
        };
    }

    /// <summary>A list of seven whole rows. The theme pads a row to far more than that, and a row out of sight has no
    /// control, so a screen reader would not find it.</summary>
    protected static ListBox SevenRows()
    {
        var list = new ListBox { Height = Tokens.RoomyRow * 7 };
        list.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(ListBoxItem.PaddingProperty, new Thickness(Tokens.Gap, 0)),
                new Setter(HeightProperty, Tokens.RoomyRow),
                new Setter(ListBoxItem.VerticalContentAlignmentProperty, VerticalAlignment.Center),
            },
        });
        return list;
    }

    protected void Actions(Button last, params ReadOnlySpan<Button> before)
    {
        var row = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.AddRange(before.ToArray());
        row.Children.Add(last);
        _bottom.Children.Add(row);
        Opened += (_, _) => last.Focus();
    }

    /// <summary>Only format the visible item, even for a large batch. The reminder button cycles past ordinary items.</summary>
    protected void Browse(int count, Func<int, string> detail, Func<int, bool> attention, int start = 0)
    {
        if (count == 0) return;
        var position = Label("OperationPosition", "", Palette.Ink, true);
        var text = Label("OperationDetail", "", Palette.Ink);
        AutomationProperties.SetLiveSetting(position, AutomationLiveSetting.Polite);
        var sheet = new Border
        {
            Background = Palette.Sheet, Padding = new Thickness(Tokens.Wide),
            Child = new StackPanel { Spacing = Tokens.Gap, Children = { position, text } },
        };
        Body.Children.Add(sheet);
        var index = start;
        var previous = Press("OperationPrevious", "上一項");
        var next = Press("OperationNext", "下一項");
        int Find(int from)
        {
            for (var i = from; i < count; i++)
                if (attention(i)) return i;
            return -1;
        }
        var first = Find(0);
        var multiple = first >= 0 && Find(first + 1) >= 0;
        var reminder = Press("OperationNextNotice", multiple ? "下一項提醒" : "查看提醒");
        reminder.IsVisible = first >= 0;
        void Display(int number)
        {
            if ((uint)number >= (uint)count) return;
            index = number;
            previous.IsEnabled = index > 0;
            next.IsEnabled = index < count - 1;
            reminder.IsEnabled = multiple || index != first;
            var note = attention(index);
            position.Foreground = note ? Palette.Warning : Palette.Ink;
            position.Text = $"第 {index + 1:N0} 項，共 {count:N0} 項" + (note ? "　請留意" : "");
            var value = detail(index);
            text.FontFamily = Look.FaceOf(value).FontFamily;
            text.Text = value;
            _scroll.Offset = new Vector(0, sheet.Bounds.Top);
        }
        Display(index);
        if (count == 1) return;
        previous.Click += (_, _) => Display(index - 1);
        next.Click += (_, _) => Display(index + 1);
        reminder.Click += (_, _) =>
        {
            var following = multiple ? Find(index + 1) : first;
            Display(following < 0 ? first : following);
        };
        _bottom.Children.Add(new WrapPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right, Children = { previous, next, reminder },
        });
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.Alt || e.Key is not (Key.Left or Key.Right)) return;
            e.Handled = true;
            Display(e.Key == Key.Left ? index - 1 : index + 1);
        }, RoutingStrategies.Tunnel);
    }
}

/// <summary>ShowDialog&lt;Confirmed?&gt; returns null on cancellation, including closing the window.</summary>
internal sealed class OperationConfirmWindow : OperationWindow
{
    public OperationConfirmWindow(OperationPlan plan, FileOperations.ConflictDecisions? decisions = null)
        : base("確認" + OperationText.Verb(plan.Request.Kind))
    {
        var kind = plan.Request.Kind;
        var valid = Enum.IsDefined(kind);
        var notes = new Dictionary<int, string>();
        var permanent = new HashSet<int>();
        var needed = Confirmed.None;
        var shown = decisions?.WarningsForConfirmation() ?? plan.Warnings;
        // One run has one target folder, so this holds for every file of it or for none.
        var noPermissionsThere = shown.Any(w => w.TargetKeepsNone);
        foreach (var warning in shown)
        {
            if ((uint)warning.Number >= (uint)plan.Items.Count) valid = false;
            var (label, consent) = warning.Kind switch
            {
                WarningKind.PermanentDelete => ("永久刪除", Confirmed.PermanentDelete),
                WarningKind.KeepsOldPermissions => ("保留原有權限", Confirmed.KeepsOldPermissions),
                WarningKind.LosesStreams => ("可能遺失附加資料", Confirmed.LosesStreams),
                WarningKind.LosesPermissions => (noPermissionsThere ? "目的地無法保留權限" : "改用目的資料夾權限",
                    Confirmed.LosesPermissions),
                WarningKind.HardLinked => ("有硬連結", Confirmed.None),
                WarningKind.LinkSkipped => ("略過連結", Confirmed.None),
                WarningKind.OpenElsewhere => ("檔案正在使用", Confirmed.None),
                _ => ("", Confirmed.None),
            };
            if (label.Length == 0) valid = false;
            if (consent == Confirmed.PermanentDelete)
            {
                if (!valid || kind != OperationKind.Delete || plan.Items[warning.Number].Refused != Reason.None)
                    valid = false;
                else permanent.Add(warning.Number);
            }
            needed |= consent;
            notes[warning.Number] = notes.TryGetValue(warning.Number, out var previous) ? previous + "、" + label : label;
        }
        int refused = 0, conflicts = 0, disguised = 0, skipped = 0, overwritten = 0, renamed = 0;
        for (var i = 0; i < plan.Items.Count; i++)
        {
            var item = plan.Items[i];
            if (item.Number != i) valid = false;
            if (item.Refused != Reason.None) refused++;
            else if (item.Conflict is not null)
            {
                conflicts++;
                switch (decisions?.ChoiceFor(i))
                {
                    case ConflictChoice.Skip: skipped++; break;
                    case ConflictChoice.Overwrite: overwritten++; break;
                    case ConflictChoice.KeepBoth: renamed++; break;
                    case null: break;
                    default: valid = false; break;
                }
            }
            if (!item.Source.IsFolder && (SafeNames.IsDisguised(item.RelativePath) ||
                kind == OperationKind.Rename && OperationText.Target(plan, item) is { } name && SafeNames.IsDisguised(name)))
            {
                disguised++;
                notes.TryAdd(i, "請核對程式檔的副檔名");
            }
        }
        var available = plan.Items.Count - refused - skipped;
        var action = permanent.Count > 0 && permanent.Count == available ? "永久刪除" : OperationText.Verb(kind);
        var heading = !valid ? "無法核對這次操作，請取消。" : OperationText.Question(kind, available, permanent.Count);
        Body.Children.Add(Label("OperationQuestion", heading, Palette.Ink, true));
        if (plan.Request.Items?.SaysLeftOut is { } leftOut) Body.Children.Add(Label("OperationLeftOut", leftOut, Palette.Warning));
        if (refused > 0) Body.Children.Add(Label("OperationRefused", $"有 {refused:N0} 項無法處理，請查看個別原因。", Palette.Warning));
        if (conflicts > 0)
        {
            var summary = decisions is null ? $"{conflicts:N0} 項同名，稍後請另選處理方式。"
                : $"同名項目已選擇覆寫 {overwritten:N0} 項、更名保留 {renamed:N0} 項、略過 {skipped:N0} 項。"
                    + (overwritten > 0 ? "覆寫無法復原。" : "");
            Body.Children.Add(Label("OperationConflicts", summary, overwritten > 0 ? Palette.Warning : Palette.Quiet));
        }
        if (disguised > 0) Body.Children.Add(Label("OperationPrograms", $"{disguised:N0} 項看似文件，最後的副檔名卻屬於程式檔。", Palette.Warning, true));
        var warnings = OperationText.Warnings(shown);
        if (warnings.Length != 0) Body.Children.Add(Label("OperationWarnings", warnings, Palette.Warning, true));

        var changesProgram = plan.Items.Any(i => OperationText.ChangesProgramEnding(plan, i));
        var tooMany = OperationText.TooManyRenames(plan);
        var checkServer = OperationText.WarnAboutServer(plan, decisions);
        var serverAccepted = !checkServer;
        var endingAccepted = !changesProgram;
        var limitAccepted = !tooMany;
        var accepted = Confirmed.None;
        var allow = valid && available > 0;
        bool Ready() => allow && accepted == needed && endingAccepted && limitAccepted && serverAccepted;
        var proceed = Press("OperationProceed", action, () =>
        {
            if (Ready()) Close(accepted);
        });
        proceed.IsEnabled = Ready();
        proceed.IsVisible = allow;
        void Ask(Confirmed flag, string id, string caption, bool ending = false)
        {
            if (!allow || !(ending ? changesProgram : needed.HasFlag(flag))) return;
            var check = new CheckBox { Content = Label(id + "Text", caption, Palette.Ink), HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetAutomationId(check, id);
            AutomationProperties.SetName(check, caption);
            check.IsCheckedChanged += (_, _) =>
            {
                if (ending) endingAccepted = check.IsChecked == true;
                else if (check.IsChecked == true) accepted |= flag;
                else accepted &= ~flag;
                proceed.IsEnabled = Ready();
            };
            Body.Children.Add(check);
        }
        Ask(Confirmed.None, "OperationProgramEnding", plan.Items.Count == 1
            ? "我了解副檔名改變後，開啟這個檔案時可能執行程式或改變開啟方式。"
            : "我了解部分檔案的程式副檔名將改變，可能執行程式或改變開啟方式。", ending: true);
        if (allow && checkServer)
        {
            const string message = "我了解共用磁碟可能無法阻止他人同時寫入。請先確認沒有其他人修改檔案。無法確認檔案身分時不會覆寫或移除來源。";
            var server = new CheckBox { Content = Label("OperationServerText", message, Palette.Warning, true),
                HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetAutomationId(server, "OperationServer");
            AutomationProperties.SetName(server, message);
            server.IsCheckedChanged += (_, _) => { serverAccepted = server.IsChecked == true; proceed.IsEnabled = Ready(); };
            Body.Children.Add(server);
        }
        if (allow && tooMany)
        {
            var message = $"我了解完成超過 {UndoHistory.BatchLimit:N0} 項時，整批無法用 Ctrl+Z 復原。";
            var limit = new CheckBox { Content = Label("OperationBatchLimitText", message, Palette.Warning, true),
                HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetAutomationId(limit, "OperationBatchLimit");
            AutomationProperties.SetName(limit, message);
            limit.IsCheckedChanged += (_, _) => { limitAccepted = limit.IsChecked == true; proceed.IsEnabled = Ready(); };
            Body.Children.Add(limit);
        }
        Ask(Confirmed.PermanentDelete, "OperationPermanentDelete", "我了解永久刪除無法復原");
        Ask(Confirmed.KeepsOldPermissions, "OperationPermissions", "同意保留原有權限，可能讓更多人存取");
        Ask(Confirmed.LosesStreams, "OperationStreams", "同意複本可能遺失來源標記或其他附加資料");
        Ask(Confirmed.LosesPermissions, "OperationOwnPermissions",
            noPermissionsThere ? "同意遺失檔案自己設定的權限" : "同意改用目的資料夾的權限");
        Browse(plan.Items.Count, i => OperationText.Planned(plan, plan.Items[i], notes.GetValueOrDefault(i), decisions),
            i => notes.ContainsKey(i) || plan.Items[i].Refused != Reason.None || plan.Items[i].Conflict is not null);
        var cancel = Press("OperationCancel", allow ? "取消" : "關閉", () => Close(null));
        cancel.IsCancel = true;
        Actions(cancel, proceed);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(null); }
            else if (e.Key == Key.Enter && proceed.IsKeyboardFocusWithin && (kind == OperationKind.Delete || needed != Confirmed.None || checkServer || changesProgram || kind == OperationKind.Rename && plan.Items.Count > 1))
                e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }
}

/// <summary>Pure review: this dialog cannot start, resume or repeat an operation.</summary>
internal sealed class OperationResultWindow : OperationWindow
{
    public OperationResultWindow(OperationPlan plan, OperationResult result) : base(OperationText.Verb(plan.Request.Kind) + "結果")
    {
        var summary = OperationText.Summary(plan, result);
        var match = plan.Id == result.Id && plan.Items.Count == result.Items.Count;
        bool NeedsAttention(ItemResult item) => Attention(item, plan.Request.Kind == OperationKind.Rename);
        var start = -1;
        for (var i = 0; match && i < result.Items.Count; i++)
        {
            var item = result.Items[i];
            match = item.Number == i && plan.Items[i].Number == i;
            if (start < 0 && NeedsAttention(item)) start = i;
        }
        var warning = !match || start >= 0 || OperationText.BatchWarning(result);
        Body.Children.Add(Label("OperationSummary", summary, warning ? Palette.Warning : Palette.Ink, true));
        if (match) Browse(result.Items.Count, i => OperationText.Item(plan, result, i), i => NeedsAttention(result.Items[i]), Math.Max(0, start));
        Done();
    }

    public OperationResultWindow(UndoRecord record, OperationResult result) : base("復原結果")
    {
        Browse(1, _ => OperationText.Undo(record, result), _ => !result.IsUndoOf(record) || result.Items is not [{ Number: 0 } item] || Attention(item));
        Done();
    }

    private static bool Attention(ItemResult item, bool rename = false) => item.Outcome != Outcome.Done || item.Reason != Reason.None ||
        item.NotRecorded || item.SourceChangedAfterCopy || item.TempLeft is not null || item.Retention is not null
        || !rename && item.AlternateName is not null || item.WindowsError != 0;

    private void Done()
    {
        var close = Press("OperationClose", "關閉", () => Close());
        close.IsCancel = true;
        Actions(close);
    }
}

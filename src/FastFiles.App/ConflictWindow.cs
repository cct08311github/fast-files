using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>NewName belongs to this item alone, even when the choice applies to the rest of the batch.</summary>
internal sealed record ConflictResponse(ConflictChoice Choice, bool ApplyToRemaining, string? NewName);

/// <summary>Asks about one planned conflict without opening either file. Closing the window cancels the batch.</summary>
internal sealed class ConflictWindow : Window
{
    public ConflictWindow(PlannedItem item, string? suggestedName, int remaining, Func<string, bool> reserved)
    {
        var conflict = item.Conflict ?? throw new ArgumentException("A planned conflict is required.", nameof(item));
        var look = Look.For(Application.Current?.ActualThemeVariant);
        Title = "同名檔案";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = Look.Font;
        FontSize = Tokens.Text;
        Background = look.Ground;
        Foreground = look.Ink;
        var width = Tokens.ResultWidth;
        var height = Tokens.ResultHeight;
        if (Screens.Primary is { } screen)
        {
            width = Math.Min(width, screen.WorkingArea.Width / screen.Scaling);
            height = Math.Min(height, screen.WorkingArea.Height / screen.Scaling - Tokens.TitleBar);
        }
        (Width, Height) = (width, height);
        (MinWidth, MinHeight) = (Math.Min(width, Tokens.PromptWidth), Math.Min(height, Tokens.PreviewShort));

        var name = new TextBox
        {
            Text = suggestedName ?? "", PlaceholderText = "請輸入新名稱", TextWrapping = TextWrapping.Wrap,
            FontFamily = Look.FaceOf(suggestedName ?? item.RelativePath).FontFamily,
        };
        look.Dress(name, true);
        AutomationProperties.SetAutomationId(name, "ConflictNewName");
        AutomationProperties.SetName(name, "保留兩者時使用的新名稱");
        var hint = Label("", look.Quiet);
        AutomationProperties.SetAutomationId(hint, "ConflictNameHint");
        AutomationProperties.SetLiveSetting(hint, AutomationLiveSetting.Polite);

        var applyText = $"本次操作其餘同名項目也這樣處理（還有 {remaining:N0} 項）";
        var apply = new CheckBox
        {
            Content = Label(applyText, look.Ink), IsVisible = remaining > 0, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(apply, applyText);
        AutomationProperties.SetAutomationId(apply, "ConflictApply");
        var scope = Label("選覆寫會連續取代這一批符合條件的檔案，無法復原。無法覆寫的項目會另外詢問或拒絕處理。選更名時，其他項目會各自取名。", look.Quiet);
        scope.IsVisible = false;
        apply.IsCheckedChanged += (_, _) => scope.IsVisible = apply.IsChecked == true;

        var keep = Press("ConflictKeepBoth", "更名並保留兩者");
        var skip = Press("ConflictSkip", "略過");
        var overwrite = Press("ConflictOverwrite", "覆寫");
        var cancel = Press("ConflictCancel", "取消操作");
        overwrite.IsEnabled = conflict.MayOverwrite;
        cancel.IsCancel = true;
        var warning = Label(conflict.MayOverwrite
            ? "覆寫會取代目的檔原有的內容，無法復原。用鍵盤覆寫時，請移到「覆寫」再按空白鍵。"
            : "無法覆寫。" + WhyNot(conflict), look.Warning);
        AutomationProperties.SetAutomationId(warning, "ConflictWarning");

        string? CheckedName()
        {
            var value = name.Text ?? "";
            var possible = FileOperations.CanRename(item, value);
            var valid = possible && !reserved(value);
            keep.IsEnabled = valid;
            hint.Text = !possible ? InvalidName(item, value) : valid ? "目的地的原有項目會保留。"
                : "這一批已有其他項目使用這個名稱，請換一個名稱。";
            hint.Foreground = valid ? look.Quiet : look.Warning;
            return valid ? value : null;
        }

        bool Apply() => remaining > 0 && apply.IsChecked == true;
        name.TextChanged += (_, _) => CheckedName();
        CheckedName();
        keep.Click += (_, _) =>
        {
            // A click can precede delivery of TextChanged. Check the current value before returning it.
            if (CheckedName() is { } value) Close(new ConflictResponse(ConflictChoice.KeepBoth, Apply(), value));
        };
        skip.Click += (_, _) => Close(new ConflictResponse(ConflictChoice.Skip, Apply(), null));
        overwrite.Click += (_, _) =>
        {
            if (conflict.MayOverwrite) Close(new ConflictResponse(ConflictChoice.Overwrite, Apply(), null));
        };
        cancel.Click += (_, _) => Close(null);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(null); }
            else if (e.Key == Key.Enter && overwrite.IsKeyboardFocusWithin) e.Handled = true;
        }, RoutingStrategies.Tunnel);

        var heading = conflict.Target.IsFolder ? "目的地已有同名資料夾" : "目的地已有同名檔案";
        var body = new StackPanel
        {
            Spacing = Tokens.Gap,
            Children =
            {
                Label(heading, look.Ink, true), Compare(item.RelativePath, item.Source, conflict, look),
                Label("保留兩者時使用的新名稱", look.Ink, true), name, hint, apply, scope,
            },
        };
        var bottom = new StackPanel
        {
            Margin = new Thickness(0, Tokens.Gap, 0, 0),
            Children =
            {
                warning,
                new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Children = { keep, skip, overwrite, cancel } },
            },
        };
        var content = new DockPanel { Margin = new Thickness(Tokens.Wide) };
        DockPanel.SetDock(bottom, Dock.Bottom);
        content.Children.Add(bottom);
        content.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = body,
        });
        Content = content;
        Opened += (_, _) =>
        {
            name.Focus();
            var value = name.Text ?? "";
            name.SelectionStart = 0;
            name.SelectionEnd = !item.Source.IsFolder && SafeNames.CanSeparateEnding(value)
                ? value.Length - SafeNames.EndingOf(value).Length : value.Length;
        };
    }

    private static Button Press(string id, string label)
    {
        var button = new Button { Content = label, Margin = new Thickness(Tokens.Gap, Tokens.Gap, 0, 0) };
        AutomationProperties.SetAutomationId(button, id);
        return button;
    }

    private static TextBlock Label(string text, IBrush ink, bool bold = false) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Foreground = ink, FontSize = Tokens.Text,
        FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
    };

    private static Grid Compare(string sourceName, ItemStamp source, Conflict conflict, Look look)
    {
        var target = conflict.Target;
        var grid = new Grid
        {
            Background = look.Sheet,
            ColumnDefinitions = [new(GridLength.Auto), new(GridLength.Star), new(GridLength.Star)],
            RowDefinitions = [new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Auto)],
        };

        void Cell(int column, int row, TextBlock label)
        {
            label.Margin = new Thickness(Tokens.Gap, Tokens.Narrow);
            Grid.SetColumn(label, column);
            Grid.SetRow(label, row);
            grid.Children.Add(label);
        }

        void FileColumn(int column, string role, string id, string? path, ItemStamp stamp, bool unknown = false)
        {
            var program = path is not null && !stamp.IsFolder && SafeNames.IsProgram(path);
            var kind = unknown ? "項目" : stamp.IsLink ? "連結" : stamp.IsFolder ? "資料夾" : program ? "程式檔" : "檔案";
            if (program) kind += $"（{SafeNames.Shown(SafeNames.EndingOf(path!))}）";
            Cell(column, 0, Label(role + kind, program ? look.Warning : look.Ink, true));
            var file = Label(path is null ? "無法確認名稱" : SafeNames.Shown(path), look.Ink);
            file.FontFamily = Look.FaceOf(path ?? "").FontFamily;
            AutomationProperties.SetAutomationId(file, id + "Name");
            Cell(column, 1, file);
            var size = Label(unknown ? "不明" : stamp.IsFolder ? "—" : $"{stamp.Size:N0} 位元組", look.Ink, source.Size != target.Size);
            var time = Label(Modified(stamp.Modified), look.Ink, source.Modified != target.Modified);
            size.TextAlignment = time.TextAlignment = TextAlignment.Right;
            AutomationProperties.SetAutomationId(size, id + "Size");
            AutomationProperties.SetAutomationId(time, id + "Modified");
            Cell(column, 2, size);
            Cell(column, 3, time);
        }

        Cell(0, 1, Label("名稱", look.Quiet));
        Cell(0, 2, Label("大小", look.Quiet));
        Cell(0, 3, Label("修改時間", look.Quiet));
        FileColumn(1, "來源", "ConflictSource", sourceName, source);
        FileColumn(2, "目的地現有", "ConflictTarget", conflict.ExistingName, target, conflict.DetailsUnavailable);
        return grid;
    }

    private static string Modified(long ticks) => ticks <= 0 || ticks > DateTime.MaxValue.Ticks ? "不明"
        : new DateTime(ticks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);

    private static string InvalidName(PlannedItem item, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "若要保留兩者，請輸入新名稱。";
        if (name.Length > 255) return "名稱太長，請縮短後再試。";
        if (name.Equals(item.RelativePath, StringComparison.OrdinalIgnoreCase)
            || name.Equals(item.Conflict?.ExistingName, StringComparison.OrdinalIgnoreCase)) return "請換一個名稱，只改大小寫仍會同名。";
        if (SafeNames.Shown(name) != name) return "名稱含有看不見的字元，請移除後再試。";
        if (!SafeNames.IsNewName(name)) return "請避開保留名稱、特殊字元，以及結尾的句點或空格。";
        if (!item.Source.IsFolder && (SafeNames.IsProgram(name) || SafeNames.IsProgram(item.RelativePath)))
            return "請保留原副檔名，避免更名後改變檔案的執行方式。";
        return "無法使用這個名稱，請換一個名稱或略過。";
    }

    private static string WhyNot(Conflict conflict) => conflict.WhyNot switch
    {
        Reason.UnknownIdentity => "無法確認來源和目的地是不同檔案。",
        Reason.SameFile => "來源與目的地是同一個檔案。",
        Reason.CaseTwin => "有多個名稱只差在大小寫，無法確認要取代哪一個。",
        Reason.ReadOnlyTarget => "目的檔是唯讀檔案。",
        Reason.LinkConflict or Reason.UnsupportedLink => "來源或目的地是連結。",
        Reason.InUse => "檔案使用中。",
        Reason.CannotKeepPermissions => "無法保留目的檔的存取權限。",
        Reason.CannotKeepStreams => "目的地無法保留檔案的所有資料。",
        Reason.OnlineOnly => "檔案尚未下載到這台電腦。",
        Reason.NoValidTime => "無法確認檔案的修改時間。",
        _ when conflict.Target.IsFolder => "目的地的同名項目是資料夾。",
        _ when conflict.Target.Attributes.HasFlag(FileAttributes.Encrypted) => "目的檔已加密。",
        _ => "目前無法安全取代這個項目，請更名保留兩者或略過。",
    };
}

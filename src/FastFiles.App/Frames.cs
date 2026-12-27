using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>A piece of a paragraph, and whether the other version has it too.</summary>
internal readonly record struct Piece(string Text, bool Changed = false);

/// <summary>One paragraph beside its other version; null where a side does not have it.</summary>
internal sealed record ComparedLine(Piece[]? Before, Piece[]? After, bool Heading = false);

internal sealed record Workspace(string Name, string Left, string Right, bool Current = false);

/// <summary>
/// How the document view and the choice of a workspace are to look, from docs/design.md. Nothing in the program makes
/// them yet, so that nobody can press what does nothing; only the pictures are taken from here, with made-up content.
/// </summary>
internal static class Frames
{
    /// <summary>Two versions side by side. What is the same is quiet; what differs has colour, a line and a sign.</summary>
    public static Control Compare(Look look, string workspace, string before, string after, string summary, IReadOnlyList<ComparedLine> lines)
    {
        var top = new Grid { Height = Tokens.TopBar, ColumnDefinitions = [new(GridLength.Star), new(GridLength.Auto), new(GridLength.Star)] };
        var field = new Border
        {
            Width = Tokens.CommandWidth, Height = Tokens.CommandHeight, VerticalAlignment = VerticalAlignment.Center,
            Background = look.Sheet, CornerRadius = new CornerRadius(Tokens.Radius), Padding = new Thickness(Tokens.Gap, 0),
            Child = Text("找檔案、資料夾或指令　　Ctrl K", look.Quiet),
        };
        Grid.SetColumn(field, 1);
        var name = Text(workspace, look.Quiet);
        name.Margin = new Thickness(Tokens.Wide, 0);
        var settings = Text("設定", look.Quiet, Tokens.Small);
        settings.HorizontalAlignment = HorizontalAlignment.Right;
        settings.Margin = new Thickness(Tokens.Wide, 0);
        Grid.SetColumn(settings, 2);
        top.Children.AddRange([name, field, settings]);

        var sheets = new Grid
        {
            Margin = new Thickness(Tokens.Gap, 0),
            ColumnDefinitions = [new(GridLength.Star), new(new GridLength(Tokens.Gap)), new(GridLength.Star)],
        };
        var left = Side(look, before, lines, false);
        var right = Side(look, after, lines, true);
        Grid.SetColumn(right, 2);
        sheets.Children.AddRange([left, right]);

        var said = Text(summary, look.Quiet, Tokens.Small);
        said.Margin = new Thickness(Tokens.Wide, Tokens.Tight);
        var keys = new ButtonBar(("Alt ↓", "下一處不同", () => { }), ("Alt ↑", "上一處", () => { }), ("Esc", "回到清單", () => { }))
        { Margin = new Thickness(Tokens.Gap, Tokens.Tight), Height = Tokens.BarHeight - 2 * Tokens.Tight };
        keys.UseLook(look);
        var bottom = new StackPanel { Children = { said, keys } };

        var all = new DockPanel { Background = look.Ground };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        all.Children.AddRange([top, bottom, sheets]);
        return all;
    }

    private static Control Side(Look look, string name, IReadOnlyList<ComparedLine> lines, bool after)
    {
        var head = Text(name, look.Ink);
        head.Height = Tokens.PaneBar;
        head.Margin = new Thickness(Tokens.Page + Tokens.Sign, Tokens.Gap, Tokens.Page, Tokens.Gap);
        head.FontWeight = FontWeight.SemiBold;
        // Each row is as high as the longer of its two paragraphs, on both sides alike: that keeps them level.
        var body = new StackPanel();
        foreach (var line in lines)
        {
            var (own, other) = after ? (line.After, line.Before) : (line.Before, line.After);
            var row = new Grid
            {
                ColumnDefinitions = [new(new GridLength(Tokens.Sign)), new(GridLength.Star)],
                Margin = new Thickness(Tokens.Page, line.Heading ? Tokens.Wide : 0, Tokens.Page, Tokens.Narrow),
            };
            var changed = own?.Any(p => p.Changed) == true || other?.Any(p => p.Changed) == true || own is null || other is null;
            var colour = after ? look.Added : look.Removed;
            var sign = own is not null && changed ? Text(after ? "+" : "−", colour) : null;
            if (sign is not null)
            {
                sign.VerticalAlignment = VerticalAlignment.Top;
                sign.LineHeight = Tokens.DocumentLine;
                sign.FontWeight = FontWeight.SemiBold;
                row.Children.Add(sign);
            }
            // The other side's paragraph stands there unseen: it keeps the room where this side has none or less.
            foreach (var (shown, seen) in ((Piece[]?, bool)[])[(own, true), (other, false)])
            {
                if (shown is null) continue;
                var text = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap, LineHeight = Tokens.DocumentLine, FontSize = Tokens.Text,
                    FontFamily = Look.FaceOf(string.Concat(shown.Select(p => p.Text))).FontFamily,
                    FontWeight = line.Heading ? FontWeight.SemiBold : FontWeight.Normal,
                    VerticalAlignment = VerticalAlignment.Top, Opacity = seen ? 1 : 0,
                };
                foreach (var piece in shown)
                {
                    // A paragraph that only one side has is changed as a whole. No weight here: a layout of mixed weights
                    // gives Chinese text the weight of what stands before it. A line through or under says it without colour.
                    var whole = piece.Changed || other is null;
                    text.Inlines!.Add(new Run(piece.Text)
                    {
                        Foreground = whole ? colour : line.Heading ? look.Ink : look.Quiet,
                        TextDecorations = !whole ? null : after ? TextDecorations.Underline : TextDecorations.Strikethrough,
                    });
                }
                Grid.SetColumn(text, 1);
                row.Children.Add(text);
            }
            body.Children.Add(row);
        }
        var sheet = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        sheet.Children.AddRange([head, body]);
        return new Border { Background = look.Sheet, Child = sheet, ClipToBounds = true };
    }

    /// <summary>The list that opens under the name of the workspace: each with the two folders it brings back.</summary>
    public static Control Workspaces(Look look, IReadOnlyList<Workspace> workspaces)
    {
        var list = new StackPanel();
        for (var i = 0; i < workspaces.Count; i++)
        {
            var one = workspaces[i];
            var row = new Grid { RowDefinitions = [new(GridLength.Auto), new(GridLength.Auto)] };
            var name = Text(one.Name, one.Current ? look.Selected : look.Ink);
            name.FontWeight = FontWeight.SemiBold;
            var folders = Text($"{one.Left}　｜　{one.Right}", look.Quiet, Tokens.Small);
            folders.TextTrimming = TextTrimming.PrefixCharacterEllipsis;
            Grid.SetRow(folders, 1);
            row.Children.AddRange([name, folders]);
            list.Children.Add(new Border
            {
                Padding = new Thickness(Tokens.Wide, Tokens.Gap), Child = row,
                Background = one.Current ? look.SelectedRow : null,
                // Current is also a mark at the edge, not only a colour.
                BorderBrush = one.Current ? look.Selected : Brushes.Transparent, BorderThickness = new Thickness(Tokens.EdgeMark, 0, 0, 0),
            });
        }
        var add = Text("把目前的畫面另存為工作區…", look.Ink);
        add.Margin = new Thickness(Tokens.Wide + Tokens.EdgeMark, Tokens.Gap);
        list.Children.Add(new Border { Height = Tokens.Hairline, Background = look.Ground, Margin = new Thickness(0, Tokens.Narrow) });
        list.Children.Add(add);
        return new Border
        {
            Width = Tokens.WorkspaceWidth, Child = list, Padding = new Thickness(0, Tokens.Narrow),
            Background = look.Sheet, BorderBrush = look.Quiet, BorderThickness = new Thickness(Tokens.Hairline), CornerRadius = new CornerRadius(Tokens.Radius),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(Tokens.Gap, Tokens.TopBar - Tokens.Gap, 0, 0),
        };
    }

    private static TextBlock Text(string text, IBrush brush, double size = Tokens.Text) =>
        new() { Text = text, FontSize = size, Foreground = brush, FontFamily = Look.FaceOf(text).FontFamily, VerticalAlignment = VerticalAlignment.Center };
}

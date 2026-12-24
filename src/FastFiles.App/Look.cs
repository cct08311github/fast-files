using Avalonia.Media;
using Avalonia.Styling;

namespace FastFiles.App;

/// <summary>The colors of the window, for light and dark.</summary>
internal sealed record Look(IBrush Back, IBrush Pane, IBrush Ink, IBrush Muted, IBrush Line, IBrush Accent, IBrush Selected, IBrush Head, IBrush Folder, IBrush Warning)
{
    public const string FontName = "Segoe UI, Microsoft JhengHei UI, Microsoft YaHei UI, Noto Sans CJK TC";
    public static readonly FontFamily Font = new(FontName);

    private static readonly Look Light = Make("#E6ECF0", "#FBFCFD", "#18252F", "#5C6D7A", "#D5DEE5", "#0A6C74", "#D3E9EA", "#F1F5F7", "#4A97A0", "#A85B00");
    private static readonly Look Dark = Make("#152029", "#1D2A34", "#E4ECF1", "#93A6B4", "#2D3D49", "#4FC0C6", "#234852", "#22313C", "#5DB0B8", "#F0AE55");

    public static Look For(ThemeVariant? theme) => theme == ThemeVariant.Dark ? Dark : Light;

    private static readonly Dictionary<string, IBrush> Kinds = new(StringComparer.OrdinalIgnoreCase)
    {
        [".doc"] = Brush("#3B6FD4"), [".docx"] = Brush("#3B6FD4"), [".xls"] = Brush("#2B8A57"), [".xlsx"] = Brush("#2B8A57"), [".csv"] = Brush("#2B8A57"),
        [".ppt"] = Brush("#CF6A2A"), [".pptx"] = Brush("#CF6A2A"), [".pdf"] = Brush("#C8453B"),
        [".png"] = Brush("#8756B8"), [".jpg"] = Brush("#8756B8"), [".jpeg"] = Brush("#8756B8"), [".gif"] = Brush("#8756B8"),
        [".zip"] = Brush("#7C7466"), [".7z"] = Brush("#7C7466"), [".rar"] = Brush("#7C7466"),
    };
    private static readonly IBrush OtherKind = Brush("#6B7C8A");
    private static readonly Dictionary<string, IBrush>.AlternateLookup<ReadOnlySpan<char>> KindOf = Kinds.GetAlternateLookup<ReadOnlySpan<char>>();

    public static IBrush KindBrush(ReadOnlySpan<char> extension) => KindOf.TryGetValue(extension, out var brush) ? brush : OtherKind;

    private static IBrush Brush(string color) => new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.Parse(color));

    private static Look Make(params string[] c) =>
        new(Brush(c[0]), Brush(c[1]), Brush(c[2]), Brush(c[3]), Brush(c[4]), Brush(c[5]), Brush(c[6]), Brush(c[7]), Brush(c[8]), Brush(c[9]));
}

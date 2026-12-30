namespace FastFiles.Core;

/// <summary>The colours of one theme, as "#RRGGBB". The names are those of docs/design.md.</summary>
public sealed record Palette(string Ground, string Sheet, string Ink, string Quiet, string Selected, string SelectedRow,
    string Added, string Removed, string Warning)
{
    public IEnumerable<(string Name, string Color)> Texts =>
        [("Ink", Ink), ("Quiet", Quiet), ("Selected", Selected), ("Added", Added), ("Removed", Removed), ("Warning", Warning)];

    public IEnumerable<(string Name, string Color)> Backgrounds => [("Ground", Ground), ("Sheet", Sheet), ("SelectedRow", SelectedRow)];
}

/// <summary>
/// Every colour, font, text size, row height and space of the program, and nowhere else. Plain data on purpose, so that
/// it can be generated. Sizes are in units of the window.
/// </summary>
public static class Tokens
{
    public static readonly Palette Light = new("#E9ECEF", "#FFFFFF", "#18212C", "#5B6672", "#1F4FA8", "#E3ECFB", "#1B6E4B", "#A8322A", "#8F4E00");
    public static readonly Palette Dark = new("#14181D", "#1C2128", "#E4E8ED", "#9BA6B3", "#A9C5FF", "#243656", "#74CDA2", "#F29488", "#EDB25C");

    // One name is drawn in one font: the whole name in the second Chinese font when the first lacks a character of it.
    public const string ChineseFont = "Microsoft JhengHei UI", WholeNameFont = "Microsoft YaHei UI";
    public const string Fonts = "Segoe UI, " + ChineseFont + ", " + WholeNameFont + ", Noto Sans CJK TC";

    public const string ByteFonts = "Consolas, Cascadia Mono, Courier New, monospace";

    public const double Text = 13, Small = 12;

    public const double Row = 17, RoomyRow = 24, HeadRow = 20;

    public const double Hairline = 1, Tight = 2, Narrow = 4, Gap = 8, Wide = 16, Page = 24;
    public const double Radius = 4, EdgeMark = 3;

    // The list.
    public const double MarkColumn = 26, Mark = 12, Indent = 16, SheetEdge = 2, LeastName = 110, BriefColumn = 240, CountColumn = 48;
    /// <summary>Says that a row is checked.</summary>
    public const double CheckedColumn = 52;
    /// <summary>Ending, size, date, attributes.</summary>
    public const double EndingColumn = 64, SizeColumn = 64, DateColumn = 92, AttributeColumn = 36;
    public const double LeastColumn = 24, MostColumn = 400, GripReach = 3;

    // The frame.
    public const double TopBar = 40, CommandWidth = 440, CommandHeight = 26, PaneBar = 24, BarHeight = 26;
    public const double TabHeight = 22, TabMost = 190, TabLeast = 34, TabArrow = 18, FilterWidth = 120;
    public const double ListWidth = 640, ListHeight = 520, CommandGroup = 56;

    // Windows and boxes.
    public const double Window = 1280, WindowHigh = 760, LeastWindow = 760, LeastWindowHigh = 420, TitleBar = 40;
    public const double PromptWidth = 420, SettingsWidth = 460, NoticeWidth = 380, ResultWidth = 680, ResultHeight = 460, ChoiceWidth = 240;
    public const double PreviewWidth = 760, PreviewHeight = 540, PreviewWide = 590;
    public const double PreviewMinimum = 380, PreviewShort = 260;
    public const double DocumentLine = 24, Sign = 20, WorkspaceWidth = 360;
}

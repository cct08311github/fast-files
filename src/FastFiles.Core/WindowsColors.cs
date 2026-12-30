namespace FastFiles.Core;

/// <summary>What a colour is for. The window draws by these, so that the colours can be checked where it is decided.</summary>
public enum Role { Ground, Sheet, Ink, Quiet, Selected, SelectedRow, Warning, OnMarked, MarkedFrame, MarkedWarning, Accent }

/// <summary>What of a list is drawn in a colour of its own.</summary>
public enum RowPart
{
    /// <summary>Names, sizes and dates.</summary>
    Text,
    /// <summary>The name of a program dressed as a document, and its sign.</summary>
    Disguised, DisguisedSign,
    /// <summary>Signs, attributes and the marks of doubt.</summary>
    Soft,
    /// <summary>The "&lt;DIR&gt;" of a folder.</summary>
    Folder,
    /// <summary>The number of a closed stack that hides marked files.</summary>
    HiddenCount,
    CursorFrame,
    /// <summary>The frame of a box that has the keyboard.</summary>
    BoxFrame,
}

public static class RowColors
{
    public static Role Of(RowPart part, bool marked) => part switch
    {
        RowPart.Text => marked ? Role.Selected : Role.Ink,
        RowPart.Disguised => marked ? Role.Selected : Role.Warning,
        RowPart.DisguisedSign => marked ? Role.MarkedWarning : Role.Warning,
        RowPart.Soft => marked ? Role.OnMarked : Role.Quiet,
        RowPart.Folder => marked ? Role.Selected : Role.Quiet,
        RowPart.HiddenCount => marked ? Role.Selected : Role.Accent,
        RowPart.CursorFrame => marked ? Role.MarkedFrame : Role.Ink,
        _ => Role.Accent,
    };

    /// <summary>The colour of a role in light and dark.</summary>
    public static string Of(Palette p, Role role) => role switch
    {
        Role.Ground => p.Ground,
        Role.Sheet => p.Sheet,
        Role.Ink or Role.MarkedFrame => p.Ink,
        Role.Quiet or Role.OnMarked => p.Quiet,
        Role.SelectedRow => p.SelectedRow,
        Role.Warning or Role.MarkedWarning => p.Warning,
        _ => p.Selected,
    };
}

/// <summary>
/// Which colour of Windows stands for each role in high contrast. A person can make these colours anything, and only
/// the pairs that Windows names are sure to be readable.
/// </summary>
public static class WindowsColors
{
    // COLOR_* of Windows.
    public const int Window = 5, WindowText = 8, Highlight = 13, HighlightText = 14, ButtonFace = 15;

    public static int Of(Role role) => role switch
    {
        Role.Ground => ButtonFace,
        Role.Sheet => Window,
        Role.Ink or Role.Quiet or Role.Warning => WindowText,
        Role.SelectedRow or Role.Accent => Highlight,
        // Everything on a marked row.
        _ => HighlightText,
    };
}

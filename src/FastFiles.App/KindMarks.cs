using Avalonia;
using Avalonia.Media;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>
/// The small shape in front of a name. Kinds of files are told apart by shape and ending, not by colour. The shapes are
/// drawn in a square of twelve units.
/// </summary>
internal static class KindMarks
{
    private const string Page = "M2 0.5H7.5L10.5 3.5V11.5H2Z M7.5 0.5V3.5H10.5";
    private const string Folder = "M0.5 1.5H4.5L6 3H11.5V10.5H0.5Z";
    private const string Warning = "M6 0.8L11.5 11H0.5Z M6 4.5V7.5 M6 8.8V9.6";
    /// <summary>The edges of the sheets below, for a stack.</summary>
    private const string Below = "M12.5 3V13H4 M14.5 5V15H6";

    private static readonly Dictionary<string, string> Kinds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["text"] = "M4 5.5H8.5 M4 7.5H8.5 M4 9.5H7",
        ["sheet"] = "M4 5H9V10H4Z M4 7.5H9 M6.5 5V10",
        ["slides"] = "M3.8 5.5H8.8V9H3.8Z",
        ["pdf"] = "M4 7H8.5V9.5H4Z M4 8.2H8.5",
        ["picture"] = "M3.5 10L5.5 7L7 9L8 8L9.5 10Z",
        ["archive"] = "M5.5 2V3 M6.5 3.5V4.5 M5.5 5V6 M5 7.5H7V10H5Z",
    };

    private static readonly Dictionary<string, string> Endings = new(StringComparer.OrdinalIgnoreCase)
    {
        [".txt"] = "text", [".doc"] = "text", [".docx"] = "text", [".odt"] = "text", [".rtf"] = "text", [".md"] = "text", [".sql"] = "text",
        [".xls"] = "sheet", [".xlsx"] = "sheet", [".xlsm"] = "sheet", [".csv"] = "sheet", [".ods"] = "sheet",
        [".ppt"] = "slides", [".pptx"] = "slides", [".odp"] = "slides", [".pdf"] = "pdf",
        [".png"] = "picture", [".jpg"] = "picture", [".jpeg"] = "picture", [".gif"] = "picture", [".bmp"] = "picture", [".tif"] = "picture",
        [".zip"] = "archive", [".7z"] = "archive", [".rar"] = "archive",
    };

    private static readonly Dictionary<string, Geometry> Made = [];

    private static Geometry Shape(string path)
    {
        if (!Made.TryGetValue(path, out var shape)) Made[path] = shape = StreamGeometry.Parse(path);
        return shape;
    }

    /// <summary>Draws the mark of an entry with its left upper corner at the given place.</summary>
    public static void Draw(DrawingContext context, Look look, bool marked, in FileEntry entry, bool parent, bool stack, Point at, double line)
    {
        using var moved = context.PushTransform(Matrix.CreateTranslation(at.X, at.Y));
        var soft = look.Of(RowColors.Of(RowPart.Soft, marked));
        if (parent || entry.IsFolder)
        {
            context.DrawGeometry(soft, null, Shape(Folder));
            return;
        }
        var warning = SafeNames.IsDisguised(entry.Name);
        var pen = new Pen(warning ? look.Of(RowColors.Of(RowPart.DisguisedSign, marked)) : soft, line);
        if (warning) context.DrawGeometry(null, pen, Shape(Warning));
        else
        {
            context.DrawGeometry(null, pen, Shape(Page));
            if (Endings.TryGetValue(Path.GetExtension(entry.Name), out var kind)) context.DrawGeometry(null, pen, Shape(Kinds[kind]));
        }
        if (stack) context.DrawGeometry(null, pen, Shape(Below));
    }
}

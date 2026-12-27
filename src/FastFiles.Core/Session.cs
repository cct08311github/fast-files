using System.Globalization;
using System.Text;

namespace FastFiles.Core;

/// <summary>Where the window was. Position in screen pixels, size in units of the window.</summary>
public readonly record struct WindowPlace(int X, int Y, double Width, double Height, bool Maximized)
{
    /// <summary>
    /// The place on the screens that are there now (working areas in pixels, with their scaling). Null when the title
    /// bar could not be reached there, for example after a screen was taken away.
    /// </summary>
    public WindowPlace? Fit(IReadOnlyList<(int X, int Y, int Width, int Height, double Scaling)> screens)
    {
        foreach (var s in screens)
        {
            var wide = (int)(Width * s.Scaling);
            var shown = Math.Min(X + wide, s.X + s.Width) - Math.Max(X, s.X);
            if (shown < 120 || Y < s.Y - 8 || Y > s.Y + s.Height - 40) continue;
            return this with { Width = Math.Min(Width, s.Width / s.Scaling), Height = Math.Min(Height, s.Height / s.Scaling) };
        }
        return null;
    }
}

public sealed record SavedTab(string Folder, SortColumn Column, bool Descending, bool Locked);

public sealed record SavedPane(IReadOnlyList<SavedTab> Tabs, int Active = 0, bool Brief = false)
{
    public static readonly SavedPane None = new([]);
}

/// <summary>
/// What is kept from one run to the next, apart from the settings: the window, the columns and the open tabs. It holds
/// the paths of the folders that are open in tabs, never names of files and never where somebody has been.
/// The file is not trusted: anything that cannot be understood is left out.
/// </summary>
public sealed record Session
{
    public const int MostBytes = 128 * 1024, MostPath = 1024;
    private const string Header = "fastfiles-state=1";

    public WindowPlace? Window { get; init; }
    /// <summary>Widths of ending, size, date and attributes.</summary>
    public IReadOnlyList<double> Widths { get; init; } = DefaultWidths;
    public bool Comfortable { get; init; }
    public bool Stacked { get; init; }
    /// <summary>The bar of keys at the bottom, which the user can hide.</summary>
    public bool Bar { get; init; } = true;
    /// <summary>The column of attributes, hidden unless asked for.</summary>
    public bool Attributes { get; init; }
    /// <summary>"system", "light" or "dark".</summary>
    public string Theme { get; init; } = "system";
    public int ActivePane { get; init; }
    public SavedPane Left { get; init; } = SavedPane.None;
    public SavedPane Right { get; init; } = SavedPane.None;
    public SavedWorkspaces Workspaces { get; init; } = SavedWorkspaces.Empty;

    public static readonly IReadOnlyList<double> DefaultWidths = [Tokens.EndingColumn, Tokens.SizeColumn, Tokens.DateColumn, Tokens.AttributeColumn];

    private static readonly string[] Columns = ["name", "ext", "size", "date", "none"];
    private static readonly SortColumn[] ColumnValues = [SortColumn.Name, SortColumn.Extension, SortColumn.Size, SortColumn.Modified, SortColumn.Unsorted];

    /// <summary>
    /// A complete folder path: a drive, a server share, or outside Windows one from the root. Not a device, not a web
    /// server written as a share, nothing with control characters or steps upward.
    /// </summary>
    public static bool CanRemember(string path)
    {
        if (path.Length is 0 or > MostPath || path.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')) return false;
        if (!OperatingSystem.IsWindows() && path[0] == '/')
            return !path.StartsWith("//", StringComparison.Ordinal) && SafeNames.IsWellFormedUtf16(path)
                && path.Split('/', StringSplitOptions.RemoveEmptyEntries).All(SafeNames.IsExact);
        return Launching.CanSendFolder(path);
    }

    public static Session Parse(string text) => Parse(text, out _);

    /// <summary>understood is false when anything had to be left out: then the file is kept before it is replaced.</summary>
    public static Session Parse(string text, out bool understood) => Parse(text, out understood, true);

    internal static Session Parse(string text, out bool understood, bool allowWorkspaces)
    {
        var session = new Session();
        understood = false;
        if (text.Length > MostBytes) return session;
        var lines = text.Split('\n');
        if (lines[0].TrimEnd('\r') != Header) return session;
        understood = true;
        var tabs = new[] { new List<SavedTab>(), new List<SavedTab>() };
        var active = new int[2];
        var brief = new bool[2];
        foreach (var raw in lines.Skip(1))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            var at = line.IndexOf('=');
            if (at < 0) { understood = false; continue; }
            var (name, value) = (line[..at], line[(at + 1)..]);
            var side = name.StartsWith("left.", StringComparison.Ordinal) ? 0 : name.StartsWith("right.", StringComparison.Ordinal) ? 1 : -1;
            if (side >= 0) name = name[(name.IndexOf('.') + 1)..];
            if (allowWorkspaces && side < 0 && name == "workspace")
            {
                if (session.Workspaces.Read(value) is { } list) session = session with { Workspaces = list };
                else understood = false;
            }
            else if (side >= 0 && name == "tab")
            {
                // The path comes last, because it may contain commas.
                var fields = value.Split(',', 4);
                if (fields.Length == 4 && (fields[1] is not ("asc" or "desc") || fields[2] is not ("locked" or "free"))) understood = false;
                if (fields.Length == 4 && tabs[side].Count < TabSet.Most && Array.IndexOf(Columns, fields[0]) is var column and >= 0 && CanRemember(fields[3]))
                    tabs[side].Add(new SavedTab(fields[3], ColumnValues[column], fields[1] == "desc", fields[2] == "locked"));
                else understood = false;
            }
            else if (side >= 0 && name == "active" && Number(value, 0, TabSet.Most) is { } tab) active[side] = (int)tab;
            else if (side >= 0 && name == "view")
            {
                brief[side] = value == "brief";
                if (value is not ("brief" or "full")) understood = false;
            }
            else if (name == "window" && value.Split(',') is [var x, var y, var w, var h, var max]
                     && Number(x, -100_000, 100_000) is { } left && Number(y, -100_000, 100_000) is { } top
                     && Number(w, 200, 20_000) is { } width && Number(h, 150, 20_000) is { } height)
            {
                session = session with { Window = new WindowPlace((int)left, (int)top, width, height, max == "yes") };
                if (max is not ("yes" or "no")) understood = false;
            }
            else if (name == "widths" && value.Split(',') is { Length: 4 } widths && widths.All(v => Number(v, 20, 600) is not null))
                session = session with { Widths = [.. widths.Select(v => Number(v, 20, 600)!.Value)] };
            else if (name == "rows" && value is "compact" or "comfortable") session = session with { Comfortable = value == "comfortable" };
            else if (name == "layout" && value is "side" or "stacked") session = session with { Stacked = value == "stacked" };
            else if (name == "attributes" && value is "on" or "off") session = session with { Attributes = value == "on" };
            else if (name == "bar" && value is "on" or "off") session = session with { Bar = value == "on" };
            else if (name == "theme" && value is "system" or "light" or "dark") session = session with { Theme = value };
            else if (name == "active" && value is "0" or "1") session = session with { ActivePane = value[0] - '0' };
            else understood = false;
        }
        return session with { Left = new SavedPane(tabs[0], active[0], brief[0]), Right = new SavedPane(tabs[1], active[1], brief[1]) };
    }

    private static double? Number(string text, double least, double most) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value >= least && value <= most ? value : null;

    public string Write()
    {
        var text = new StringBuilder(Header + "\n");
        void Line(FormattableString line) => text.Append(line.ToString(CultureInfo.InvariantCulture)).Append('\n');
        if (Window is { } w) Line($"window={w.X},{w.Y},{w.Width:F0},{w.Height:F0},{(w.Maximized ? "yes" : "no")}");
        Line($"widths={Widths[0]:F0},{Widths[1]:F0},{Widths[2]:F0},{Widths[3]:F0}");
        Line($"rows={(Comfortable ? "comfortable" : "compact")}");
        Line($"layout={(Stacked ? "stacked" : "side")}");
        // Only said when changed, so that an earlier version still reads the file.
        if (!Bar) Line($"bar=off");
        if (Attributes) Line($"attributes=on");
        Line($"theme={Theme}");
        Line($"active={ActivePane}");
        foreach (var (side, pane) in ((string, SavedPane)[])[("left", Left), ("right", Right)])
        {
            var kept = 0;
            var active = 0;
            var budget = MostBytes / 3;
            Line($"{side}.view={(pane.Brief ? "brief" : "full")}");
            for (var i = 0; i < pane.Tabs.Count; i++)
            {
                var tab = pane.Tabs[i];
                if (!CanRemember(tab.Folder)) continue;
                var line = $"{side}.tab={Columns[Array.IndexOf(ColumnValues, tab.Column)]},{(tab.Descending ? "desc" : "asc")},{(tab.Locked ? "locked" : "free")},{tab.Folder}";
                // Never writes more than it will read.
                if ((budget -= Encoding.UTF8.GetByteCount(line) + 1) < 0) break;
                if (i <= pane.Active) active = kept;
                kept++;
                text.Append(line).Append('\n');
            }
            Line($"{side}.active={active}");
        }
        return text.Append(Workspaces.Lines).ToString();
    }

    public static string? FileIn(string folder) => Settings.FileIn(folder) is { } file ? Path.Combine(Path.GetDirectoryName(file)!, "state.txt") : null;
}

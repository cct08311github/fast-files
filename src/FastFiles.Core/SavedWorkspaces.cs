using System.Collections.Immutable;
using System.Text;

namespace FastFiles.Core;

/// <summary>Named snapshots of both panes. No selection, filters, clipboard, window placement or file access.</summary>
public sealed class SavedWorkspaces
{
    public sealed record View(string Name, SavedPane Left, SavedPane Right, int ActivePane, bool Stacked)
    {
        public override string ToString() => nameof(View);
    }

    // Keep the existing one-third budget per pane. Do not shorten either a saved snapshot or the current view.
    public const int Maximum = 16;
    private const int Budget = Session.MostBytes / 4;
    public static SavedWorkspaces Empty { get; } = new([], "");
    public ImmutableArray<View> Items { get; }
    internal string Lines { get; }

    private SavedWorkspaces(ImmutableArray<View> items, string lines) => (Items, Lines) = (items, lines);

    public SavedWorkspaces? Add(string name, Session current)
    {
        if (Items.Length >= Maximum || !ValidName(name) || current is not { ActivePane: 0 or 1 }
            || Items.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))
            || Freeze(current.Left) is not { } left || Freeze(current.Right) is not { } right) return null;
        var item = new View(name, left, right, current.ActivePane, current.Stacked);
        var line = Line(item);
        return Encoding.UTF8.GetByteCount(Lines) + Encoding.UTF8.GetByteCount(line) > Budget
            ? null : new(Items.Add(item), Lines + line);
    }

    public SavedWorkspaces? Remove(View item)
    {
        for (int i = 0; i < Items.Length; i++)
        {
            if (!ReferenceEquals(Items[i], item)) continue;
            var kept = Items.RemoveAt(i);
            return kept.IsEmpty ? Empty : new(kept, string.Concat(kept.Select(Line)));
        }
        return null;
    }

    internal SavedWorkspaces? Read(string value)
    {
        var split = value.IndexOf('\t');
        if (Items.Length >= Maximum || split is < 1 or > 64 || value.Length > Budget) return null;
        // Each workspace is one line. Tab characters are forbidden in the names and paths. Accept exactly
        // one level and require the canonical encoding, including all tabs, their order and both active indexes.
        var view = Session.Parse(value[(split + 1)..].Replace('\t', '\n'), out bool valid, allowWorkspaces: false);
        return valid && Add(value[..split], view) is { } next && next.Lines == Lines + "workspace=" + value + "\n"
            ? next : null;
    }

    private static string Line(View item)
    {
        var view = new Session
        {
            Left = item.Left, Right = item.Right, Stacked = item.Stacked, ActivePane = item.ActivePane,
        };
        return "workspace=" + item.Name + "\t" + view.Write().Replace('\n', '\t') + "\n";
    }

    private static bool ValidName(string name) => name is { Length: > 0 and <= 64 }
        && name.Trim() == name && SafeNames.IsNewName(name) && SafeNames.Shown(name) == name;

    private static SavedPane? Freeze(SavedPane pane)
    {
        if (pane?.Tabs is not { Count: > 0 and <= TabSet.Most } tabs || (uint)pane.Active >= (uint)tabs.Count)
            return null;
        var copy = ImmutableArray.CreateBuilder<SavedTab>(tabs.Count);
        for (int i = 0; i < copy.Capacity; i++)
        {
            var tab = tabs[i];
            if (tab?.Folder is not { } path || !Session.CanRemember(path)
                || SafeNames.Shown(path) != path || !Enum.IsDefined(tab.Column)) return null;
            copy.Add(tab);
        }
        return new(copy.MoveToImmutable(), pane.Active, pane.Brief);
    }
}

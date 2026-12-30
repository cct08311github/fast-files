namespace FastFiles.Core;

/// <summary>
/// What a row of a stack needs to be drawn and said. The head is the file that <see cref="Versions.Find"/> puts first;
/// a closed stack stands for that file alone.
/// </summary>
public sealed record StackRow(int Stack, bool Head, bool Open, int Files, int PartStart, int PartLength, bool UnclearOrder,
    IReadOnlyList<int> Unlike);

/// <summary>The rows of a list once stacks are folded away. Entries keep their places in the listing.</summary>
public sealed class StackView
{
    private readonly Dictionary<int, StackRow> _rows = [];
    private readonly Dictionary<int, int> _stackOf = [];
    private readonly List<int[]> _members = [];
    private readonly List<string> _keys = [];

    /// <summary>The entries that are shown, as places in the listing.</summary>
    public int[] Rows { get; private set; } = [];

    public StackRow? Of(int index) => _rows.GetValueOrDefault(index);

    /// <summary>The number of the stack that an entry belongs to, also while it is folded away.</summary>
    public int? StackOf(int index) => _stackOf.TryGetValue(index, out var stack) ? stack : null;

    /// <summary>How many stacks there are, numbered from 0.</summary>
    public int Count => _members.Count;

    /// <summary>The places of all files of a stack, the newest version first.</summary>
    public IReadOnlyList<int> Members(int stack) => _members[stack];

    /// <summary>The names of a stack's files as one text: it is the same stack as long as this is the same.</summary>
    public string Key(int stack) => _keys[stack];

    public static string KeyOf(Listing listing, IEnumerable<int> members) =>
        string.Join('\0', members.Where(i => i >= 0 && i < listing.Count && !listing[i].IsFolder).Select(i => listing[i].Name).Order(StringComparer.Ordinal));

    /// <summary>
    /// Only the verdict for this whole set of files can allow a stack to start closed.
    /// </summary>
    private static bool MayStartClosed(VersionStack stack) => stack.Firm && !stack.UnclearOrder;

    /// <summary>
    /// A stack that <paramref name="closed"/> names by its <see cref="Key"/> was closed by hand. Any other is open, unless
    /// it may start closed and none of its files is named in <paramref name="open"/>. Names last through a new reading,
    /// and no file is in two stacks. The order of the files is the one that is given, which time alone does not decide.
    /// </summary>
    public static StackView Arrange(Listing listing, VersionGroups groups, IReadOnlySet<string> open,
        IReadOnlySet<string>? closed = null, IReadOnlySet<string>? ambiguous = null)
    {
        var view = new StackView();
        // What each head brings with it, and what is therefore not shown in its own place.
        var under = new Dictionary<int, int[]>();
        var folded = new HashSet<int>();
        var members = new HashSet<int>();
        foreach (var stack in groups.Stacks)
        {
            var files = stack.Files.Where(f => f.Index >= 0 && f.Index < listing.Count && !listing[f.Index].IsFolder).ToArray();
            // A repeated head would fold itself away, taking every member with it even when open.
            members.Clear();
            if (files.Length < 2 || files.Any(f => !members.Add(f.Index) || view._stackOf.ContainsKey(f.Index)
                || ambiguous?.Contains(listing[f.Index].Name) == true)) continue;
            var number = view._members.Count;
            var key = KeyOf(listing, files.Select(f => f.Index));
            var isOpen = closed?.Contains(key) != true && (files.Length != stack.Files.Count || !MayStartClosed(stack)
                || files.Any(f => open.Contains(listing[f.Index].Name)));
            view._keys.Add(key);
            view._members.Add([.. files.Select(f => f.Index)]);
            for (var i = 0; i < files.Length; i++)
            {
                var file = files[i];
                view._stackOf[file.Index] = number;
                if (i > 0) folded.Add(file.Index);
                if (i == 0 || isOpen)
                    view._rows[file.Index] = new StackRow(number, i == 0, isOpen, files.Length, file.PartStart, file.PartLength,
                        stack.UnclearOrder, file.Unlike);
            }
            if (isOpen) under[files[0].Index] = [.. files.Skip(1).Select(f => f.Index)];
        }
        var rows = new List<int>(listing.Count);
        for (var i = 0; i < listing.Count; i++)
        {
            if (folded.Contains(i)) continue;
            rows.Add(i);
            if (under.TryGetValue(i, out var more)) rows.AddRange(more);
        }
        view.Rows = [.. rows];
        return view;
    }

    /// <summary>
    /// The groups of one reading of a folder, told in the places of another by the names. It holds until the names have
    /// been looked at again, so that stacks do not fall apart and close up again with every new reading.
    /// </summary>
    public static VersionGroups Carry(VersionGroups groups, Listing from, Listing to) => Carry(groups, from, new RowIndex(to));

    internal static VersionGroups Carry(VersionGroups groups, Listing from, RowIndex to)
    {
        if (groups.Stacks.Count == 0 && groups.Suggestions.Count == 0) return groups;
        int Moved(int index) => index >= 0 && index < from.Count && !from[index].IsFolder
            && to[from[index].Name] is var found and >= 0 && !to.Listing[found].IsFolder ? found : -1;
        var seen = new HashSet<int>();
        VersionStack? CarryStack(VersionStack stack)
        {
            seen.Clear();
            var files = new List<VersionFile>(stack.Files.Count);
            foreach (var file in stack.Files)
            {
                var next = Moved(file.Index);
                if (next < 0 || !seen.Add(next)) continue;
                // Time affects both the head and the warning about a doubtful order. Wait for a new verdict.
                if (from[file.Index].Modified != to.Listing[next].Modified) return null;
                files.Add(file with { Index = next });
            }
            // A missing member may have been the only link between two names. Wait for a fresh verdict.
            return files.Count < 2 ? null : stack with { Files = files, Firm = stack.Firm && files.Count == stack.Files.Count };
        }
        var stacks = groups.Stacks.Select(CarryStack).OfType<VersionStack>().ToArray();
        var suggestions = groups.Suggestions
            .Select(s => (IReadOnlyList<int>)[.. s.Select(Moved).Where(i => i >= 0).Distinct()])
            .Where(s => s.Count > 1).ToArray();
        return new VersionGroups(stacks, suggestions);
    }
}

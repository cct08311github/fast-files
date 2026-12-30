using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>Read-only suggestions for a single example. The frozen subset still needs planning and confirmation.</summary>
internal sealed class BatchNames
{
    private readonly record struct Reading(IReadOnlyList<RenameProposal> Rows, bool[] Available);

    private readonly FileEntry[] _sources;
    private readonly Reading[] _all;
    private readonly bool[] _included;
    private IReadOnlyList<RenameProposal> _rows = [];
    private bool[] _available = [];

    internal RenameProposal this[int index] => _rows[index];
    internal int Count => _sources.Length;
    internal int Included { get; private set; }
    internal bool CanInclude(int index) => _available[index];
    internal bool IsIncluded(int index) => _included[index];

    /// <summary>Empty when there is nothing to choose. The first is the cautious one, before any choice.</summary>
    internal IReadOnlyList<string> Readings { get; }

    private BatchNames(FileEntry[] sources, Reading[] all, IReadOnlyList<string> readings)
    {
        _sources = sources;
        _all = all;
        _included = new bool[sources.Length];
        Readings = readings;
        Read(0);
    }

    // Consent given to one reading's names must never carry over to another's.
    internal void Read(int reading)
    {
        (_rows, _available) = _all[reading];
        Array.Clear(_included);
        Included = 0;
        for (var i = 0; i < _rows.Count; i++)
            if (_rows[i].Certainty == RenameCertainty.Certain && _available[i]) Toggle(i);
    }

    private static bool Usable(string name) => !string.IsNullOrEmpty(name) && SafeNames.IsNewName(name)
        && SafeNames.IsWellFormedUtf16(name) && SafeNames.Shown(name) == name;

    internal static string? Refusal(Listing listing, Choice choice)
    {
        if (listing.Problem is not null || !listing.Complete) return "資料夾還沒有讀取完整，請重新整理後再試。";
        // First, so that a selection hidden by the filter is not said to be too small.
        if (choice.Hidden != 0) return choice.SaysLeftOut + "請先清除篩選。";
        if (choice.Items is not { Length: >= 2 }) return "批次改名請先選取兩個以上的檔案。";
        if (choice.Items.Length > FileOperations.BatchRenameLimit)
            return $"批次改名一次最多 {FileOperations.BatchRenameLimit:N0} 個檔案，請減少選取。";
        if (choice.Items.Any(f => f.IsFolder || f.IsLink)) return "批次改名只處理檔案，請取消選取資料夾或連結。";
        return choice.Items.Any(f => !Usable(f.Name))
            ? "選取的名稱含有無法使用或看不見的字元，請改用單項改名。" : null;
    }

    internal static string? Example(Listing listing, Choice choice) =>
        Refusal(listing, choice) is null ? choice.Items[0].Name : null;

    // Run on a worker. Never select the first reading of an ambiguous example on the user's behalf.
    internal static BatchNames? Preview(Listing listing, Choice choice, string change, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (Example(listing, choice) is not { } example || !Usable(change) || example == change
            || SafeNames.IsProgram(change) && !SafeNames.IsProgram(example)) return null;
        var sources = choice.Items.ToArray();
        var selected = Selection.FromChoice(listing, new Choice(sources, 0), out _);
        if (selected is null || selected.Items.Any(i => i.HasCaseTwin)) return null;
        stop.ThrowIfCancellationRequested();

        var rules = RenameByExample.Rules(example, change);
        if (rules.Count == 0) return null;
        var files = sources.Select(f => f.Name).ToArray();
        var existing = AllNames().ToArray();
        var rows = RenameByExample.Propose(rules[0], [.. rules.Skip(1)], files, existing, stop);
        if (rows.Count != sources.Length || rows[0].NewName != change) return null;

        var all = new List<Reading> { Checked(rows) };
        var readings = new List<string> { "尚未指定，只改沒有疑義的項目" };
        foreach (var rule in rules)
        {
            stop.ThrowIfCancellationRequested();
            var own = RenameByExample.Propose(rule, [], files, existing, stop);
            if (own.Count != sources.Length || own[0].NewName != change
                || all.Skip(1).Any(a => a.Rows.Select(r => r.NewName).SequenceEqual(own.Select(r => r.NewName)))) continue;
            all.Add(Checked(own));
            readings.Add(SafeNames.Shown(rule.Description));
        }
        if (all.Count < 3)
        {
            all.RemoveRange(1, all.Count - 1);
            readings.Clear();
        }
        stop.ThrowIfCancellationRequested();
        return new BatchNames(sources, [.. all], readings);

        Reading Checked(IReadOnlyList<RenameProposal> proposed)
        {
            var available = new bool[sources.Length];
            for (var i = 0; i < proposed.Count; i++)
            {
                stop.ThrowIfCancellationRequested();
                var row = proposed[i];
                available[i] = !row.NameTaken && row.Name == sources[i].Name
                    && row.NewName is { } target && row.Name != target && Usable(target)
                    && (!SafeNames.IsProgram(target) || SafeNames.IsProgram(row.Name));
            }
            return new Reading(proposed, available);
        }

        IEnumerable<string> AllNames()
        {
            for (var i = 0; i < listing.Count; i++)
            {
                if ((i & 255) == 0) stop.ThrowIfCancellationRequested();
                yield return listing[i].Name;
            }
        }
    }

    internal string Line(int index)
    {
        var row = _rows[index];
        var choice = !_available[index] ? "不改" : _included[index] ? "改名"
            : row.Certainty == RenameCertainty.Unsure ? "待選" : "略過";
        var to = row.NewName is null ? "" : "　→　" + SafeNames.Shown(row.NewName);
        return $"{choice}　{SafeNames.Shown(row.Name)}{to}";
    }

    internal string Detail(int index)
    {
        var row = _rows[index];
        var text = "原名稱　" + SafeNames.Shown(row.Name)
            + "\n新名稱　" + (row.NewName is { } name ? SafeNames.Shown(name) : "無法推算");
        if (row.Reason.Length > 0) text += "\n" + SafeNames.Shown(row.Reason);
        if (row.OtherName is { } other) text += "\n另一種可能　" + SafeNames.Shown(other);
        if (row.NewName == row.Name) text += "\n名稱未改變。";
        if (row.NewName is { } target && (SafeNames.IsProgram(row.Name) || SafeNames.IsProgram(target)))
            text += "\n這一項涉及程式檔，請核對副檔名。";
        return text;
    }

    internal bool Toggle(int index)
    {
        if (!_available[index]) return false;
        _included[index] = !_included[index];
        Included += _included[index] ? 1 : -1;
        return true;
    }

    internal (Choice Choice, RenamePair[] Pairs)? Freeze()
    {
        if (Included < 2) return null;
        var entries = new FileEntry[Included];
        var pairs = new RenamePair[Included];
        var at = 0;
        for (var i = 0; i < Count; i++)
        {
            if (!_included[i]) continue;
            entries[at] = _sources[i];
            pairs[at++] = new RenamePair(_sources[i].Name, _rows[i].NewName!);
        }
        return (new Choice(entries, 0), pairs);
    }
}

using System.Runtime.InteropServices;

namespace FastFiles.Core;

/// <summary>What the names of two files say about them. Never whether they are the same file.</summary>
public enum VersionVerdict
{
    Different,

    /// <summary>The names are not enough to tell; offered to the user, never grouped.</summary>
    Possible,

    /// <summary>Suggested as versions of one document.</summary>
    Same,
}

/// <summary>A file of a stack: its place in the listing and the characters of its name that differ from the others.</summary>
/// <param name="Unlike">
/// Places in its name where the stem or a note in brackets is written differently from another file of the stack and only
/// folding makes them one, such as 乾料 and 幹料. Empty when they are the same ignoring case.
/// </param>
public readonly record struct VersionFile(int Index, int PartStart, int PartLength, IReadOnlyList<int> Unlike);

/// <summary>Versions of one document, the newest first. The first one is the file that a closed stack shows.</summary>
public sealed record VersionStack(IReadOnlyList<VersionFile> Files, bool UnclearOrder)
{
    public int Shown => Files[0].Index;

    /// <summary>
    /// True when the stack may start closed: every file is written like the others and differs from each of them by a
    /// clear mark. Otherwise a closed stack could hide a file that is something else.
    /// </summary>
    public bool Firm { get; init; }
}

/// <param name="Suggestions">Places of files that may belong together. Nothing is grouped because of them.</param>
public sealed record VersionGroups(IReadOnlyList<VersionStack> Stacks, IReadOnlyList<IReadOnlyList<int>> Suggestions);

/// <summary>
/// Finds files of one folder that are versions of one document, from their names alone. The rules are those of
/// shared/version-names.json, which FastEdit uses too; shared/README.md describes them.
/// </summary>
public static class Versions
{
    /// <summary>More files than this are a series, not the versions of a document, and are left apart.</summary>
    public const int MostInAStack = 200;

    public static VersionVerdict Judge(string a, string b) => Judge(NameParts.Read(a), NameParts.Read(b));

    private static VersionVerdict Judge(NameParts a, NameParts b)
    {
        if (!a.Eligible || !b.Eligible) return VersionVerdict.Different;
        if (IsBackupOf(a, b) || IsBackupOf(b, a)) return VersionVerdict.Same;
        if (a.Stem != b.Stem) return a.LooseStem == b.LooseStem ? VersionVerdict.Possible : VersionVerdict.Different;
        // In source code and documents another date, or a number behind an underscore, is another version of one text.
        // In data and pictures it is other data.
        var same = a.Ending == b.Ending && a.Notes == b.Notes && a.Period == b.Period && a.Numbered == b.Numbered
            && (a.DateIsVersion
                ? !(a.Series is { } x && b.Series is { } y && Math.Abs(x - y) > NameParts.SeriesGap)
                : a.Date == b.Date && a.Series == b.Series)
            // Without any mark, two ways of writing a word are two names: "頭髮" and "頭發" are no versions of each other.
            && (a.Marked || b.Marked || Writing.Comparer.Equals(a.Name, b.Name));
        return same ? VersionVerdict.Same : VersionVerdict.Possible;
    }

    private static bool IsBackupOf(NameParts backup, NameParts file)
    {
        if (!backup.IsBackup) return false;
        if (file.IsBackup) return backup.Core == file.Core;
        if (file.Name.Length != backup.Core.Length) return false;
        for (var i = 0; i < file.Name.Length; i++)
            if (FindFolding.Of(file.Name[i]) != backup.Core[i]) return false;
        return true;
    }

    /// <summary>
    /// The stacks and suggestions among the files of a listing. Folders and files that can run are left out. A stack is
    /// all files that are joined by <see cref="VersionVerdict.Same"/>, also through files in between.
    /// </summary>
    public static VersionGroups Find(Listing listing, CancellationToken stop = default)
    {
        stop.ThrowIfCancellationRequested();
        // In every sort order the folders come first. Fewer than two files cannot form a group.
        var firstFile = 0;
        while (firstFile < listing.Count && listing[firstFile].IsFolder) firstFile++;
        if (listing.Count - firstFile < 2) return new VersionGroups([], []);
        var read = new NameParts?[listing.Count];
        Parallel.For(firstFile, read.Length, new ParallelOptions { CancellationToken = stop }, i =>
        {
            ref readonly var entry = ref listing[i];
            if (SafeNames.IsProgram(entry.Name)) return;
            var parts = NameParts.Read(entry.Name);
            if (parts.Eligible) read[i] = parts;
        });
        stop.ThrowIfCancellationRequested();

        // A changing directory may also list a file with the very same name. Keep both rows visible.
        HashSet<string>? folders = null;
        if (firstFile > 0)
        {
            folders = new(firstFile, StringComparer.Ordinal);
            for (var i = 0; i < firstFile; i++) folders.Add(listing[i].Name);
        }

        // Instead of comparing every pair: only files with the same loose stem can have anything to do with each other.
        // Each of them points to the next one, which costs far less than a list for every stem.
        var first = new Dictionary<string, int>(read.Length - firstFile, StringComparer.Ordinal);
        var next = new int[read.Length];
        for (var i = read.Length - 1; i >= firstFile; i--)
        {
            if (read[i] is not { } p || folders?.Contains(p.Name) == true) continue;
            next[i] = first.GetValueOrDefault(p.LooseStem, -1);
            first[p.LooseStem] = i;
        }
        stop.ThrowIfCancellationRequested();

        var joined = new int[read.Length];
        for (var i = firstFile; i < joined.Length; i++) joined[i] = i;
        var stacks = new List<VersionStack>();
        var suggestions = new List<IReadOnlyList<int>>();
        var files = new List<int>();
        foreach (var head in first.Values)
        {
            if (next[head] < 0) continue;
            stop.ThrowIfCancellationRequested();
            files.Clear();
            for (var i = head; i >= 0; i = next[i]) files.Add(i);
            if (JoinFiles(read, joined, files) && files.Count <= MostInAStack) suggestions.Add([.. files.Order()]);
            // The files of one stack now share a root.
            files.Sort((a, b) => Root(joined, a).CompareTo(Root(joined, b)));
            for (int from = 0, to = 1; from < files.Count; from = to)
            {
                for (to = from + 1; to < files.Count && Root(joined, files[to]) == Root(joined, files[from]);) to++;
                if (to - from is > 1 and <= MostInAStack) stacks.Add(Stack(listing, read, files.GetRange(from, to - from)));
            }
        }
        stacks.Sort((a, b) => a.Shown.CompareTo(b.Shown));
        suggestions.Sort((a, b) => a[0].CompareTo(b[0]));
        return new VersionGroups(stacks, suggestions);
    }

    /// <summary>Joins the files that are the same. True when more than one group remains.</summary>
    private static bool JoinFiles(NameParts?[] read, int[] joined, List<int> files)
    {
        // Files that may be the same stand next to each other; among them those without a series number first.
        files.Sort((a, b) =>
        {
            var result = Kind(read[a]!, read[b]!);
            return result != 0 ? result : (read[a]!.Series ?? -1).CompareTo(read[b]!.Series ?? -1);
        });
        for (int from = 0, to = 1; from < files.Count; from = to)
        {
            for (to = from + 1; to < files.Count && Kind(read[files[from]]!, read[files[to]]!) == 0;) to++;
            JoinKind(read, joined, CollectionsMarshal.AsSpan(files)[from..to]);
        }

        // A backup and the file it was made from differ in their ending, so they are not of one kind.
        if (files.Exists(i => read[i]!.IsBackup))
        {
            var cores = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var i in files)
                if (read[i]!.IsBackup)
                {
                    if (cores.TryGetValue(read[i]!.Core, out var other)) Join(joined, other, i);
                    else cores.Add(read[i]!.Core, i);
                }
            var lookup = cores.GetAlternateLookup<ReadOnlySpan<char>>();
            Span<char> folded = stackalloc char[256];
            foreach (var i in files)
            {
                if (read[i]!.IsBackup) continue;
                FindFolding.Fold(read[i]!.Name, folded);
                if (lookup.TryGetValue(folded[..read[i]!.Name.Length], out var backup)) Join(joined, backup, i);
            }
        }
        return files.Exists(i => Root(joined, i) != Root(joined, files[0]));
    }

    // Files of one kind, those without a number behind an underscore first. Joins what Judge calls the same.
    private static void JoinKind(NameParts?[] read, int[] joined, Span<int> kind)
    {
        // A marked file without such a number is the same as every file of its kind.
        foreach (var anchor in kind)
            if (read[anchor]!.Marked && read[anchor]!.Series is null)
            {
                foreach (var i in kind) Join(joined, anchor, i);
                return;
            }

        var numbered = 0;
        while (numbered < kind.Length && read[kind[numbered]]!.Series is null) numbered++;
        if (numbered == 0)
        {
            for (var k = 1; k < kind.Length; k++)
                if (read[kind[k]]!.Series - read[kind[k - 1]]!.Series <= NameParts.SeriesGap) Join(joined, kind[k - 1], kind[k]);
        }
        else if (numbered < kind.Length)
        {
            // Every unmarked file is the same as every marked one, so all are joined.
            foreach (var i in kind) Join(joined, kind[0], i);
        }
        else if (numbered > 1)
        {
            // Unmarked files are only joined when they are written alike.
            var written = new Dictionary<string, int>(numbered, Writing.Comparer);
            foreach (var i in kind)
                if (!written.TryAdd(read[i]!.Name, i)) Join(joined, written[read[i]!.Name], i);
        }
    }

    private static int Kind(NameParts a, NameParts b)
    {
        var result = string.CompareOrdinal(a.Stem, b.Stem);
        if (result == 0) result = string.CompareOrdinal(a.Ending, b.Ending);
        if (result == 0) result = string.CompareOrdinal(a.Notes, b.Notes);
        if (result == 0) result = string.CompareOrdinal(a.Period, b.Period);
        if (result == 0) result = string.CompareOrdinal(a.Numbered, b.Numbered);
        if (result != 0 || a.DateIsVersion) return result;
        result = string.CompareOrdinal(a.Date, b.Date);
        return result != 0 ? result : (a.Series ?? -1).CompareTo(b.Series ?? -1);
    }

    private static int Root(int[] joined, int i)
    {
        while (joined[i] != i) i = joined[i] = joined[joined[i]];
        return i;
    }

    private static void Join(int[] joined, int a, int b) => joined[Root(joined, a)] = Root(joined, b);

    private static VersionStack Stack(Listing listing, NameParts?[] read, List<int> group)
    {
        // Numbers and times disagree when a lower number is newer than a higher one.
        var numbered = group.Where(i => read[i]!.Number is not null && !read[i]!.IsBackup).ToList();
        numbered.Sort((a, b) => CompareNumbers(read[a]!.Number, read[b]!.Number));
        var unclear = false;
        var newestBelow = long.MinValue;
        for (var from = 0; from < numbered.Count;)
        {
            var (newest, to) = (newestBelow, from);
            for (; to < numbered.Count && CompareNumbers(read[numbered[to]]!.Number, read[numbered[from]]!.Number) == 0; to++)
            {
                var time = listing[numbered[to]].Modified;
                unclear |= time < newestBelow;
                newest = Math.Max(newest, time);
            }
            (newestBelow, from) = (newest, to);
        }
        unclear |= WordsDisagree(listing, read, group) || DatesDisagree(listing, read, group) || UnnumberedIsAhead(listing, read, group)
            || BackupIsAhead(listing, read, group);
        var byNumber = !unclear && group.All(i => read[i]!.Number is not null || read[i]!.IsBackup);

        // Files of one time and number are ordered by their dates only where all of them write one form of date:
        // otherwise "comparable" would not carry from pair to pair, and there would be no order.
        var dates = group.Where(i => !read[i]!.IsBackup).GroupBy(Tie).ToDictionary(g => g.Key,
            g => g.First() is var one && read[one]!.Date.Length > 0 && g.All(i => read[i]!.Date.Length == read[one]!.Date.Length));
        (long, string) Tie(int i) => (listing[i].Modified, string.Join('.', (read[i]!.Number ?? [-1]).AsSpan().TrimEnd(0).ToArray()));
        // A file without a word is newer than one called old, and older than one with any other word.
        static (int, int) Stage(NameParts file) => file.Stage is not { } stage ? (1, 0) : (stage.Stage == 0 ? 0 : stage.Stage + 1, stage.Count);
        int Words(int a, int b)
        {
            var (x, y) = (read[a]!, read[b]!);
            if (x.IsBackup || y.IsBackup) return 0;
            var result = dates[Tie(a)] && Tie(a) == Tie(b) ? string.CompareOrdinal(y.Date, x.Date) : 0;
            return result != 0 ? result : Stage(y).CompareTo(Stage(x));
        }

        group.Sort((a, b) =>
        {
            var (x, y) = (read[a]!, read[b]!);
            // A backup is never shown in front of the file it was made from.
            var result = x.IsBackup.CompareTo(y.IsBackup);
            var time = listing[b].Modified.CompareTo(listing[a].Modified);
            var number = CompareNumbers(y.Number, x.Number);
            if (result == 0) result = byNumber ? number : time;
            if (result == 0) result = byNumber ? time : number;
            if (result == 0) result = Words(a, b);
            if (result == 0) result = x.Copies.CompareTo(y.Copies);
            return result != 0 ? result : string.CompareOrdinal(listing[a].Name, listing[b].Name);
        });
        // Where only the names decide which file stands in front, the order is not known. That is so of two with the same
        // words and as many copy marks, and of a word on one side alone, whatever the copy marks, unless it is "old". Of
        // two with the same words the one with fewer copy marks is in front, and two words that differ order the two.
        var front = group[0];
        unclear |= !read[front]!.IsBackup && group.Skip(1).Any(i => !read[i]!.IsBackup && Tie(i) == Tie(front)
            && (!dates[Tie(front)] || read[i]!.Date == read[front]!.Date)
            && (read[i]!.Stage == read[front]!.Stage
                ? read[i]!.Copies == read[front]!.Copies
                : (read[i]!.Stage is null || read[front]!.Stage is null) && (read[i]!.Stage ?? read[front]!.Stage)!.Value.Stage != 0));
        var unlike = Unlike(listing, read, group);
        var firm = Array.TrueForAll(unlike, u => u.Count == 0) && CanClose(read, group);
        return new VersionStack([.. group.Select((i, k) => new VersionFile(i, read[i]!.Differs.Start, read[i]!.Differs.Length, unlike[k]))], unclear)
        {
            Firm = firm,
        };
    }

    // A folded dot or letter can make two different Windows endings look the same to the parser.
    private static bool CanClose(NameParts?[] read, List<int> group)
    {
        var ending = read[group[0]]!.OriginalEnding;
        var marks = new HashSet<string>(group.Count, StringComparer.Ordinal);
        foreach (var i in group)
        {
            var file = read[i]!;
            if (!marks.Add(file.Clear) || !file.OriginalEnding.Equals(ending, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    // A later date in the name of an older file.
    private static bool DatesDisagree(Listing listing, NameParts?[] read, List<int> group)
    {
        var dated = group.Where(i => read[i]!.Date.Length > 0 && !read[i]!.IsBackup).ToList();
        return dated.Exists(a => dated.Exists(b =>
        {
            var (x, y) = (read[a]!.Date, read[b]!.Date);
            // A month and day without a year is not compared with a full date, nor a time with none.
            var length = Math.Min(x.Length, y.Length);
            return (x.Length == 4) == (y.Length == 4) && string.CompareOrdinal(x, 0, y, 0, length) < 0
                && listing[a].Modified > listing[b].Modified;
        }));
    }

    private static bool UnnumberedIsAhead(Listing listing, NameParts?[] read, List<int> group)
    {
        int[]? highest = null;
        var at = long.MinValue;
        foreach (var i in group)
        {
            if (read[i]!.IsBackup || read[i]!.Number is not { } number) continue;
            var order = CompareNumbers(number, highest);
            if (order > 0) (highest, at) = (number, listing[i].Modified);
            else if (order == 0) at = Math.Max(at, listing[i].Modified);
        }
        return highest is not null && group.Exists(i => !read[i]!.IsBackup && read[i]!.Number is null && listing[i].Modified > at);
    }

    // "old" newer than "new", "final" newer than "final2": between files of one number the words order them too.
    private static bool WordsDisagree(Listing listing, NameParts?[] read, List<int> group)
    {
        var worded = group.Where(i => read[i]!.Stage is not null && !read[i]!.IsBackup).ToList();
        foreach (var a in worded)
            foreach (var b in worded)
                if (read[a]!.Stage!.Value.CompareTo(read[b]!.Stage!.Value) < 0 && listing[a].Modified > listing[b].Modified
                    && CompareNumbers(read[a]!.Number, read[b]!.Number) == 0)
                    return true;
        // What is called old is not newer than a file that says nothing.
        return worded.Exists(a => read[a]!.Stage!.Value.Stage == 0 && group.Exists(b => read[b]!.Stage is null && !read[b]!.IsBackup
            && listing[a].Modified > listing[b].Modified && CompareNumbers(read[a]!.Number, read[b]!.Number) == 0));
    }

    // A backup should be an older state: one that is newer, or has a higher number, than all files that are none is not.
    // Such a number can come in through another backup of the same kind.
    private static bool BackupIsAhead(Listing listing, NameParts?[] read, List<int> group)
    {
        var others = group.Where(i => !read[i]!.IsBackup).ToList();
        if (others.Count == 0) return false;
        var newest = others.Max(i => listing[i].Modified);
        return group.Exists(b => read[b]!.IsBackup
            && (listing[b].Modified > newest || others.TrueForAll(i => CompareNumbers(read[b]!.Number, read[i]!.Number) > 0)));
    }

    // The stems and notes of a stack fold to the same, so each is of one length in all files.
    private static IReadOnlyList<int>[] Unlike(Listing listing, NameParts?[] read, List<int> group)
    {
        List<int>?[] unlike = new List<int>?[group.Count];
        var first = read[group[0]]!;
        for (var piece = -1; piece < first.NoteAt.Count; piece++)
        {
            (int Start, int Length) At(int i) => piece < 0 ? (read[i]!.StemStart, read[i]!.Stem.Length) : read[i]!.NoteAt[piece];
            for (var at = 0; at < At(group[0]).Length; at++)
            {
                var c = char.ToUpperInvariant(listing[group[0]].Name[At(group[0]).Start + at]);
                if (group.TrueForAll(i => char.ToUpperInvariant(listing[i].Name[At(i).Start + at]) == c)) continue;
                for (var k = 0; k < group.Count; k++) (unlike[k] ??= []).Add(At(group[k]).Start + at);
            }
        }
        return [.. unlike.Select(u => (IReadOnlyList<int>?)u ?? [])];
    }

    /// <summary>Version by version part, "1.10" above "1.9"; no number is below every number.</summary>
    private static int CompareNumbers(int[]? a, int[]? b)
    {
        if (a is null || b is null) return (a is not null).CompareTo(b is not null);
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var result = (i < a.Length ? a[i] : 0).CompareTo(i < b.Length ? b[i] : 0);
            if (result != 0) return result;
        }
        return 0;
    }

    /// <summary>
    /// The name to propose for saving the next version: the number one higher, or "_v2" where there is none. Copy marks
    /// of Windows at the end are dropped. Never a name that exists, ignoring case; null when no good name can be made.
    /// </summary>
    public static string? NextVersion(string name, IEnumerable<string> existing)
    {
        // Upper and lower case only: folding must never decide whether a name is taken.
        var taken = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase) { name };
        var parts = NameParts.Read(name);
        // Everything is found in the folded name, and the name is cut at the same places.
        var folded = FindFolding.Fold(name);
        // A backup keeps both of its endings.
        var end = NameParts.EndingStart(folded, parts.IsBackup ? parts.CoreLength : name.Length);
        var (stem, ending) = (name[..WithoutCopyMarks(folded.AsSpan(0, end))], name[end..]);
        var read = NameParts.Read(stem + ending);

        var (start, stop, chinese) = read.Number is not null ? read.NumberAt : default;
        var next = stop > start ? read.Number![^1] + 1 : 2;
        // There are only so many names to step over.
        for (var last = next + taken.Count; next <= last && next <= 9999; next++)
        {
            var candidate = stop > start
                ? stem[..start] + (chinese && next <= 99 ? Chinese(next) : next.ToString().PadLeft(stop - start, '0')) + stem[stop..] + ending
                : $"{stem}_v{next}{ending}";
            if (taken.Contains(candidate)) continue;
            // Removing " - Copy" can expose an ending that did not run before.
            if (SafeNames.IsProgram(candidate) && !SafeNames.IsProgram(name)) return null;
            return SafeNames.IsNewName(candidate) ? candidate : null;
        }
        return null;
    }

    // The length of the stem without the marks that Windows itself adds: " - 複製", " - Copy (2)".
    private static int WithoutCopyMarks(ReadOnlySpan<char> stem)
    {
        while (true)
        {
            var text = stem;
            if (text.EndsWith(")") && text.LastIndexOf(" (") is var open and > 0
                && text[(open + 2)..^1] is { Length: > 0 and <= 3 } digits && digits.IndexOfAnyExceptInRange('0', '9') < 0)
                text = text[..open];
            var length = text.Length;
            foreach (var word in NameParts.CopyWords)
                if (text.EndsWith(word, StringComparison.Ordinal) && text[..^word.Length].EndsWith(" - "))
                {
                    length = text.Length - word.Length - 3;
                    break;
                }
            if (length == text.Length || length == 0) return stem.Length;
            stem = stem[..length];
        }
    }

    private static string Chinese(int value)
    {
        const string digits = NameParts.ChineseDigits;
        var tens = value / 10 == 0 ? "" : (value / 10 == 1 ? "" : digits[value / 10 - 1].ToString()) + "十";
        return tens + (value % 10 == 0 ? "" : digits[value % 10 - 1].ToString());
    }
}

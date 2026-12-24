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
        if ((a.IsBackup || b.IsBackup) && a.Core == b.Core) return VersionVerdict.Same;
        if (a.Stem != b.Stem) return a.LooseStem == b.LooseStem ? VersionVerdict.Possible : VersionVerdict.Different;
        var same = a.Ending == b.Ending && a.Notes == b.Notes && a.Period == b.Period && a.Numbered == b.Numbered && (a.Date == b.Date || a.DateIsVersion)
            && !(a.Series is { } x && b.Series is { } y && Math.Abs(x - y) > a.SeriesGap);
        return same ? VersionVerdict.Same : VersionVerdict.Possible;
    }

    /// <summary>
    /// The stacks and suggestions among the files of a listing. Folders and files that can run are left out. A stack is
    /// all files that are joined by <see cref="VersionVerdict.Same"/>, also through files in between.
    /// </summary>
    public static VersionGroups Find(Listing listing, CancellationToken stop = default)
    {
        var read = new NameParts?[listing.Count];
        Parallel.For(0, read.Length, new ParallelOptions { CancellationToken = stop }, i =>
        {
            ref readonly var entry = ref listing[i];
            if (entry.IsFolder || SafeNames.IsProgram(entry.Name)) return;
            var parts = NameParts.Read(entry.Name);
            if (parts.Eligible) read[i] = parts;
        });
        stop.ThrowIfCancellationRequested();

        // Instead of comparing every pair: only files with the same loose stem can have anything to do with each other.
        // Each of them points to the next one, which costs far less than a list for every stem.
        var first = new Dictionary<string, int>(read.Length, StringComparer.Ordinal);
        var next = new int[read.Length];
        for (var i = read.Length - 1; i >= 0; i--)
        {
            if (read[i] is not { } p) continue;
            next[i] = first.GetValueOrDefault(p.LooseStem, -1);
            first[p.LooseStem] = i;
        }
        stop.ThrowIfCancellationRequested();

        var joined = new int[read.Length];
        for (var i = 0; i < joined.Length; i++) joined[i] = i;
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
        var open = -1;
        for (var k = 0; k < files.Count; k++)
        {
            var (i, p) = (files[k], read[files[k]]!);
            if (k == 0 || Kind(read[files[k - 1]]!, p) != 0)
            {
                // A name without a series number is the same as all of its kind.
                open = p.Series is null ? i : -1;
                continue;
            }
            if (open >= 0) Join(joined, open, i);
            else if (p.Series - read[files[k - 1]]!.Series <= p.SeriesGap) Join(joined, files[k - 1], i);
        }

        // A backup and the file it was made from differ in their ending, so they are not of one kind.
        if (files.Exists(i => read[i]!.IsBackup))
        {
            var cores = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var i in files)
                if (read[i]!.IsBackup) cores.TryAdd(read[i]!.Core, i);
            foreach (var i in files)
                if (cores.TryGetValue(read[i]!.Core, out var backup)) Join(joined, backup, i);
        }
        return files.Exists(i => Root(joined, i) != Root(joined, files[0]));
    }

    private static int Kind(NameParts a, NameParts b)
    {
        var result = string.CompareOrdinal(a.Stem, b.Stem);
        if (result == 0) result = string.CompareOrdinal(a.Ending, b.Ending);
        if (result == 0) result = string.CompareOrdinal(a.Notes, b.Notes);
        if (result == 0) result = string.CompareOrdinal(a.Period, b.Period);
        if (result == 0) result = string.CompareOrdinal(a.Numbered, b.Numbered);
        return result != 0 || a.DateIsVersion ? result : string.CompareOrdinal(a.Date, b.Date);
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
        unclear |= WordsDisagree(listing, read, group) || BackupIsAhead(listing, read, group);
        var byNumber = !unclear && group.All(i => read[i]!.Number is not null || read[i]!.IsBackup);

        group.Sort((a, b) =>
        {
            var (x, y) = (read[a]!, read[b]!);
            // A backup is never shown in front of the file it was made from.
            var result = x.IsBackup.CompareTo(y.IsBackup);
            var time = listing[b].Modified.CompareTo(listing[a].Modified);
            var number = CompareNumbers(y.Number, x.Number);
            if (result == 0) result = byNumber ? number : time;
            if (result == 0) result = byNumber ? time : number;
            if (result == 0) result = x.Copies.CompareTo(y.Copies);
            return result != 0 ? result : string.CompareOrdinal(listing[a].Name, listing[b].Name);
        });
        var unlike = Unlike(listing, read, group);
        return new VersionStack([.. group.Select((i, k) => new VersionFile(i, read[i]!.Differs.Start, read[i]!.Differs.Length, unlike[k]))], unclear);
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
        // A backup keeps both of its endings.
        var end = NameParts.EndingStart(name, parts.IsBackup ? parts.Core.Length : name.Length);
        var (stem, ending) = (WithoutCopyMarks(name[..end]), name[end..]);
        var read = NameParts.Read(stem + ending);

        var (start, stop, chinese) = read.Number is not null ? read.NumberAt : default;
        var next = stop > start ? read.Number![^1] + 1 : 2;
        // There are only so many names to step over.
        for (var last = next + taken.Count; next <= last && next <= 9999; next++)
        {
            var candidate = stop > start
                ? stem[..start] + (chinese && next <= 99 ? Chinese(next) : next.ToString().PadLeft(stop - start, '0')) + stem[stop..] + ending
                : $"{stem}_v{next}{ending}";
            if (!taken.Contains(candidate)) return SafeNames.IsNewName(candidate) ? candidate : null;
        }
        return null;
    }

    // Only the marks that Windows itself adds: " - 複製", " - Copy (2)". "合約副本" is a name of its own.
    private static string WithoutCopyMarks(string stem)
    {
        while (true)
        {
            var text = stem;
            if (text.EndsWith(')') && text.LastIndexOf(" (", StringComparison.Ordinal) is var open and > 0
                && text.AsSpan(open + 2, text.Length - open - 3) is { Length: > 0 and <= 3 } digits && digits.IndexOfAnyExceptInRange('0', '9') < 0)
                text = text[..open];
            var mark = ((string[])[" - 複製", " - 复制", " - 副本", " - Copy"]).FirstOrDefault(m => text.EndsWith(m, StringComparison.OrdinalIgnoreCase));
            if (mark is null || text.Length == mark.Length) return stem;
            stem = text[..^mark.Length];
        }
    }

    private static string Chinese(int value)
    {
        const string digits = "一二三四五六七八九";
        var tens = value / 10 == 0 ? "" : (value / 10 == 1 ? "" : digits[value / 10 - 1].ToString()) + "十";
        return tens + (value % 10 == 0 ? "" : digits[value % 10 - 1].ToString());
    }
}

namespace FastFiles.Core;

/// <summary>
/// What a name says about versions: the name that remains, and the marks behind it. It reads the name as
/// <see cref="FindFolding"/> folds it, so that the writing does not matter; places are the same in both. This is only
/// ever a base for suggestions, never for the question whether two names are one file.
/// </summary>
internal sealed class NameParts
{
    private const int MostParts = 8;

    /// <summary>False for names that are never part of a pair.</summary>
    public bool Eligible { get; private set; }

    public string Stem { get; private set; } = "";

    /// <summary>The stem without version marks in its middle, such as "api_v2_client".</summary>
    public string LooseStem { get; private set; } = "";

    /// <summary>The ending, with what a backup put behind it.</summary>
    public string Ending { get; private set; } = "";

    /// <summary>The name without the endings of backups, and whether there was one.</summary>
    public string Core { get; private set; } = "";

    public bool IsBackup { get; private set; }

    public string Notes { get; private set; } = "";

    /// <summary>Where the text of each note stands in the name, in the order of <see cref="Notes"/>.</summary>
    public IReadOnlyList<(int Start, int Length)> NoteAt { get; private set; } = [];

    /// <summary>A year, or a year and a month.</summary>
    public string Period { get; private set; } = "";

    public string Date { get; private set; } = "";

    /// <summary>True when another date is another version of one document, not other data.</summary>
    public bool DateIsVersion { get; private set; }

    /// <summary>A number that may as well count different things, and how far two of them may be apart.</summary>
    public int? Series { get; private set; }

    public int SeriesGap { get; private set; }

    /// <summary>The numbers of a version, to order by. Null when the name has none.</summary>
    public int[]? Number { get; private set; }

    /// <summary>The last number of the version in the name, and the form it is written in.</summary>
    public (int Start, int End, bool Chinese) NumberAt { get; private set; }

    public int Copies { get; private set; }

    /// <summary>Numbers in brackets that no copy word stands before. Names that differ in them are never the same.</summary>
    public string Numbered { get; private set; } = "";

    /// <summary>Where the stem starts in the name, behind "Copy of ".</summary>
    public int StemStart { get; private set; }

    /// <summary>How far the words of the name say the document is, and their count. Null when no word says it.</summary>
    public (int Stage, int Count)? Stage { get; private set; }

    /// <summary>The part of the name that tells it from its stem, for drawing.</summary>
    public (int Start, int Length) Differs { get; private set; }

    private enum Kind { Version, Bare, Word, Copy, CopyNumber, Date, Period, Note }

    private readonly record struct Part(Kind Kind, int Start, int End, string Value = "", int NumberStart = 0, int NumberEnd = 0, bool Chinese = false);

    private const string Separators = " _-.\u2013\u2014";
    private const string ChineseDigits = "一二三四五六七八九";

    private static string[] Folds(params string[] words) => [.. words.Select(FindFolding.Fold).Distinct().OrderByDescending(w => w.Length)];

    private static HashSet<string> Set(params string[] words) => new(words.Select(FindFolding.Fold), StringComparer.Ordinal);

    private static readonly string[] CopyWords = Folds("複製", "副本", "拷貝", "copy");

    // "old" comes before "new"; drafts before revisions, and revisions before the final one.
    private static readonly (int Stage, string[] Words)[] Staged =
    [
        (0, Folds("old")), (1, Folds("初稿", "草稿", "draft")), (2, Folds("new", "修正版", "修訂版", "修正", "修訂", "重跑", "rerun")),
        (3, Folds("最終版", "最終", "定稿", "定版", "final")),
    ];

    private static readonly string[] Words = [.. Staged.SelectMany(s => s.Words).OrderByDescending(w => w.Length)];
    private static readonly string[] Prefixes = Folds("copy of ", "副本 ", "複製 ");

    private static readonly string[] BackupEndings = Folds(".bak", ".backup", ".orig", ".old");

    // Words after which a number counts things and not versions.
    private static readonly string[] SeriesWords = Folds(
        "step", "part", "page", "chapter", "ch", "vol", "no", "img", "dsc", "photo", "scan", "步驟", "附件", "附表", "附圖", "章", "節", "頁", "冊",
        "卷", "期", "第", "照片", "掃描", "發票");

    // Different places that a file is for, never different versions.
    private static readonly HashSet<string> Environments =
        Set("prod", "prd", "test", "uat", "sit", "dev", "qa", "stg", "staging", "正式", "測試", "生產");

    private static readonly HashSet<string> Code = Set(".sql", ".cs", ".java", ".c", ".cpp", ".h", ".js", ".jse", ".ts", ".py", ".pyw", ".rs",
        ".go", ".php", ".rb", ".kt", ".swift", ".vb", ".vbs", ".wsf", ".ps1", ".psm1", ".sh", ".bat", ".cmd", ".pas", ".pkb", ".pks",
        ".prc", ".fnc", ".trg", ".html", ".css");

    private static readonly HashSet<string> Documents = Set(".doc", ".docx", ".odt", ".rtf", ".ppt", ".pptx", ".odp");

    private static readonly HashSet<string> Media = Set(
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".tif", ".tiff", ".heic", ".heif", ".avif", ".webp", ".svg", ".ico", ".psd",
        ".raw", ".dng", ".cr2", ".cr3", ".nef", ".arw", ".orf", ".rw2", ".raf",
        ".mp3", ".wav", ".m4a", ".flac", ".aac", ".ogg", ".opus", ".wma", ".aif", ".aiff", ".amr", ".mid",
        ".mp4", ".m4v", ".mov", ".avi", ".mkv", ".wmv", ".webm", ".flv", ".mpg", ".mpeg", ".3gp", ".mts", ".m2ts");

    private static readonly HashSet<string> Programs = Set([.. SafeNames.ProgramEndings]);

    private static readonly HashSet<string> Endings = new([.. Code, .. Documents, .. Media], StringComparer.Ordinal);

    // Used again for each name, so that a large folder leaves little to clean up.
    [ThreadStatic] private static List<Part>? _marks;

    public static NameParts Read(string name)
    {
        var parts = new NameParts();
        // Names that cannot be shown or written as they are stay alone.
        if (SafeNames.IsNewName(name) && !name.StartsWith("~$", StringComparison.Ordinal)) parts.Parse(FindFolding.Fold(name));
        return parts;
    }

    /// <summary>Where the ending starts; the length of the name when it has none.</summary>
    internal static int EndingStart(string name, int end)
    {
        var dot = name.AsSpan(0, end).LastIndexOf('.');
        if (dot <= 0 || end - dot is < 2 or > 17) return end;
        var ending = name.AsSpan(dot + 1, end - dot - 1);
        // Digits behind a dot belong to a number or a date, words with spaces to a sentence.
        return ending.Contains(' ') || ending.IndexOfAnyExceptInRange('0', '9') < 0 || ending[0] is >= '0' and <= '9' && ending.Contains('-') ? end : dot;
    }

    private void Parse(string name)
    {
        // "app.log.1" is the older half of a log, not a version of anything.
        var last = name.LastIndexOf('.');
        if (last > 0 && last < name.Length - 1 && name.AsSpan(last + 1).IndexOfAnyExceptInRange('0', '9') < 0)
        {
            var before = name.LastIndexOf('.', last - 1);
            if (before > 0 && name.AsSpan(before + 1, last - before - 1) is { Length: > 0 and <= 5 } word && IsLetters(word)) return;
        }

        var end = name.Length;
        for (var found = true; found;)
        {
            found = false;
            foreach (var backup in BackupEndings)
                if (end > backup.Length && name.AsSpan(0, end).EndsWith(backup, StringComparison.Ordinal))
                {
                    (end, found, IsBackup) = (end - backup.Length, true, true);
                    break;
                }
        }
        Core = name[..end];
        var ending = EndingStart(name, end);
        var plain = Endings.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name.AsSpan(ending, end - ending), out var known)
            ? known : name[ending..end];
        Ending = IsBackup ? name[ending..] : plain;
        DateIsVersion = Code.Contains(plain) || Documents.Contains(plain);

        var prefix = 0;
        foreach (var start in Prefixes)
            if (ending > start.Length && name.StartsWith(start, StringComparison.Ordinal))
            {
                prefix = start.Length;
                Copies++;
                break;
            }

        var parts = _marks ??= new List<Part>(MostParts + 4);
        parts.Clear();
        var at = ending;
        while (parts.Count < MostParts)
        {
            var stop = Trim(name, prefix, at);
            if (stop == prefix || !(Bracket(name, prefix, stop, parts) || Plain(name, prefix, stop, parts, Media.Contains(plain)))) break;
            at = parts[^1].Start;
        }
        parts.Reverse();
        // A bare month and day counts only next to a mark that is clearly one of a version. Where it does not, it is
        // part of the stem, and so is all that stands before it.
        if (!parts.Any(p => p.Kind is Kind.Version or Kind.Word or Kind.Copy))
            parts.RemoveRange(0, parts.FindLastIndex(p => p is { Kind: Kind.Date, Value.Length: 4 }) + 1);

        var stemEnd = Trim(name, prefix, parts.Count > 0 ? parts[0].Start : ending);
        Stem = name[prefix..stemEnd];
        StemStart = prefix;
        var characters = 0;
        foreach (var c in Stem)
            if (!char.IsLowSurrogate(c)) characters++;
        LooseStem = WithoutInnerVersions(Stem);

        List<(string Text, int Start)>? notes = null;
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            switch (part.Kind)
            {
                case Kind.Word:
                    var written = name.AsSpan(part.NumberStart, part.NumberEnd - part.NumberStart);
                    var word = (StageOf(part.Value), written.IsEmpty ? 1 : Digits(written));
                    if (Stage is null || word.CompareTo(Stage.Value) > 0) Stage = word;
                    break;
                case Kind.Version:
                    Number = Numbers(part.Value);
                    NumberAt = (part.NumberStart, part.NumberEnd, part.Chinese);
                    break;
                case Kind.Bare:
                    (Series, SeriesGap) = (int.Parse(part.Value), 5);
                    break;
                case Kind.Copy:
                    Copies++;
                    break;
                case Kind.CopyNumber:
                    Copies++;
                    // The rule for "(n)", here alone: the number of a copy only behind a word that says so. A download
                    // of the same name, or pictures renamed together, are numbered too and may be different files.
                    if (prefix == 0 && (i == 0 || parts[i - 1].Kind != Kind.Copy)) Numbered = And(Numbered, part.Value);
                    break;
                case Kind.Date:
                    Date = And(Date, part.Value);
                    break;
                case Kind.Period:
                    Period = And(Period, part.Value);
                    break;
                case Kind.Note:
                    (notes ??= []).Add((part.Value, name.IndexOf(part.Value, part.Start + 1, StringComparison.Ordinal)));
                    break;
            }
        }
        if (notes is not null)
        {
            notes.Sort((a, b) => string.CompareOrdinal(a.Text, b.Text) is var order and not 0 ? order : a.Start - b.Start);
            // Joined by what no name can hold, so that two notes never read like one.
            Notes = string.Join('\0', notes.Select(n => n.Text));
            NoteAt = [.. notes.Select(n => (n.Start, n.Text.Length))];
        }
        if (Number is null && parts.FindLast(p => p.Kind == Kind.Bare) is { Kind: Kind.Bare } bare)
        {
            Number = [int.Parse(bare.Value)];
            NumberAt = (bare.NumberStart, bare.NumberEnd, false);
        }

        if (parts.Count > 0) Differs = (parts[0].Start, Trim(name, parts[0].Start, ending) - parts[0].Start);
        else if (prefix > 0) Differs = (0, prefix);
        else Differs = IsBackup ? (end, name.Length - end) : (stemEnd, 0);
        // The marks are read in any case, for the next version; these two only keep a name out of pairs.
        Eligible = characters >= 2 && (Code.Contains(plain) || !Programs.Contains(plain));
    }

    private static string And(string before, string value) => before.Length == 0 ? value : before + ";" + value;

    private static int StageOf(string word)
    {
        foreach (var (stage, words) in Staged)
            if (Array.IndexOf(words, word) >= 0) return stage;
        return 0;
    }

    // "1.10" as its parts.
    private static int[] Numbers(string value)
    {
        var numbers = new int[value.AsSpan().Count('.') + 1];
        var i = 0;
        foreach (var range in value.AsSpan().Split('.')) numbers[i++] = int.Parse(value.AsSpan(range), System.Globalization.CultureInfo.InvariantCulture);
        return numbers;
    }

    private static bool IsLetters(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
            if (!char.IsAsciiLetter(c)) return false;
        return true;
    }

    private static int Trim(string name, int from, int end)
    {
        while (end > from && Separators.Contains(name[end - 1])) end--;
        return end;
    }

    private static bool Bracket(string name, int from, int end, List<Part> parts)
    {
        var open = name[end - 1] switch { ')' => '(', ']' => '[', '】' => '【', '〕' => '〔', _ => '\0' };
        if (open == '\0') return false;
        var start = name.LastIndexOf(open, end - 1, Math.Min(end - from, 24));
        if (start < from || start + 2 > end - 1) return false;
        var inner = name[(start + 1)..(end - 1)];
        // An inner bracket would make this one something else.
        if (inner.AsSpan().IndexOfAny("()[]") >= 0) return false;
        if (inner.Length <= 3 && inner.AsSpan().IndexOfAnyExceptInRange('0', '9') < 0)
        {
            parts.Add(new Part(Kind.CopyNumber, start, end, inner));
            return true;
        }
        if (Environments.GetAlternateLookup<ReadOnlySpan<char>>().Contains(inner.AsSpan().TrimEnd("0123456789 _-"))) return false;
        var inside = new List<Part>();
        var at = inner.Length;
        while (inside.Count < 3 && Trim(inner, 0, at) is var stop and > 0 && Plain(inner, 0, stop, inside, false)) at = inside[^1].Start;
        if (inside.Count > 0 && Trim(inner, 0, at) == 0)
            // Places inside the brackets are places in the name.
            foreach (var part in inside) parts.Add(part with { Start = start, End = end, NumberStart = start + 1 + part.NumberStart, NumberEnd = start + 1 + part.NumberEnd });
        else parts.Add(new Part(Kind.Note, start, end, inner.Trim()));
        return true;
    }

    /// <summary>One mark that ends at the given place. Adds it, and returns false when there is none.</summary>
    private static bool Plain(string name, int from, int end, List<Part> parts, bool media)
    {
        var text = name.AsSpan(from, end - from);
        if (ReadDate(name, from, end, parts)) return true;

        var digits = end;
        while (digits > from && name[digits - 1] is >= '0' and <= '9') digits--;
        var count = end - digits;

        // Words, which may carry a count: "final2", "rerun2".
        var wordEnd = count is 1 or 2 ? digits : end;
        foreach (var (words, kind) in (ReadOnlySpan<(string[], Kind)>)[(CopyWords, Kind.Copy), (Words, Kind.Word)])
            foreach (var word in words)
            {
                var start = wordEnd - word.Length;
                if (start < from || !name.AsSpan(start, word.Length).SequenceEqual(word)) continue;
                if (char.IsAsciiLetter(word[0]) && start > from && char.IsAsciiLetter(name[start - 1])) continue;
                parts.Add(new Part(kind, start, end, word, start + word.Length, end));
                return true;
            }

        if (name[end - 1] == '版' && Edition(name, from, end, parts)) return true;
        if (count == 0) return false;

        var numbers = digits;
        while (numbers > from && (name[numbers - 1] is >= '0' and <= '9' || name[numbers - 1] == '.')) numbers--;
        while (name[numbers] == '.') numbers++;
        var before = numbers;
        while (before > from && numbers - before < 2 && name[before - 1] is ' ' or '.') before--;
        if (IsVersionNumber(name.AsSpan(numbers, end - numbers)))
        {
            foreach (var mark in (ReadOnlySpan<string>)["VERSION", "版本", "VER", "V"])
            {
                var start = before - mark.Length;
                if (start < from || !name.AsSpan(start, mark.Length).SequenceEqual(mark)) continue;
                if (mark[0] == 'V' && start > from && char.IsAsciiLetter(name[start - 1])) continue;
                parts.Add(new Part(Kind.Version, start, end, name[numbers..end], name.LastIndexOf('.', end - 1, end - numbers) is var dot and >= 0 ? dot + 1 : numbers, end));
                return true;
            }
        }

        // "_8": a small number behind an underscore.
        if (count <= 2 && !media && digits - 1 > from && name[digits - 1] == '_' && !CountsThings(name.AsSpan(from, digits - 1 - from)))
        {
            parts.Add(new Part(Kind.Bare, digits - 1, end, name[digits..end], digits, end));
            return true;
        }
        // "copy 2"
        if (count <= 3 && digits > from && name[digits - 1] == ' ' && CopyWords.Any(w => name.AsSpan(from, digits - 1 - from).EndsWith(w)))
        {
            parts.Add(new Part(Kind.CopyNumber, digits, end, name[digits..end]));
            return true;
        }
        return false;
    }

    private static bool IsVersionNumber(ReadOnlySpan<char> value)
    {
        var count = 0;
        foreach (var range in value.Split('.'))
            if (++count > 4 || value[range].Length is 0 or > 4) return false;
        return true;
    }

    private static bool CountsThings(ReadOnlySpan<char> stem)
    {
        foreach (var word in SeriesWords)
        {
            if (!stem.EndsWith(word, StringComparison.Ordinal)) continue;
            var start = stem.Length - word.Length;
            if (!char.IsAsciiLetter(word[0]) || start == 0 || !char.IsAsciiLetter(stem[start - 1])) return true;
        }
        return false;
    }

    /// <summary>"第2版" and "第二版".</summary>
    private static bool Edition(string name, int from, int end, List<Part> parts)
    {
        var start = end - 1;
        while (start > from && end - start <= 4 && (name[start - 1] is >= '0' and <= '9' || name[start - 1] == '十' || ChineseDigits.Contains(name[start - 1]))) start--;
        if (start == end - 1 || start <= from || name[start - 1] != '第') return false;
        var written = name.AsSpan(start, end - 1 - start);
        var chinese = written.IndexOfAnyExceptInRange('0', '9') >= 0;
        var value = 0;
        if (!chinese) value = int.Parse(written);
        else
        {
            var ten = written.IndexOf('十');
            if (ten < 0 && written.Length == 1) value = ChineseDigits.IndexOf(written[0]) + 1;
            else if (ten is 0 or 1 && written.Length - ten <= 2)
                value = (ten == 0 ? 1 : ChineseDigits.IndexOf(written[0]) + 1) * 10
                    + (ten + 1 < written.Length ? ChineseDigits.IndexOf(written[^1]) + 1 : 0);
            if (value <= 0) return false;
        }
        parts.Add(new Part(Kind.Version, start - 1, end, value.ToString(), start, end - 1, chinese));
        return true;
    }

    /// <summary>A full date, with a time or without; a year and month; a year; or a month and day.</summary>
    private static bool ReadDate(string name, int from, int end, List<Part> parts)
    {
        // A time counts only behind a date.
        foreach (var length in (ReadOnlySpan<int>)[6, 4])
        {
            var start = end - length;
            if (start - 1 <= from || name[start - 1] is not ('_' or ' ' or '-') || !IsTime(name.AsSpan(start, length))) continue;
            if (FullDate(name, from, start - 1) is not { } date) continue;
            parts.Add(new Part(Kind.Date, date.Start, end, date.Value + "+" + name[start..end]));
            return true;
        }
        if (FullDate(name, from, end) is { } full)
        {
            parts.Add(new Part(Kind.Date, full.Start, end, full.Value));
            return true;
        }
        foreach (var length in (ReadOnlySpan<int>)[7, 6, 4])
        {
            var start = end - length;
            if (start < from || start > from && name[start - 1] is >= '0' and <= '9') continue;
            var text = name.AsSpan(start, length);
            var year = Digits(text[..Math.Min(4, length)]);
            var month = length == 4 ? 0 : Digits(text[^2..]);
            if (length == 7 && text[4] is not ('-' or '.' or '_')) continue;
            if (year is >= 1990 and <= 2099 && (length == 4 || month is >= 1 and <= 12))
            {
                parts.Add(new Part(Kind.Period, start, end, length == 4 ? $"{year}" : $"{year}{month:00}"));
                return true;
            }
            // "1224", which the caller keeps only next to a clear mark. 2024 has a 29 February.
            if (length == 4 && IsDay(2024, Digits(text[..2]), Digits(text[2..])))
            {
                parts.Add(new Part(Kind.Date, start, end, text.ToString()));
                return true;
            }
        }
        return false;
    }

    /// <summary>"20261224", "2026-12-24", and the years of the Republic "1151224" and "115.12.24".</summary>
    private static (int Start, string Value)? FullDate(string name, int from, int end)
    {
        foreach (var (length, years, separated) in (ReadOnlySpan<(int, int, bool)>)[(10, 4, true), (9, 3, true), (8, 4, false), (7, 3, false)])
        {
            var start = end - length;
            if (start < from || start > from && name[start - 1] is >= '0' and <= '9') continue;
            var text = name.AsSpan(start, length);
            var gap = separated ? 1 : 0;
            if (separated && (text[years] is not ('-' or '.' or '_') || text[years + 3] != text[years])) continue;
            var year = Digits(text[..years]);
            var month = Digits(text.Slice(years + gap, 2));
            var day = Digits(text[^2..]);
            if (years == 3) year = year is >= 100 and <= 199 ? year + 1911 : -1;
            if (year is >= 1990 and <= 2099 && IsDay(year, month, day)) return (start, $"{year}{month:00}{day:00}");
        }
        return null;
    }

    private static bool IsDay(int year, int month, int day) => month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month);

    private static bool IsTime(ReadOnlySpan<char> text) =>
        Digits(text[..2]) is >= 0 and < 24 && Digits(text[2..4]) is >= 0 and < 60 && (text.Length == 4 || Digits(text[4..]) is >= 0 and < 60);

    /// <summary>The value of up to nine digits, or -1.</summary>
    private static int Digits(ReadOnlySpan<char> text)
    {
        var value = 0;
        foreach (var c in text)
        {
            if (!char.IsAsciiDigit(c)) return -1;
            value = value * 10 + (c - '0');
        }
        return value;
    }

    private static string WithoutInnerVersions(string stem)
    {
        if (!stem.Contains('V')) return stem;
        var kept = new System.Text.StringBuilder(stem.Length);
        for (var i = 0; i < stem.Length; i++)
        {
            if (stem[i] == 'V' && i > 0 && Separators.Contains(stem[i - 1]))
            {
                var end = i + 1;
                while (end < stem.Length && (char.IsAsciiDigit(stem[end]) || stem[end] == '.' && end > i + 1)) end++;
                if (end > i + 1 && end < stem.Length && Separators.Contains(stem[end]))
                {
                    i = end;
                    continue;
                }
            }
            kept.Append(stem[i]);
        }
        return kept.ToString();
    }
}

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

    /// <summary>The ending Windows sees, after removing only backup endings present in the original writing.</summary>
    public ReadOnlySpan<char> OriginalEnding
    {
        get
        {
            var text = Name.AsSpan();
            while (text.Length > CoreLength && BackupEnding(text, StringComparison.OrdinalIgnoreCase) is { } backup)
                text = text[..^backup.Length];
            return Path.GetExtension(text);
        }
    }

    /// <summary>The name as it is.</summary>
    public string Name { get; private set; } = "";

    public bool IsBackup { get; private set; }

    /// <summary>The folded name without the endings of backups; only kept for a backup.</summary>
    public string Core { get; private set; } = "";

    /// <summary>The length of the name without the endings of backups.</summary>
    public int CoreLength { get; private set; }

    /// <summary>True when the name has any mark: of a version, a date, a number, a copy or a backup.</summary>
    public bool Marked { get; private set; }

    /// <summary>
    /// The marks that clearly tell versions apart: version number, version words and their count, copy marks and their
    /// number, endings of backups. Empty when the name has none.
    /// </summary>
    public string Clear { get; private set; } = "";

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

    /// <summary>How far apart two numbers behind an underscore may be and still count one document.</summary>
    public const int SeriesGap = 5;

    /// <summary>The numbers of a version, to order by. Null when the name has none.</summary>
    public int[]? Number { get; private set; }

    /// <summary>The last number of the version in the name, and the form it is written in.</summary>
    public (int Start, int End, bool Chinese) NumberAt { get; private set; }

    public int Copies { get; private set; }

    /// <summary>Numbers in brackets without a copy word, and any series before the last. These must agree exactly.</summary>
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
    public const string ChineseDigits = "一二三四五六七八九";

    private static string[] Folds(params string[] words) => [.. words.Select(FindFolding.Fold).Distinct().OrderByDescending(w => w.Length)];

    private static HashSet<string> Set(params string[] words) => new(words.Select(FindFolding.Fold), StringComparer.Ordinal);

    /// <summary>The words for a copy, folded.</summary>
    public static readonly string[] CopyWords = Folds("複製", "副本", "拷貝", "copy");

    // "old" comes before "new"; drafts before revisions, and revisions before the final one.
    private static readonly (int Stage, string[] Words)[] Staged =
    [
        (0, Folds("old")), (1, Folds("初稿", "草稿", "draft")), (2, Folds("new", "修正版", "修訂版", "修正", "修訂", "重跑", "rerun")),
        (3, Folds("最終版", "最終", "定稿", "定版", "final")),
    ];

    // These are marks wherever they stand; every other word must be set apart.
    private static readonly string[] Free = Folds("最終版", "最終", "定稿", "定版", "修正版", "修訂版", "初稿", "草稿");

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

    private static readonly HashSet<string> Endings = new([.. Code, .. Documents, .. Media], StringComparer.Ordinal);

    // Used again for each name, so that a large folder leaves little to clean up.
    [ThreadStatic] private static List<Part>? _marks;

    public static NameParts Read(string name)
    {
        var parts = new NameParts { Name = name };
        // Names that cannot be shown or written as they are stay alone.
        if (!SafeNames.IsNewName(name) || name.StartsWith("~$", StringComparison.Ordinal)) return parts;
        // Folded here and not into a text of its own: most of it is not kept.
        Span<char> folded = stackalloc char[256];
        FindFolding.Fold(name, folded);
        parts.Parse(folded[..name.Length]);
        return parts;
    }

    /// <summary>Where the ending starts; the length of the name when it has none.</summary>
    internal static int EndingStart(ReadOnlySpan<char> name, int end)
    {
        var dot = name[..end].LastIndexOf('.');
        if (dot <= 0 || end - dot is < 2 or > 17) return end;
        var ending = name.Slice(dot + 1, end - dot - 1);
        // Digits behind a dot belong to a number or a date, words with spaces to a sentence.
        return ending.Contains(' ') || ending.IndexOfAnyExceptInRange('0', '9') < 0 || ending[0] is >= '0' and <= '9' && ending.Contains('-') ? end : dot;
    }

    private static string? BackupEnding(ReadOnlySpan<char> name, StringComparison comparison)
    {
        foreach (var backup in BackupEndings)
            if (name.Length > backup.Length && name.EndsWith(backup, comparison)) return backup;
        return null;
    }

    private void Parse(ReadOnlySpan<char> name)
    {
        // A single mark is common. Only collect and sort when there are distinct marks.
        List<string>? multiple = null;
        void Mark(string value)
        {
            if (Clear.Length == 0) Clear = value;
            else if (Clear != value)
            {
                multiple ??= [Clear];
                if (!multiple.Contains(value)) multiple.Add(value);
            }
        }

        var end = name.Length;
        while (BackupEnding(name[..end], StringComparison.Ordinal) is { } backup)
        {
            Mark("B" + backup);
            end -= backup.Length;
            IsBackup = true;
        }
        CoreLength = end;
        if (IsBackup) Core = name[..end].ToString();
        var ending = EndingStart(name, end);
        var plain = Endings.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name[ending..end], out var known)
            ? known : name[ending..end].ToString();
        Ending = IsBackup ? name[ending..].ToString() : plain;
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
        var media = Media.Contains(plain);
        var at = ending;
        while (parts.Count < MostParts)
        {
            var stop = Trim(name, prefix, at);
            if (stop == prefix || !(Bracket(name, prefix, stop, parts, media) || Plain(name, prefix, stop, parts, media))) break;
            at = parts[^1].Start;
        }
        parts.Reverse();
        // A bare month and day counts only next to a mark that is clearly one of a version. Where it does not, it is
        // part of the stem, and so is all that stands before it.
        if (!parts.Any(p => p.Kind is Kind.Version or Kind.Word or Kind.Copy))
        {
            var keep = parts.FindLastIndex(p => p is { Kind: Kind.Date, Value.Length: 4 }) + 1;
            // Marks inside one bracket share a start. A later mark must not cut the date out of the stem.
            while (keep > 0 && keep < parts.Count && parts[keep].Start == parts[keep - 1].Start) keep++;
            parts.RemoveRange(0, keep);
        }

        var stemEnd = Trim(name, prefix, parts.Count > 0 ? parts[0].Start : ending);
        Stem = name[prefix..stemEnd].ToString();
        StemStart = prefix;
        var characters = 0;
        foreach (var c in Stem)
            if (!char.IsLowSurrogate(c)) characters++;
        LooseStem = WithoutInnerVersions(Stem);

        List<(string Text, int Start)>? notes = null;
        var lastSeries = -1;
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            switch (part.Kind)
            {
                case Kind.Word:
                    var written = name[part.NumberStart..part.NumberEnd];
                    var word = (StageOf(part.Value), written.IsEmpty ? 1 : Digits(written));
                    if (Stage is null || word.CompareTo(Stage.Value) > 0) Stage = word;
                    Mark($"W{part.Value}{word.Item2}");
                    break;
                case Kind.Version:
                    Number = Numbers(part.Value);
                    NumberAt = (part.NumberStart, part.NumberEnd, part.Chinese);
                    // "v2" and "v2.0" are one version.
                    Mark("V" + string.Join('.', Number.AsSpan().TrimEnd(0).ToArray()));
                    break;
                case Kind.Bare:
                    // Only the last number may vary as a version. Distinguish earlier ones from bracketed numbers.
                    if (lastSeries < 0) lastSeries = parts.FindLastIndex(p => p.Kind == Kind.Bare);
                    if (i == lastSeries) Series = int.Parse(part.Value);
                    else Numbered = And(Numbered, "_" + part.Value);
                    break;
                case Kind.Copy:
                    Copies++;
                    Mark("C");
                    break;
                case Kind.CopyNumber:
                    Copies++;
                    // The rule for "(n)", here alone: the number of a copy only behind a word that says so. A download
                    // of the same name, or pictures renamed together, are numbered too and may be different files.
                    if (prefix == 0 && (i == 0 || parts[i - 1].Kind != Kind.Copy)) Numbered = And(Numbered, part.Value);
                    else Mark("C" + part.Value);
                    break;
                case Kind.Date:
                    Date = And(Date, part.Value);
                    break;
                case Kind.Period:
                    Period = And(Period, part.Value);
                    break;
                case Kind.Note:
                    (notes ??= []).Add((part.Value, part.Start + 1 + name[(part.Start + 1)..].IndexOf(part.Value, StringComparison.Ordinal)));
                    break;
            }
        }
        if (notes is not null)
        {
            // Joined by what no name can hold, so that two notes never read like one.
            Notes = string.Join('\0', notes.Select(n => n.Text));
            NoteAt = [.. notes.Select(n => (n.Start, n.Text.Length))];
        }
        if (Number is null && lastSeries >= 0)
        {
            var bare = parts[lastSeries];
            Number = [Series!.Value];
            NumberAt = (bare.NumberStart, bare.NumberEnd, false);
        }

        if (parts.Count > 0) Differs = (parts[0].Start, Trim(name, parts[0].Start, ending) - parts[0].Start);
        else if (prefix > 0) Differs = (0, prefix);
        else Differs = IsBackup ? (end, name.Length - end) : (stemEnd, 0);

        Marked = prefix > 0 || IsBackup;
        foreach (var part in parts) Marked |= part.Kind != Kind.Note;
        if (prefix > 0) Mark("C");
        if (multiple is not null)
        {
            multiple.Sort(StringComparer.Ordinal);
            Clear = string.Join('\0', multiple);
        }
        // The marks are read in any case, for the next version; these two only keep a name out of pairs.
        // A program ending can be longer than the limit used to parse version marks.
        Eligible = characters >= 2 && (Code.Contains(plain) || !SafeNames.IsProgram(name[..end]));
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

    // A word is a mark of its own when it cannot be read as the end of the name's last word.
    private static bool SetApart(ReadOnlySpan<char> name, int from, int start, string word)
    {
        if (Array.IndexOf(Free, word) >= 0 || start == from) return true;
        var (i, sign) = (start, false);
        while (i > from && Separators.Contains(name[i - 1])) sign |= name[--i] is '_' or '-' or '\u2013' or '\u2014';
        // In English a space or dot alone can separate ordinary words of a name.
        return char.IsAsciiLetter(word[0]) ? sign : i < start;
    }

    private static int Trim(ReadOnlySpan<char> name, int from, int end)
    {
        while (end > from && Separators.Contains(name[end - 1])) end--;
        return end;
    }

    private static bool Bracket(ReadOnlySpan<char> name, int from, int end, List<Part> parts, bool media)
    {
        var open = name[end - 1] switch { ')' => '(', ']' => '[', '】' => '【', '〕' => '〔', _ => '\0' };
        if (open == '\0') return false;
        var start = from + name[from..end].LastIndexOf(open);
        if (start < from || start + 2 > end - 1) return false;
        var inner = name[(start + 1)..(end - 1)];
        // An inner bracket would make this one something else.
        if (inner.IndexOfAny("()[]【】〔〕") >= 0) return false;
        if (inner.Length <= 3 && inner.IndexOfAnyExceptInRange('0', '9') < 0)
        {
            parts.Add(new Part(Kind.CopyNumber, start, end, inner.ToString()));
            return true;
        }
        if (Environments.GetAlternateLookup<ReadOnlySpan<char>>().Contains(inner.TrimEnd("0123456789 _-"))) return false;
        var inside = new List<Part>();
        var at = inner.Length;
        while (inside.Count < 3 && Trim(inner, 0, at) is var stop and > 0 && Plain(inner, 0, stop, inside, media)) at = inside[^1].Start;
        if (inside.Count > 0 && Trim(inner, 0, at) == 0)
        {
            // Keep a whole bracket in the stem if taking its marks would exceed the limit.
            if (parts.Count + inside.Count > MostParts) return false;
            // Places inside the brackets are places in the name.
            foreach (var part in inside) parts.Add(part with { Start = start, End = end, NumberStart = start + 1 + part.NumberStart, NumberEnd = start + 1 + part.NumberEnd });
        }
        else parts.Add(new Part(Kind.Note, start, end, inner.Trim().ToString()));
        return true;
    }

    /// <summary>One mark that ends at the given place. Adds it, and returns false when there is none.</summary>
    private static bool Plain(ReadOnlySpan<char> name, int from, int end, List<Part> parts, bool media)
    {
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
                if (start < from || !name.Slice(start, word.Length).SequenceEqual(word) || !SetApart(name, from, start, word)) continue;
                parts.Add(new Part(kind, start, end, word, start + word.Length, end));
                return true;
            }

        if (name[end - 1] == '版' && Edition(name, from, end, parts)) return true;
        if (count == 0) return false;

        var numbers = digits;
        while (numbers > from && (name[numbers - 1] is >= '0' and <= '9' || name[numbers - 1] == '.')) numbers--;
        while (name[numbers] == '.') numbers++;
        if (IsVersionNumber(name[numbers..end]))
        {
            foreach (var mark in (ReadOnlySpan<string>)["VERSION", "版本", "VER", "V"])
            {
                var start = numbers - mark.Length;
                if (start < from || !name.Slice(start, mark.Length).SequenceEqual(mark)) continue;
                if (mark[0] == 'V' && start > from && char.IsAsciiLetter(name[start - 1])) continue;
                var dot = name[numbers..end].LastIndexOf('.');
                parts.Add(new Part(Kind.Version, start, end, name[numbers..end].ToString(), dot >= 0 ? numbers + dot + 1 : numbers, end));
                return true;
            }
        }

        // "_8": a small number behind an underscore.
        if (count <= 2 && !media && digits - 1 > from && name[digits - 1] == '_' && !CountsThings(name[from..(digits - 1)]))
        {
            parts.Add(new Part(Kind.Bare, digits - 1, end, name[digits..end].ToString(), digits, end));
            return true;
        }
        // "copy 2"
        if (count <= 3 && digits > from && name[digits - 1] == ' ')
            foreach (var word in CopyWords)
            {
                var start = digits - 1 - word.Length;
                if (start < from || !name.Slice(start, word.Length).SequenceEqual(word) || !SetApart(name, from, start, word)) continue;
                parts.Add(new Part(Kind.CopyNumber, digits, end, name[digits..end].ToString()));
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
    private static bool Edition(ReadOnlySpan<char> name, int from, int end, List<Part> parts)
    {
        var start = end - 1;
        while (start > from && end - start <= 4 && (name[start - 1] is >= '0' and <= '9' || name[start - 1] == '十' || ChineseDigits.Contains(name[start - 1]))) start--;
        if (start == end - 1 || start <= from || name[start - 1] != '第') return false;
        var written = name[start..(end - 1)];
        var chinese = written.IndexOfAnyExceptInRange('0', '9') >= 0;
        var value = 0;
        if (!chinese) value = int.Parse(written);
        else
        {
            if (written.IndexOfAnyInRange('0', '9') >= 0 || written.Count('十') > 1) return false;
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
    private static bool ReadDate(ReadOnlySpan<char> name, int from, int end, List<Part> parts)
    {
        // A time counts only behind a date.
        foreach (var length in (ReadOnlySpan<int>)[6, 4])
        {
            var start = end - length;
            if (start - 1 <= from || name[start - 1] != '_' || !IsTime(name.Slice(start, length))) continue;
            if (FullDate(name, from, start - 1) is not { } date) continue;
            parts.Add(new Part(Kind.Date, date.Start, end, date.Value + "+" + name[start..end].ToString()));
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
            var text = name.Slice(start, length);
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

    // A date of DateText that ends at the given place.
    private static (int Start, string Value)? FullDate(ReadOnlySpan<char> name, int from, int end)
    {
        for (var start = Math.Max(from, end - DateText.Longest); start < end; start++)
        {
            if (start > from && char.IsAsciiDigit(name[start - 1])) continue;
            if (DateText.At(name[..end], start) is var (date, length) && length == end - start)
                return (start, date.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture));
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
                // A dot belongs to the number only with a digit behind it; otherwise it sets the next word apart.
                while (end < stem.Length && (char.IsAsciiDigit(stem[end])
                    || stem[end] == '.' && end > i + 1 && end + 1 < stem.Length && char.IsAsciiDigit(stem[end + 1]))) end++;
                if (end > i + 1 && end < stem.Length && Separators.Contains(stem[end]))
                {
                    i = end;
                    continue;
                }
            }
            kept.Append(stem[i]);
        }
        return kept.Length == stem.Length ? stem : kept.ToString();
    }
}

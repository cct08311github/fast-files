using System.Globalization;
using System.Text;

namespace FastFiles.Core;

public enum RenameCertainty
{
    Certain,

    /// <summary>Not to be renamed unless the user says so for this file.</summary>
    Unsure,

    Unchanged,
}

/// <param name="NewName">Null when the rule gives no name for this file.</param>
/// <param name="Reason">
/// Why the file is unsure, for the user; empty otherwise. It can contain text of the file's name, so whoever shows it
/// uses <see cref="SafeNames.Shown"/>.
/// </param>
public readonly record struct RenameProposal(string Name, string? NewName, RenameCertainty Certainty, string Reason);

/// <summary>One way to read an example: which pieces of a name are kept, rewritten or added.</summary>
public sealed class RenameRule
{
    internal enum Does { Literal, Keep, Date, Pad }

    /// <param name="Piece">The number of a piece of the name; unused for a literal.</param>
    /// <param name="Text">The literal, the form of a date, or the width of a number.</param>
    internal readonly record struct Step(Does Does, int Piece, string Text);

    internal RenameRule(IReadOnlyList<RenameByExample.Piece> example, IReadOnlyList<Step> steps, string ending, bool endingChanged, string description) =>
        (Example, Steps, Ending, EndingChanged, Description) = (example, steps, ending, endingChanged, description);

    internal IReadOnlyList<RenameByExample.Piece> Example { get; }

    internal IReadOnlyList<Step> Steps { get; }

    internal string Ending { get; }

    internal bool EndingChanged { get; }

    /// <summary>There are readings of the example beyond those that are offered.</summary>
    internal bool Cut { get; set; }

    /// <summary>Digits were typed that look like a part of a date but are no writing of it.</summary>
    internal bool DateDoubt { get; init; }

    /// <summary>A number or a part of a date of the example taken as typed: offered for choosing, not held against the likely reading.</summary>
    internal bool AsTyped { get; init; }

    /// <summary>
    /// The rule in words, for choosing between several. It contains text of the names, so whoever shows it uses
    /// <see cref="SafeNames.Shown"/>.
    /// </summary>
    public string Description { get; }
}

/// <summary>
/// Derives a rule from one name and what the user typed instead, and proposes names for other files. It renames
/// nothing. In doubt a file is unsure.
/// </summary>
public static class RenameByExample
{
    private const int MostRules = 8;

    // Of those, at most this many are numbers taken as typed.
    private const int MostTyped = 3;

    internal enum Kind { Text, Number, Date, Separator }

    internal readonly record struct Piece(Kind Kind, string Text, DateOnly Date = default);

    // Year, month, day, and the year of the Republic.
    private static readonly string[] DateForms =
    [
        "{0}{1:00}{2:00}", "{0}-{1:00}-{2:00}", "{0}.{1:00}.{2:00}", "{0}_{1:00}_{2:00}", "{3}{1:00}{2:00}", "{3}.{1:00}.{2:00}",
        "{3}-{1:00}-{2:00}", "{3}_{1:00}_{2:00}", "{0}年{1}月{2}日", "{0}年{1:00}月{2:00}日", "{3}年{1}月{2}日", "{3}年{1:00}月{2:00}日",
        "{1:00}{2:00}", "{1}月{2}日", "{1:00}月{2:00}日",
        // A year, and a year with its month.
        "{0}", "{3}", "{0}{1:00}", "{0}-{1:00}", "{0}.{1:00}", "{0}_{1:00}", "{3}{1:00}", "{3}.{1:00}", "{3}-{1:00}", "{3}_{1:00}",
        "{0}年{1}月", "{0}年{1:00}月", "{3}年{1}月", "{3}年{1:00}月",
    ];

    /// <summary>
    /// The rules that explain the example, the simplest first. Empty when the typed name cannot be used. The others
    /// are for the user to choose from.
    /// </summary>
    public static IReadOnlyList<RenameRule> Rules(string from, string to)
    {
        if (!SafeNames.IsNewName(to)) return [];
        var (fromEnd, toEnd) = (NameParts.EndingStart(from, from.Length), NameParts.EndingStart(to, to.Length));
        var source = Pieces(from[..fromEnd]);
        var (body, ending) = (to[..toEnd], to[toEnd..]);
        var changed = ending != from[fromEnd..];
        var rules = new List<RenameRule>();
        var steps = new List<RenameRule.Step>();
        var used = new int[source.Count];
        var (cut, doubts) = (false, 0);
        Explain(0);
        if (rules.Count > 0)
        {
            var likely = rules[0];
            var typed = Enumerable.Range(0, likely.Steps.Count).Select(i => AsTypedAt(likely, i, body)).OfType<RenameRule>()
                .Take(MostTyped).ToList();
            // They are part of what the user can choose from, so room is made for them.
            if (rules.Count + typed.Count > MostRules)
            {
                rules.RemoveRange(MostRules - typed.Count, rules.Count - (MostRules - typed.Count));
                cut = true;
            }
            rules.AddRange(typed);
        }
        foreach (var rule in rules) rule.Cut = cut;
        return rules;

        // Goes through the typed name and tries what can stand at each place, the likeliest first.
        void Explain(int at)
        {
            // Every way through the typed name ends in a rule, so one more way means one more reading.
            if (rules.Count == MostRules)
            {
                cut = true;
                return;
            }
            if (at == body.Length)
            {
                rules.Add(new RenameRule(source, [.. steps], ending, changed, Describe(source, steps)) { DateDoubt = doubts > 0 });
                return;
            }

            var options = Options(source, used, body, at);
            if (options.Count == 0)
            {
                // Digits and Latin words are added whole, Chinese character by character, so that "新報告" still finds 報告.
                var end = at + 1;
                while (end < body.Length && SameRun(body[at], body[end])) end++;
                var doubt = char.IsAsciiDigit(body[at]) && source.Exists(p => p.Kind == Kind.Date && PartOfDate(p, body[at..end])) ? 1 : 0;
                doubts += doubt;
                Literal(at, end);
                doubts -= doubt;
                return;
            }
            var longest = options.Max(o => o.Length);
            foreach (var (step, length) in options.Where(o => o.Length == longest))
            {
                steps.Add(step);
                used[step.Piece]++;
                Explain(at + length);
                used[step.Piece]--;
                steps.RemoveAt(steps.Count - 1);
            }
            // A number that is typed twice may be meant as it is, in one of the two places.
            if (char.IsAsciiDigit(body[at]) && Occurs(body, body.Substring(at, longest)) > 1) Literal(at, at + longest);
        }

        void Literal(int at, int end)
        {
            var before = steps.Count > 0 && steps[^1].Does == RenameRule.Does.Literal ? steps[^1].Text : null;
            if (before is not null) steps[^1] = steps[^1] with { Text = before + body[at..end] };
            else steps.Add(new RenameRule.Step(RenameRule.Does.Literal, -1, body[at..end]));
            Explain(end);
            if (before is not null) steps[^1] = steps[^1] with { Text = before };
            else steps.RemoveAt(steps.Count - 1);
        }
    }

    // "12月報表" may mean month 12 for every file, though the 12 also stands in the name; "2026預算" the year 2026.
    private static RenameRule? AsTypedAt(RenameRule rule, int at, string body)
    {
        var step = rule.Steps[at];
        if (step.Does == RenameRule.Does.Literal) return null;
        var piece = rule.Example[step.Piece];
        var text = step.Does switch
        {
            RenameRule.Does.Keep when piece.Kind == Kind.Number => piece.Text,
            RenameRule.Does.Pad => piece.Text.TrimStart('0').PadLeft(int.Parse(step.Text, CultureInfo.InvariantCulture), '0'),
            RenameRule.Does.Date when Parts(step.Text) != (true, true, true) => Written(piece.Date, step.Text),
            _ => null,
        };
        if (text is null || Occurs(body, text) > 1) return null;

        var steps = new List<RenameRule.Step>(rule.Steps);
        steps[at] = new RenameRule.Step(RenameRule.Does.Literal, -1, text);
        for (var i = Math.Min(at + 1, steps.Count - 1); i > 0; i--)
            if (steps[i].Does == RenameRule.Does.Literal && steps[i - 1].Does == RenameRule.Does.Literal)
            {
                steps[i - 1] = steps[i - 1] with { Text = steps[i - 1].Text + steps[i].Text };
                steps.RemoveAt(i);
            }
        var source = (List<Piece>)rule.Example;
        return new RenameRule(source, steps, rule.Ending, rule.EndingChanged, Describe(source, steps)) { AsTyped = true, DateDoubt = rule.DateDoubt };
    }

    // Which of year, month and day a form of a date writes.
    private static (bool Year, bool Month, bool Day) Parts(string form) =>
        (form.Contains("{0", StringComparison.Ordinal) || form.Contains("{3", StringComparison.Ordinal),
            form.Contains("{1", StringComparison.Ordinal), form.Contains("{2", StringComparison.Ordinal));

    // A date that is written only in part loses the rest, and that must be what the example lost.
    private static bool LosesPartOfADate(RenameRule rule, List<Piece> pieces)
    {
        for (var i = 0; i < pieces.Count; i++)
        {
            if (pieces[i].Kind != Kind.Date) continue;
            var (year, month, day, used) = (false, false, false, false);
            foreach (var step in rule.Steps)
            {
                if (step.Does == RenameRule.Does.Literal || step.Piece != i) continue;
                var written = step.Does == RenameRule.Does.Date ? Parts(step.Text) : (true, true, true);
                (year, month, day, used) = (year | written.Item1, month | written.Item2, day | written.Item3, true);
            }
            var (date, example) = (pieces[i].Date, rule.Example[i].Date);
            if (used && (!year && date.Year != example.Year || !month && date.Month != example.Month || !day && date.Day != example.Day)) return true;
        }
        return false;
    }

    private static bool PartOfDate(Piece piece, string digits)
    {
        var date = piece.Date;
        foreach (var value in (ReadOnlySpan<int>)[date.Year, date.Year % 100, date.Month, date.Day, date.Year - 1911])
            if (digits == value.ToString(CultureInfo.InvariantCulture) || digits == value.ToString("00", CultureInfo.InvariantCulture)) return true;
        return digits.Length > 1 && string.Concat(piece.Text.Where(char.IsAsciiDigit)).Contains(digits, StringComparison.Ordinal);
    }

    private static List<(RenameRule.Step Step, int Length)> Options(List<Piece> source, int[] used, string body, int at)
    {
        var options = new List<(RenameRule.Step Step, int Length)>();
        var rest = body.AsSpan(at);
        for (var i = 0; i < source.Count; i++)
        {
            var piece = source[i];
            var keep = new RenameRule.Step(RenameRule.Does.Keep, i, "");
            switch (piece.Kind)
            {
                case Kind.Text when rest.StartsWith(piece.Text, StringComparison.Ordinal) && Bounded(body, at, piece.Text.Length):
                    options.Add((keep, piece.Text.Length));
                    break;
                case Kind.Number when at == 0 || !char.IsAsciiDigit(body[at - 1]):
                    var digits = 0;
                    while (digits < rest.Length && char.IsAsciiDigit(rest[digits])) digits++;
                    if (digits == 0 || !rest[..digits].TrimStart('0').SequenceEqual(piece.Text.AsSpan().TrimStart('0'))) break;
                    options.Add((rest[..digits].SequenceEqual(piece.Text) ? keep : new RenameRule.Step(RenameRule.Does.Pad, i, $"{digits}"), digits));
                    break;
                case Kind.Date:
                    if (rest.StartsWith(piece.Text, StringComparison.Ordinal) && Bounded(body, at, piece.Text.Length))
                    {
                        // Written as it was: each file keeps its own writing.
                        options.Add((keep, piece.Text.Length));
                        break;
                    }
                    foreach (var form in DateForms)
                        if (Written(piece.Date, form) is { } date && rest.StartsWith(date, StringComparison.Ordinal) && Bounded(body, at, date.Length)
                            && !options.Exists(o => o.Step.Piece == i && o.Length == date.Length && o.Step.Does == RenameRule.Does.Date
                                && Written(Probe, o.Step.Text) == Written(Probe, form)))
                            options.Add((new RenameRule.Step(RenameRule.Does.Date, i, form), date.Length));
                    break;
            }
        }
        // Unused pieces first, unchanged before rewritten, else in the order of the name.
        return [.. options.OrderBy(o => used[o.Step.Piece]).ThenBy(o => o.Step.Does == RenameRule.Does.Keep ? 0 : 1)];
    }

    // A day on which forms that differ for some dates also differ.
    private static readonly DateOnly Probe = new(2026, 1, 2);

    private static string? Written(DateOnly date, string form) => form.Contains("{3}", StringComparison.Ordinal) && date.Year < 1912 ? null
        : string.Format(CultureInfo.InvariantCulture, form, date.Year, date.Month, date.Day, date.Year - 1911);

    private static int Occurs(string text, string part)
    {
        var count = 0;
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    private static bool IsLatin(char c) => c < '\u2E80' && char.IsLetter(c);

    private static bool SameRun(char a, char b) => char.IsAsciiDigit(a) ? char.IsAsciiDigit(b) : IsLatin(a) && IsLatin(b);

    // A word or a number of the name is not found inside a longer one.
    private static bool Bounded(string text, int at, int length) =>
        (at == 0 || !SameRun(text[at - 1], text[at])) && (at + length == text.Length || !SameRun(text[at + length - 1], text[at + length]));

    private static string Describe(List<Piece> source, List<RenameRule.Step> steps)
    {
        var text = new StringBuilder();
        foreach (var step in steps)
        {
            if (text.Length > 0) text.Append('＋');
            var piece = step.Does == RenameRule.Does.Literal ? default : source[step.Piece];
            text.Append(step.Does switch
            {
                RenameRule.Does.Literal => $"固定文字「{step.Text}」",
                RenameRule.Does.Keep => $"原名的「{piece.Text}」",
                RenameRule.Does.Pad => $"「{piece.Text}」補成 {step.Text} 位",
                _ => $"日期改寫成「{Written(piece.Date, step.Text)}」",
            });
        }
        return text.ToString();
    }

    /// <summary>The pieces of a name without its ending.</summary>
    internal static List<Piece> Pieces(string name)
    {
        var pieces = new List<Piece>();
        for (var at = 0; at < name.Length;)
        {
            if (char.IsAsciiDigit(name[at]) && DateAt(name, at) is var (date, length) && !(at + length < name.Length && IsMark(name[at + length])))
            {
                pieces.Add(new Piece(Kind.Date, name.Substring(at, length), date));
                at += length;
                continue;
            }
            var kind = KindOf(name[at]);
            var end = at + 1;
            while (end < name.Length && (IsMark(name[end])
                || KindOf(name[end]) == kind && (kind != Kind.Text || IsLatin(name[at]) == IsLatin(name[end])))) end++;
            pieces.Add(new Piece(kind, name[at..end]));
            at = end;
        }
        return pieces;
    }

    // Halves of a character pair are mostly Chinese characters. A combining mark stays with what it stands behind.
    private static Kind KindOf(char c) => char.IsAsciiDigit(c) ? Kind.Number
        : char.IsLetter(c) || char.IsSurrogate(c) || IsMark(c) ? Kind.Text
        : Kind.Separator;

    private static bool IsMark(char c) => char.GetUnicodeCategory(c)
        is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    private static (DateOnly, int)? DateAt(string name, int at)
    {
        Span<int> runs = stackalloc int[3];
        var first = Run(name, at);
        if (first is 7 or 8)
            return Day(Number(name, at, first - 4), Number(name, at + first - 4, 2), Number(name, at + first - 2, 2), first == 7) is { } whole
                ? (whole, first) : null;
        if (first is not (3 or 4) || at + first >= name.Length) return null;
        var gap = name[at + first];
        if (gap is not ('-' or '.' or '_' or '年')) return null;
        var next = at + first + 1;
        var month = Run(name, next);
        if (month is < 1 or > 2 || next + month >= name.Length || name[next + month] != (gap == '年' ? '月' : gap)) return null;
        var third = next + month + 1;
        var day = Run(name, third);
        if (day is < 1 or > 2 || gap != '年' && (month != 2 || day != 2)) return null;
        var end = third + day;
        if (gap == '年')
        {
            if (end >= name.Length || name[end] != '日') return null;
            end++;
        }
        return Day(Number(name, at, first), Number(name, next, month), Number(name, third, day), first == 3) is { } date ? (date, end - at) : null;
    }

    private static int Run(string name, int at)
    {
        var end = at;
        while (end < name.Length && char.IsAsciiDigit(name[end])) end++;
        return end - at;
    }

    private static int Number(string name, int at, int length) => int.Parse(name.AsSpan(at, length), CultureInfo.InvariantCulture);

    private static DateOnly? Day(int year, int month, int day, bool republic)
    {
        if (republic) year = year is >= 100 and <= 199 ? year + 1911 : 0;
        return year is >= 1990 and <= 2099 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month)
            ? new DateOnly(year, month, day) : null;
    }

    /// <summary>
    /// Proposes a name for each file by one rule. A file for which one of the other rules would give another name is
    /// unsure; pass none when the user has chosen the rule.
    /// </summary>
    /// <param name="existing">All names of the folder, so that no proposal takes one of them.</param>
    public static IReadOnlyList<RenameProposal> Propose(RenameRule rule, IReadOnlyList<RenameRule> others, IReadOnlyList<string> files,
        IEnumerable<string> existing, CancellationToken stop = default)
    {
        var proposals = new RenameProposal[files.Count];
        for (var i = 0; i < files.Count; i++)
        {
            stop.ThrowIfCancellationRequested();
            var name = files[i];
            var (newName, reason) = Apply(rule, name);
            if (newName is not null && reason.Length == 0 && others.Any(o => !o.AsTyped && Apply(o, name).Name != newName)) reason = "範例有不只一種解讀";
            var certainty = reason.Length > 0 ? RenameCertainty.Unsure : newName == name ? RenameCertainty.Unchanged : RenameCertainty.Certain;
            proposals[i] = new RenameProposal(name, newName, certainty, reason);
        }

        // Upper and lower case only, as Windows does: folding must never decide whether two names are one.
        var wanted = proposals.Where(p => p.NewName is not null).GroupBy(p => p.NewName!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        // A folder can hold names that differ only in case, so only the file's own name, as it is, does not count.
        var taken = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in existing)
            if (present.Add(name)) taken[name] = taken.GetValueOrDefault(name) + 1;
        for (var i = 0; i < proposals.Length; i++)
        {
            var p = proposals[i];
            if (p.NewName is null || p.NewName == p.Name) continue;
            var clash = wanted[p.NewName] > 1 ? "和另一個檔案的新名稱相同"
                : taken.GetValueOrDefault(p.NewName) > (p.NewName.Equals(p.Name, StringComparison.OrdinalIgnoreCase) && present.Contains(p.Name) ? 1 : 0)
                    ? "資料夾裡已經有這個名稱"
                : null;
            if (clash is not null) proposals[i] = p with { Certainty = RenameCertainty.Unsure, Reason = clash };
        }
        return proposals;
    }

    private static (string? Name, string Reason) Apply(RenameRule rule, string name)
    {
        var end = NameParts.EndingStart(name, name.Length);
        var pieces = Pieces(name[..end]);
        if (pieces.Count != rule.Example.Count) return (null, "名稱的結構和範例不同");
        for (var i = 0; i < pieces.Count; i++)
            if (pieces[i].Kind != rule.Example[i].Kind || pieces[i].Kind == Kind.Separator && pieces[i].Text != rule.Example[i].Text)
                return (null, "名稱的結構和範例不同");

        var result = new StringBuilder();
        var kept = new bool[pieces.Count];
        foreach (var step in rule.Steps)
        {
            if (step.Does == RenameRule.Does.Literal)
            {
                result.Append(step.Text);
                continue;
            }
            var piece = pieces[step.Piece];
            kept[step.Piece] = true;
            if (step.Does == RenameRule.Does.Keep) result.Append(piece.Text);
            else if (step.Does == RenameRule.Does.Pad)
                result.Append(piece.Text.TrimStart('0').PadLeft(int.Parse(step.Text, CultureInfo.InvariantCulture), '0'));
            else if (Written(piece.Date, step.Text) is { } date) result.Append(date);
            else return (null, "日期早於民國元年");
        }
        result.Append(rule.EndingChanged ? rule.Ending : name[end..]);

        var newName = result.ToString();
        if (!SafeNames.IsNewName(newName)) return (null, "新名稱無法使用");
        if (SafeNames.IsProgram(newName) && !SafeNames.IsProgram(name)) return (null, "新名稱會變成可以執行的檔案");

        var reasons = new List<string>();
        // By what Windows takes as the ending, whatever this class takes as one.
        if (rule.EndingChanged || !string.Equals(Path.GetExtension(name), Path.GetExtension(newName), StringComparison.Ordinal))
            reasons.Add("副檔名會改變");
        // What was not listed may write the same typed text from other pieces, so no file is sure.
        if (rule.Cut) reasons.Add("範例還有更多解讀，沒有全部列出");
        if (rule.DateDoubt) reasons.Add("輸入的數字像是日期的一部分，但看不出寫法");
        // What the example dropped was one thing; a file that has another there would lose something else.
        for (var i = 0; i < pieces.Count; i++)
            if (!kept[i] && pieces[i].Kind != Kind.Separator && pieces[i].Text != rule.Example[i].Text)
            {
                reasons.Add($"會去掉和範例不同的內容「{pieces[i].Text}」");
                break;
            }
        if (LosesPartOfADate(rule, pieces)) reasons.Add("會去掉日期裡和範例不同的年、月或日");
        // Zeros in front may belong to a number, so they are dropped only where the example dropped them.
        for (var i = 0; i < rule.Steps.Count; i++)
        {
            var step = rule.Steps[i];
            if (step.Does != RenameRule.Does.Pad) continue;
            var width = int.Parse(step.Text, CultureInfo.InvariantCulture);
            if (Shortens(pieces[step.Piece].Text, width) && !Shortens(rule.Example[step.Piece].Text, width))
            {
                reasons.Add("會去掉數字前面的 0");
                break;
            }
        }
        return (newName, string.Join('；', reasons));
    }

    private static bool Shortens(string number, int width) => Math.Max(number.TrimStart('0').Length, width) < number.Length;
}

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>
/// What a folder comparison found, in the order and words shown, and which rows are checked. For display and choice
/// only: a copy is planned again from the original row numbers.
/// </summary>
internal sealed class FolderDifferences
{
    private readonly Listing _left, _right;
    private readonly ImmutableArray<FolderComparison.Row> _rows;
    private readonly bool _stacked;
    private readonly int[] _all, _notSame;
    private readonly HashSet<int> _checked = [];

    internal FolderDifferences(Listing left, Listing right, FolderComparison.Result result, bool stacked)
    {
        if (result.Status != FolderComparison.State.Complete) throw new ArgumentException(null, nameof(result));
        (_left, _right, _rows, _stacked) = (left, right, result.Rows, stacked);
        var names = new string[_rows.Length];
        var keys = new byte[_rows.Length][];
        _all = new int[_rows.Length];
        for (var i = 0; i < _all.Length; i++)
        {
            _all[i] = i;
            names[i] = _rows[i].Left is { } at ? left[at].Name : right[_rows[i].Right!.Value].Name;
            keys[i] = NameOrder.KeyOf(names[i]);
        }
        Array.Sort(_all, (a, b) =>
        {
            var order = Group(_rows[a].Difference).CompareTo(Group(_rows[b].Difference));
            if (order == 0) order = NameOrder.Compare(keys[a], keys[b]);
            if (order == 0) order = string.CompareOrdinal(names[a], names[b]);
            return order != 0 ? order : a.CompareTo(b);
        });
        _notSame = [.. _all.Where(row => !Same(row))];
        Summary = Summarize();
    }

    internal string Summary { get; }
    internal int Selected => _checked.Count;

    /// <summary>Original row numbers in the order shown.</summary>
    internal int[] Visible(bool showSame) => showSame ? _all : _notSame;

    internal bool IsSelected(int row) => _checked.Contains(row);

    internal bool CanCopy(int row, FolderComparison.Direction direction) => (_rows[row].Difference, direction) is
        (FolderComparison.Kind.LeftOnly, FolderComparison.Direction.LeftToRight)
        or (FolderComparison.Kind.RightOnly, FolderComparison.Direction.RightToLeft)
        or (FolderComparison.Kind.DifferentMainStream,
            FolderComparison.Direction.LeftToRight or FolderComparison.Direction.RightToLeft);

    internal bool CanSelect(int row) => CanCopy(row, FolderComparison.Direction.LeftToRight)
        || CanCopy(row, FolderComparison.Direction.RightToLeft);

    internal bool Toggle(int row)
    {
        if (!CanSelect(row)) return false;
        if (!_checked.Remove(row)) _checked.Add(row);
        return true;
    }

    internal bool Has(FolderComparison.Kind kind) => _rows.Any(row => row.Difference == kind);

    /// <summary>Only for files missing on one side. A different file replaces one by name, so each needs its own choice.</summary>
    internal void Check(FolderComparison.Kind kind)
    {
        if (kind is not (FolderComparison.Kind.LeftOnly or FolderComparison.Kind.RightOnly))
            throw new ArgumentOutOfRangeException(nameof(kind));
        for (var i = 0; i < _rows.Length; i++)
            if (_rows[i].Difference == kind) _checked.Add(i);
    }

    internal void Clear() => _checked.Clear();

    internal int SelectedFor(FolderComparison.Direction direction) => _checked.Count(row => CanCopy(row, direction));

    /// <summary>Whether <see cref="Freeze"/> would give rows, told from the checked ones alone.</summary>
    internal bool CanCopyAll(FolderComparison.Direction direction) => Selected > 0 && SelectedFor(direction) == Selected;

    /// <summary>The checked rows in the order shown, so that the confirmation lists them as they were seen. Null
    /// rather than leaving out a checked row which cannot go this way.</summary>
    internal int[]? Freeze(FolderComparison.Direction direction) =>
        SelectedFor(direction) == _checked.Count ? [.. _all.Where(_checked.Contains)] : null;

    internal string Line(int row)
    {
        var (a, b) = Entries(row);
        var line = new StringBuilder(IsSelected(row) ? "已勾選　" : "").Append(Label(_rows[row].Difference));
        if (OneSide(row) is { } side) line.Append('（').Append(side).Append('）');
        line.Append('　');
        if (_rows[row].Difference == FolderComparison.Kind.CaseConflict)
            line.Append(Name(a!.Value)).Append('／').Append(Name(b!.Value));
        else line.Append(Name((a ?? b)!.Value));
        return line.ToString();
    }

    internal string Detail(int row)
    {
        var item = _rows[row];
        var (a, b) = Entries(row);
        var text = new StringBuilder(Label(item.Difference));
        void Add(string line) => text.Append('\n').Append(line);
        if (OneSide(row) is { } side) Add(side);
        if (item.Difference == FolderComparison.Kind.CaseConflict)
        {
            Add($"{Side(true)}　{Name(a!.Value)}");
            Add($"{Side(false)}　{Name(b!.Value)}");
        }
        else Add($"名稱　{Name((a ?? b)!.Value)}");
        if (item.Difference is FolderComparison.Kind.LeftOnly or FolderComparison.Kind.RightOnly
            or FolderComparison.Kind.DifferentMainStream)
        {
            if (a is { } first) Add($"{Side(true)}　{Facts(first)}");
            if (b is { } second) Add($"{Side(false)}　{Facts(second)}");
        }
        if (item.FirstDifference is { } at) Add($"第一處差異在第 {at + 1:N0} 個位元組");
        var why = item.Difference switch
        {
            FolderComparison.Kind.Directory => "只比對這一層，未比對資料夾內容",
            FolderComparison.Kind.SameFile => "兩側是同一個檔案。",
            FolderComparison.Kind.EqualMainStream => "主要內容相同，不含附加資料。",
            FolderComparison.Kind.Unverified => "無法核對內容，可能正在使用、已變更或沒有權限。",
            FolderComparison.Kind.CaseConflict => "兩側名稱只有大小寫不同，不會複製。",
            FolderComparison.Kind.TypeConflict => "一側是檔案，另一側是資料夾。",
            FolderComparison.Kind.Ambiguous => $"位於{Side(item.Left is not null)}。有只差大小寫或重複的名稱，無法判斷對應項目。",
            FolderComparison.Kind.Unsupported => "連結、離線檔案或無法可靠指定的項目，不比對。",
            _ => null,
        };
        if (why is not null) Add(why);
        if (a is { } x && Shown(x.Name) != x.Name || b is { } y && Shown(y.Name) != y.Name)
            Add("部分字元已替換顯示，請核對原始名稱。");
        return text.ToString();
    }

    private (FileEntry? Left, FileEntry? Right) Entries(int row) => (
        _rows[row].Left is { } a ? _left[a] : null,
        _rows[row].Right is { } b ? _right[b] : null);

    // An ambiguous row stands for one side even when the other side has that name too.
    private string? OneSide(int row) => _rows[row] is var item
        && item.Difference is FolderComparison.Kind.Directory or FolderComparison.Kind.Unsupported
        && (item.Left is null || item.Right is null) ? "只在" + Side(item.Left is not null) : null;

    private string Side(bool left) => ComparisonText.Side(left, _stacked);

    private string Label(FolderComparison.Kind kind) => kind switch
    {
        FolderComparison.Kind.LeftOnly => "只在" + Side(true),
        FolderComparison.Kind.RightOnly => "只在" + Side(false),
        FolderComparison.Kind.DifferentMainStream => "內容不同",
        FolderComparison.Kind.SameFile => "同一個檔案",
        FolderComparison.Kind.EqualMainStream => "內容相同",
        FolderComparison.Kind.Directory => "資料夾",
        FolderComparison.Kind.CaseConflict => "大小寫不同",
        FolderComparison.Kind.TypeConflict => "類型不同",
        FolderComparison.Kind.Ambiguous => "名稱重複",
        FolderComparison.Kind.Unsupported => "不支援",
        _ => "無法核對",
    };

    private static int Group(FolderComparison.Kind kind) => kind switch
    {
        FolderComparison.Kind.LeftOnly or FolderComparison.Kind.RightOnly or FolderComparison.Kind.DifferentMainStream => 0,
        FolderComparison.Kind.Directory => 2,
        FolderComparison.Kind.SameFile or FolderComparison.Kind.EqualMainStream => 3,
        _ => 1,
    };

    private bool Same(int row) => Group(_rows[row].Difference) == 3;

    /// <summary>A name or a text from a file as it may be drawn and read aloud.</summary>
    internal static string Shown(string name)
    {
        var shown = SafeNames.Shown(name);
        return SafeNames.IsWellFormedUtf16(shown) ? shown : Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(shown));
    }

    private static string Name(FileEntry entry) =>
        Shown(entry.Name) + (!entry.IsFolder && SafeNames.IsDisguised(entry.Name) ? SafeNames.DisguisedNote : "");

    private static string Facts(FileEntry entry) => $"{entry.Size:N0} 位元組，修改於 {Time(entry.Modified)}";

    internal static string Time(long ticks) => ticks <= 0 ? "不明"
        : new DateTime(ticks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture);

    private string Summarize()
    {
        var counts = new List<string>();
        var differs = false;
        void Count(string what, Func<FolderComparison.Row, bool> match, bool difference = true)
        {
            var count = _rows.Count(match);
            if (count == 0) return;
            counts.Add($"{what} {count:N0}");
            differs |= difference;
        }
        void Kind(FolderComparison.Kind kind) => Count(Label(kind), row => row.Difference == kind);
        Kind(FolderComparison.Kind.LeftOnly);
        Kind(FolderComparison.Kind.RightOnly);
        Kind(FolderComparison.Kind.DifferentMainStream);
        Kind(FolderComparison.Kind.Unverified);
        Kind(FolderComparison.Kind.CaseConflict);
        Kind(FolderComparison.Kind.TypeConflict);
        Kind(FolderComparison.Kind.Ambiguous);
        Kind(FolderComparison.Kind.Unsupported);
        static bool Folder(FolderComparison.Row row) => row.Difference == FolderComparison.Kind.Directory;
        Count($"只在{Side(true)}的資料夾", row => Folder(row) && row.Right is null);
        Count($"只在{Side(false)}的資料夾", row => Folder(row) && row.Left is null);
        Count("兩側都有的資料夾", row => Folder(row) && row.Left is not null && row.Right is not null, difference: false);
        Count("相同", row => Group(row.Difference) == 3, difference: false);
        if (counts.Count == 0) return "沒有項目";
        var line = string.Join("，", counts);
        if (differs) return line;
        // Folders alone say nothing about files.
        return line + (_rows.Any(row => Group(row.Difference) == 3)
            ? "\n這一層的檔案主要內容都相同。\n不含附加資料與子資料夾內容。"
            : "\n這一層沒有可比對的檔案。\n不含子資料夾內容。");
    }
}

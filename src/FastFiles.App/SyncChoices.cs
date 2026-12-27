using System.Text;
using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

internal enum SyncFilter { Runnable, Add, Replace, OnlyInTarget, Blocked, All }

/// <summary>What is checked. The bytes are those written to each side.</summary>
internal readonly record struct SyncCounts(int Folders, int Adds, int Replaces, int Newer, long ToLeft, long ToRight)
{
    internal int Total => Folders + Adds + Replaces;
}

/// <summary>
/// The rows of one scan as the preview shows them, and which are checked. A checked row always has the rows that make
/// its folders checked too. For display and choice only: the engine checks every file again.
/// </summary>
internal sealed class SyncChoices
{
    private readonly SyncScan _scan;
    private readonly SyncDirection _direction;
    private readonly bool _stacked, _sameDisk;
    private readonly long? _leftFree, _rightFree;
    private readonly bool[] _checked;
    // The rows that wait for the row that makes their folder.
    private readonly Dictionary<int, List<int>> _below = [];
    private int _folders, _adds, _replaces, _newer;
    private Int128 _toLeft, _toRight;

    internal SyncChoices(SyncScan scan, SyncDirection direction, bool stacked, long? leftFree, long? rightFree, bool sameDisk)
    {
        (_scan, _direction, _stacked, _leftFree, _rightFree, _sameDisk) = (scan, direction, stacked, leftFree, rightFree, sameDisk);
        _checked = new bool[scan.Rows.Length];
        int folders = 0, adds = 0, replaces = 0, only = 0, others = 0;
        for (var i = 0; i < scan.Rows.Length; i++)
        {
            var row = scan.Rows[i];
            switch (row.Kind)
            {
                case SyncKind.CreateFolder: folders++; break;
                case SyncKind.Add: adds++; break;
                case SyncKind.Replace: replaces++; break;
                case SyncKind.OnlyInTarget: only++; break;
                default: others++; break;
            }
            if (!row.CanRun) continue;
            if (scan.FolderRowOf(i) is not { } above) continue;
            if (!_below.TryGetValue(above, out var list)) _below.Add(above, list = []);
            list.Add(i);
        }
        for (var i = 0; i < scan.Rows.Length; i++)
            if (scan.Rows[i].Kind is SyncKind.CreateFolder or SyncKind.Add) Check(i);
        HasAdd = folders + adds > 0;
        HasReplace = scan.Rows.Any(row => row.Kind == SyncKind.Replace && !row.TargetNewer);
        DefaultFilter = folders + adds + replaces > 0 ? SyncFilter.Runnable : SyncFilter.All;
        var summary = new StringBuilder($"建立 {folders:N0} 個資料夾、新增 {adds:N0} 個檔案、可覆寫 {replaces:N0} 個、"
            + $"只在目的地 {only:N0} 個、其他不能處理 {others:N0} 個\n").Append(SyncText.Same(scan));
        if (scan.NotListed > 0) summary.Append($"\n還有 {scan.NotListed:N0} 個不能處理的項目沒有列出。");
        if (scan.State == SyncState.Limited) summary.Append('\n').Append(SyncText.Incomplete);
        Summary = summary.ToString();
    }

    internal string Summary { get; }
    internal SyncFilter DefaultFilter { get; }
    /// <summary>Whether <see cref="CheckAll"/> has anything to check.</summary>
    internal bool HasAdd { get; }
    internal bool HasReplace { get; }

    internal SyncCounts Counts => new(_folders, _adds, _replaces, _newer, Clamp(_toLeft), Clamp(_toRight));

    private static long Clamp(Int128 value) => value > long.MaxValue ? long.MaxValue : (long)value;

    internal bool IsChecked(int row) => _checked[row];
    internal bool CanCheck(int row) => _scan.Rows[row].CanRun;

    private void Mark(int number, bool on)
    {
        if (_checked[number] == on) return;
        _checked[number] = on;
        var row = _scan.Rows[number];
        var step = on ? 1 : -1;
        if (row.Kind == SyncKind.CreateFolder) { _folders += step; return; }
        if (row.Kind == SyncKind.Add) _adds += step;
        else
        {
            _replaces += step;
            if (row.TargetNewer) _newer += step;
        }
        var bytes = (Int128)Math.Max(0, row.Size) * step;
        if (row.ToRight) _toRight += bytes;
        else _toLeft += bytes;
    }

    // A checked row has its folders checked already, so the walk up ends at the first one.
    private void Check(int row)
    {
        for (int? at = row; at is { } number && !_checked[number]; at = _scan.FolderRowOf(number)) Mark(number, true);
    }

    private void Uncheck(int row)
    {
        var waiting = new Stack<int>();
        waiting.Push(row);
        while (waiting.TryPop(out var number))
        {
            if (!_checked[number]) continue;
            Mark(number, false);
            if (_below.TryGetValue(number, out var list))
                foreach (var below in list) waiting.Push(below);
        }
    }

    internal bool Toggle(int row)
    {
        if (!CanCheck(row)) return false;
        if (_checked[row]) Uncheck(row);
        else Check(row);
        return true;
    }

    /// <summary>Add stands for new files and folders. Replace leaves out what is newer in the target.</summary>
    internal void CheckAll(SyncKind kind)
    {
        if (kind is not (SyncKind.Add or SyncKind.Replace)) throw new ArgumentOutOfRangeException(nameof(kind));
        for (var i = 0; i < _checked.Length; i++)
        {
            var row = _scan.Rows[i];
            if (kind == SyncKind.Add ? row.Kind is SyncKind.Add or SyncKind.CreateFolder
                : row is { Kind: SyncKind.Replace, TargetNewer: false }) Check(i);
        }
    }

    internal void Clear()
    {
        for (var i = 0; i < _checked.Length; i++) Mark(i, false);
    }

    /// <summary>The checked rows in the order of the scan, or null when there are none.</summary>
    internal int[]? Freeze()
    {
        var total = Counts.Total;
        if (total == 0) return null;
        var rows = new int[total];
        for (int i = 0, at = 0; i < _checked.Length; i++)
            if (_checked[i]) rows[at++] = i;
        return rows;
    }

    internal int[] Visible(SyncFilter filter)
    {
        bool Shown(SyncRow row) => filter switch
        {
            SyncFilter.Runnable => row.CanRun,
            SyncFilter.Add => row.Kind is SyncKind.Add or SyncKind.CreateFolder,
            SyncFilter.Replace => row.Kind == SyncKind.Replace,
            SyncFilter.OnlyInTarget => row.Kind == SyncKind.OnlyInTarget,
            SyncFilter.Blocked => !row.CanRun && row.Kind != SyncKind.OnlyInTarget,
            SyncFilter.All => true,
            _ => throw new ArgumentOutOfRangeException(nameof(filter)),
        };
        var shown = new List<int>();
        for (var i = 0; i < _checked.Length; i++)
            if (Shown(_scan.Rows[i])) shown.Add(i);
        return [.. shown];
    }

    internal static string FilterName(SyncFilter filter) => filter switch
    {
        SyncFilter.Runnable => "可以處理",
        SyncFilter.Add => "新增",
        SyncFilter.Replace => "覆寫",
        SyncFilter.OnlyInTarget => "只在目的地",
        SyncFilter.Blocked => "無法處理",
        SyncFilter.All => "全部",
        _ => throw new ArgumentOutOfRangeException(nameof(filter)),
    };

    /// <summary>What the run button says it will do.</summary>
    internal string Action
    {
        get
        {
            var parts = new List<string>();
            if (_folders > 0) parts.Add($"建立 {_folders:N0} 個資料夾");
            if (_adds > 0) parts.Add($"新增 {_adds:N0} 個");
            if (_replaces > 0) parts.Add($"覆寫 {_replaces:N0} 個");
            return parts.Count > 0 ? string.Join("、", parts) : "沒有勾選項目";
        }
    }

    internal string CountText
    {
        get
        {
            var counts = Counts;
            if (counts.Total == 0) return "沒有勾選任何項目";
            var text = new StringBuilder("已勾選：").Append(Action);
            if (counts.Newer > 0) text.Append($"（其中 {counts.Newer:N0} 個目的地較新）");
            if (counts.ToRight > 0) text.Append($"　寫到{Side(false)} {counts.ToRight:N0} 位元組");
            if (counts.ToLeft > 0) text.Append($"　寫到{Side(true)} {counts.ToLeft:N0} 位元組");
            return text.ToString();
        }
    }

    /// <summary>A line for each disk that may not take what is checked, or nothing. An unknown space says nothing.</summary>
    internal string SpaceWarning
    {
        get
        {
            var counts = Counts;
            var lines = new List<string>();
            void Warn(string where, long? free, Int128 needed)
            {
                if (free is { } space && needed > space)
                    lines.Add($"{where}所在磁碟的可用空間 {space:N0} 位元組，勾選的項目需要 {Clamp(needed):N0} 位元組，可能寫不完。");
            }
            if (_sameDisk)
                Warn("兩側", _leftFree is { } a && _rightFree is { } b ? Math.Min(a, b) : _leftFree ?? _rightFree,
                    (Int128)counts.ToLeft + counts.ToRight);
            else
            {
                Warn(Side(true), _leftFree, counts.ToLeft);
                Warn(Side(false), _rightFree, counts.ToRight);
            }
            return string.Join('\n', lines);
        }
    }

    private string Side(bool left) => ComparisonText.Side(left, _stacked);

    private string Label(SyncRow row) => row.Kind == SyncKind.Replace && row.TargetNewer
        ? SyncText.Kind(row.Kind) + "（目的地較新）" : SyncText.Kind(row.Kind);

    private static string Facts(long size, long modified) => $"{size:N0} 位元組 {FolderDifferences.Time(modified)}";

    // Which side of two that differ is newer, where neither is the target.
    private string? Newer(SyncRow row) => row.Kind != SyncKind.Different || row.Source is not { } a || row.Target is not { } b
        || a.Modified == b.Modified ? null : Side(a.Modified > b.Modified ? row.ToRight : !row.ToRight) + "較新";

    private static bool Disguised(SyncRow row) => row.Kind != SyncKind.CreateFolder && SafeNames.IsDisguised(row.Name);

    /// <summary>The whole row as it is read out.</summary>
    internal string Line(int number) => (_checked[number] ? Mark(number) + "　" : "") + Words(number);

    /// <summary>What the first column of a row shows.</summary>
    internal string Mark(int number) => _checked[number] ? "已勾選" : "";

    /// <summary>What the rest of a row shows.</summary>
    internal string Words(int number)
    {
        var row = _scan.Rows[number];
        var line = new StringBuilder(Label(row)).Append('　')
            .Append(FolderDifferences.Shown(_scan.PathOf(number)));
        if (Disguised(row)) line.Append(SafeNames.DisguisedNote);
        if (_direction == SyncDirection.Both && row.CanRun) line.Append("　→ ").Append(Side(!row.ToRight));
        if (row.Source is { } source && row.Target is { } target)
        {
            line.Append('　').Append(Side(row.ToRight)).Append(' ').Append(Facts(source.Size, source.Modified))
                .Append('／').Append(Side(!row.ToRight)).Append(' ').Append(Facts(target.Size, target.Modified));
            if (Newer(row) is { } newer) line.Append('　').Append(newer);
        }
        else if (row.Kind == SyncKind.Add) line.Append('　').Append(Facts(row.Size, row.Modified));
        return line.ToString();
    }

    internal string Detail(int number)
    {
        var row = _scan.Rows[number];
        var path = _scan.PathOf(number);
        // The kind and the path first, in one line: they are what has to be seen.
        var text = new StringBuilder(Label(row)).Append('　').Append(FolderDifferences.Shown(path));
        if (Disguised(row)) text.Append(SafeNames.DisguisedNote);
        void Add(string line) => text.Append('\n').Append(line);
        if (row.CanRun && _direction == SyncDirection.Both) Add($"方向　{Side(row.ToRight)} → {Side(!row.ToRight)}");
        if (row.Kind == SyncKind.OnlyInTarget) Add("位於" + Side(!row.ToRight));
        if (row.Source is { } source && row.Target is { } target)
        {
            Add($"{Side(row.ToRight)}　{Facts(source.Size, source.Modified)}");
            Add($"{Side(!row.ToRight)}　{Facts(target.Size, target.Modified)}");
            if (Newer(row) is { } newer) Add(newer);
            else if (row.Kind != SyncKind.Different && row.TargetNewer) Add("目的地較新");
        }
        else if (row.Kind == SyncKind.Add) Add(Facts(row.Size, row.Modified));
        Add(SyncText.Why(row.Kind, row.WhyNot));
        if (FolderDifferences.Shown(path) != path) Add("部分字元已替換顯示，請核對原始名稱。");
        return text.ToString();
    }
}

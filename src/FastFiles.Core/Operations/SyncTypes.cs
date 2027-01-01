using System.Collections.Immutable;

namespace FastFiles.Core.Operations;

public enum SyncDirection { Unspecified, LeftToRight, RightToLeft, Both }

public sealed record SyncOptions(SyncDirection Direction, bool ReadAll);

public enum SyncState { Unavailable, Cancelled, Limited, Complete }

public enum SyncRefusal { None, Unreadable, NotLocalNtfs, SameFolder, Nested, ClonedVolumes, RestoreFailed }

public enum SyncKind
{
    Unverified,
    /// <summary>With <see cref="Add"/> and <see cref="Replace"/> the only kinds that can be run.</summary>
    CreateFolder,
    Add, Replace,
    OnlyInTarget, Different, NotReplaceable, SameFile, CaseConflict, TypeConflict, Ambiguous, Unsupported,
    NameNotCreatable, Unreadable, ChangedWhileReading, TooDeep, Temporary, SystemFolder,
}

/// <summary>One name that is not the same on both sides.</summary>
/// <param name="Folder">The number of the folder that has the name. A folder's number is larger than its parent's.</param>
/// <param name="ToRight">The source is the left side. It says nothing for a name that both sides have and none gives.</param>
public sealed record SyncRow(int Folder, string Name, SyncKind Kind, bool ToRight)
{
    /// <summary>Of the source; 0 when there is none.</summary>
    public long Size { get; init; }
    public long Modified { get; init; }
    /// <summary>Both are there only for files whose contents were found to differ.</summary>
    public ItemStamp? Source { get; init; }
    public ItemStamp? Target { get; init; }
    /// <summary>Only a one-way replacement needs to bind the old contents to the scanned row.</summary>
    internal ImmutableArray<byte> TargetDigest { get; init; }
    public Reason WhyNot { get; init; }
    public bool TargetNewer { get; init; }
    /// <summary>The place in the listing of the source side, for <see cref="SyncKind.Add"/> and <see cref="SyncKind.Replace"/>.</summary>
    internal int SourceIndex { get; init; }

    public bool CanRun => Kind is SyncKind.CreateFolder or SyncKind.Add or SyncKind.Replace;
}

public readonly record struct SyncProgress(int Folders, int Visited);

internal sealed record SyncLimits(int Runnable = 100_000, int Others = 100_000, int Visited = 1_000_000,
    int Folders = 200_000, int Depth = 128);

/// <summary>One pair of folders. A side that does not have it has no ref.</summary>
internal sealed class SyncFolder(int parent, string name, int depth)
{
    public int Parent { get; } = parent;
    public string Name { get; } = name;
    public int Depth { get; } = depth;
    public FolderRef? Left, Right;
    /// <summary>Kept only for a side that is the source of a file that can be run.</summary>
    public Listing? LeftList, RightList;
    /// <summary>The row that makes this folder where it is missing.</summary>
    public int? CreateRow;
    public bool LeftMissing, RightMissing;
}

/// <summary>What one scan saw. It holds no handle, and can be run once.</summary>
public sealed class SyncScan
{
    private readonly IReadOnlyList<SyncFolder> _folders;
    private int _run;

    internal SyncScan(SyncState state, SyncRefusal refusal, string leftRoot, string rightRoot,
        ImmutableArray<SyncRow> rows, IReadOnlyList<SyncFolder> folders, SyncDirection direction)
    {
        (State, Refusal, LeftRoot, RightRoot) = (state, refusal, leftRoot, rightRoot);
        (Rows, _folders, Direction) = (rows, folders, direction);
    }

    public SyncState State { get; }
    public SyncRefusal Refusal { get; }
    public ImmutableArray<SyncRow> Rows { get; }
    /// <summary>For display, and the paths that a run starts from.</summary>
    public string LeftRoot { get; }
    public string RightRoot { get; }
    internal SyncDirection Direction { get; }
    internal IReadOnlyList<SyncFolder> Folders => _folders;

    /// <summary>Files with the same contents, byte by byte.</summary>
    public int Same { get; internal init; }
    /// <summary>Files of the same size and time, which were not read.</summary>
    public int SameTime { get; internal init; }
    public int Visited { get; internal init; }
    /// <summary>Names that cannot be run and are too many to be listed.</summary>
    public int NotListed { get; internal init; }

    /// <summary>The path below the two roots.</summary>
    public string PathOf(int row)
    {
        var folder = Rows[row].Folder;
        return folder == 0 ? Rows[row].Name : FolderPath(folder) + '\\' + Rows[row].Name;
    }

    /// <summary>The row that has to make the folder of this row first, or null when it is there.</summary>
    public int? FolderRowOf(int row) => _folders[Rows[row].Folder].CreateRow;

    /// <summary>The sizes of the sources together, at most <see cref="long.MaxValue"/>.</summary>
    public long BytesOf(IEnumerable<int> rows)
    {
        long total = 0;
        foreach (var row in rows)
        {
            var size = Math.Max(0, Rows[row].Size);
            total = size > long.MaxValue - total ? long.MaxValue : total + size;
        }
        return total;
    }

    /// <summary>What a run reports: a file that replaces one is read once more, to compare it before it does.</summary>
    public long ProgressBytesOf(IReadOnlyList<int> rows)
    {
        var all = BytesOf(rows);
        var again = BytesOf(rows.Where(row => Rows[row].Kind == SyncKind.Replace));
        return again > long.MaxValue - all ? long.MaxValue : all + again;
    }

    internal string FolderPath(int folder)
    {
        var parts = new Stack<string>();
        for (var at = folder; at > 0; at = _folders[at].Parent) parts.Push(_folders[at].Name);
        return string.Join('\\', parts);
    }

    internal bool Claim() => Interlocked.Exchange(ref _run, 1) == 0;
}

public enum SyncOutcome { Unknown, NotStarted, NotDone, Done, DoneWhileOpen }

/// <param name="Left">Where a temporary file or a kept folder was left.</param>
public sealed record SyncItem(int Row, SyncOutcome Outcome, Reason Reason, int WindowsError, string? Left,
    bool SourceChangedAfter)
{
    /// <summary>The journal does not have it, or not all of it, whatever its reason says.</summary>
    public bool NotRecorded { get; init; }
}

/// <param name="Items">In the order of the rows that were asked for.</param>
public sealed record SyncResult(IReadOnlyList<SyncItem> Items, bool Stopped, bool Cancelled, Reason StopReason)
{
    internal bool ScanComplete { get; init; }

    public bool Whole => !Stopped && ScanComplete && Items.All(item => item.Outcome == SyncOutcome.Done);
}

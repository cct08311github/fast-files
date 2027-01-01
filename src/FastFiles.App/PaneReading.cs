using FastFiles.Core;

namespace FastFiles.App;

internal enum OpenTarget { None, Parent, Folder, File, Refused }

/// <summary>Whether the visible rows may be used, including after a failed refresh of a complete listing.</summary>
internal sealed class PaneReading
{
    internal const string CannotOpen = "清單讀取失敗，請重新整理後再開啟檔案。";
    internal const string CannotMenu = "清單讀取失敗，請重新整理後再開啟右鍵選單。";
    private Listing? _earlier;
    private bool _partShown;

    internal bool Busy { get; private set; }
    internal string? Stale { get; private set; }

    internal static bool Current(int visit, int now, bool paused, CancellationToken stop) =>
        visit == now && !paused && !stop.IsCancellationRequested;

    internal static Task HandleError(Exception error, CancellationToken stop, Action<Exception> report,
        Func<bool> current, Func<Task> showFailure)
    {
        if (error is OperationCanceledException && stop.IsCancellationRequested) return Task.CompletedTask;
        report(error);
        return current() ? showFailure() : Task.CompletedTask;
    }

    // Only reading the folder again can recover its original disk order.
    internal static Listing InOrder(Listing listing, SortOrder wanted) =>
        listing.Order == wanted || wanted.Column == SortColumn.Unsorted ? listing : listing.SortBy(wanted);

    // Capture this before the sort starts. It may finish ahead of the failed read's own fallback sort.
    internal Listing ForSort(Listing shown) =>
        shown.Complete && (Busy || Stale is not null) ? shown.AsEarlier() : shown;

    internal bool Failed(Listing listing) => Stale is not null || listing.Problem is not null;

    internal string? Warning(Listing listing)
    {
        var problem = Stale ?? listing.Problem;
        return problem is not null && listing.Count > 0 ? problem + "無法拖出項目，請先重新整理。" : problem;
    }

    // Keep folder navigation available even after a read fails.
    internal OpenTarget Open(Listing listing, bool onParent, FileEntry? entry) => onParent ? OpenTarget.Parent : entry switch
    {
        null => OpenTarget.None,
        { IsFolder: true } => OpenTarget.Folder,
        _ when Failed(listing) => OpenTarget.Refused,
        _ => OpenTarget.File,
    };

    internal bool Ready(Listing listing, string folder) =>
        !Busy && !Failed(listing) && listing.Complete && folder.Length != 0 && listing.Folder == folder;

    internal string PreviewProblem(Listing listing, bool comparing) =>
        Busy ? "正在更新清單…" : !Failed(listing) ? PreviewFile.Changed
        : comparing ? "清單讀取失敗，請重新整理後再比對。" : "清單讀取失敗，請重新整理後再預覽。";

    internal void Begin(bool newFolder)
    {
        Busy = true;
        _partShown = false;
        if (newFolder)
        {
            Stale = null;
            _earlier = null;
        }
    }

    // A pause can come before a cached listing is displayed, even while it is being sorted.
    // Resume visits the same folder. Only fill the placeholder left by the original visit.
    internal Listing? Earlier(FolderMemory memory, string folder, Listing shown, bool newFolder, bool fresh, bool search)
    {
        if (fresh || search || shown is not { Count: 0, Complete: false, Problem: null, Folder: null })
            _earlier = null;
        else if (newFolder) _earlier = memory.Find(folder);
        if (_earlier?.Folder != folder) _earlier = null;
        return _earlier;
    }

    internal void EarlierShown() => _earlier = null;

    internal void Cancel()
    {
        Busy = false;
        _partShown = false;
    }

    internal void Reset()
    {
        Cancel();
        Stale = null;
        _earlier = null;
    }

    internal bool TakesPart(bool firstShown, int shown, int incoming) => Busy && (!firstShown || incoming >= shown);

    // Cached rows are incomplete too. Only an accepted part of this reading counts, even after a sort.
    internal void PartShown() => _partShown = true;

    /// <summary>False keeps the previous rows as an earlier listing. A successful empty result replaces them.</summary>
    internal bool Finish(Listing previous, Listing incoming)
    {
        if (incoming.Problem is { } problem && incoming.Count == 0 && previous.Count != 0)
        {
            Fail(problem, previous.Count);
            return false;
        }
        Reset();
        return true;
    }

    internal void Fail(string problem, int shown)
    {
        Busy = false;
        Stale = shown == 0 ? problem : problem + (_partShown
            ? "目前只顯示這次讀到的部分內容。" : "目前顯示的是上次的內容。");
    }
}

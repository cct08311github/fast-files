using FastFiles.Core;

namespace FastFiles.App;

/// <summary>Whether the visible rows may be used, including after a failed refresh of a complete listing.</summary>
internal sealed class PaneReading
{
    internal const string CannotOpen = "清單讀取失敗，請重新整理後再開啟檔案。";
    private bool _partShown;

    internal bool Busy { get; private set; }
    internal string? Stale { get; private set; }

    internal static bool Current(int visit, int now, bool paused, CancellationToken stop) =>
        visit == now && !paused && !stop.IsCancellationRequested;

    // Only reading the folder again can recover its original disk order.
    internal static Listing InOrder(Listing listing, SortOrder wanted) =>
        listing.Order == wanted || wanted.Column == SortColumn.Unsorted ? listing : listing.SortBy(wanted);

    internal bool Failed(Listing listing) => Stale is not null || listing.Problem is not null;

    internal bool Ready(Listing listing, string folder) =>
        !Busy && !Failed(listing) && listing.Complete && folder.Length != 0 && listing.Folder == folder;

    internal string PreviewProblem(Listing listing, bool comparing) =>
        Busy ? "正在更新清單…" : !Failed(listing) ? PreviewFile.Changed
        : comparing ? "清單讀取失敗，請重新整理後再比對。" : "清單讀取失敗，請重新整理後再預覽。";

    internal void Begin(bool newFolder)
    {
        Busy = true;
        _partShown = false;
        if (newFolder) Stale = null;
    }

    internal void Cancel()
    {
        Busy = false;
        _partShown = false;
    }

    internal void Reset()
    {
        Cancel();
        Stale = null;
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

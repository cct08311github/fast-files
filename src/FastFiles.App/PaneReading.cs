using FastFiles.Core;

namespace FastFiles.App;

/// <summary>Whether the visible rows may be used, including after a failed refresh of a complete listing.</summary>
internal sealed class PaneReading
{
    internal bool Busy { get; private set; }
    internal string? Stale { get; private set; }

    internal static bool Current(int visit, int now, bool paused, CancellationToken stop) =>
        visit == now && !paused && !stop.IsCancellationRequested;

    internal bool Failed(Listing listing) => Stale is not null || listing.Problem is not null;

    internal bool Ready(Listing listing, string folder) =>
        !Busy && !Failed(listing) && listing.Complete && folder.Length != 0 && listing.Folder == folder;

    internal void Begin(bool newFolder)
    {
        Busy = true;
        if (newFolder) Stale = null;
    }

    internal void Cancel() => Busy = false;

    internal void Reset()
    {
        Busy = false;
        Stale = null;
    }

    internal bool TakesPart(bool firstShown, int shown, int incoming) => Busy && (!firstShown || incoming >= shown);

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
        Stale = shown == 0 ? problem : problem + "目前顯示的是上次的內容。";
    }
}

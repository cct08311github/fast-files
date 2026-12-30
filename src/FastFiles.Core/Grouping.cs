namespace FastFiles.Core;

/// <summary>
/// Looks at the names of one listing after another, away from the window. Only the latest one is ever told: what an
/// earlier one found, or how it failed, is nobody's news any more.
/// </summary>
public sealed class Grouping
{
    private CancellationTokenSource? _stop;

    /// <summary>Ends when the names have been looked at. It never ends with an error.</summary>
    public Task Done { get; private set; } = Task.CompletedTask;

    /// <summary>The names could not be grouped, or the groups not be shown: the list is the plain one.</summary>
    public bool Failed { get; private set; }

    /// <summary>
    /// <paramref name="arrived"/> gets the groups and <paramref name="said"/> is called after a failure, both where this
    /// was started from, and only while <paramref name="shown"/> still gives this listing.
    /// </summary>
    public void Start(Listing listing, Func<Listing, CancellationToken, VersionGroups> find, Func<Listing> shown,
        Action<VersionGroups> arrived, Action said)
    {
        _stop?.Cancel();
        _stop = new CancellationTokenSource();
        Failed = false;
        Done = listing.Count < 2 ? Task.CompletedTask : Run(listing, find, shown, arrived, said, _stop.Token);
    }

    private async Task Run(Listing listing, Func<Listing, CancellationToken, VersionGroups> find, Func<Listing> shown,
        Action<VersionGroups> arrived, Action said, CancellationToken stop)
    {
        VersionGroups? groups = null;
        try { groups = await Task.Run(() => find(listing, stop), stop); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        // Whatever the names do to the rules, the folder must still be listed.
        catch (Exception) { }
        bool Stale() => stop.IsCancellationRequested || !ReferenceEquals(listing, shown());
        if (Stale()) return;
        try
        {
            if (groups is not null)
            {
                arrived(groups);
                return;
            }
        }
        // Nobody waits for this task to see an error, so it is noted here.
        catch (Exception) { }
        Failed = true;
        try { said(); }
        catch (Exception) { }
    }
}

using System.Runtime.CompilerServices;

namespace FastFiles.Core.Operations;

/// <summary>
/// One question about one selected object. A match is only a read-only comparison.
/// It proves nothing about held handles, capacity, Windows warnings or permission to delete.
/// </summary>
internal sealed class RecycleConfirmation
{
    // Each inspection can be used once, for either the question or the recheck, without keeping it alive.
    private static readonly ConditionalWeakTable<RecycleObservation, object> Used = new();
    private readonly RecycleObservation _original;
    private readonly Listing _listing;
    private readonly int _index;
    private readonly CancellationToken _stop;
    private const int Pending = 0, Confirmed = 1, Checking = 2, Ended = 3;
    private int _state;

    private RecycleConfirmation(RecycleInput candidate, RecycleObservation original, Listing listing, int index,
        CancellationToken stop) =>
        (Candidate, _original, _listing, _index, _stop) = (candidate, original, listing, index, stop);

    internal RecycleInput Candidate { get; }

    // Capture the exact view while creating the local candidate. A parsed packet cannot start a question.
    internal static RecycleConfirmation? Prepare(Listing? listing, ReadOnlySpan<int> indexes,
        RecycleObservation? original, CancellationToken stop = default)
    {
        if (original is null || !Used.TryAdd(original, new object()) || stop.IsCancellationRequested
            || listing is null || indexes is not [var index]
            || RecycleInput.Preflight(listing, [index], original) is not { } candidate || stop.IsCancellationRequested)
            return null;
        return new(candidate, original, listing, index, stop);
    }

    private bool Current(Listing? listing, ReadOnlySpan<int> indexes) =>
        ReferenceEquals(listing, _listing) && indexes is [var index] && index == _index && !_stop.IsCancellationRequested;

    // Pass the exact candidate the user accepted, or null for any other answer.
    internal void Answer(RecycleInput? accepted, Listing? listing, ReadOnlySpan<int> indexes)
    {
        if (!ReferenceEquals(accepted, Candidate) || !Current(listing, indexes)
            || Interlocked.CompareExchange(ref _state, Confirmed, Pending) != Pending)
            Withdraw();
    }

    internal void Withdraw() => Interlocked.Exchange(ref _state, Ended);

    // Retire even on an unknown result or an exception. A second attempt during inspection cancels both.
    internal bool MatchesOnce(RecycleInput? packet, Listing? listing, ReadOnlySpan<int> indexes,
        Func<RecycleObservation?>? inspect)
    {
        try
        {
            if (Interlocked.CompareExchange(ref _state, Checking, Confirmed) != Confirmed || inspect is null
                || !Current(listing, indexes) || !Candidate.Matches(packet, _listing, [_index], _original)
                || Volatile.Read(ref _state) != Checking || !Current(listing, indexes)) return false;

            var fresh = inspect();
            return fresh is not null && Used.TryAdd(fresh, new object())
                && Candidate.Matches(packet, _listing, [_index], fresh)
                && Interlocked.CompareExchange(ref _state, Ended, Checking) == Checking && Current(listing, indexes);
        }
        finally { Withdraw(); }
    }
}

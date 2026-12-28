namespace FastFiles.Core.Operations;

// Evidence for ONE queued item. A missing result must never look like S_OK.
internal enum RecycleSource { Unknown, Unchanged, Missing, Changed }
internal enum RecycleTarget { Unknown, None, Unverified, Verified }
internal enum RecycleDecision { Unknown, Allowed, Cancelled, Refused }
internal enum RecycleOutcome { Unknown, Cancelled, Skipped, Failed, PossiblePermanentDeletion, Recycled }

/// <summary>Interpret the final observations. No result is a reason to retry or to delete permanently.</summary>
internal readonly record struct RecycleReport
{
    internal RecycleDecision Decision { get; init; }
    internal bool CallbacksInOrder { get; init; }
    internal int? Item { get; init; }
    internal int? Finish { get; init; }
    internal int? Perform { get; init; }
    internal bool? Aborted { get; init; }
    internal bool WarningDeclined { get; init; }
    internal RecycleSource Source { get; init; }
    internal RecycleTarget Target { get; init; }
    // A rejected callback can still carry a warning. It cannot replace the first item's result.
    internal bool UnexpectedDeleteWithoutTarget { get; init; }
    internal bool ReportedDeleteWithoutTarget => UnexpectedDeleteWithoutTarget || Item == 0 && Target == RecycleTarget.None;

    internal RecycleOutcome Outcome
    {
        get
        {
            // PostDeleteItem succeeded without a result object and the source really is gone.
            // Even a later failure or cancellation of the overall operation must not mask this.
            if (ReportedDeleteWithoutTarget)
                return Source == RecycleSource.Missing ? RecycleOutcome.PossiblePermanentDeletion : RecycleOutcome.Unknown;
            if (!CallbacksInOrder || Perform is null || Aborted is null) return RecycleOutcome.Unknown;

            if (!WarningDeclined && Source == RecycleSource.Missing && Target == RecycleTarget.Verified
                && Decision == RecycleDecision.Allowed && Item == 0 && Finish == 0 && Perform == 0 && Aborted == false)
                return RecycleOutcome.Recycled;

            if (Source != RecycleSource.Unchanged || Target is not (RecycleTarget.None or RecycleTarget.Unknown)
                || Item == 0) return RecycleOutcome.Unknown;

            // Only explicit cancellation and skip signals. Other positive codes are not proof of either.
            const int userIgnored = 0x00270005; // COPYENGINE_S_USER_IGNORED
            if (WarningDeclined) return Aborted == true ? RecycleOutcome.Cancelled : RecycleOutcome.Unknown;
            if (Decision == RecycleDecision.Cancelled || Cancelled(Item) || Cancelled(Finish) || Cancelled(Perform))
                return RecycleOutcome.Cancelled;
            if (Item == userIgnored && Aborted == false && Finish == 0 && Perform == 0)
                return RecycleOutcome.Skipped;
            if (Item is < 0 || Finish is < 0 || Perform < 0 || Decision == RecycleDecision.Refused)
                return RecycleOutcome.Failed;
            return RecycleOutcome.Unknown;
        }
    }

    private static bool Cancelled(int? code) => code is unchecked((int)0x800704C7) // ERROR_CANCELLED
        or unchecked((int)0x80270000) or unchecked((int)0x80270001); // COPYENGINE_E_USER_CANCELLED, E_CANCELLED
}

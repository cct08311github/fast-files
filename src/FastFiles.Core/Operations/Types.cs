using System.Collections.Frozen;
using System.Collections.Immutable;

namespace FastFiles.Core.Operations;

// Plain data of file operations. Every enum starts at its most careful value, so that a value nobody set never
// overwrites, deletes or reports success.

public enum OperationKind { Copy, Move, Rename, CreateFolder, Delete }

/// <summary>
/// Which file something is, whatever it is called: the number of its volume and its number there. A zero is a number
/// that the system did not give.
/// </summary>
/// <remarks>
/// Equality is the two numbers only, however the file was reached, also inside <see cref="ItemStamp"/> and
/// <see cref="FolderRef"/>. It says that two unknown files are equal, so equality alone never decides about files: it
/// takes <see cref="IsSameAs"/>, <see cref="MayBeSameAs"/>, or other evidence while <see cref="IsKnown"/> is false.
/// </remarks>
public readonly record struct FileIdentity(ulong Volume, UInt128 File)
{
    /// <summary>True for a file that is reached over a server, also one of this computer.</summary>
    public bool OnServer { get; init; }

    private bool FileKnown => File != 0 && File != UInt128.MaxValue;

    /// <summary>Both numbers are there. Only then does the identity alone say which file it is.</summary>
    public bool IsKnown => FileKnown && Volume != 0;

    public bool Equals(FileIdentity other) => Volume == other.Volume && File == other.File;

    public override int GetHashCode() => HashCode.Combine(Volume, File);

    /// <summary>
    /// What the answer to "how is this file reached" means. Only a file of this computer answers "invalid parameter";
    /// an answer, and any other error, is a server, because that is the careful side.
    /// </summary>
    internal static bool IsServerAnswer(bool answered, int error) => answered || error != 87;

    /// <summary>True only when both are known, because two unknown files are not one file.</summary>
    public bool IsSameAs(FileIdentity other) => IsKnown && other.IsKnown && Equals(other);

    /// <summary>
    /// False only when the two are surely different; use this before anything that replaces a file. Different file
    /// numbers prove it. A different volume proves it only when both numbers are there and no server is involved,
    /// because a server can give one disk two numbers.
    /// </summary>
    public bool MayBeSameAs(FileIdentity other)
    {
        if (!FileKnown || !other.FileKnown) return true;
        if (File != other.File) return false;
        return Volume == other.Volume || Volume == 0 || other.Volume == 0 || OnServer || other.OnServer;
    }
}

/// <summary>What an item was like when it was looked at. Times are UTC, in ticks.</summary>
public sealed record ItemStamp(FileIdentity Id, long Size, long Modified, long Changed,
    FileAttributes Attributes, uint ReparseTag, uint Links)
{
    /// <summary>When it was made, or 0 when not known. A folder's other times change with what is in it.</summary>
    public long Created { get; init; }

    public bool IsFolder => (Attributes & FileAttributes.Directory) != 0;

    /// <summary>
    /// A time of Windows (100 ns since 1601) as ticks, or 0 for a number that is no date, which a listing gives as 0
    /// too, so that both say the same of the same file.
    /// </summary>
    internal static long Ticks(long fileTime) =>
        fileTime >= 0 && fileTime <= 2_650_467_743_999_999_999 ? fileTime + 504_911_232_000_000_000 : 0;

    /// <summary>A junction, symbolic link or mount point. Cloud and deduplicated files are not links.</summary>
    public bool IsLink => (ReparseTag & 0x2000_0000) != 0;

    /// <summary>
    /// No reparse point, or one that is known to be an ordinary file or folder: deduplicated (0x80000013), compressed by
    /// the system (0x80000017) or of a cloud (0x9000?01A). Anything else is refused.
    /// </summary>
    public bool IsOrdinary => ReparseTag is 0 or 0x8000_0013 or 0x8000_0017 || (ReparseTag & 0xFFFF_0FFF) == 0x9000_001A;
}

/// <summary>Why something was not done.</summary>
public enum Reason
{
    None, IncompleteListing, NothingSelected, InvalidPath, InvalidName, NoAnswer, NotConfirmed, TargetChanged,
    SourceChanged, NameTaken, InUse, SameFile, IntoItself, CaseTwin, ReadOnlyTarget, LinkConflict, UnsupportedLink,
    OnlineOnly, CannotKeepPermissions, CannotKeepStreams,
    /// <summary>The drive or server gives files no identity, so two cannot be told apart and nothing is overwritten.</summary>
    UnknownIdentity,
    ConnectionLost, Cancelled, SystemError,
    DiskFull, OtherVolume,
    /// <summary>The server does not take this name, such as that of a device. No other name is tried.</summary>
    NameRefusedByServer,
    JournalFailed,
    /// <summary>Not built yet.</summary>
    NotSupported,
    /// <summary>
    /// With <see cref="Outcome.Done"/>: the copy was made while another program had the file open. No change was seen,
    /// which does not prove that there was none, so it may be half old and half new.
    /// </summary>
    CopiedWhileOpen,
    /// <summary>
    /// Files cannot be made in the target folder, such as one that is read-only or that lets only folders be made. A file
    /// is needed there to keep it from being exchanged.
    /// </summary>
    TargetTakesNoFiles,
    /// <summary>The copy was read back against its source and was not found equal.</summary>
    ContentsDiffer,
    /// <summary>With <see cref="Outcome.CopiedSourceKept"/>: cancelled while the copy was compared, so both stay.</summary>
    ComparisonCancelled,
    /// <summary>The time of writing of the source is no date, so whether it changes and what a copy keeps cannot be checked.</summary>
    NoValidTime,
    /// <summary>A final copy was verified but the source could not safely be removed.</summary>
    SourceRemovalUnavailable,
    /// <summary>The two objects or the protection used for the comparison could no longer be verified.</summary>
    VerificationLost,
    /// <summary>Another item in this batch changed. This item was never started.</summary>
    PriorSourceChanged,
    /// <summary>The full drop or its destination could not be confirmed again before the batch.</summary>
    DropChanged,
    /// <summary>Another item changed again before the batch was started. This item was never started.</summary>
    PriorItemChanged,
}

/// <summary>One item that the user chose, named exactly as the folder listed it, however odd the name is.</summary>
public sealed record SelectedItem(string Name, long Size, long Modified, FileAttributes Attributes, bool HasCaseTwin)
{
    /// <summary>When it was made, or 0 when the listing did not say.</summary>
    public long Created { get; init; }
}

/// <summary>
/// A caller can name existing items only from a complete, current listing. Undo can return one file
/// described by a live move record after taking the record's only attempt.
/// </summary>
public sealed class Selection
{
    private Selection(string folder, ImmutableArray<SelectedItem> items) => (Folder, Items) = (folder, items);

    public string Folder { get; }
    public IReadOnlyList<SelectedItem> Items { get; }
    /// <summary>Keep the visible-selection warning even when the other pane initiates a paste.</summary>
    public string? SaysLeftOut { get; private init; }

    // Only the full checked drop can supply this selection. A clipboard or ordinary request cannot reuse it.
    internal DropInspection? Drop { get; private init; }

    // An explicit mapping cannot stand in for an unread part of the source listing.
    internal bool FullListing { get; private init; }

    internal static Selection FromDrop(DropInspection evidence)
    {
        var items = ImmutableArray.CreateBuilder<SelectedItem>(evidence.Files.Length);
        for (var i = 0; i < evidence.Files.Length; i++)
        {
            var stamp = evidence.Files[i];
            items.Add(new(evidence.Drop.Names[i], stamp.Size, stamp.Modified, stamp.Attributes, false)
                { Created = stamp.Created });
        }
        return new Selection(evidence.Source.Folder, items.MoveToImmutable()) { Drop = evidence };
    }

    // A move with Keep Both has two different names. A caller's NewName cannot choose a restore name.
    internal string? RestoreName { get; private init; }
    internal ImmutableArray<byte> RestoreDigest { get; private init; }

    internal static Selection ForVerifiedUndo(UndoRecord undo) =>
        new(undo.TargetFolder.FinalPath,
            [new SelectedItem(undo.TargetName, undo.Result.Size, undo.Result.Modified, undo.Result.Attributes, false)
                { Created = undo.Result.Created }])
        {
            RestoreName = undo.SourceName, RestoreDigest = undo.Issued!.Digest,
        };

    /// <summary>Map just the visible selection back into the very listing that supplied it.</summary>
    public static Selection? FromChoice(Listing listing, Choice choice, out Reason why)
    {
        if (!listing.Complete) { why = Reason.IncompleteListing; return null; }
        if (choice.Items is not { Length: > 0 } items) { why = Reason.NothingSelected; return null; }
        why = Reason.SourceChanged;
        if (items.Length > listing.Count || choice.Hidden < 0 || choice.Hidden > listing.Count - items.Length) return null;
        var positions = new Dictionary<string, int>(items.Length, StringComparer.Ordinal);
        for (var i = 0; i < items.Length; i++)
            if (string.IsNullOrEmpty(items[i].Name) || !positions.TryAdd(items[i].Name, i)) return null;
        var indexes = new int[items.Length];
        Array.Fill(indexes, -1);
        for (var i = 0; i < listing.Count; i++)
        {
            ref readonly var row = ref listing[i];
            if (!positions.TryGetValue(row.Name, out var place)) continue;
            if (indexes[place] >= 0 || row != items[place]) return null;
            indexes[place] = i;
        }
        if (Array.IndexOf(indexes, -1) >= 0) return null;
        return Capture(listing, indexes, choice.SaysLeftOut, out why);
    }

    /// <summary>The folder is the one the listing was read from, so that names of one folder never act in another.</summary>
    public static Selection? From(Listing listing, IEnumerable<int> indexes, out Reason why) =>
        Capture(listing, indexes, null, out why);

    private static Selection? Capture(Listing listing, IEnumerable<int> indexes, string? leftOut, out Reason why)
    {
        why = Reason.None;
        var folder = listing.Folder;
        if (!listing.Complete) why = Reason.IncompleteListing;
        else if (folder is null || !SafeNames.IsExactFolder(folder)) why = Reason.InvalidPath;
        if (why != Reason.None) return null;

        var chosen = indexes.Distinct().ToArray();
        if (chosen.Length == 0 || chosen.Any(i => i < 0 || i >= listing.Count))
        {
            why = Reason.NothingSelected;
            return null;
        }
        // Index only the chosen names, but check them against every row, including hidden ones.
        // Store one chosen position per name, or -1 if another position has that spelling.
        var positions = new Dictionary<string, int>(chosen.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var index in chosen) positions.TryAdd(listing[index].Name, index);
        for (var i = 0; i < listing.Count; i++)
        {
            var name = listing[i].Name;
            if (positions.TryGetValue(name, out var at) && at >= 0 && at != i) positions[name] = -1;
        }

        var items = ImmutableArray.CreateBuilder<SelectedItem>(chosen.Length);
        foreach (var index in chosen)
        {
            ref readonly var entry = ref listing[index];
            if (!SafeNames.IsOneName(entry.Name))
            {
                why = Reason.InvalidName;
                return null;
            }
            items.Add(new SelectedItem(entry.Name, entry.Size, entry.Modified, entry.Attributes, positions[entry.Name] < 0) { Created = entry.Created });
        }
        return new Selection(folder!, items.MoveToImmutable()) { SaysLeftOut = leftOut, FullListing = listing.Problem is null };
    }
}

public sealed record OperationRequest(OperationKind Kind, Selection? Items, string? TargetFolder, string? NewName);

public enum WarningKind
{
    PermanentDelete, KeepsOldPermissions, LosesStreams, HardLinked, LinkSkipped, OpenElsewhere, LosesPermissions,
}

public sealed record Warning(WarningKind Kind, int Number)
{
    /// <summary>With <see cref="WarningKind.LosesPermissions"/>: the target keeps no permissions at all.</summary>
    internal bool TargetKeepsNone { get; init; }

    // A move under a new name gets the permissions of the destination folder. An overwrite keeps those of the file that
    // is there, so it loses nothing to agree to unless the target keeps none.
    internal bool AppliesTo(ConflictChoice choice) => Kind != WarningKind.LosesPermissions
        || choice != ConflictChoice.Skip && (choice != ConflictChoice.Overwrite || TargetKeepsNone);
}

public sealed record OperationPlan(Guid Id, OperationRequest Request, IReadOnlyList<PlannedItem> Items,
    long Files, long Bytes, IReadOnlyList<Warning> Warnings)
{
    /// <summary>Which folders were looked at; a run refuses when the paths lead elsewhere by then.</summary>
    public FolderRef? SourceFolder { get; init; }
    public FolderRef? TargetFolder { get; init; }
    internal bool AcrossVolumes { get; init; }
    internal FileOperations? RenameOwner { get; init; }

    // Only the exact plan that the engine handed to the caller can receive confirmation.
    // A record copy shares this ticket but is not its owner.
    private sealed class Ticket(OperationPlan original)
    {
        internal bool Owns(OperationPlan plan) => ReferenceEquals(plan, original);
        private readonly Lock _gate = new();
        private Answers? _answer;
        private bool _started;

        public void Bind(OperationPlan plan, Answers answer)
        {
            if (!ReferenceEquals(plan, original)) return;
            lock (_gate)
                if (!_started) _answer ??= answer;
        }

        public bool Accept(OperationPlan plan, Answers answers)
        {
            if (!ReferenceEquals(plan, original)) return false;
            lock (_gate)
            {
                // Plain runs can be retried after a missing confirmation. They can never gain conflict rights.
                if (_answer is null)
                {
                    if (answers.Bound) return false;
                }
                else if (_started || !ReferenceEquals(answers, _answer)) return false;
                _started = true;
                return true;
            }
        }
    }

    private Ticket? _ticket;

    internal OperationPlan Issue()
    {
        if (RenameOwner is not null && _ticket is not null) throw new InvalidOperationException();
        _ticket = new(this);
        return this;
    }

    internal bool IsOriginal => _ticket?.Owns(this) == true;
    internal void Bind(Answers answers) => _ticket?.Bind(this, answers);
    internal bool Accept(Answers answers) => _ticket?.Accept(this, answers) == true;
}

public sealed record PlannedItem(int Number, string RelativePath, ItemStamp Source, Conflict? Conflict, Reason Refused)
{
    /// <summary>For a batch rename only. The exact source is RelativePath.</summary>
    public string? RenameTo { get; internal init; }
    internal ImmutableArray<NamedStream> TransferStreams { get; init; } = [];
    internal long TransferBytes { get; init; }
    internal ImmutableArray<NamedStream> ReplacedStreams { get; init; }
    internal ImmutableArray<byte> ReplacedDigest { get; init; }
    internal AccessList? SourceAccess { get; init; }
    internal AccessList? ReplacedAccess { get; init; }
}

/// <summary>
/// Something already has the name. Both sizes and times are there for the question, and when it may not be overwritten
/// <see cref="WhyNot"/> says why; with <see cref="Reason.UnknownIdentity"/> keeping both is what to offer first.
/// </summary>
public sealed record Conflict(ItemStamp Target, bool MayOverwrite, Reason WhyNot = Reason.None)
{
    /// <summary>The actual spelling of the existing name when the handle supplied it.</summary>
    public string? ExistingName { get; init; }
    public bool DetailsUnavailable { get; init; }
    /// <summary>Where it may be overwritten: the target keeps no permissions, so none of the old file stay.</summary>
    internal bool TargetKeepsNoPermissions { get; init; }
}

public enum ConflictChoice { Unanswered = 0, Skip, Overwrite, KeepBoth }

[Flags]
public enum Confirmed { None = 0, PermanentDelete = 1, KeepsOldPermissions = 2, LosesStreams = 4, LosesPermissions = 8 }

/// <summary>What the user answered before the run. A missing answer never overwrites.</summary>
public sealed record Answers(IReadOnlyDictionary<int, ConflictChoice> Conflicts, Confirmed Confirmed = Confirmed.None)
{
    // The dictionary may come from a live dialog. Keep exactly the choices and warnings that were accepted.
    private FrozenDictionary<int, Confirmed>? Accepted { get; init; }
    internal bool Bound => Accepted is not null;
    internal FrozenDictionary<int, string> Names { get; private init; } = FrozenDictionary<int, string>.Empty;

    /// <summary>Confirm this plan once. Preparing it again always requires fresh answers.</summary>
    public static Answers ForPlan(OperationPlan plan, IReadOnlyDictionary<int, ConflictChoice> conflicts,
        Confirmed confirmed = Confirmed.None) => ForPlan(plan, conflicts, confirmed, FrozenDictionary<int, string>.Empty);

    internal static Answers ForPlan(OperationPlan plan, IReadOnlyDictionary<int, ConflictChoice> conflicts,
        Confirmed confirmed, IReadOnlyDictionary<int, string> names)
    {
        var choices = conflicts.ToFrozenDictionary();
        var byItem = new Dictionary<int, Confirmed>();
        var shown = Confirmed.None;
        foreach (var warning in plan.Warnings)
        {
            if (!warning.AppliesTo(choices.GetValueOrDefault(warning.Number))) continue;
            var permission = confirmed & (warning.Kind switch
            {
                WarningKind.KeepsOldPermissions => Confirmed.KeepsOldPermissions,
                WarningKind.LosesStreams => Confirmed.LosesStreams,
                WarningKind.LosesPermissions => Confirmed.LosesPermissions,
                WarningKind.PermanentDelete => Confirmed.PermanentDelete,
                _ => Confirmed.None,
            });
            if (permission == Confirmed.None) continue;
            byItem[warning.Number] = byItem.GetValueOrDefault(warning.Number) | permission;
            shown |= permission;
        }
        var answers = new Answers(choices, shown)
        {
            Accepted = byItem.ToFrozenDictionary(), Names = names.ToFrozenDictionary(),
        };
        plan.Bind(answers);
        return answers;
    }

    internal Answers Snapshot() => Bound ? this : this with { Conflicts = Conflicts.ToFrozenDictionary() };

    internal bool ConfirmsFor(int number, Confirmed needed) => Accepted is null
        ? Confirms(needed) : (Accepted.GetValueOrDefault(number) & needed) == needed;

    public ConflictChoice For(int number) => Conflicts.GetValueOrDefault(number, ConflictChoice.Unanswered);

    /// <summary>True only when every needed confirmation was given.</summary>
    public bool Confirms(Confirmed needed) => (Confirmed & needed) == needed;
}

public enum Outcome { Unknown = 0, Done, Skipped, Refused, Failed, Cancelled, CopiedSourceKept }

/// <summary>Only a confirmed move has a location and a live record for restoring it without replacement.
/// With an uncertain outcome show both possible names, without offering either as a verified target.</summary>
public sealed record FolderRetention(string OriginalPath, string? ProposedPath, UndoRecord? Restore)
{
    internal static string NameFor(Guid operation) => $"FastFiles-保留-{operation:N}";
    public string? Location => Restore is null ? null : ProposedPath;
}

public sealed record ItemResult(int Number, Outcome Outcome, Reason Reason, int WindowsError, UndoRecord? Undo)
{
    /// <summary>The chosen name for Keep Both. With an unknown outcome it is only a possible location.</summary>
    public string? AlternateName { get; init; }

    /// <summary>Where to find a folder kept during undo or when creation did not finish.</summary>
    public FolderRetention? Retention { get; init; }

    /// <summary>
    /// A possible temporary name left in the target folder, or null. If the copy was seen elsewhere,
    /// the full path there. The name is for inspection only and may now refer to a different file.
    /// </summary>
    public string? TempLeft { get; init; }

    /// <summary>A journal write failed. <see cref="Reason"/> may describe a separate problem with the item.</summary>
    public bool NotRecorded { get; init; }

    /// <summary>Overwrite completed, but the source no longer matched when checked after commit.</summary>
    public bool SourceChangedAfterCopy { get; init; }
}

public sealed record OperationResult(Guid Id, IReadOnlyList<ItemResult> Items)
{
    // For displaying this call only. The result of Undo has its own operation ID.
    internal UndoRecord? SubmittedUndo { get; init; }
    public bool IsUndoOf(UndoRecord record) => SubmittedUndo is not null && ReferenceEquals(SubmittedUndo, record);

    /// <summary>
    /// Files were copied from a server, where nothing can prove that others did not change them at the same time. Said
    /// once for the batch: a mark on every file would only teach the user to overlook marks.
    /// </summary>
    public bool ServerChangesNotExcluded { get; init; }

    /// <summary>The operation has returned a result but the worker could not confirm restoring its prior mode.</summary>
    public bool WorkerRestoreFailed { get; internal init; }

    /// <summary>
    /// The access list of the target folder was not the same after a move as before it, so what was asked about kept
    /// permissions may not hold for what was moved.
    /// </summary>
    public bool TargetRightsChanged { get; init; }

    /// <summary>After a move the access list of the target folder could not be read, so it is not known whether it changed.</summary>
    public bool TargetRightsUnread { get; init; }
}

/// <summary>Holds no names, so that it can be shown and kept anywhere.</summary>
public readonly record struct OperationProgress(long Bytes, long Files, int Number)
{
    public OperationPhase Phase { get; init; }

    /// <summary>
    /// When there was last a sign of life, as a timestamp of the engine's clock. A copy can be silent for long, so a
    /// window that has heard nothing for more than a second says "仍在進行"; the run is over only when it returns.
    /// </summary>
    public long HeardAt { get; init; }
}

/// <summary>
/// What is being done: the window says "複製", "核對" and "移除來源". <see cref="Cancelling"/> from the moment cancelling
/// is asked until the copy has really stopped, when the window says "正在取消".
/// </summary>
public enum OperationPhase { Working, Copying, Comparing, RemovingSource, Cancelling }

/// <summary>A folder by the path Windows gives for its handle, and by which folder it is.</summary>
public sealed record FolderRef(string FinalPath, FileIdentity Id);

/// <summary>Only a record issued by the operation and still matching what is on disk can take an item back.</summary>
public sealed record UndoRecord(OperationKind Kind, FolderRef SourceFolder, FolderRef TargetFolder,
    string SourceName, string TargetName, ItemStamp Result)
{
    // Copies share the same single attempt, including ordinary moves and renames.
    // Reconstructing public fields alone cannot authorise an undo.
    internal Original? Issued { get; init; }

    internal sealed class Original(OperationKind kind, JournalRecord record, ItemStamp left,
        ImmutableArray<NamedStream> verifiedStreams = default, ImmutableArray<byte> digest = default)
    {
        private int _taken;
        internal bool RestoresFolder => record.RetainsFolder;
        // An empty stream list is valid. Only a verified move supplies a list at all.
        internal ImmutableArray<NamedStream> VerifiedStreams { get; } = verifiedStreams;
        internal ImmutableArray<byte> Digest { get; } = digest;
        internal bool RestoresTransfer => !VerifiedStreams.IsDefault;

        // FileIdentity equality ignores how the file was reached. That too must match the issued record.
        private bool Matches(UndoRecord undo) =>
            undo.Kind == kind && undo.SourceName == record.SourceName && undo.TargetName == record.TargetName
            && undo.SourceFolder == record.SourceFolder && undo.SourceFolder.Id.OnServer == record.SourceFolder.Id.OnServer
            && undo.TargetFolder == record.TargetFolder && undo.TargetFolder.Id.OnServer == record.TargetFolder.Id.OnServer
            && undo.Result == left && undo.Result.Id.OnServer == left.Id.OnServer;

        internal bool AvailableFor(UndoRecord undo, Guid operation, int number) =>
            ReferenceEquals(undo.Issued, this) && record.Operation == operation && record.Number == number
            && Matches(undo) && Volatile.Read(ref _taken) == 0;

        internal bool TryTake(UndoRecord undo) => Matches(undo)
            && Interlocked.Exchange(ref _taken, 1) == 0;

        internal void AllowRetry() => Volatile.Write(ref _taken, 0);
    }
}

public enum JournalStep { Intended, TempComplete, Committed, SourceRemoved, Finished, Failed, Retaining, Retained, SourceKept }

public sealed record JournalRecord(Guid Operation, int Number, JournalStep Step, DateTime Utc,
    FolderRef SourceFolder, FolderRef TargetFolder, string SourceName, string TargetName, string? TempName,
    ItemStamp Source, ItemStamp? Replaced, ItemStamp? Result, bool DidReplace, bool SameVolume)
{
    /// <summary>The target is a recovery name in the same parent. Never automatically remove it.</summary>
    public bool RetainsFolder { get; init; }

    /// <summary>One execution of this item. A retry of the same plan must not close an earlier attempt.</summary>
    public Guid Attempt { get; init; }

    /// <summary>On SourceKept, whether the entire comparison completed. Never authorises any removal.</summary>
    public bool ContentsVerified { get; init; }
}

public interface IOperationJournal
{
    /// <summary>Returns only when the record is safe. When it throws, the operation must not take its next step.</summary>
    void Write(JournalRecord record);
}

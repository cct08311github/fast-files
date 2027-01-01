using System.Collections.Immutable;

namespace FastFiles.Core.Operations;

public sealed partial class FileOperations
{
    // Eligibility for a question only. This reads existing objects and releases every handle.
    // The operation still needs its own guards, comparison and exact permission match on a finished copy.
    /// <summary>For a visible confirmation and a fresh, explicit decision for each conflict in this batch.</summary>
    public OperationPlan PrepareInteractive(OperationRequest request, CancellationToken stop)
    {
        var basic = Prepare(request, stop, acrossVolumes: false, interactive: true);
        stop.ThrowIfCancellationRequested();
        if (request.Kind is not (OperationKind.Copy or OperationKind.Move) || request.Items?.RestoreName is not null
            || basic.SourceFolder is not { } from || basic.TargetFolder is not { } to)
            return basic;

        var across = request.Kind == OperationKind.Move && Apart(from, to);
        if (across ? basic.Items.Any(i => i.Refused != Reason.OtherVolume) : !basic.Items.Any(Candidate)) return basic;
        try
        {
            using var source = HoldSource(request.Items!.Folder, from);
            using var target = Hold(request.TargetFolder, to);
            CheckParents();

            var plan = across ? PrepareVerifiedMove(request, stop) : basic;
            stop.ThrowIfCancellationRequested();
            if (plan.SourceFolder != from || plan.TargetFolder != to) return basic;
            if (!plan.Items.Any(Candidate))
            {
                CheckParents();
                return plan;
            }

            // Neither stands in the way of replacing. What is lost with the permissions is asked about with the choice.
            var blocked = plan.Warnings
                .Where(w => w.Kind is not (WarningKind.KeepsOldPermissions or WarningKind.LosesPermissions))
                .Select(w => w.Number).ToHashSet();
            var items = plan.Items.ToImmutableArray().ToBuilder();
            var total = plan.Bytes;
            foreach (var item in plan.Items)
            {
                stop.ThrowIfCancellationRequested();
                if (!Candidate(item)) continue;
                if (blocked.Contains(item.Number))
                {
                    if (plan.Warnings.Any(w => w.Kind == WarningKind.LosesStreams && w.Number == item.Number))
                        items[item.Number] = item with { Conflict = item.Conflict! with { WhyNot = Reason.CannotKeepStreams } };
                    continue;
                }
                try
                {
                    var candidate = PlanReplacement(plan, item, source, target, stop);
                    // A replacing move needs two complete comparisons, one on each side of the rename.
                    var original = across ? 2 * item.TransferBytes : item.Source.Size;
                    total = ReplacementBudget(total, original, candidate.TransferBytes, request.Kind == OperationKind.Move)
                        ?? throw Refuse(Reason.NotSupported);
                    items[item.Number] = candidate;
                }
                catch (Halt halt)
                {
                    stop.ThrowIfCancellationRequested();
                    if (halt.Code != 0 && halt.Outcome is Outcome.Failed or Outcome.Unknown)
                        _reports?.Report(DiagnosticStage.Planning, code: halt.Code);
                    // A refusal to replace must not take away Skip or Keep Both.
                    items[item.Number] = item with { Conflict = item.Conflict! with { WhyNot = halt.Reason } };
                }
            }
            CheckParents();
            return (plan with { Items = items.ToImmutable(), Bytes = total }).Issue();

            void CheckParents()
            {
                CheckReplacementParent(source, from, Reason.SourceChanged);
                CheckReplacementParent(target, to, Reason.TargetChanged);
                stop.ThrowIfCancellationRequested();
            }
        }
        catch (Halt halt)
        {
            stop.ThrowIfCancellationRequested();
            if (halt.Code != 0 && halt.Outcome is Outcome.Failed or Outcome.Unknown)
                _reports?.Report(DiagnosticStage.Planning, code: halt.Code);
            return basic;
        }

        static bool Candidate(PlannedItem item) => item is
        {
            Refused: Reason.None, Conflict: { ExistingName: not null, DetailsUnavailable: false }
        };
    }

    internal static long? ReplacementBudget(long total, long original, long bytes, bool moving)
    {
        if (original < 0 || original > total || bytes < 0) return null;
        var rest = total - original;
        // The copy and one comparison; a move compares once more before the source goes.
        var passes = moving ? 3 : 2;
        return bytes > (long.MaxValue - rest) / passes ? null : rest + passes * bytes;
    }

    private void CheckReplacementParent(Folder folder, FolderRef expected, Reason gone)
    {
        if (!SameReplacementParent(folder, expected, gone)) throw Refuse(gone);
    }

    private bool SameReplacementParent(Folder folder, FolderRef expected, Reason gone)
    {
        var stamp = Read(folder.Held, "", folder.OnServer, gone);
        var path = ReplacementPath(folder.Held, "", folder.OnServer, gone);
        if (string.IsNullOrEmpty(path)) throw Refuse(gone);
        return folder.Ref == expected && SameForm(stamp.Id, expected.Id) && stamp.IsFolder && stamp.ReparseTag == 0
            && (stamp.Attributes & (FileAttributes.ReparsePoint | OnlineOnly)) == 0 && path == expected.FinalPath;
    }

    private string ReplacementPath(IHeld file, string name, bool onServer, Reason gone)
    {
        var found = _files.FinalPath(file, out var path);
        if (!found.Ok) throw Fail(found, name, onServer, gone);
        return path;
    }

    private PlannedItem PlanReplacement(OperationPlan plan, PlannedItem item, Folder source, Folder target,
        CancellationToken stop)
    {
        var conflict = item.Conflict!;
        var listed = Listed(plan.Request, item);
        var existing = conflict.ExistingName!;
        var old = conflict.Target;
        if (!SafeNames.IsReachable(listed.Name) || !OnlyCase(listed.Name, existing)) throw Refuse(Reason.InvalidName);
        // On a server only known ids say that the two are two files. On this computer, where a volume gives none, the
        // handles held below show it.
        if ((source.OnServer || target.OnServer) && (!item.Source.Id.IsKnown || !old.Id.IsKnown))
            throw Refuse(Reason.UnknownIdentity);
        if (item.Source.Id.IsKnown && old.Id.IsKnown && item.Source.Id.MayBeSameAs(old.Id)) throw Refuse(Reason.SameFile);
        if ((old.Attributes & FileAttributes.ReadOnly) != 0) throw Refuse(Reason.ReadOnlyTarget);
        if (!PermissionPair.PlainFile(item.Source) || !TransferFile(source, item.Source)
            || !PermissionPair.PlainFile(old) || !TransferFile(target, old)) throw Refuse(Reason.NotSupported);
        if (old.Created <= ItemStamp.Ticks(0) || old.Modified <= ItemStamp.Ticks(0) || !HasChangeTime(old))
            throw Refuse(Reason.NoValidTime);
        NeedsPosix(target);
        if (plan.Request.Kind == OperationKind.Move) FileSystemOf(source);

        var use = plan.Request.Kind == OperationKind.Move ? Use.ReadForMove : Use.Read;
        var (held, stamp) = Chosen(source, listed, use, item.Source);
        using var original = held;
        RequireTransferSource(source, original, stamp, listed);
        if (!SameTransferStamp(item.Source, stamp)) throw Refuse(Reason.SourceChanged);
        var opened = _files.Open(target.Held, listed.Name, Use.ReadForMove, out var guard);
        using var destination = guard;
        if (!opened.Ok) throw Fail(opened, existing, target.OnServer, Reason.TargetChanged);
        if (destination is null || !destination.KeepsWritersOut) throw Refuse(Reason.InUse);
        Verify(destination, target, existing, old, Reason.TargetChanged);
        var sourceRights = !KeepsNoPermissions(source);
        var targetRights = !KeepsNoPermissions(target);
        var (own, wanted) = ((AccessList?)null, (AccessList?)null);
        if (sourceRights && (_files.ReadAccess(source.Held) is null || (own = _files.ReadAccess(original)) is null)
            || targetRights && (_files.ReadAccess(target.Held) is null || (wanted = _files.ReadAccess(destination)) is null))
            throw Refuse(Reason.CannotKeepPermissions);

        var streams = CheckStreams(original, listed.Name, source.OnServer, stamp.Size, out var bytes);
        // A copy would lose them without a word, and an overwrite is not offered for that.
        if (streams.Count > 0 && KeepsStreams(target) != true) throw Refuse(Reason.CannotKeepStreams);
        var previous = CheckStreams(destination, existing, target.OnServer, old.Size, out _);
        if (plan.AcrossVolumes && (item.TransferBytes != bytes || !SameStreams(item.TransferStreams, streams)))
            throw Refuse(Reason.SourceChanged);
        using var readers = new OldContents(_files, destination, existing, old, previous, stop);
        var digest = readers.Digest();
        if (!SameStreams(previous, StreamsOf(destination, existing, target.OnServer))
            || !SameStreams(streams, StreamsOf(original, listed.Name, source.OnServer))) throw Refuse(Reason.CannotKeepStreams);
        if (targetRights && !wanted!.SameAs(_files.ReadAccess(destination))
            || sourceRights && !own!.SameAs(_files.ReadAccess(original)))
            throw Refuse(Reason.CannotKeepPermissions);
        Verify(original, source, listed.Name, stamp, Reason.SourceChanged);
        Verify(destination, target, existing, old, Reason.TargetChanged);
        return item with
        {
            Conflict = conflict with { MayOverwrite = true, WhyNot = Reason.None, TargetKeepsNoPermissions = !targetRights },
            TransferStreams = [.. streams], TransferBytes = bytes, ReplacedStreams = [.. previous],
            ReplacedDigest = digest, SourceAccess = own, ReplacedAccess = wanted,
        };

        void Verify(IHeld file, Folder parent, string name, ItemStamp expected, Reason gone)
        {
            if (!file.KeepsWritersOut || ReplacementPath(file, name, parent.OnServer, gone) != ChildPath(parent, name)
                || !SameTransferStamp(expected, Read(file, name, parent.OnServer, gone))
                || !SameTransferStamp(expected, Taken(parent, listed.Name, true, out var actual, gone)) || actual != name)
                throw Refuse(gone);
        }

        IReadOnlyList<NamedStream> CheckStreams(IHeld file, string name, bool onServer, long size, out long bytes)
        {
            var streams = StreamsOf(file, name, onServer);
            bytes = TransferSize(size, streams);
            if (streams.Count == 0) return streams;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var stream in streams)
            {
                stop.ThrowIfCancellationRequested();
                var key = stream.Name;
                CheckReplacementStreamName(key, names);
                // A writer of a named stream can coexist with the guard on the main stream.
                var error = _files.OpenContent(file, key, false, true, out var content);
                using (content)
                {
                    if (!error.Ok) throw Fail(error, name, onServer);
                    if (content is null || !content.CheckHandle(out var length).Ok || length != stream.Size)
                        throw Refuse(Reason.CannotKeepStreams);
                }
            }
            return streams;
        }
    }
}

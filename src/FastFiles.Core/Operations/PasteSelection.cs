namespace FastFiles.Core.Operations;

public sealed partial class FileOperations
{
    /// <summary>A short-lived selection in this process. It holds no source handles and grants no permission.</summary>
    public sealed class PasteSelection
    {
        private readonly FileOperations _operations;
        private readonly FolderRef _folder;
        private readonly ItemStamp _parent;
        private readonly ItemStamp[] _sources;

        private PasteSelection(FileOperations operations, OperationKind kind, Selection items, FolderRef folder,
            ItemStamp parent, ItemStamp[] sources) =>
            (_operations, Kind, Items, _folder, _parent, _sources) = (operations, kind, items, folder, parent, sources);

        public OperationKind Kind { get; }
        public Selection Items { get; }

        internal static PasteSelection Inspect(FileOperations operations, OperationKind kind, Selection items,
            PasteSelection? expected, CancellationToken stop)
        {
            using var folder = operations.HoldSource(items.Folder, expected?._folder);
            if (!folder.Ref.Id.IsKnown) throw Refuse(Reason.UnknownIdentity);
            if (folder.OnServer) throw Refuse(Reason.NotSupported);
            var parent = operations.Read(folder.Held, "", false);
            RequireLocalStamp(parent);
            if (!parent.Id.IsSameAs(folder.Ref.Id) || !parent.IsFolder || !parent.IsOrdinary) throw Refuse(Reason.SourceChanged);
            if (expected is not null && (folder.Ref != expected._folder || !SameTransferStamp(expected._parent, parent)))
                throw Refuse(Reason.SourceChanged);

            var sources = expected?._sources ?? new ItemStamp[items.Items.Count];
            for (var i = 0; i < sources.Length; i++)
            {
                stop.ThrowIfCancellationRequested();
                var listed = items.Items[i];
                var (item, stamp) = operations.Chosen(folder, listed, Use.Look);
                using (item)
                {
                    RequireLocalStamp(stamp);
                    if (stamp.Id.Volume != parent.Id.Volume || stamp.Created != listed.Created
                        || stamp.Modified != listed.Modified || stamp.Attributes != listed.Attributes)
                        throw Refuse(Reason.SourceChanged);
                    // An open ignoring case can succeed even after the exact name has gone.
                    var error = operations._files.FinalPath(item, out var path);
                    if (!error.Ok) throw Fail(error, listed.Name, false);
                    if (path != ChildPath(folder, listed.Name)) throw Refuse(Reason.SourceChanged);
                    if (expected is null) sources[i] = stamp;
                    else if (!SameTransferStamp(sources[i], stamp)) throw Refuse(Reason.SourceChanged);
                }
            }
            if (!SameTransferStamp(parent, operations.Read(folder.Held, "", false))) throw Refuse(Reason.SourceChanged);
            return expected ?? new(operations, kind, items, folder.Ref, parent, sources);
        }

        private static void RequireLocalStamp(ItemStamp stamp)
        {
            if (!stamp.Id.IsKnown) throw Refuse(Reason.UnknownIdentity);
            if (stamp.Id.OnServer) throw Refuse(Reason.NotSupported);
            if (!HasFolderTimes(stamp)) throw Refuse(Reason.NoValidTime);
        }

        /// <summary>On the worker thread, before asking any questions. Prepare and validate afresh for each paste.</summary>
        public Reason Validate(OperationPlan plan, CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            if (!plan.IsOriginal || plan.Request.Kind != Kind || !ReferenceEquals(plan.Request.Items, Items)
                || plan.Request.NewName is not null || plan.Items.Count != _sources.Length
                || plan.AcrossVolumes && !plan.RemoveVerifiedSource) return Reason.NotConfirmed;
            if (plan.SourceFolder is { } folder && (folder != _folder || folder.Id.OnServer)) return Reason.SourceChanged;
            for (var i = 0; i < _sources.Length; i++)
            {
                stop.ThrowIfCancellationRequested();
                var item = plan.Items[i];
                if (item.Refused != Reason.None) return item.Refused;
                if (item.Number != i || item.RelativePath != Items.Items[i].Name || !SameTransferStamp(_sources[i], item.Source))
                    return Reason.SourceChanged;
            }
            if (plan.SourceFolder is null || plan.TargetFolder is null) return Reason.NotConfirmed;

            // A real plan can already be stale. Check the live names too, without binding or consuming an answer.
            _operations.InspectPasteSelection(Kind, Items, this, stop, out var why);
            return why;
        }
    }

    /// <summary>Inspect a confirmed listing selection without changing anything. Run off the window thread.</summary>
    public PasteSelection? CapturePasteSelection(OperationKind kind, Selection? items, CancellationToken stop, out Reason why) =>
        InspectPasteSelection(kind, items, null, stop, out why);

    private PasteSelection? InspectPasteSelection(OperationKind kind, Selection? items, PasteSelection? expected,
        CancellationToken stop, out Reason why)
    {
        stop.ThrowIfCancellationRequested();
        why = Reason.None;
        if (items is null) why = Reason.NothingSelected;
        else if (items.Drop is not null || kind is not (OperationKind.Copy or OperationKind.Move)) why = Reason.NotSupported;
        else
        {
            try
            {
                var saved = PasteSelection.Inspect(this, kind, items, expected, stop);
                stop.ThrowIfCancellationRequested();
                return saved;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
            catch (Halt halt)
            {
                if (halt.Code != 0 && halt.Outcome is Outcome.Failed or Outcome.Unknown)
                    _reports?.Report(DiagnosticStage.Clipboard, code: halt.Code);
                why = halt.Reason;
            }
            catch (Exception error)
            {
                _reports?.Report(DiagnosticStage.Clipboard, error);
                why = Reason.SystemError;
            }
            stop.ThrowIfCancellationRequested();
        }
        return null;
    }
}

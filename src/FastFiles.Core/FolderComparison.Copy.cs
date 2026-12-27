using System.Collections.Immutable;
using FastFiles.Core.Operations;

namespace FastFiles.Core;

public static partial class FolderComparison
{
    public enum Direction { Unspecified, LeftToRight, RightToLeft }

    public readonly struct Result
    {
        private readonly Listing? _left, _right;
        private readonly Dictionary<int, FileComparison.Observation>? _different;
        public State Status { get; }
        public ImmutableArray<Row> Rows { get; }

        internal Result(State status, ImmutableArray<Row> rows, Listing? left = null, Listing? right = null,
            Dictionary<int, FileComparison.Observation>? different = null) =>
            (Status, Rows, _left, _right, _different) = (status, rows, left, right, different);

        /// <summary>Build a fresh read-only plan for explicitly selected rows. No choice, answer or deletion
        /// follows from a comparison. Even a one-sided row only describes a name in the earlier listing.</summary>
        public OperationPlan? PrepareCopy(FileOperations operations, Listing left, Listing right, Direction direction,
            ReadOnlySpan<int> rows, CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            if (operations is null || Status != State.Complete || _different is null
                || direction is not (Direction.LeftToRight or Direction.RightToLeft)
                || !ReferenceEquals(_left, left) || !ReferenceEquals(_right, right)
                || rows.IsEmpty || rows.Length > Rows.Length) return null;

            var forward = direction == Direction.LeftToRight;
            var source = forward ? left : right;
            var target = forward ? right : left;
            var picked = rows.ToArray();
            var indexes = new int[picked.Length];
            var seen = new HashSet<int>();
            for (int n = 0; n < picked.Length; n++)
            {
                stop.ThrowIfCancellationRequested();
                int index = picked[n];
                if ((uint)index >= (uint)Rows.Length || !seen.Add(index)) return null;
                var row = Rows[index];
                if (row.Difference != (forward ? Kind.LeftOnly : Kind.RightOnly)
                    && row.Difference != Kind.DifferentMainStream) return null;
                if ((forward ? row.Left : row.Right) is not { } position) return null;
                indexes[n] = position;
            }

            if (Selection.From(source, indexes, out _) is not { } selection || selection.Items.Count != picked.Length)
                return null;
            var request = new OperationRequest(OperationKind.Copy, selection, target.Folder, null);
            var plan = operations.PrepareInteractive(request, stop);
            if (!plan.IsOriginal || plan.Items.Count != picked.Length || plan.Files != picked.Length
                || plan.SourceFolder is not { Id.IsKnown: true, Id.OnServer: false } from
                || plan.TargetFolder is not { Id.IsKnown: true, Id.OnServer: false } to
                || from.Id.MayBeSameAs(to.Id) || plan.Warnings.Count != 0) return null;

            for (int n = 0; n < picked.Length; n++)
            {
                stop.ThrowIfCancellationRequested();
                var item = plan.Items[n];
                var entry = source[indexes[n]];
                if (item.Refused != Reason.None || item.Number != n || item.RelativePath != entry.Name
                    || item.Source.Links != 1 || !PreviewFile.Matches(entry, item.Source, null)) return null;
                if (Rows[picked[n]].Difference != Kind.DifferentMainStream)
                {
                    // A newly occupied name requires a fresh preview, never an implicit replacement.
                    if (item.Conflict is not null) return null;
                    continue;
                }
                if (!_different.TryGetValue(picked[n], out var original)
                    || item.Conflict is not { DetailsUnavailable: false, Target.Links: 1, Target.Id.OnServer: false } other
                    || other.ExistingName != entry.Name || item.Source.Id.MayBeSameAs(other.Target.Id)
                    || item.Source != (forward ? original.Left : original.Right)
                    || other.Target != (forward ? original.Right : original.Left)) return null;
            }
            return plan;
        }
    }
}

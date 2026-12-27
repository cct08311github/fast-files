using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>Keep the issuing engine through confirmation. Only the submitted run receives a journal.</summary>
internal sealed class BatchRenameRun : IOperationJournal
{
    private readonly FileOperations _owner;
    private IOperationJournal? _journal;
    private int _submitted;

    internal OperationPlan Plan { get; }

    private BatchRenameRun(Func<IOperationJournal, FileOperations> create, Selection source,
        RenamePair[] names, CancellationToken stop)
    {
        _owner = create(this);
        Plan = _owner.PrepareBatchRename(source, names, stop);
    }

    internal static BatchRenameRun? Prepare(Func<IOperationJournal, FileOperations> create, Listing listing,
        (Choice Choice, RenamePair[] Pairs) picked, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var selection = Selection.FromChoice(listing, picked.Choice, out _);
        return selection is null ? null : new BatchRenameRun(create, selection, picked.Pairs, stop);
    }

    internal OperationResult Execute(OperationPlan plan, Answers answers, IOperationJournal journal,
        IProgress<OperationProgress>? progress, CancellationToken stop)
    {
        if (!ReferenceEquals(Plan, plan) || ReferenceEquals(this, journal) || Interlocked.Exchange(ref _submitted, 1) != 0)
            throw new InvalidOperationException();
        _journal = journal;
        try { return _owner.Execute(Plan, answers, progress, stop); }
        finally { _journal = null; }
    }

    void IOperationJournal.Write(JournalRecord record)
    {
        if (_journal is null || record.Operation != Plan.Id) throw new InvalidOperationException();
        _journal.Write(record);
    }
}

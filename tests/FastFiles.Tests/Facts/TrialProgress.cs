using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using FastFiles.Core.Operations;

namespace FastFiles.Tests.Facts;

// IFileOperationProgressSink in SDK order. All item and name pointers are borrowed, never saved.
[GeneratedComInterface(Options = ComInterfaceOptions.ManagedObjectWrapper)]
[Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2")]
internal partial interface ITrialProgress
{
    [PreserveSig] int StartOperations();
    [PreserveSig] int FinishOperations(int result);
    [PreserveSig] int PreRenameItem(uint flags, nint item, nint name);
    [PreserveSig] int PostRenameItem(uint flags, nint item, nint name, int result, nint created);
    [PreserveSig] int PreMoveItem(uint flags, nint item, nint folder, nint name);
    [PreserveSig] int PostMoveItem(uint flags, nint item, nint folder, nint name, int result, nint created);
    [PreserveSig] int PreCopyItem(uint flags, nint item, nint folder, nint name);
    [PreserveSig] int PostCopyItem(uint flags, nint item, nint folder, nint name, int result, nint created);
    [PreserveSig] int PreDeleteItem(uint flags, nint item);
    [PreserveSig] int PostDeleteItem(uint flags, nint item, int result, nint created);
    [PreserveSig] int PreNewItem(uint flags, nint folder, nint name);
    [PreserveSig] int PostNewItem(uint flags, nint folder, nint name, nint template, uint attributes, int result, nint created);
    [PreserveSig] int UpdateProgress(uint total, uint done);
    [PreserveSig] int ResetTimer();
    [PreserveSig] int PauseTimer();
    [PreserveSig] int ResumeTimer();
}

internal readonly record struct TrialCompletion(int Perform, bool? Aborted, bool WarningDeclined = false);
internal enum TrialCallback { Other, Start, Finish, PreDelete, PostDelete }
internal sealed record TrialRejection(TrialCallback Kind, int? Result);

[GeneratedComClass]
internal sealed partial class TrialProgress(Func<nint, RecycleDecision> before, Func<nint, nint, bool> after)
    : ITrialProgress
{
    private const int Abort = unchecked((int)0x80004004);
    private const uint RecycleIfPossible = 0x80;
    private readonly int _thread = Environment.CurrentManagedThreadId;
    private int _invalid, _unexpectedDelete;
    private enum Step { Queueing, Performing, Started, Deleting }
    private Step _step;
    private bool _submitted, _inside, _retired;
    private RecycleReport _report;
    internal uint? PreFlags { get; private set; }
    internal uint? PostFlags { get; private set; }
    internal int? CallbackFailure { get; private set; }
    private TrialRejection? _firstRejection;
    internal TrialRejection? FirstRejection => Volatile.Read(ref _firstRejection);

    private bool Uninterrupted => !_retired && Volatile.Read(ref _invalid) == 0;
    private bool Ready => Environment.CurrentManagedThreadId == _thread && Uninterrupted
        && !_inside && _report.Finish is null;

    private int Reject(TrialCallback kind = TrialCallback.Other, int? result = null)
    {
        Interlocked.Exchange(ref _invalid, 1);
        Interlocked.CompareExchange(ref _firstRejection, new TrialRejection(kind, result), null);
        return Abort;
    }

    // Registration and DeleteItem queue work. Only PerformOperations may release the sample.
    internal void BeginPerform()
    {
        if (!Ready || _step != Step.Queueing)
        {
            Reject();
            throw new InvalidOperationException();
        }
        _step = Step.Performing;
    }

    // Close acceptance as soon as PerformOperations returns. Read the final evidence only after
    // the aborted query, unregistration and cleanup, which may themselves deliver a late callback.
    internal void Stop() => _retired = true;

    internal RecycleReport Retire()
    {
        Stop();
        return Snapshot();
    }

    private RecycleReport Snapshot() => _report with
    {
        CallbacksInOrder = _step is Step.Started or Step.Deleting && !_inside && _report.Finish.HasValue
            && Volatile.Read(ref _invalid) == 0,
        UnexpectedDeleteWithoutTarget = Volatile.Read(ref _unexpectedDelete) != 0,
    };

    internal RecycleReport Observe(Func<TrialCompletion> submit, Func<RecycleSource> inspect, Action warn)
    {
        if (!Ready || _submitted || _step != Step.Queueing)
        {
            Reject();
            throw new InvalidOperationException();
        }
        _submitted = true;
        TrialCompletion? completion = null;
        RecycleReport report;
        try { completion = submit(); }
        finally
        {
            Stop();
            // Check for a missing sample even after an exception if a callback signalled possible loss.
            // Inspect once, then include any rejected notifications that arrived during inspection.
            var source = completion.HasValue || Snapshot().ReportedDeleteWithoutTarget ? inspect() : RecycleSource.Unknown;
            report = Snapshot() with { Source = source };
            if (completion is { } call)
                report = report with { Perform = call.Perform, Aborted = call.Aborted, WarningDeclined = call.WarningDeclined };
            if (report.Outcome == RecycleOutcome.PossiblePermanentDeletion) warn();
        }
        return report;
    }

    public int StartOperations()
    {
        if (!Ready || _step != Step.Performing) return Reject(TrialCallback.Start);
        _step = Step.Started;
        return 0;
    }

    public int FinishOperations(int result)
    {
        if (!Ready || _step is not (Step.Started or Step.Deleting)) return Reject(TrialCallback.Finish, result);
        _report = _report with { Finish = result };
        return 0;
    }

    public int PreDeleteItem(uint flags, nint item)
    {
        if (!Ready || _step != Step.Started || item == 0) return Reject(TrialCallback.PreDelete);
        _step = Step.Deleting;
        PreFlags = flags;
        _inside = true;
        try
        {
            var decision = (flags & RecycleIfPossible) == 0 ? RecycleDecision.Refused : before(item);
            _report = _report with { Decision = decision };
            return decision == RecycleDecision.Allowed && Uninterrupted ? 0 : Abort;
        }
        catch (Exception error) { CallbackFailure = error.HResult; return Reject(TrialCallback.PreDelete); }
        finally { _inside = false; }
    }

    public int PostDeleteItem(uint flags, nint item, int result, nint created)
    {
        if (!Ready || _step != Step.Deleting || _report.Item.HasValue || item == 0)
        {
            if (result == 0 && created == 0) Interlocked.Exchange(ref _unexpectedDelete, 1);
            return Reject(TrialCallback.PostDelete, result);
        }
        PostFlags = flags;
        _inside = true;
        try
        {
            _report = _report with
            {
                Item = result, Target = created == 0 ? RecycleTarget.None : RecycleTarget.Unverified,
            };
            if (result == 0 && created != 0 && _report.Decision == RecycleDecision.Allowed
                && after(item, created) && Uninterrupted)
                _report = _report with { Target = RecycleTarget.Verified };
            return Uninterrupted ? 0 : Abort;
        }
        catch (Exception error) { CallbackFailure = error.HResult; return Reject(TrialCallback.PostDelete, result); }
        finally { _inside = false; }
    }

    // This test queues exactly one delete. No extra operations or connected items are expected.
    public int PreRenameItem(uint flags, nint item, nint name) => Reject();
    public int PostRenameItem(uint flags, nint item, nint name, int result, nint created) => Reject();
    public int PreMoveItem(uint flags, nint item, nint folder, nint name) => Reject();
    public int PostMoveItem(uint flags, nint item, nint folder, nint name, int result, nint created) => Reject();
    public int PreCopyItem(uint flags, nint item, nint folder, nint name) => Reject();
    public int PostCopyItem(uint flags, nint item, nint folder, nint name, int result, nint created) => Reject();
    public int PreNewItem(uint flags, nint folder, nint name) => Reject();
    public int PostNewItem(uint flags, nint folder, nint name, nint template, uint attributes, int result, nint created)
        => Reject();
    public int UpdateProgress(uint total, uint done) => Ready ? 0 : Reject();
    public int ResetTimer() => Ready ? 0 : Reject();
    public int PauseTimer() => Ready ? 0 : Reject();
    public int ResumeTimer() => Ready ? 0 : Reject();
}

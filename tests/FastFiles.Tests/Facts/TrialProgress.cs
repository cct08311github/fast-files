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

[GeneratedComClass]
internal sealed partial class TrialProgress(Func<nint, RecycleDecision> before, Func<nint, nint, bool> after)
    : ITrialProgress
{
    private const int Abort = unchecked((int)0x80004004);
    private const uint RecycleIfPossible = 0x80;
    private readonly int _thread = Environment.CurrentManagedThreadId;
    private int _invalid;
    private bool _started, _pre, _inside, _retired;
    private RecycleReport _report;

    private bool Ready => Environment.CurrentManagedThreadId == _thread && Volatile.Read(ref _invalid) == 0
        && !_retired && !_inside && _report.Finish is null;

    private int Reject()
    {
        Interlocked.Exchange(ref _invalid, 1);
        return Abort;
    }

    internal RecycleReport Retire()
    {
        _retired = true;
        return _report with
        {
            CallbacksInOrder = _started && !_inside && _report.Finish.HasValue && Volatile.Read(ref _invalid) == 0,
        };
    }

    public int StartOperations()
    {
        if (!Ready || _started) return Reject();
        _started = true;
        return 0;
    }

    public int FinishOperations(int result)
    {
        if (!Ready || !_started) return Reject();
        _report = _report with { Finish = result };
        return 0;
    }

    public int PreDeleteItem(uint flags, nint item)
    {
        if (!Ready || !_started || _pre || item == 0) return Reject();
        _pre = _inside = true;
        try
        {
            var decision = (flags & RecycleIfPossible) == 0 ? RecycleDecision.Refused : before(item);
            _report = _report with { Decision = decision };
            return decision == RecycleDecision.Allowed && Volatile.Read(ref _invalid) == 0 && !_retired ? 0 : Abort;
        }
        catch (Exception) { return Reject(); }
        finally { _inside = false; }
    }

    public int PostDeleteItem(uint flags, nint item, int result, nint created)
    {
        if (!Ready || !_pre || _report.Item.HasValue || item == 0) return Reject();
        _inside = true;
        try
        {
            _report = _report with
            {
                Item = result, Target = created == 0 ? RecycleTarget.None : RecycleTarget.Unverified,
            };
            if (result == 0 && created != 0 && _report.Decision == RecycleDecision.Allowed && after(item, created))
                _report = _report with { Target = RecycleTarget.Verified };
            return Volatile.Read(ref _invalid) == 0 ? 0 : Abort;
        }
        catch (Exception) { return Reject(); }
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

namespace FastFiles.Core.Operations;

/// <summary>
/// One ordered stream of reports, including a cancellation while a system call is silent. Cancellation is
/// terminal. A listener can itself ask to stop, so finish delivering that report before sending the last one.
/// </summary>
internal sealed class OperationReports : IDisposable
{
    private readonly Lock _gate = new();
    private readonly IProgress<OperationProgress>? _listener;
    private readonly TimeProvider _clock;
    private readonly CancellationToken _stop;
    private readonly CancellationTokenRegistration _registration;
    private OperationProgress _last;
    private bool _sending, _cancelled;

    public OperationReports(IProgress<OperationProgress>? listener, TimeProvider clock, CancellationToken stop,
        OperationProgress initial = default)
    {
        (_listener, _clock, _stop, _last) = (listener, clock, stop, initial);
        if (listener is not null && stop.CanBeCanceled) _registration = stop.Register(Cancel);
    }

    public void Report(OperationProgress value)
    {
        if (_listener is null) return;
        lock (_gate)
        {
            if (_cancelled) return;
            if (!_stop.IsCancellationRequested) Send(_last = value);
        }
        // A callback that could not enter left delivery to this thread. Test after unlocking so a cancellation
        // cannot fall between the test and the unlock.
        if (_stop.IsCancellationRequested) Cancel();
    }

    private void Cancel()
    {
        // The listener might itself wait for the cancelling thread. Never block that thread behind a report.
        if (!_gate.TryEnter()) return;
        try
        {
            if (_cancelled || _sending) return;
            _cancelled = true;
            Send(_last with { Phase = OperationPhase.Cancelling });
        }
        finally { _gate.Exit(); }
    }

    private void Send(OperationProgress value)
    {
        _sending = true;
        try { _listener!.Report(value with { HeardAt = _clock.GetTimestamp() }); }
        catch (Exception) { } // A window that cannot receive progress does not decide the outcome.
        finally { _sending = false; }
    }

    public void Dispose()
    {
        // Unregistering can remove a callback that was queued but had not run yet.
        _registration.Dispose();
        if (_listener is not null && _stop.IsCancellationRequested) Cancel();
    }
}

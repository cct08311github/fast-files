using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace FastFiles.Core;

/// <summary>
/// Installed by the window program only. Ordinary reports cannot block a window or a file operation on disk.
/// A terminating thread writes its own report immediately, without waiting for the ordinary reports.
/// </summary>
public sealed class DiagnosticEvents(Func<DiagnosticLog> open)
{
    private DiagnosticLog? _log;
    private int _queued;
    private volatile DiagnosticStage _stage = DiagnosticStage.Startup;
    [ThreadStatic] private static bool _reporting;

    public DiagnosticStage Stage { get => _stage; set => _stage = value; }

    // Return normally and let the runtime decide what happens to the exception.
    public void Unhandled(object? sender, UnhandledExceptionEventArgs args) =>
        Write(Stage, args.ExceptionObject as Exception, null, args.IsTerminating);

    public void Unobserved(object? sender, UnobservedTaskExceptionEventArgs args) =>
        Report(DiagnosticStage.Background, args.Exception.InnerException ?? args.Exception);

    /// <summary>Bound the queue as well as the files. A shutting down process may miss a queued report.</summary>
    public void Report(DiagnosticStage stage, Exception? error = null, int? code = null, [CallerLineNumber] int line = 0)
    {
        if (_reporting) return;
        var last = Marshal.GetLastPInvokeError();
        var submitted = false;
        try
        {
            if (Interlocked.Increment(ref _queued) > 8) return;
            submitted = ThreadPool.UnsafeQueueUserWorkItem(static item =>
            {
                try { item.owner.Write(item.stage, item.error, item.code, false, item.line); }
                finally { Interlocked.Decrement(ref item.owner._queued); }
            }, (owner: this, stage, error, code, line), preferLocal: false);
        }
        catch (Exception) { }
        finally
        {
            if (!submitted) Interlocked.Decrement(ref _queued);
            Marshal.SetLastPInvokeError(last);
        }
    }

    private void Write(DiagnosticStage stage, Exception? error, int? code, bool crash, [CallerLineNumber] int line = 0)
    {
        if (_reporting) return;
        var last = Marshal.GetLastPInvokeError();
        _reporting = true;
        try
        {
            // No lock: a crash may interrupt a thread that is still finding the profile folder.
            var log = Volatile.Read(ref _log);
            if (log is null)
            {
                var candidate = open();
                log = Interlocked.CompareExchange(ref _log, candidate, null) ?? candidate;
            }
            log.TryWrite(stage, error, code, crash, line);
        }
        catch (Exception) { } // Failure to locate the data folder must not escape either.
        finally
        {
            _reporting = false;
            Marshal.SetLastPInvokeError(last);
        }
    }
}

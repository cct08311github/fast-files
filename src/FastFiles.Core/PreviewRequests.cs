using FastFiles.Core.Operations;

namespace FastFiles.Core;

/// <summary>A choice from one immutable reading. A refusal carries no file.</summary>
public readonly record struct PreviewTarget(Listing Listing, FileEntry? File, string? Problem);

/// <summary>
/// One reader shared by the window's quick view and F3. Start and Stop run on the window thread.
/// A blocked disk can hold one worker, but never the window, and cannot announce an old result.
/// </summary>
public sealed class PreviewRequests
{
    private readonly SemaphoreSlim _slot = new(1, 1);
    private CancellationTokenSource? _pending;
    internal delegate PreviewPage ReadPage(Listing listing, FileEntry file, long offset, ItemStamp? stamp, CancellationToken stop);
    private readonly ReadPage _read;
    private readonly TimeProvider _clock;

    public DiagnosticEvents? Reports { get; init; }

    public PreviewRequests() : this(PreviewFile.Read, TimeProvider.System) { }

    internal PreviewRequests(ReadPage read, TimeProvider clock) => (_read, _clock) = (read, clock);

    /// <summary>Invalidate the result before waking any continuations.</summary>
    public void Stop()
    {
        var earlier = _pending;
        _pending = null;
        earlier?.Cancel();
    }

    public async Task Start(PreviewTarget target, long offset, ItemStamp? first, bool follow,
        Func<bool> current, Action<PreviewPage> show)
    {
        Stop();
        using var request = new CancellationTokenSource();
        _pending = request;
        var stop = request.Token;
        bool Current() => _pending == request && current() && !stop.IsCancellationRequested;
        try
        {
            PreviewPage page;
            Exception? failure = null;
            var timedOut = false;
            if (target.File is not { } file || target.Problem is not null)
                page = PreviewPage.Failed(target.Problem ?? PreviewFile.Unavailable);
            else
            {
                if (follow) await Task.Delay(TimeSpan.FromMilliseconds(300), _clock, stop);
                if (!Current()) return;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10), _clock);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop, timeout.Token);
                var token = limit.Token;
                try
                {
                    await _slot.WaitAsync(token);
                    Task<PreviewPage>? work = null;
                    try
                    {
                        if (!Current()) return;
                        // At most one read per slot. Isolate per-thread placeholder settings if restoration fails.
                        work = Task.Factory.StartNew(Read, CancellationToken.None,
                            TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    }
                    finally { if (work is null) _slot.Release(); }

                    // Once scheduled, only the worker can release the slot, even if the window stops waiting.
                    PreviewPage Read()
                    {
                        try
                        {
                            token.ThrowIfCancellationRequested();
                            return _read(target.Listing, file, offset, first, token);
                        }
                        catch (Exception e)
                        {
                            failure = e;
                            return PreviewPage.Failed(PreviewFile.Unavailable);
                        }
                        finally { _slot.Release(); }
                    }
                    page = await work.WaitAsync(token);
                    token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !stop.IsCancellationRequested)
                {
                    timedOut = true;
                    page = PreviewPage.Failed("等候讀取逾時，請稍後再試。");
                }
            }
            if (Current())
            {
                if (timedOut) Reports?.Report(DiagnosticStage.Preview, new TimeoutException());
                else if (target.File is not null && target.Problem is null && page.Problem == PreviewFile.Unavailable)
                    Reports?.Report(DiagnosticStage.Preview, failure);
                show(page);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { if (_pending == request) _pending = null; }
    }
}

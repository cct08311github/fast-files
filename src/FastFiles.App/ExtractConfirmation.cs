using System.Runtime.ExceptionServices;

namespace FastFiles.App;

/// <summary>Only a positive answer can start extraction. Declining the second question allows another try.</summary>
internal sealed class ExtractConfirmation
{
    private bool _asking, _done;
    private ExceptionDispatchInfo? _failure;

    internal async Task Proceed(bool refused, Func<Task<bool>>? askAgain, Action<bool> close)
    {
        if (refused || _asking || _done) return;
        _asking = true;
        try
        {
            if (askAgain is not null && !await askAgain()) return;
            _done = true;
            close(true);
        }
        catch (Exception error)
        {
            _done = true;
            _failure = ExceptionDispatchInfo.Capture(error);
            try { close(false); }
            catch (Exception closeError)
            {
                // The click does not await us. Return both errors, in order, through Result when the dialog ends.
                _failure = ExceptionDispatchInfo.Capture(new AggregateException(error, closeError));
            }
        }
        finally { _asking = false; }
    }

    internal bool Result(bool confirmed)
    {
        _failure?.Throw();
        return _done && confirmed;
    }
}

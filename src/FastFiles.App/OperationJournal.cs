using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>One worker, one run. Even opening the journal is part of the first mandatory write.</summary>
internal sealed class OperationJournal(Func<FileJournal> open, DiagnosticEvents? reports) : IOperationJournal, IDisposable
{
    private readonly Lazy<FileJournal> _file = new(open);
    private bool _disposed;

    public void Write(JournalRecord record)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Opening and writing errors must reach TryLog, which prevents the next change.
        _file.Value.Write(record);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (!_file.IsValueCreated) return;
        // Each successful record was already flushed to disk. A close error must not hide the result.
        try { _file.Value.Dispose(); }
        catch (Exception error) { reports?.Report(DiagnosticStage.Journal, error); }
    }
}

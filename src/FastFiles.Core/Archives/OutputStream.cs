using FastFiles.Core.Operations;

namespace FastFiles.Core.Archives;

/// <summary>
/// A new held file as a stream that is written and sought in, never read. After a write has failed, or once it is
/// abandoned, nothing more reaches the file, so that whatever writes to it can still be closed.
/// </summary>
internal sealed class OutputStream(IFileSystem files, IHeld file) : Stream
{
    private long position, length;
    private bool abandoned;

    /// <summary>The first write that failed.</summary>
    public FsError? Failure { get; private set; }

    public void Abandon() => abandoned = true;

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (!abandoned && !buffer.IsEmpty)
        {
            var error = files.Write(file, position, buffer);
            if (!error.Ok)
            {
                (abandoned, Failure) = (true, error);
                throw new ArchiveIoException(error);
            }
        }
        position += buffer.Length;
        length = Math.Max(length, position);
    }

    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => position + offset,
        _ => length + offset,
    };

    public override long Position
    {
        get => position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            position = value;
        }
    }

    public override long Length => length;
    public override bool CanRead => false;
    public override bool CanSeek => true;
    public override bool CanWrite => true;
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

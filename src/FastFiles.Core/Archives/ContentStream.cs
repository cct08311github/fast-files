using FastFiles.Core.Operations;

namespace FastFiles.Core.Archives;

/// <summary>The archive itself could not be read, which says nothing about what is in it.</summary>
internal sealed class ArchiveIoException(FsError error) : IOException($"ZIP: {error.Kind} ({error.Code})")
{
    public FsError Error => error;
}

/// <summary>The content of a held file as a stream that seeks. Disposing it closes the content.</summary>
internal sealed class ContentStream(IContent content, long length) : Stream
{
    private long position;

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var left = length - position;
        if (left <= 0 || buffer.IsEmpty) return 0;
        var most = (int)Math.Min(buffer.Length, left);
        var error = content.Read(position, buffer[..most], out var read);
        if (!error.Ok) throw new ArchiveIoException(error);
        // The file is held against writing, so an early end is a read that failed.
        if (read <= 0 || read > most) throw new ArchiveIoException(new(FsKind.Other));
        position += read;
        return read;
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
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) content.Dispose();
        base.Dispose(disposing);
    }
}

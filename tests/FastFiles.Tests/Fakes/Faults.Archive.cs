using FastFiles.Core.Operations;

namespace FastFiles.Tests.Fakes;

internal sealed partial class Faulty
{
    public FsError CreateFile(IHeld folder, string name, out IHeld? made) =>
        Do(nameof(CreateFile), () => (files.CreateFile(folder, name, out var h), h), out made);

    public FsError Write(IHeld file, long at, ReadOnlySpan<byte> bytes)
    {
        // As Do, which a span cannot go through.
        var owner = CountWith ?? this;
        var (make, instead, crash) = owner.Enter(nameof(Write));
        var done = make ? files.Write(file, at, bytes) : default;
        return owner.Leave(done, instead, crash);
    }

    public FsError WriteStream(IHeld file, string stream, ReadOnlySpan<byte> bytes)
    {
        var owner = CountWith ?? this;
        var (make, instead, crash) = owner.Enter(nameof(WriteStream));
        var done = make ? files.WriteStream(file, stream, bytes) : default;
        return owner.Leave(done, instead, crash);
    }

    public FsError FreeSpace(IHeld folder, out long bytes)
    {
        var got = 0L;
        var error = Do(nameof(FreeSpace), () => files.FreeSpace(folder, out got));
        bytes = error.Ok ? got : 0;
        return error;
    }
}

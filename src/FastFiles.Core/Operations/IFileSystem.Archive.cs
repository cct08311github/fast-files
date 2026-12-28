namespace FastFiles.Core.Operations;

/// <summary>What making and reading archives needs of the files.</summary>
internal partial interface IFileSystem
{
    /// <summary>
    /// Makes a new empty file, never taking one that is there. The handle may write, set, rename and delete; while it is
    /// open others may only read.
    /// </summary>
    FsError CreateFile(IHeld folder, string name, out IHeld? made);

    /// <summary>Success only when all of it is written.</summary>
    FsError Write(IHeld file, long at, ReadOnlySpan<byte> bytes);

    /// <summary>
    /// Makes a new named stream (":name:$DATA") on the held file and writes it. A stream that is there is never taken:
    /// that is <see cref="FsKind.NameTaken"/>.
    /// </summary>
    FsError WriteStream(IHeld file, string stream, ReadOnlySpan<byte> bytes);

    /// <summary>The bytes of the volume that the current user may still use, quotas considered.</summary>
    FsError FreeSpace(IHeld folder, out long bytes);
}

namespace FastFiles.Core.Operations;

// A file system limited to dropped or renamed folders never makes content.
internal sealed partial class WindowsFileSystem
{
    public FsError CreateFile(IHeld folder, string name, out IHeld? made)
    {
        made = null;
        if (_folders is not null) return new(FsKind.AccessDenied);
        const uint access = Native.FileWriteData | Native.FileWriteAttributes | Native.FileReadAttributes | Native.Delete;
        var status = WindowsFiles.Open(Of(folder), name, access, Native.ShareRead, out var handle, Native.FileCreate,
            Native.NonDirectoryFile, refuseReparse: true);
        // A folder that has the name answers "is a directory" instead of "name collision".
        const uint fileIsADirectory = 0xC000_00BA;
        if (status == fileIsADirectory) return new(FsKind.NameTaken, unchecked((int)status));
        return Give(status, handle, out made, access, Native.ShareRead);
    }

    public FsError Write(IHeld file, long at, ReadOnlySpan<byte> bytes) =>
        _folders is not null || file is Held { Transferring: true }
            ? new(FsKind.AccessDenied) : WindowsFiles.Write(Of(file), at, bytes);

    public FsError WriteStream(IHeld file, string stream, ReadOnlySpan<byte> bytes)
    {
        // Opening a new named stream has its own access check. Do not use a read handle as a writer.
        if (_folders is not null || file is not Held { Transferring: false } held || !held.HeldFor(Use.Finish))
            return new(FsKind.AccessDenied);
        var status = WindowsFiles.CreateStream(Of(file), stream, out var content);
        using (content) return NtStatus.Ok(status) ? WindowsFiles.Write(content, 0, bytes) : FsError.OfStatus(status);
    }

    public FsError FreeSpace(IHeld folder, out long bytes)
    {
        bytes = 0;
        return _folders is not null
            ? new(FsKind.AccessDenied) : FsError.OfStatus(WindowsFiles.FreeSpace(Of(folder), out bytes));
    }
}

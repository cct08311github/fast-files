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

    // An empty write makes no system call and a new named stream has its own access check.
    // Both still require the same exclusive writer as a nonempty write.
    private bool CanWriteArchive(IHeld file) =>
        _folders is null && file is Held { Transferring: false } held && held.HeldFor(Use.Finish);

    public FsError Write(IHeld file, long at, ReadOnlySpan<byte> bytes) =>
        CanWriteArchive(file) ? WindowsFiles.Write(Of(file), at, bytes) : new(FsKind.AccessDenied);

    public FsError WriteStream(IHeld file, string stream, ReadOnlySpan<byte> bytes)
    {
        if (!CanWriteArchive(file)) return new(FsKind.AccessDenied);
        var status = WindowsFiles.CreateStream(Of(file), stream, out var content);
        using (content)
        {
            if (!NtStatus.Ok(status)) return FsError.OfStatus(status);
            var written = WindowsFiles.Write(content, 0, bytes);
            // The named stream has its own handle. Report any delayed error while we still hold it.
            return written.Ok ? FsError.OfWin32(WindowsFiles.Flush(content)) : written;
        }
    }

    public FsError FreeSpace(IHeld folder, out long bytes)
    {
        bytes = 0;
        return _folders is not null
            ? new(FsKind.AccessDenied) : FsError.OfStatus(WindowsFiles.FreeSpace(Of(folder), out bytes));
    }
}

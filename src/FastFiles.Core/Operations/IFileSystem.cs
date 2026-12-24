namespace FastFiles.Core.Operations;

/// <summary>What went wrong, as far as the operations tell it apart.</summary>
internal enum FsKind
{
    None, NotFound, NameTaken, InUse, AccessDenied, DiskFull, ConnectionLost, OtherVolume, NameInvalid, NotEmpty,
    Cancelled, Other,
}

/// <summary>The kind of an error with the number of Windows, which the result keeps.</summary>
internal readonly record struct FsError(FsKind Kind, int Code = 0)
{
    public bool Ok => Kind == FsKind.None;
}

/// <summary>What an item is opened for. Each has its own rights and says what others may do meanwhile.</summary>
internal enum Use
{
    /// <summary>Only to see it. Gets in the way of nobody.</summary>
    Look,
    /// <summary>To rename, move or delete a file or a link. Nobody may write to it or take it away meanwhile.</summary>
    ChangeFile,
    /// <summary>The same for a folder, into which others may still write.</summary>
    ChangeFolder,
    /// <summary>To copy a file that nobody is writing: nobody can start to, or rename or delete it.</summary>
    Read,
    /// <summary>To copy a file that another program has open for writing. It can change, which is checked afterwards.</summary>
    ReadShared,
    /// <summary>To change attributes, which also a read-only file allows.</summary>
    Attributes,
    /// <summary>To finish a new copy: write through, set, flush, rename or delete, with nobody else writing.</summary>
    Finish,
}

/// <summary>A named stream of a file, such as the internet mark, without the content of the file itself.</summary>
internal readonly record struct NamedStream(string Name, long Size);

/// <summary>Told what a running copy does. False stops the copy, and what it made is removed.</summary>
internal interface ICopyWatch
{
    /// <summary>
    /// Both files are open and nothing is copied yet: what the source is, which file the new one is, and where it is by
    /// the path of its handle. Told once, for the first stream.
    /// </summary>
    bool Started(ItemStamp source, ItemStamp copy, string copyPath);

    /// <summary>
    /// A further stream starts. Its handles need not let anything be read, so the source is null when it did not say;
    /// it is compared again at the end.
    /// </summary>
    bool StreamStarted(ItemStamp? source);

    bool Progress(long bytes);
}

/// <summary>An open item. It stays that item, whatever happens to its name.</summary>
internal interface IHeld : IDisposable;

/// <summary>The content of a file or of one of its streams, read from first to last.</summary>
internal interface IContent : IDisposable
{
    /// <summary>Reads on. 0 bytes at the end.</summary>
    FsError Read(Span<byte> into, out int read);
}

/// <summary>
/// Everything the operations do to files, by held folders and single names. A link is always opened itself. Nothing
/// throws for what Windows refuses; the error is returned.
/// </summary>
internal interface IFileSystem
{
    /// <summary>Opens the folder of a path and keeps it from being renamed or removed.</summary>
    FsError HoldFolder(string path, out IHeld? folder);

    FsError Open(IHeld folder, string name, Use use, out IHeld? item);

    /// <summary>Makes a new folder, never taking one that is there.</summary>
    FsError CreateFolder(IHeld folder, string name, out IHeld? made);

    FsError Stamp(IHeld item, out ItemStamp? stamp);

    /// <summary>The path of the held item as it is now.</summary>
    FsError FinalPath(IHeld item, out string path);

    /// <summary>Renames within its folder, or moves into a held folder. Never replaces anything.</summary>
    FsError Rename(IHeld item, IHeld? targetFolder, string name);

    /// <summary>Deletes the held item; a folder only when it is empty.</summary>
    FsError Delete(IHeld item);

    /// <summary>Looks at a folder by its path, holding nothing and getting in the way of nobody.</summary>
    FsError LookAt(string path, out ItemStamp? stamp);

    /// <summary>Who may do what with the held item. Null when it cannot be read or not all of it is understood.</summary>
    AccessList? ReadAccess(IHeld item);

    /// <summary>The account that new items are made by, as the SID in an access list is written. Null when not known.</summary>
    string? CurrentUser();

    /// <summary>
    /// Makes an empty file that goes away when it is closed, also when the program ends. While it is there the folder
    /// is not empty, so nobody can turn it into a junction.
    /// </summary>
    FsError CreateAnchor(IHeld folder, string name, out IHeld? anchor);

    /// <summary>Copies a file of a held folder to a new name in another. Never takes a name that is there.</summary>
    FsError Copy(IHeld sourceFolder, string sourceName, IHeld targetFolder, string targetName, ICopyWatch watch);

    /// <summary>
    /// Opens a held file once more, by its handle and not by a name, to read its content ("") or one of its streams
    /// (":name:$DATA"). Past the cache the bytes come from where the file is, and every buffer that is read into must
    /// begin and be long in multiples of the sector size.
    /// </summary>
    FsError OpenContent(IHeld file, string stream, bool pastCache, out IContent? content);

    FsError Streams(IHeld item, out IReadOnlyList<NamedStream> streams);

    FsError KeepsStreams(IHeld folder, out bool keeps);

    /// <summary>Sets the attributes and, unless it is 0, the time of the last change of the content.</summary>
    FsError SetBasic(IHeld item, FileAttributes attributes, long modified);

    /// <summary>Returns when the content is on the disk.</summary>
    FsError Flush(IHeld item);
}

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
}

/// <summary>An open item. It stays that item, whatever happens to its name.</summary>
internal interface IHeld : IDisposable;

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
}

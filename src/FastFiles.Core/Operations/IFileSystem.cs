namespace FastFiles.Core.Operations;

/// <summary>What went wrong, as far as the operations tell it apart.</summary>
internal static class FinalPaths
{
    /// <summary>
    /// The paths of two handles, both read with the same flags, so that they can be compared: a server may refuse the
    /// normalised name for one of the two only. Each set of flags is tried in turn. Returns an error, 0 for success.
    /// </summary>
    public static int Alike<T>(T first, T second, ReadOnlySpan<uint> flags, Func<T, uint, (int Error, string Path)> read,
        out string one, out string other)
    {
        var error = 0;
        foreach (var way in flags)
        {
            (error, one) = read(first, way);
            if (error != 0) { other = ""; continue; }
            (error, other) = read(second, way);
            if (error == 0) return 0;
        }
        one = other = "";
        return error;
    }
}

internal enum FsKind
{
    None, NotFound, NameTaken, InUse, AccessDenied, DiskFull, ConnectionLost, OtherVolume, NameInvalid, NotEmpty,
    Cancelled, Other, ProofLost,
}

/// <summary>The kind of an error with the number of Windows, which the result keeps.</summary>
internal readonly record struct FsError(FsKind Kind, int Code = 0)
{
    /// <summary>What a status of NtCreateFile and NtSetInformationFile means.</summary>
    public static FsError OfStatus(uint status) => new(status switch
    {
        _ when NtStatus.Ok(status) => FsKind.None,
        NtStatus.ObjectNameNotFound or 0xC000_003A or NtStatus.DeletePending => FsKind.NotFound, // 3A: path not found
        NtStatus.ObjectNameCollision => FsKind.NameTaken,
        NtStatus.SharingViolation => FsKind.InUse,
        NtStatus.AccessDenied or NtStatus.CannotDelete => FsKind.AccessDenied,
        NtStatus.NotSameDevice => FsKind.OtherVolume,
        NtStatus.ObjectNameInvalid => FsKind.NameInvalid,
        NtStatus.DirectoryNotEmpty => FsKind.NotEmpty,
        0xC000_007F => FsKind.DiskFull,
        // The server or the way to it is gone: time-out, network error, name deleted, session ended or expired,
        // connection reset, aborted or disconnected, path, name, network or host not reachable.
        0xC000_00B5 or 0xC000_00C4 or 0xC000_00C9 or 0xC000_009D or 0xC000_0203 or 0xC000_020C or 0xC000_023C
            or 0xC000_035C or 0xC000_020D or 0xC000_0241 or 0xC000_013B or 0xC000_013C or 0xC000_00BE
            or 0xC000_00CC or 0xC000_023D or 0xC000_023E or 0xC000_023F or 0xC000_0236 => FsKind.ConnectionLost,
        _ => FsKind.Other,
    }, unchecked((int)status));

    /// <summary>What an error of Windows means.</summary>
    public static FsError OfWin32(int error) => new(error switch
    {
        0 => FsKind.None,
        2 or 3 => FsKind.NotFound,
        80 or 183 => FsKind.NameTaken,
        32 or 33 => FsKind.InUse,
        5 => FsKind.AccessDenied,
        39 or 112 => FsKind.DiskFull,
        51 or 53 or 54 or 55 or 59 or 64 or 67 or 121 or 1167 or 1225 or 1229 or 1231 or 1232 or 1233 or 1234
            or 1236 => FsKind.ConnectionLost,
        17 => FsKind.OtherVolume,
        123 => FsKind.NameInvalid,
        145 => FsKind.NotEmpty,
        1235 => FsKind.Cancelled,
        _ => FsKind.Other,
    }, error);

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
    /// <summary>List one folder while a separate handle protects it against removal and renaming.</summary>
    ListFolder,
    /// <summary>To copy a file that nobody is writing: nobody can start to, or rename or delete it.</summary>
    Read,
    /// <summary>To copy a file that another program has open for writing. It can change, which is checked afterwards.</summary>
    ReadShared,
    /// <summary>To change attributes, which also a read-only file allows.</summary>
    Attributes,
    /// <summary>To change a temporary file's attributes without letting it move or be written to.</summary>
    TempAttributes,
    /// <summary>To finish a new copy: write through, set, flush, rename or delete, with nobody else writing.</summary>
    Finish,
    /// <summary>Read the file and its access list, holding the right to rename it and sharing only reads.</summary>
    ReadForMove,
}

/// <summary>A named stream of a file, such as the internet mark, without the content of the file itself.</summary>
internal readonly record struct NamedStream(string Name, long Size);

/// <summary>Told what a running copy does. False stops the copy, and what it made is removed.</summary>
internal interface ICopyWatch
{
    /// <summary>
    /// Both files are open and nothing is copied yet: what the source is, which file the new one is, and where it and the
    /// held target folder are by the paths of their handles, both read the same way. Told once, for the first stream.
    /// </summary>
    bool Started(ItemStamp source, ItemStamp copy, string copyPath, string folderPath, IHeld borrowedCopy);

    bool Cancelling { get; }

    /// <summary>
    /// A further stream starts. Its handles need not let anything be read, so the source is null when it did not say;
    /// it is compared again at the end.
    /// </summary>
    bool StreamStarted(ItemStamp? source);

    bool Progress(long bytes);
}

/// <summary>An open item. It stays that item, whatever happens to its name.</summary>
internal interface IHeld : IDisposable
{
    /// <summary>Still open for data, sharing only reads. An attributes-only handle cannot exclude writers.</summary>
    bool KeepsWritersOut { get; }

    /// <summary>Open to write data. With <see cref="KeepsWritersOut"/> on two handles, they are two different files.</summary>
    bool CanWrite { get; }
}

/// <summary>The content of a file or of one of its streams.</summary>
internal interface IContent : IDisposable
{
    /// <summary>Ask this handle itself. A stream with the same name and length may still be listed after a disconnect.</summary>
    FsError CheckHandle(out long size);

    /// <summary>Reads from a place. It may give less than asked; 0 bytes at the end.</summary>
    FsError Read(long at, Span<byte> into, out int read);
}

/// <summary>What a name in a held folder leads to, as far as it could be asked.</summary>
internal enum NamePresence
{
    /// <summary>The question failed, so nothing is known.</summary>
    Unknown,
    /// <summary>Windows said that there is no such name.</summary>
    Absent,
    /// <summary>The file was deleted and goes when its last handle closes. It is not gone yet.</summary>
    DeletePending,
    Present,
}

/// <summary>
/// Everything the operations do to files, by held folders and single names. A link is always opened itself. Nothing
/// throws for what Windows refuses; the error is returned.
/// </summary>
internal partial interface IFileSystem
{
    /// <summary>Run synchronously in one verified local directory. Never fall back to opening an unchecked path.</summary>
    T? WithRenameFolder<T>(string path, CancellationToken stop, Func<IFileSystem, T> use, out bool restored) where T : class;

    /// <summary>Read the held directory to its end once, checking only names reserved for this batch.</summary>
    bool ScanRenameNames(IHeld folder, RenameNames names, CancellationToken stop);

    /// <summary>Opens the folder of a path and keeps it from being renamed or removed.</summary>
    FsError HoldFolder(string path, out IHeld? folder);

    FsError Open(IHeld folder, string name, Use use, out IHeld? item);

    /// <summary>Open the very same object with new rights. Never look it up by name.</summary>
    FsError Reopen(IHeld original, Use use, out IHeld? item);

    /// <summary>Makes a new folder, never taking one that is there.</summary>
    FsError CreateFolder(IHeld folder, string name, out IHeld? made);

    FsError Stamp(IHeld item, out ItemStamp? stamp);

    /// <summary>The path of the held item as it is now.</summary>
    FsError FinalPath(IHeld item, out string path);

    /// <summary>Exact current spelling. Never accept a fallback to the name used when opening it.</summary>
    FsError NormalizedPath(IHeld item, out string path);

    /// <summary>Renames within its folder, or moves into a held folder. Never replaces anything.</summary>
    FsError Rename(IHeld item, IHeld? targetFolder, string name);

    /// <summary>
    /// Renames a finished copy within its folder over the file that has the name, with POSIX semantics when
    /// <paramref name="posix"/> is set, which only local ReFS needs. A handle to that file that does not share delete
    /// stops either rename. An error does not always mean nothing happened.
    /// </summary>
    FsError Replace(IHeld copy, string name, bool posix);

    /// <summary>Deletes the held item; a folder only when it is empty.</summary>
    FsError Delete(IHeld item);

    /// <summary>Ask about one exact name. A delete that is pending is told apart from a name that is free.</summary>
    NamePresence Presence(IHeld folder, string name, out FsError error);

    /// <summary>Whether the volume of the folder keeps access lists.</summary>
    FsError KeepsPermissions(IHeld folder, out bool keeps);

    /// <summary>List the held folder from the beginning. Success requires an explicit end with no children.</summary>
    FsError CheckEmpty(IHeld folder);

    /// <summary>Remove each exact name from an ordinal set once. Require an explicit end with no names left.</summary>
    FsError CheckNames(IHeld folder, HashSet<string> remaining, CancellationToken stop);

    /// <summary>Looks at a folder by its path, holding nothing and getting in the way of nobody.</summary>
    FsError LookAt(string path, out ItemStamp? stamp);

    /// <summary>Who may do what with the held item. Null when it cannot be read or not all of it is understood.</summary>
    AccessList? ReadAccess(IHeld item);

    /// <summary>
    /// Compare the ordered DACL and its protection against inheritance. The caller must have verified the old
    /// destination (ReadForMove) and the temporary file (Finish) against the plan and first copy callback.
    /// Only when requested, try to correct a difference on the copy and verify again. Never change the original.
    /// An error after an attempt can still mean the temporary DACL was changed. Do not publish that copy.
    /// </summary>
    FsError MatchPermissions(IHeld original, IHeld copy, bool apply);

    /// <summary>
    /// Lets only the owner of a new copy at it, before it has content: it is made in a folder whose list may let more
    /// people in than the list of the file that it will replace. Read the list back and probe for rename and removal.
    /// On failure try to restore the previous list only on the same, still empty copy with the expected private list.
    /// AccessDenied permits the caller to check for an exact match only if opening for WRITE_DAC was denied or the
    /// previous list was verified after a denied write or probe. A read failure always stops the copy.
    /// </summary>
    FsError MakePrivate(IHeld copy);

    /// <summary>The access list of the held item byte for byte, with whether it is protected.</summary>
    FsError ReadExactAccess(IHeld item, out FileDacl? list);

    /// <summary>Who makes new items, as the SIDs in an access list are written. Null when not known.</summary>
    Account? CurrentUser();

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
    /// begin and be long in multiples of the sector size, as must the place read from. With
    /// <paramref name="noWriters"/> nobody can write to that stream while it is open, and it is refused as in use when
    /// somebody has it open to write.
    /// </summary>
    FsError OpenContent(IHeld file, string stream, bool pastCache, bool noWriters, out IContent? content);

    /// <summary>The name of the file system an item is on, such as "NTFS" or "exFAT".</summary>
    FsError FileSystem(IHeld item, out string name);

    FsError Streams(IHeld item, out IReadOnlyList<NamedStream> streams);

    FsError KeepsStreams(IHeld folder, out bool keeps);

    /// <summary>Sets attributes and optional modification and creation times. Zero leaves a time alone.</summary>
    FsError SetBasic(IHeld item, FileAttributes attributes, long modified, long created = 0);

    /// <summary>Returns when the content is on the disk.</summary>
    FsError Flush(IHeld item);
}

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.Core.Operations;

/// <summary>The NTSTATUS values that this program tells apart.</summary>
internal static class NtStatus
{
    public const uint Success = 0, InvalidInfoClass = 0xC000_0003, InvalidParameter = 0xC000_000D,
        AccessDenied = 0xC000_0022, ObjectNameInvalid = 0xC000_0033, ObjectNameNotFound = 0xC000_0034,
        ObjectNameCollision = 0xC000_0035, SharingViolation = 0xC000_0043, DeletePending = 0xC000_0056,
        NotSupported = 0xC000_00BB, NotSameDevice = 0xC000_00D4, DirectoryNotEmpty = 0xC000_0101,
        CannotDelete = 0xC000_0121, ReparsePointEncountered = 0xC000_050B;

    public static bool Ok(uint status) => (int)status >= 0;
}

internal enum RenameMode
{
    /// <summary>Fails when the name is taken.</summary>
    KeepExisting,
    /// <summary>Replaces a file that nobody has open. Works on servers.</summary>
    Replace,
    /// <summary>Replaces a file with POSIX semantics: open handles that share delete do not stop it. NTFS and ReFS only.</summary>
    ReplaceOpen,
}

/// <summary>
/// Works on items through handles, so that what was checked is what gets changed, also when a path is swapped
/// meanwhile. Nothing here decides whether something may be done.
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class WindowsFiles
{
    private const uint HoldAccess = Native.FileListDirectory | Native.FileTraverse | Native.FileReadAttributes | Native.Synchronize;
    // Without FILE_SHARE_DELETE nobody can rename or delete the folder. Writing stays shared, or nothing could be moved in.
    private const uint HoldShare = Native.ShareRead | Native.ShareWrite;
    private const long FileTimeToTicks = 504_911_232_000_000_000;

    /// <summary>Opens the folder the user is in, once, by its path. Links above it are followed, as the user did.</summary>
    public static uint HoldFolder(string path, out SafeFileHandle folder)
    {
        var name = SafeNames.NtPath(path);
        if (name is null)
        {
            folder = new SafeFileHandle();
            return NtStatus.ObjectNameInvalid;
        }
        return Create(null, name, HoldAccess, HoldShare, Native.FileOpen, Native.DirectoryFile, Native.ObjectCaseInsensitive, out folder);
    }

    /// <summary>
    /// Holds a folder inside a held folder. A link, or any reparse point that is not known to be an ordinary folder, is
    /// refused and never entered.
    /// </summary>
    public static uint HoldChild(SafeFileHandle parent, string name, out SafeFileHandle folder) =>
        HoldChild(parent, name, Native.ObjectCaseInsensitive | Native.ObjectDontReparse, out folder);

    // A link is refused twice: by OBJ_DONT_REPARSE and by the tag read from the handle. The attributes are a parameter
    // only so that a test can leave out the first and see that the second refuses alone.
    internal static uint HoldChild(SafeFileHandle parent, string name, uint attributes, out SafeFileHandle folder)
    {
        RequireOpen(parent);
        var status = Create(parent, OneName(name), HoldAccess, HoldShare, Native.FileOpen,
            Native.DirectoryFile | Native.OpenReparsePoint, attributes, out folder);
        if (!NtStatus.Ok(status)) return status;
        var error = ReadStamp(folder, out var stamp);
        if (error == 0 && stamp!.IsOrdinary) return status;
        folder.Dispose();
        // An error of Windows as a status, so that its number is kept.
        return error == 0 ? NtStatus.ReparsePointEncountered : 0xC007_0000 | (uint)error;
    }

    // Query only the drive letter. Never traverse a drive path to find out whether it touches a server.
    internal static string? DeviceDirectory(string folder)
    {
        if (!PreviewFile.LocalPath(folder)) return null;
        var names = stackalloc char[512];
        var length = Native.QueryDosDeviceW(folder[..2], names, 512);
        if (length is 0 or > 512) return null;
        var list = new ReadOnlySpan<char>(names, (int)length);
        var end = list.IndexOf('\0'); // Only the first mapping is current.
        if (end < 1 || !PreviewFile.LocalVolume(list[..end])) return null;
        var rest = folder[2..].Replace('/', '\\');
        return string.Concat(list[..end], rest.Length == 1 ? rest : rest.TrimEnd('\\'));
    }

    internal static SafeFileHandle OpenStateFolder(string physical)
    {
        const uint access = Native.FileReadAttributes | Native.ReadControl | Native.Synchronize;
        var status = Create(null, physical, access, Native.ShareRead | Native.ShareWrite, Native.FileOpen,
            Native.OpenReparsePoint | Native.OpenNoRecall, Native.ObjectCaseInsensitive | Native.ObjectDontReparse,
            out var folder);
        if (NtStatus.Ok(status)) return folder;
        folder.Dispose();
        throw new IOException("Cannot open the local folder.", unchecked((int)status));
    }

    // List only a directory already checked through its metadata handle. Keep no-recall on both opens.
    internal static uint ReopenStateFolder(SafeFileHandle first, out SafeFileHandle listing) =>
        Create(first, string.Empty, Native.FileListDirectory | Native.FileReadAttributes | Native.ReadControl | Native.Synchronize,
            Native.ShareRead | Native.ShareWrite, Native.FileOpen, Native.OpenReparsePoint | Native.OpenNoRecall,
            Native.ObjectCaseInsensitive | Native.ObjectDontReparse, out listing);

    /// <summary>Open the resolved device, never the drive letter again. Neither ancestors nor the leaf may redirect.</summary>
    internal static SafeFileHandle? OpenPreview(string folder, string name, out string path, Action<string>? refused = null,
        bool comparing = false)
    {
        // The Windows tests need to distinguish a native error from refusal of an unexpected object.
        SafeFileHandle? Reject(string stage, uint code = 0)
        {
            refused?.Invoke($"{stage} (0x{code:X8})");
            return null;
        }
        path = "";
        if (!SafeNames.IsReachable(name) || DeviceDirectory(folder) is not { } directory) return Reject("mapping");
        const uint share = Native.ShareRead | Native.ShareWrite | Native.ShareDelete;
        const uint options = Native.OpenReparsePoint | Native.OpenNoRecall;
        const uint attributes = Native.ObjectDontReparse | Native.ObjectCaseInsensitive;
        const uint disk = 1;
        // FILE_DIRECTORY_FILE restricts the allowed create options. Keep both safeguards, ask for
        // metadata only and require a directory in the returned stamp before any relative open.
        const uint metadata = Native.FileReadAttributes | Native.Synchronize;
        var status = Create(null, directory, metadata, share, Native.FileOpen, options, attributes, out var parent);
        using (parent)
        {
            if (!NtStatus.Ok(status)) return Reject("directory open", status);
            if (Native.GetFileType(parent) != disk) return Reject("directory type");
            var error = ReadStamp(parent, out var stamp);
            if (error != 0) return Reject("directory stamp", (uint)error);
            if (stamp is not { IsFolder: true, Id.IsKnown: true, Id.OnServer: false, ReparseTag: 0 }
                || !PreviewFile.Ordinary(stamp.Attributes)) return Reject("directory check");
            // Ask only for metadata first. Never request data from a reparse point or a placeholder.
            status = Create(parent, name, metadata, share, Native.FileOpen, Native.NonDirectoryFile | options, attributes, out var first);
            using (first)
            {
                if (!NtStatus.Ok(status)) return Reject("file open", status);
                if (Native.GetFileType(first) != disk) return Reject("file type");
                error = ReadStamp(first, out var seen);
                if (error != 0) return Reject("file stamp", (uint)error);
                if (seen is not { IsFolder: false, Id.IsKnown: true, Id.OnServer: false, ReparseTag: 0 }
                    || !PreviewFile.Ordinary(seen.Attributes)) return Reject("file check");
                path = Join(directory, name);
                if (!PreviewPathStillMatches(first, folder, name, path))
                {
                    error = FinalPath(first, Native.VolumeNameNt, out var now);
                    return Reject(now.Equals(path, StringComparison.OrdinalIgnoreCase) ? "path case or mapping" : "final path", (uint)error);
                }
                status = ReopenPreview(first, out var item, comparing);
                if (NtStatus.Ok(status) && !item.IsInvalid && Native.GetFileType(item) == disk
                    && (error = ReadStamp(item, out var reopened)) == 0 && reopened == seen && !reopened!.Id.OnServer) return item;
                item.Dispose();
                return Reject("data handle", NtStatus.Ok(status) ? (uint)error : status);
            }
        }
    }

    // An empty relative name requests the held file itself. Keep the NT no-recall flag on both opens.
    // F59 renames the held file and fills its old place before asking for this second handle.
    // Only comparison holds the main stream against writes and renames through the final check.
    internal static uint ReopenPreview(SafeFileHandle first, out SafeFileHandle item, bool comparing = false) =>
        Create(first, string.Empty, Native.FileReadData | Native.FileReadAttributes | Native.Synchronize,
            comparing ? Native.ShareRead : Native.ShareRead | Native.ShareWrite | Native.ShareDelete, Native.FileOpen,
            Native.NonDirectoryFile | Native.OpenReparsePoint | Native.OpenNoRecall,
            Native.ObjectCaseInsensitive | Native.ObjectDontReparse, out item);

    internal static bool PreviewPathStillMatches(SafeFileHandle item, string folder, string name, string expected) =>
        DeviceDirectory(folder) is { } directory && Join(directory, name) == expected
        && FinalPath(item, Native.VolumeNameNt, out var current) == 0 && current == expected;

    /// <summary>Opens or creates one item of a held folder by its exact name. A link is opened itself.</summary>
    public static uint Open(SafeFileHandle folder, string name, uint access, uint share, out SafeFileHandle item,
        uint disposition = Native.FileOpen, uint options = 0, bool refuseReparse = false)
    {
        RequireOpen(folder);
        var attributes = Native.ObjectCaseInsensitive | (refuseReparse ? Native.ObjectDontReparse : 0);
        return Create(folder, OneName(name), access | Native.Synchronize, share, disposition, options | Native.OpenReparsePoint,
            attributes, out item);
    }

    // Without this a folder that failed to open would become "no folder", which Windows reads as another place: a
    // move would turn into a rename where the file is, and could replace a file there.
    private static void RequireOpen(SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        // The value itself is looked at too: zero is what Windows would read as no folder.
        if (handle.IsInvalid || handle.IsClosed || handle.DangerousGetHandle() is 0 or -1)
            throw new ArgumentException("The handle is not open.", nameof(handle));
    }

    private static string OneName(string name) =>
        SafeNames.IsOneName(name) ? name : throw new ArgumentException("Not the name of one item.", nameof(name));

    private static uint Create(SafeFileHandle? root, string name, uint access, uint share, uint disposition, uint options,
        uint attributes, out SafeFileHandle handle)
    {
        if (name.Length > 32_766) // The length of a UNICODE_STRING is 16 bits of bytes.
        {
            handle = new SafeFileHandle();
            return NtStatus.ObjectNameInvalid;
        }
        if (root is not null) RequireOpen(root);
        var held = false;
        try
        {
            root?.DangerousAddRef(ref held);
            fixed (char* text = name)
            {
                var unicode = new Native.UnicodeString
                {
                    Buffer = text, Length = (ushort)(name.Length * 2), MaximumLength = (ushort)(name.Length * 2),
                };
                var about = new Native.ObjectAttributes
                {
                    Length = (uint)sizeof(Native.ObjectAttributes),
                    RootDirectory = root?.DangerousGetHandle() ?? 0,
                    ObjectName = &unicode,
                    Attributes = attributes,
                };
                Native.IoStatusBlock io;
                return Native.NtCreateFile(out handle, access, &about, &io, null, (uint)FileAttributes.Normal, share, disposition,
                    options | Native.SynchronousIoNonAlert, null, 0);
            }
        }
        finally
        {
            if (held) root!.DangerousRelease();
        }
    }

    /// <summary>
    /// Opens a held file, or a stream of it, once more relative to its handle, so that no name is looked up. Past the
    /// cache every read takes a buffer, a place and a length in multiples of the sector size.
    /// </summary>
    public static uint OpenContent(SafeFileHandle file, string stream, bool pastCache, bool noWriters, out SafeFileHandle content)
    {
        if (stream.Length > 0 && (stream[0] != ':' || stream.AsSpan().ContainsAny('\\', '/')))
            throw new ArgumentException("Not the name of a stream.", nameof(stream));
        RequireOpen(file);
        var options = Native.NonDirectoryFile | Native.SequentialOnly | (pastCache ? Native.NoIntermediateBuffering : 0);
        return Create(file, stream, Native.FileReadData | Native.FileReadAttributes | Native.Synchronize,
            Native.ShareRead | Native.ShareDelete | (noWriters ? 0 : Native.ShareWrite), Native.FileOpen, options,
            Native.ObjectCaseInsensitive, out content);
    }

    /// <summary>Reads on from where the handle stands. Returns a Windows error, 0 for success and at the end.</summary>
    public static int Read(SafeFileHandle content, long at, Span<byte> into, out int read)
    {
        uint got = 0;
        bool done;
        // On a handle that waits for each call, this structure only says where to read from.
        var place = new NativeOverlapped { OffsetLow = unchecked((int)at), OffsetHigh = (int)(at >> 32) };
        fixed (byte* start = into) done = Native.ReadFile(content, start, (uint)into.Length, &got, &place);
        read = (int)got;
        if (done) return 0;
        var error = Marshal.GetLastPInvokeError();
        return error == 38 ? 0 : error; // 38: the end of the file.
    }

    /// <summary>
    /// Opens an item by its path only to see it: shares everything, and follows links unless
    /// <paramref name="options"/> says to open the link itself.
    /// </summary>
    public static uint LookAt(string path, uint access, out SafeFileHandle item, uint options = 0)
    {
        var name = SafeNames.NtPath(path);
        if (name is null)
        {
            item = new SafeFileHandle();
            return NtStatus.ObjectNameInvalid;
        }
        return Create(null, name, access | Native.Synchronize, Native.ShareRead | Native.ShareWrite | Native.ShareDelete,
            Native.FileOpen, options, Native.ObjectCaseInsensitive, out item);
    }

    /// <summary>The owner and the access list of the open item, which needs READ_CONTROL. Null when not known.</summary>
    public static AccessList? ReadAccess(SafeFileHandle item)
    {
        nint owner, list, descriptor;
        const int fileObject = 1;
        const uint ownerAndList = 0x1 | 0x4;
        if (Native.GetSecurityInfo(item, fileObject, ownerAndList, &owner, null, &list, null, &descriptor) != 0) return null;
        try
        {
            // No list at all means that everybody may do everything.
            if (list == 0 || owner == 0) return null;
            var sid = (byte*)owner;
            // An ACL starts with 8 bytes, its size in the third and fourth; a SID with 8 and then 4 for each part.
            return AccessList.Read(new ReadOnlySpan<byte>(sid, 8 + 4 * sid[1]), new ReadOnlySpan<byte>((byte*)list, ((ushort*)list)[1]));
        }
        finally
        {
            Native.LocalFree(descriptor);
        }
    }

    /// <summary>
    /// What the open item is like. Returns a Windows error, 0 for success. A system that gives no file id leaves it
    /// unknown.
    /// </summary>
    public static int ReadStamp(SafeFileHandle item, out ItemStamp? stamp) => ReadStamp(item, out stamp, out _);

    /// <summary>As the one before, and names the call that failed.</summary>
    internal static int ReadStamp(SafeFileHandle item, out ItemStamp? stamp, out string failed)
    {
        stamp = null;
        failed = "basic or standard information";
        Native.BasicInfo basic;
        Native.StandardInfo standard;
        Native.IdInfo id;
        Native.AttributeTagInfo tag = default;
        if (!Native.GetFileInformationByHandleEx(item, Native.FileBasicInfo, &basic, (uint)sizeof(Native.BasicInfo))
            || !Native.GetFileInformationByHandleEx(item, Native.FileStandardInfo, &standard, (uint)sizeof(Native.StandardInfo)))
            return Marshal.GetLastPInvokeError();
        failed = "attribute tag information";
        if ((basic.FileAttributes & (uint)FileAttributes.ReparsePoint) != 0
            && !Native.GetFileInformationByHandleEx(item, Native.FileAttributeTagInfo, &tag, (uint)sizeof(Native.AttributeTagInfo)))
            return Marshal.GetLastPInvokeError();
        var identity = Native.GetFileInformationByHandleEx(item, Native.FileIdInfo, &id, (uint)sizeof(Native.IdInfo))
            ? new FileIdentity(id.VolumeSerialNumber, new UInt128(id.FileIdHigh, id.FileIdLow))
            : default;
        // Asked of the open handle, so that a mapped drive is the server that it is.
        var remote = stackalloc byte[Native.RemoteProtocolInfoSize];
        var answered = Native.GetFileInformationByHandleEx(item, Native.FileRemoteProtocolInfo, remote, Native.RemoteProtocolInfoSize);
        identity = identity with { OnServer = FileIdentity.IsServerAnswer(answered, answered ? 0 : Marshal.GetLastPInvokeError()) };
        stamp = new ItemStamp(identity, standard.Directory != 0 ? 0 : standard.EndOfFile, ItemStamp.Ticks(basic.LastWriteTime),
            ItemStamp.Ticks(basic.ChangeTime), (FileAttributes)basic.FileAttributes, tag.ReparseTag, standard.NumberOfLinks)
        { Created = ItemStamp.Ticks(basic.CreationTime) };
        return 0;
    }

    /// <summary>
    /// Renames the open item, which needs DELETE access, to a name in its own folder, or moves it into a held folder.
    /// The name is one name and never a path.
    /// </summary>
    public static uint Rename(SafeFileHandle item, SafeFileHandle? targetFolder, string name, RenameMode mode)
    {
        if (targetFolder is not null) RequireOpen(targetFolder);
        return SetName(item, targetFolder, OneName(name), mode);
    }

    /// <summary>
    /// Moves the open item into a held folder by the folder's whole path, for servers that take no folder handle. The
    /// path is read from the handle here, so no other place can be named.
    /// </summary>
    public static uint RenameByFullName(SafeFileHandle item, SafeFileHandle targetFolder, string name, RenameMode mode)
    {
        RequireOpen(targetFolder);
        OneName(name);
        if (FinalPath(targetFolder, out var folder) != 0 || SafeNames.NtPath(Join(folder, name)) is not { } whole)
            return NtStatus.ObjectNameInvalid;
        return SetName(item, null, whole, mode);
    }

    private static uint SetName(SafeFileHandle item, SafeFileHandle? targetFolder, string name, RenameMode mode)
    {
        RequireOpen(item);
        var bytes = name.Length * 2;
        var buffer = new byte[sizeof(Native.RenameInformation) + bytes];
        var held = false;
        try
        {
            targetFolder?.DangerousAddRef(ref held);
            fixed (byte* start = buffer)
            {
                var about = (Native.RenameInformation*)start;
                about->Flags = mode switch
                {
                    RenameMode.Replace => Native.RenameReplaceIfExists,
                    RenameMode.ReplaceOpen => Native.RenameReplaceIfExists | Native.RenamePosixSemantics,
                    _ => 0,
                };
                about->RootDirectory = targetFolder?.DangerousGetHandle() ?? 0;
                about->FileNameLength = (uint)bytes;
                name.CopyTo(new Span<char>(&about->FileName, name.Length));
                Native.IoStatusBlock io;
                return Native.NtSetInformationFile(item, &io, start, (uint)buffer.Length,
                    mode == RenameMode.ReplaceOpen ? Native.FileRenameInformationEx : Native.FileRenameInformation);
            }
        }
        finally
        {
            if (held) targetFolder!.DangerousRelease();
        }
    }

    /// <summary>
    /// Deletes the open item when its last handle closes; needs DELETE access. A link goes, not what it points to, and
    /// a folder must be empty.
    /// </summary>
    public static uint Delete(SafeFileHandle item)
    {
        byte delete = 1;
        Native.IoStatusBlock io;
        return Native.NtSetInformationFile(item, &io, &delete, 1, Native.FileDispositionInformation);
    }

    /// <summary>
    /// The path of the open item as Windows has it now, for the calls that only take paths: by volume id on this
    /// computer, by server and share elsewhere. Returns a Windows error, 0 for success.
    /// </summary>
    public static int FinalPath(SafeFileHandle item, out string path)
    {
        var error = 0;
        // Servers can refuse to give the normalised name, then the name as it was opened has to do.
        foreach (var flags in PathFlags)
        {
            error = FinalPath(item, flags, out path);
            if (error == 0) return 0;
        }
        path = "";
        return error;
    }

    private static readonly uint[] PathFlags =
    [
        Native.VolumeNameGuid, Native.VolumeNameDos, Native.FileNameOpened | Native.VolumeNameGuid,
        Native.FileNameOpened | Native.VolumeNameDos,
    ];

    internal static int FinalPath(SafeFileHandle item, uint flags, out string path)
    {
        path = "";
        var buffer = new char[512];
        while (true)
        {
            uint length;
            fixed (char* start = buffer) length = Native.GetFinalPathNameByHandleW(item, start, (uint)buffer.Length, flags);
            if (length == 0) return Marshal.GetLastPInvokeError();
            if (length < buffer.Length)
            {
                path = new string(buffer, 0, (int)length);
                return 0;
            }
            buffer = new char[length + 1];
        }
    }

    /// <summary>A name below a final path, joined without any change to either.</summary>
    public static string Join(string folder, string name) => folder.EndsWith('\\') ? folder + name : folder + '\\' + name;

    /// <summary>The named streams of an open file. Returns a Windows error, 0 for success.</summary>
    public static int Streams(SafeFileHandle item, out IReadOnlyList<NamedStream> streams)
    {
        var found = new List<NamedStream>();
        streams = found;
        // Aligned for FILE_STREAM_INFO, whose entries lie on 8-byte boundaries.
        var buffer = new long[512];
        while (true)
        {
            fixed (long* start = buffer)
            {
                if (Native.GetFileInformationByHandleEx(item, Native.FileStreamInfo, start, (uint)buffer.Length * 8))
                {
                    const int invalidData = 13;
                    return StreamList.Read(new ReadOnlySpan<byte>(start, buffer.Length * 8), found) ? 0 : invalidData;
                }
            }
            var error = Marshal.GetLastPInvokeError();
            if (error == 38) return 0; // FileStreamInfo at the end of its list.
            // A refused query is not an empty list. Only a volume known to have no streams can do without it.
            if (error is 1 or 50 or 87 && KeepsStreams(item, out var keeps) == 0 && !keeps) return 0;
            if (error is not (234 or 122) || buffer.Length >= 1 << 17) return error;
            buffer = new long[buffer.Length * 4];
        }
    }

    /// <summary>Sets attributes and nonzero times. Returns a Windows error.</summary>
    public static int SetBasic(SafeFileHandle item, FileAttributes attributes, long modified, long created = 0)
    {
        const FileAttributes settable = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System
            | FileAttributes.Archive | FileAttributes.NotContentIndexed | FileAttributes.Temporary;
        var wanted = attributes & settable;
        // Zero would mean "leave the attributes alone", and zero times are left alone.
        var basic = new Native.BasicInfo
        {
            CreationTime = created == 0 ? 0 : created - FileTimeToTicks,
            LastWriteTime = modified == 0 ? 0 : modified - FileTimeToTicks,
            FileAttributes = (uint)(wanted == 0 ? FileAttributes.Normal : wanted),
        };
        return Native.SetFileInformationByHandle(item, Native.FileBasicInfo, &basic, (uint)sizeof(Native.BasicInfo))
            ? 0 : Marshal.GetLastPInvokeError();
    }

    public static int Flush(SafeFileHandle item) => Native.FlushFileBuffers(item) ? 0 : Marshal.GetLastPInvokeError();

    private sealed class Copying(ICopyWatch watch, SafeFileHandle targetFolder)
    {
        public ICopyWatch Watch { get; } = watch;
        public SafeFileHandle TargetFolder { get; } = targetFolder;
        public Exception? Failed;
        public bool Started;
        /// <summary>The Windows error with which the first stream could not be read, or 0.</summary>
        public int Unread;
    }

    /// <summary>For the fact tests: told which call on a handle of a running copy failed. Null otherwise.</summary>
    internal static Action<string>? CopyTrace;

    /// <summary>For the fact tests: shown the destination handle of a running copy at its start. Null otherwise.</summary>
    internal static Action<SafeFileHandle>? CopyHandle;

    private static bool Told(int stream, string handle, string call, int error)
    {
        if (error != 0) CopyTrace?.Invoke($"stream {stream}, {handle} handle, {call}: error {error}");
        return error == 0;
    }

    /// <summary>
    /// CopyFile2 that never replaces a file. It copies all streams, attributes and the time of the last write, not the
    /// permissions. Gives the HRESULT; a copy stopped by the watch is left for inspection.
    /// </summary>
    public static int Copy(string from, string to, ICopyWatch watch, SafeFileHandle targetFolder,
        bool openReparsePoint = false)
    {
        var state = new Copying(watch, targetFolder);
        var held = GCHandle.Alloc(state);
        try
        {
            var parameters = new Native.CopyParameters
            {
                Size = (uint)sizeof(Native.CopyParameters),
                Flags = Native.CopyFailIfExists | (openReparsePoint ? Native.CopyOpenAndCopyReparsePoint : 0),
                Progress = &Report,
                Context = (void*)GCHandle.ToIntPtr(held),
            };
            var result = Native.CopyFile2(from, to, &parameters);
            if (state.Failed is { } failed) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
            // What could not be read at the start is the error, not the cancelling that followed from it.
            return state.Unread == 0 ? result : unchecked((int)0x8007_0000) | state.Unread;
        }
        finally
        {
            held.Free();
        }
    }

    [UnmanagedCallersOnly]
    private static int Report(byte* message, void* context)
    {
        // COPYFILE2_PROGRESS_STOP leaves the partial file intact. CANCEL would delete it.
        const int goOn = 0, stop = 2, chunkFinished = 2, streamStarted = 3, streamFinished = 4;
        var state = (Copying)GCHandle.FromIntPtr((nint)context).Target!;
        try
        {
            // COPYFILE2_MESSAGE: the kind and 4 bytes of padding, then a union that starts at 8. In it the stream number
            // and 4 bytes, the two handles at 16 and 24, and in the "finished" kinds the bytes of the whole file so far.
            switch (*(int*)message)
            {
                case streamStarted:
                    // The stream number lies at 8. The first stream says which files the two are; a handle of a later,
                    // named one need not let that be read.
                    var stream = *(int*)(message + 8);
                    using (var source = new SafeFileHandle(*(nint*)(message + 16), false))
                    using (var copy = new SafeFileHandle(*(nint*)(message + 24), false))
                    {
                        var error = ReadStamp(source, out var was, out var call);
                        var read = Told(stream, "source", call, error);
                        if (state.Started)
                        {
                            // Only to learn what such a handle allows; nothing is decided by it.
                            if (CopyTrace is not null) Told(stream, "copy", "stamp", ReadStamp(copy, out _, out var tried) is var no && no != 0 ? no : 0);
                            return state.Watch.StreamStarted(read ? was : null) ? goOn : stop;
                        }
                        state.Started = true;
                        CopyHandle?.Invoke(copy);
                        ItemStamp? made = null;
                        var (path, folder) = ("", "");
                        if (read)
                        {
                            error = ReadStamp(copy, out made, out call);
                            read = Told(stream, "copy", call, error);
                        }
                        if (read)
                        {
                            error = FinalPaths.Alike(state.TargetFolder, copy, PathFlags,
                                static (item, flags) => (FinalPath(item, flags, out var found), found), out folder, out path);
                            read = Told(stream, "copy", "final path", error);
                        }
                        if (!read)
                        {
                            state.Unread = error;
                            return stop;
                        }
                        return state.Watch.Started(was!, made!, path, folder, new WindowsFileSystem.Held(copy)) ? goOn : stop;
                    }
                case chunkFinished:
                    return state.Watch.Progress(*(long*)(message + 72)) ? goOn : stop;
                case streamFinished:
                    return state.Watch.Progress(*(long*)(message + 56)) ? goOn : stop;
                default:
                    return state.Watch.Cancelling ? stop : goOn;
            }
        }
        catch (Exception e)
        {
            // Nothing may leave a callback; the copy is cancelled and the error goes on from the caller.
            state.Failed = e;
            return stop;
        }
    }

    /// <summary>
    /// Whether the volume of the open item can store more than one stream per file, which the internet mark needs.
    /// Returns a Windows error, 0 for success.
    /// </summary>
    public static int KeepsStreams(SafeFileHandle item, out bool keeps)
    {
        uint flags;
        var read = Native.GetVolumeInformationByHandleW(item, null, 0, null, null, &flags, null, 0);
        keeps = read && (flags & Native.FileNamedStreams) != 0;
        return read ? 0 : Marshal.GetLastPInvokeError();
    }

    public static int KeepsPermissions(SafeFileHandle item, out bool keeps)
    {
        uint flags;
        var read = Native.GetVolumeInformationByHandleW(item, null, 0, null, null, &flags, null, 0);
        keeps = read && (flags & Native.FilePersistentAcls) != 0;
        return read ? 0 : Marshal.GetLastPInvokeError();
    }

    public static int FileSystemName(SafeFileHandle item, out string name)
    {
        const int longest = 261; // MAX_PATH + 1
        var text = stackalloc char[longest];
        var read = Native.GetVolumeInformationByHandleW(item, null, 0, null, null, null, text, longest);
        name = read ? new string(text) : "";
        return read ? 0 : Marshal.GetLastPInvokeError();
    }
}

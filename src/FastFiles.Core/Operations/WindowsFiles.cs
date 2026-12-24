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
    /// <summary>Replaces a file also while handles to it are open. Local NTFS only, and only with a guard held.</summary>
    ReplaceOpen,
}

/// <summary>
/// Works on items through handles, so that what was checked is what gets changed, also when a path is swapped
/// meanwhile. Nothing here decides whether something may be done.
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe class WindowsFiles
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
        return error == 0 ? NtStatus.ReparsePointEncountered : NtStatus.AccessDenied;
    }

    /// <summary>Opens or creates one item of a held folder by its exact name. A link is opened itself.</summary>
    public static uint Open(SafeFileHandle folder, string name, uint access, uint share, out SafeFileHandle item,
        uint disposition = Native.FileOpen, uint options = 0)
    {
        RequireOpen(folder);
        return Create(folder, OneName(name), access | Native.Synchronize, share, disposition, options | Native.OpenReparsePoint,
            Native.ObjectCaseInsensitive, out item);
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

    /// <summary>Opens an item by its path only to see it: shares everything, and follows links.</summary>
    public static uint LookAt(string path, uint access, out SafeFileHandle item)
    {
        var name = SafeNames.NtPath(path);
        if (name is null)
        {
            item = new SafeFileHandle();
            return NtStatus.ObjectNameInvalid;
        }
        return Create(null, name, access | Native.Synchronize, Native.ShareRead | Native.ShareWrite | Native.ShareDelete,
            Native.FileOpen, 0, Native.ObjectCaseInsensitive, out item);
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
    public static int ReadStamp(SafeFileHandle item, out ItemStamp? stamp)
    {
        stamp = null;
        Native.BasicInfo basic;
        Native.StandardInfo standard;
        Native.IdInfo id;
        Native.AttributeTagInfo tag = default;
        if (!Native.GetFileInformationByHandleEx(item, Native.FileBasicInfo, &basic, (uint)sizeof(Native.BasicInfo))
            || !Native.GetFileInformationByHandleEx(item, Native.FileStandardInfo, &standard, (uint)sizeof(Native.StandardInfo)))
            return Marshal.GetLastPInvokeError();
        if ((basic.FileAttributes & (uint)FileAttributes.ReparsePoint) != 0
            && !Native.GetFileInformationByHandleEx(item, Native.FileAttributeTagInfo, &tag, (uint)sizeof(Native.AttributeTagInfo)))
            return Marshal.GetLastPInvokeError();
        var identity = Native.GetFileInformationByHandleEx(item, Native.FileIdInfo, &id, (uint)sizeof(Native.IdInfo))
            ? new FileIdentity(id.VolumeSerialNumber, new UInt128(id.FileIdHigh, id.FileIdLow))
            : default;
        // Only a file of this computer answers "invalid parameter" here; any other answer is taken as a server.
        var remote = stackalloc byte[Native.RemoteProtocolInfoSize];
        identity = identity with
        {
            OnServer = Native.GetFileInformationByHandleEx(item, Native.FileRemoteProtocolInfo, remote, Native.RemoteProtocolInfoSize)
                || Marshal.GetLastPInvokeError() != 87,
        };
        stamp = new ItemStamp(identity, standard.Directory != 0 ? 0 : standard.EndOfFile, basic.LastWriteTime + FileTimeToTicks,
            basic.ChangeTime + FileTimeToTicks, (FileAttributes)basic.FileAttributes, tag.ReparseTag, standard.NumberOfLinks);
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
        foreach (var name in (ReadOnlySpan<uint>)[0, Native.FileNameOpened])
            foreach (var volume in (ReadOnlySpan<uint>)[Native.VolumeNameGuid, Native.VolumeNameDos])
            {
                error = FinalPath(item, name | volume, out path);
                if (error == 0) return 0;
            }
        path = "";
        return error;
    }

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
}

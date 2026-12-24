using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.Core.Operations;

/// <summary><see cref="IFileSystem"/> on Windows, by <see cref="WindowsFiles"/>.</summary>
[SupportedOSPlatform("windows")]
internal sealed partial class WindowsFileSystem : IFileSystem
{
    /// <summary>Open to the fact tests, which open with rights that no operation asks for yet.</summary>
    internal sealed class Held(SafeFileHandle handle) : IHeld
    {
        public SafeFileHandle Handle { get; } = handle;
        public void Dispose() => Handle.Dispose();
    }

    private static SafeFileHandle Of(IHeld item) => ((Held)item).Handle;

    private static FsError Give(uint status, SafeFileHandle handle, out IHeld? item)
    {
        if (NtStatus.Ok(status))
        {
            item = new Held(handle);
            return default;
        }
        handle.Dispose();
        item = null;
        return Status(status);
    }

    public FsError HoldFolder(string path, out IHeld? folder)
    {
        var status = WindowsFiles.HoldFolder(path, out var handle);
        return Give(status, handle, out folder);
    }

    public FsError Open(IHeld folder, string name, Use use, out IHeld? item)
    {
        const uint all = Native.ShareRead | Native.ShareWrite | Native.ShareDelete;
        const uint change = Native.Delete | Native.FileReadAttributes | Native.ReadControl;
        const uint read = Native.FileReadData | Native.FileReadAttributes | Native.ReadControl;
        var (access, share, options) = use switch
        {
            Use.ChangeFile => (change, Native.ShareRead, 0u),
            Use.ChangeFolder => (change, Native.ShareRead | Native.ShareWrite, 0u),
            Use.Read => (read, Native.ShareRead, 0u),
            Use.ReadShared => (read, all, 0u),
            Use.Attributes => (Native.FileReadAttributes | Native.FileWriteAttributes, all, 0u),
            Use.Finish => (Native.FileWriteData | Native.FileWriteAttributes | Native.FileReadAttributes | Native.Delete,
                Native.ShareRead, Native.WriteThrough),
            _ => (Native.FileReadAttributes, all, 0u),
        };
        var status = WindowsFiles.Open(Of(folder), name, access, share, out var handle, options: options);
        return Give(status, handle, out item);
    }

    public FsError CreateFolder(IHeld folder, string name, out IHeld? made)
    {
        var status = WindowsFiles.Open(Of(folder), name, Native.Delete | Native.FileReadAttributes,
            Native.ShareRead | Native.ShareWrite, out var handle, Native.FileCreate, Native.DirectoryFile);
        return Give(status, handle, out made);
    }

    public FsError Stamp(IHeld item, out ItemStamp? stamp) => Win32(WindowsFiles.ReadStamp(Of(item), out stamp));

    public FsError FinalPath(IHeld item, out string path) => Win32(WindowsFiles.FinalPath(Of(item), out path));

    public FsError Rename(IHeld item, IHeld? targetFolder, string name) =>
        Status(WindowsFiles.Rename(Of(item), targetFolder is null ? null : Of(targetFolder), name, RenameMode.KeepExisting));

    public FsError Delete(IHeld item) => Status(WindowsFiles.Delete(Of(item)));

    public FsError LookAt(string path, out ItemStamp? stamp)
    {
        stamp = null;
        var status = WindowsFiles.LookAt(path, Native.FileReadAttributes, out var folder);
        using (folder) return NtStatus.Ok(status) ? Win32(WindowsFiles.ReadStamp(folder, out stamp)) : Status(status);
    }

    public AccessList? ReadAccess(IHeld item)
    {
        if (WindowsFiles.ReadAccess(Of(item)) is { } list) return list;
        // The handle may not have the right to read it; another one that only reads does no harm.
        if (WindowsFiles.FinalPath(Of(item), out var path) != 0) return null;
        var status = WindowsFiles.LookAt(path, Native.ReadControl, out var again, Native.OpenReparsePoint);
        using (again) return NtStatus.Ok(status) ? WindowsFiles.ReadAccess(again) : null;
    }

    public Account? CurrentUser()
    {
        using var me = WindowsIdentity.GetCurrent();
        // The owner is that of the token (TokenOwner), which Windows gives to what this program makes.
        return me.User is { } user && me.Owner is { } owner ? new Account(Hex(user), Hex(owner)) : null;
    }

    private static string Hex(SecurityIdentifier sid)
    {
        var bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        return Convert.ToHexString(bytes);
    }

    public FsError CreateAnchor(IHeld folder, string name, out IHeld? anchor)
    {
        // Nobody else may move or delete it: with the anchor gone the folder could be turned into a junction.
        var status = WindowsFiles.Open(Of(folder), name, Native.Delete | Native.FileReadAttributes,
            Native.ShareRead | Native.ShareWrite, out var handle, Native.FileCreate,
            Native.NonDirectoryFile | Native.DeleteOnClose);
        return Give(status, handle, out anchor);
    }

    private sealed class Content(SafeFileHandle handle) : IContent
    {
        public FsError Read(Span<byte> into, out int read) => Win32(WindowsFiles.Read(handle, into, out read));
        public void Dispose() => handle.Dispose();
    }

    public FsError OpenContent(IHeld file, string stream, bool pastCache, out IContent? content)
    {
        var status = WindowsFiles.OpenContent(Of(file), stream, pastCache, out var handle);
        if (NtStatus.Ok(status))
        {
            content = new Content(handle);
            return default;
        }
        handle.Dispose();
        content = null;
        return Status(status);
    }

    public FsError Streams(IHeld item, out IReadOnlyList<NamedStream> streams) =>
        Win32(WindowsFiles.Streams(Of(item), out streams));

    public FsError KeepsStreams(IHeld folder, out bool keeps) => Win32(WindowsFiles.KeepsStreams(Of(folder), out keeps));

    public FsError SetBasic(IHeld item, FileAttributes attributes, long modified) =>
        Win32(WindowsFiles.SetBasic(Of(item), attributes, modified));

    public FsError Flush(IHeld item) => Win32(WindowsFiles.Flush(Of(item)));

    public FsError Copy(IHeld sourceFolder, string sourceName, IHeld targetFolder, string targetName, ICopyWatch watch)
    {
        // The paths come from the held folders, never from what the user typed.
        var to = "";
        var error = WindowsFiles.FinalPath(Of(sourceFolder), out var from);
        if (error == 0) error = WindowsFiles.FinalPath(Of(targetFolder), out to);
        if (error != 0) return Win32(error);
        var result = WindowsFiles.Copy(WindowsFiles.Join(from, sourceName), WindowsFiles.Join(to, targetName), watch);
        // An HRESULT that carries a Windows error has it in the low half.
        return result >= 0 ? default : Win32((result & 0x7FFF_0000) == 0x0007_0000 ? result & 0xFFFF : result);
    }

    internal static FsError Status(uint status) => new(status switch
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
        // The server or the way to it is gone: time-out, network error, name deleted, session ended or expired.
        0xC000_00B5 or 0xC000_00C4 or 0xC000_00C9 or 0xC000_009D or 0xC000_0203 or 0xC000_020C or 0xC000_023C
            or 0xC000_035C => FsKind.ConnectionLost,
        _ => FsKind.Other,
    }, unchecked((int)status));

    internal static FsError Win32(int error) => new(error switch
    {
        0 => FsKind.None,
        2 or 3 => FsKind.NotFound,
        80 or 183 => FsKind.NameTaken,
        32 or 33 => FsKind.InUse,
        5 => FsKind.AccessDenied,
        39 or 112 => FsKind.DiskFull,
        53 or 54 or 59 or 64 or 67 or 121 or 1231 or 1236 => FsKind.ConnectionLost,
        17 => FsKind.OtherVolume,
        123 => FsKind.NameInvalid,
        145 => FsKind.NotEmpty,
        1235 => FsKind.Cancelled,
        _ => FsKind.Other,
    }, error);
}

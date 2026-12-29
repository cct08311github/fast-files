using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.Core.Operations;

/// <summary><see cref="IFileSystem"/> on Windows, by <see cref="WindowsFiles"/>.</summary>
[SupportedOSPlatform("windows")]
internal sealed partial class WindowsFileSystem : IFileSystem
{
    internal sealed record DropFolders(FixedDirectory From, FixedDirectory To);
    private readonly DropFolders? _folders;

    internal WindowsFileSystem() { }

    // Valid only inside DropInspection.WithFiles or WithRenameFolder. The caller keeps the locations held.
    internal WindowsFileSystem(FixedDirectory from, FixedDirectory to) => _folders = new(from, to);

    /// <summary>Open to the fact tests, which open with rights that no operation asks for yet.</summary>
    internal sealed class Held(SafeFileHandle handle, uint access = 0, uint share = 0) : IHeld
    {
        public SafeFileHandle Handle { get; } = handle;
        public bool KeepsWritersOut => !Handle.IsClosed && !Handle.IsInvalid && share == Native.ShareRead
            && (access & (Native.FileReadData | Native.FileWriteData)) != 0;
        public bool CanWrite => !Handle.IsClosed && !Handle.IsInvalid && (access & Native.FileWriteData) != 0;
        public bool HeldFor(Use use) => KeepsWritersOut && access == Rights(use).Access;
        public void Dispose() => Handle.Dispose();
    }

    private static SafeFileHandle Of(IHeld item) => ((Held)item).Handle;

    private static FsError Give(uint status, SafeFileHandle handle, out IHeld? item, uint access = 0, uint share = 0)
    {
        if (NtStatus.Ok(status))
        {
            item = new Held(handle, access, share);
            return default;
        }
        handle.Dispose();
        item = null;
        return FsError.OfStatus(status);
    }

    public T? WithRenameFolder<T>(string path, CancellationToken stop, Func<IFileSystem, T> use, out bool restored)
        where T : class
    {
        restored = true; // A refusal before changing the thread mode requires no restoration.
        if (_folders is not null || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) return null;
        const sbyte expose = 2;
        var previous = Native.RtlSetThreadPlaceholderCompatibilityMode(expose);
        // This is a local worker failure, not evidence that the selected folder changed.
        if (previous < 0) throw new InvalidOperationException();
        restored = false;
        try
        {
            using var parent = FixedDirectory.Open(path, stop);
            return parent is null ? null : use(new WindowsFileSystem(parent, parent));
        }
        finally { restored = Native.RtlSetThreadPlaceholderCompatibilityMode(previous) == expose; }
    }

    public bool ScanRenameNames(IHeld folder, RenameNames names, CancellationToken stop)
    {
        if (_folders is null || !ReferenceEquals(_folders.From, _folders.To)) return false;
        var buffer = new long[65536 / sizeof(long)];
        var kind = Native.FileFullDirectoryRestartInfo;
        while (!stop.IsCancellationRequested && DirectoryEntries.ReadPage(Of(folder), buffer, kind))
        {
            var page = MemoryMarshal.AsBytes(buffer.AsSpan());
            while (true)
            {
                if (stop.IsCancellationRequested || !DirectoryEntries.TryEntry(page, out var bytes, out var next)
                    || !names.Observe(MemoryMarshal.Cast<byte, char>(page.Slice(DirectoryEntries.NameOffset, bytes)))) return false;
                if (next == 0) break;
                page = page[next..];
            }
            kind = Native.FileFullDirectoryInfo;
        }
        return !stop.IsCancellationRequested && _folders.From.Current();
    }

    public FsError HoldFolder(string path, out IHeld? folder)
    {
        if (_folders is not null)
        {
            folder = null;
            var parent = path == _folders.From.Folder ? _folders.From : path == _folders.To.Folder ? _folders.To : null;
            if (parent is null) return new(FsKind.ProofLost);
            var opened = WindowsFiles.ReopenStateFolder(parent.Handle, out var same);
            var result = Give(opened, same, out var reopened);
            if (!result.Ok) return result;
            try
            {
                if (!parent.Location((Held)reopened!, out _)) return new(FsKind.ProofLost);
                folder = reopened;
                return default;
            }
            finally { if (folder is null) reopened!.Dispose(); }
        }
        var status = WindowsFiles.HoldFolder(path, out var handle);
        return Give(status, handle, out folder);
    }

    private static (uint Access, uint Share, uint Options) Rights(Use use)
    {
        const uint all = Native.ShareRead | Native.ShareWrite | Native.ShareDelete;
        const uint change = Native.Delete | Native.FileReadAttributes | Native.ReadControl;
        const uint read = Native.FileReadData | Native.FileReadAttributes | Native.ReadControl;
        return use switch
        {
            Use.ChangeFile => (change, Native.ShareRead, 0u),
            Use.ChangeFolder => (change, Native.ShareRead | Native.ShareWrite, 0u),
            Use.ListFolder => (Native.FileListDirectory | Native.FileReadAttributes, all, Native.DirectoryFile),
            Use.Read => (read, Native.ShareRead, 0u),
            Use.ReadForMove => (read | Native.Delete, Native.ShareRead, Native.NonDirectoryFile | Native.OpenNoRecall),
            Use.ReadShared => (read, all, 0u),
            Use.Attributes => (Native.FileReadAttributes | Native.FileWriteAttributes, all, 0u),
            Use.TempAttributes => (Native.FileReadData | Native.FileReadAttributes | Native.FileWriteAttributes, Native.ShareRead, 0u),
            Use.Finish => (Native.FileWriteData | Native.FileWriteAttributes | Native.FileReadAttributes | Native.Delete,
                Native.ShareRead, Native.WriteThrough),
            _ => (Native.FileReadAttributes, all, 0u),
        };
    }

    public FsError Open(IHeld folder, string name, Use use, out IHeld? item)
    {
        var (access, share, options) = Rights(use);
        if (_folders is not null)
        {
            item = null;
            if (use == Use.ReadShared) return new(FsKind.InUse);
            if (use is not (Use.Read or Use.Look) && !_folders.To.Location((Held)folder, out _))
                return new(FsKind.AccessDenied);
            options |= Native.OpenNoRecall;
            if (use is Use.Read or Use.Finish or Use.TempAttributes) options |= Native.NonDirectoryFile;
        }
        var status = WindowsFiles.Open(Of(folder), name, access, share, out var handle, options: options,
            refuseReparse: _folders is not null || use is Use.ListFolder or Use.ReadForMove);
        return Give(status, handle, out item, access, share);
    }

    public FsError Reopen(IHeld original, Use use, out IHeld? item)
    {
        // ReOpenFile cannot enforce all the original NT create options for a move guard.
        item = null;
        if (use == Use.ReadForMove) return new(FsKind.Other);
        var (access, share, options) = Rights(use);
        const uint writeThrough = 0x80000000; // FILE_FLAG_WRITE_THROUGH, not the NT create option.
        var flags = Native.OpenReparsePoint | (options == Native.WriteThrough ? writeThrough : 0);
        var error = Reopen(Of(original), access, share, flags, out var handle);
        item = error.Ok ? new Held(handle!, access, share) : null;
        return error;
    }

    private static FsError Reopen(SafeFileHandle first, uint access, uint share, uint flags, out SafeFileHandle? reopened)
    {
        reopened = null;
        if (first.IsClosed || first.IsInvalid) return new(FsKind.Other);
        var handle = Native.ReOpenFile(first, access, share, flags);
        if (handle.IsInvalid)
        {
            var error = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
            handle.Dispose();
            return error == 0 ? new(FsKind.Other) : FsError.OfWin32(error);
        }
        reopened = handle;
        return default;
    }

    public FsError CreateFolder(IHeld folder, string name, out IHeld? made)
    {
        var status = WindowsFiles.Open(Of(folder), name, Native.Delete | Native.FileReadAttributes,
            Native.ShareRead | Native.ShareWrite, out var handle, Native.FileCreate, Native.DirectoryFile);
        return Give(status, handle, out made);
    }

    public FsError Stamp(IHeld item, out ItemStamp? stamp) => FsError.OfWin32(WindowsFiles.ReadStamp(Of(item), out stamp));

    public FsError FinalPath(IHeld item, out string path) => FsError.OfWin32(WindowsFiles.FinalPath(Of(item), out path));

    public FsError NormalizedPath(IHeld item, out string path)
    {
        var handle = Of(item);
        var error = WindowsFiles.FinalPath(handle, Native.VolumeNameGuid, out path);
        if (error != 0) error = WindowsFiles.FinalPath(handle, Native.VolumeNameDos, out path);
        return error == 0 && path.Length == 0 ? new(FsKind.Other) : FsError.OfWin32(error);
    }

    public FsError Rename(IHeld item, IHeld? targetFolder, string name) =>
        FsError.OfStatus(WindowsFiles.Rename(Of(item), targetFolder is null ? null : Of(targetFolder), name, RenameMode.KeepExisting));

    public FsError Replace(IHeld copy, string name, bool posix)
    {
        var status = WindowsFiles.Rename(Of(copy), null, name, posix ? RenameMode.ReplaceOpen : RenameMode.Replace);
        // Any other answer that is not plain success leaves open what happened.
        return status != NtStatus.Success && NtStatus.Ok(status) ? new(FsKind.Other, (int)status) : FsError.OfStatus(status);
    }

    public FsError Delete(IHeld item) => FsError.OfStatus(WindowsFiles.Delete(Of(item)));

    public NamePresence Presence(IHeld folder, string name, out FsError error)
    {
        var status = WindowsFiles.Open(Of(folder), name, Native.FileReadAttributes,
            Native.ShareRead | Native.ShareWrite | Native.ShareDelete, out var handle);
        handle.Dispose();
        error = FsError.OfStatus(status);
        // Both statuses read as "not found" elsewhere. Only the first says that the name is free.
        return status switch
        {
            NtStatus.ObjectNameNotFound => NamePresence.Absent,
            NtStatus.DeletePending => NamePresence.DeletePending,
            NtStatus.SharingViolation => NamePresence.Present,
            _ => NtStatus.Ok(status) ? NamePresence.Present : NamePresence.Unknown,
        };
    }

    public FsError KeepsPermissions(IHeld folder, out bool keeps) =>
        FsError.OfWin32(WindowsFiles.KeepsPermissions(Of(folder), out keeps));

    public FsError CheckEmpty(IHeld folder) => CheckDirectory(folder, null, default);

    public FsError CheckNames(IHeld folder, HashSet<string> remaining, CancellationToken stop) =>
        CheckDirectory(folder, remaining, stop);

    private static unsafe FsError CheckDirectory(IHeld folder, HashSet<string>? remaining, CancellationToken stop)
    {
        var dots = new DirectoryEntries();
        var kind = Native.FileFullDirectoryRestartInfo;
        // FILE_FULL_DIR_INFO entries must start on an eight-byte boundary.
        const int size = 4096;
        long* buffer = stackalloc long[size / sizeof(long)];
        while (true)
        {
            if (stop.IsCancellationRequested) return new(FsKind.Cancelled);
            var entries = new Span<byte>(buffer, size);
            entries.Clear();
            if (!Native.GetFileInformationByHandleEx(Of(folder), kind, buffer, (uint)entries.Length))
            {
                const int noMoreFiles = 18;
                var error = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
                if (error == noMoreFiles) return remaining is { Count: > 0 } ? new(FsKind.ProofLost) : default;
                return error == 0 ? new(FsKind.Other) : FsError.OfWin32(error);
            }
            var read = dots.Read(entries, remaining);
            if (!read.Ok) return read;
            kind = Native.FileFullDirectoryInfo;
        }
    }

    public FsError LookAt(string path, out ItemStamp? stamp)
    {
        stamp = null;
        var status = WindowsFiles.LookAt(path, Native.FileReadAttributes, out var folder);
        using (folder) return NtStatus.Ok(status) ? FsError.OfWin32(WindowsFiles.ReadStamp(folder, out stamp)) : FsError.OfStatus(status);
    }

    public AccessList? ReadAccess(IHeld item)
    {
        if (WindowsFiles.ReadAccess(Of(item)) is { } list) return list;
        // The handle may not have the right to read it; another one that only reads does no harm.
        // It also asks to read attributes, which ReadStamp needs for the identity check below.
        if (WindowsFiles.FinalPath(Of(item), out var path) != 0) return null;
        var status = WindowsFiles.LookAt(path, Native.ReadControl | Native.FileReadAttributes, out var again, Native.OpenReparsePoint);
        // Opened by its path, so it must prove to be the same item.
        using (again)
            return NtStatus.Ok(status) && WindowsFiles.ReadStamp(Of(item), out var held) == 0
                && WindowsFiles.ReadStamp(again, out var opened) == 0 && held!.Id.IsSameAs(opened!.Id)
                ? WindowsFiles.ReadAccess(again) : null;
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
        public unsafe FsError CheckHandle(out long size)
        {
            size = 0;
            if (handle.IsClosed || handle.IsInvalid) return new(FsKind.Other);
            Native.StandardInfo info;
            if (!Native.GetFileInformationByHandleEx(handle, Native.FileStandardInfo, &info, (uint)sizeof(Native.StandardInfo)))
            {
                var error = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
                return error == 0 ? new(FsKind.Other) : FsError.OfWin32(error);
            }
            size = info.EndOfFile;
            return info.DeletePending == 0 && info.Directory == 0 ? default : new(FsKind.Other);
        }

        public FsError Read(long at, Span<byte> into, out int read) => FsError.OfWin32(WindowsFiles.Read(handle, at, into, out read));
        public void Dispose() => handle.Dispose();
    }

    public FsError FileSystem(IHeld item, out string name) =>
        FsError.OfWin32(WindowsFiles.FileSystemName(Of(item), out name));

    public FsError OpenContent(IHeld file, string stream, bool pastCache, bool noWriters, out IContent? content)
    {
        var status = WindowsFiles.OpenContent(Of(file), stream, pastCache, noWriters, out var handle);
        if (NtStatus.Ok(status))
        {
            content = new Content(handle);
            return default;
        }
        handle.Dispose();
        content = null;
        return FsError.OfStatus(status);
    }

    public FsError Streams(IHeld item, out IReadOnlyList<NamedStream> streams) =>
        FsError.OfWin32(WindowsFiles.Streams(Of(item), out streams));

    public FsError KeepsStreams(IHeld folder, out bool keeps) => FsError.OfWin32(WindowsFiles.KeepsStreams(Of(folder), out keeps));

    public FsError SetBasic(IHeld item, FileAttributes attributes, long modified, long created = 0) =>
        FsError.OfWin32(WindowsFiles.SetBasic(Of(item), attributes, modified, created));

    public FsError Flush(IHeld item) => FsError.OfWin32(WindowsFiles.Flush(Of(item)));

    public FsError Copy(IHeld sourceFolder, string sourceName, IHeld targetFolder, string targetName, ICopyWatch watch)
    {
        // The paths come from the held folders, never from what the user typed.
        string from, to;
        if (_folders is not null)
        {
            if (!_folders.From.Location((Held)sourceFolder, out from) || !_folders.To.Location((Held)targetFolder, out to))
                return new(FsKind.ProofLost);
        }
        else
        {
            var error = WindowsFiles.FinalPath(Of(sourceFolder), out from);
            if (error != 0) return FsError.OfWin32(error);
            error = WindowsFiles.FinalPath(Of(targetFolder), out to);
            if (error != 0) return FsError.OfWin32(error);
        }
        var result = WindowsFiles.Copy(WindowsFiles.Join(from, sourceName), WindowsFiles.Join(to, targetName), watch,
            Of(targetFolder), openReparsePoint: _folders is not null);
        // An HRESULT that carries a Windows error has it in the low half.
        return result >= 0 ? default : FsError.OfWin32((result & 0x7FFF_0000) == 0x0007_0000 ? result & 0xFFFF : result);
    }
}

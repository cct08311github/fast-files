using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.Core.Operations;

internal static class PermissionPair
{
    public static bool PlainFile(ItemStamp? item) =>
        item is { IsFolder: false, Links: 1, ReparseTag: 0 }
        && (item.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Encrypted
            | FileOperations.OnlineOnly)) == 0;

    public static bool EmptyCopy(ItemStamp? item, IReadOnlyList<NamedStream>? streams) =>
        PlainFile(item) && item!.Size == 0 && streams is { Count: 0 };

    public static bool CanMatch(ItemStamp? original, ItemStamp? copy) =>
        PlainFile(original) && PlainFile(copy) && (original!.Attributes & FileAttributes.ReadOnly) == 0
        && original.Id.Volume == copy!.Id.Volume && original.Id.OnServer == copy.Id.OnServer
        // Two files without known ids are told apart by the two handles that are held meanwhile.
        && !(original.Id.IsKnown && copy.Id.IsKnown && original.Id.MayBeSameAs(copy.Id));
}

/// <summary>Keep the exact ACEs in order, including fields the move warning does not interpret.</summary>
internal sealed class FileDacl
{
    private readonly byte[] _bytes;
    private FileDacl(byte[] bytes, bool protect) => (_bytes, Protected) = (bytes, protect);

    internal ReadOnlySpan<byte> Bytes => _bytes;
    internal bool Protected { get; }

    /// <summary>Protected, with one line: full control for whoever owns the item (OWNER RIGHTS, S-1-3-4).</summary>
    public static FileDacl OwnerOnly { get; } = new(
        [2, 0, 28, 0, 1, 0, 0, 0, 0, 0, 20, 0, 0xFF, 0x01, 0x1F, 0, 1, 1, 0, 0, 0, 0, 0, 3, 4, 0, 0, 0], true);

    public bool Matches(FileDacl? other) =>
        other is not null && Protected == other.Protected && Bytes.SequenceEqual(other.Bytes);

    internal delegate FsError ReadList(out FileDacl? list);

    internal static FsError ProtectCopy(ReadList read, Func<FileDacl, FsError> write, Func<FsError> probe, Func<bool> empty)
    {
        var error = read(out var before);
        if (!error.Ok) return Stop(error);
        if (before is null) return new(FsKind.Other);
        error = write(OwnerOnly);
        if (!error.Ok) return Recover(error);
        error = read(out var now);
        if (!error.Ok) return Recover(Stop(error));
        if (!OwnerOnly.Matches(now)) return new(FsKind.Other); // Never overwrite an unexpected list.

        error = probe();
        // CopyFile2 holds the writer during this probe. Only ERROR_SHARING_VIOLATION (32) is expected here.
        if (error.Ok || error is { Kind: FsKind.InUse, Code: 32 }) return default;
        return Recover(error);

        // Guard may excuse a denial on a change-only share. Never excuse a failed read or uncertain recovery.
        static FsError Stop(FsError first) => first.Kind == FsKind.AccessDenied ? new(FsKind.Other, first.Code) : first;

        FsError Recover(FsError first)
        {
            try
            {
                if (!empty() || !read(out var current).Ok) return Stop(first);
                if (before.Matches(current)) return first;
                if (!OwnerOnly.Matches(current)) return Stop(first);
                var restored = write(before);
                var readBack = read(out var final);
                return restored.Ok && readBack.Ok && before.Matches(final) ? first : Stop(first);
            }
            catch (ObjectDisposedException) { return Stop(first); }
        }
    }

    // The OS has checked the ACL. Exclude only unused capacity after the last ACE, not any part of an ACE.
    public static FileDacl? Read(ReadOnlySpan<byte> acl, ushort control)
    {
        const ushort present = 0x0004, protect = 0x1000;
        if ((control & present) == 0 || acl.Length < 8 || acl.Length % 4 != 0 || acl[0] is not (2 or 4)
            || BinaryPrimitives.ReadUInt16LittleEndian(acl[2..]) != acl.Length) return null;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(acl[4..]);
        var used = 8;
        for (var i = 0; i < count; i++)
        {
            // Only known allow/deny ACE types, including object and callback forms. Keep their whole bodies.
            if (acl.Length - used < 4 || acl[used] is not (0 or 1 or 4 or 5 or 6 or 9 or 10 or 11 or 12)) return null;
            var size = BinaryPrimitives.ReadUInt16LittleEndian(acl[(used + 2)..]);
            if (size < 16 || size % 4 != 0 || size > acl.Length - used) return null;
            used += size;
        }
        var bytes = acl[..used].ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), (ushort)used);
        return new(bytes, (control & protect) != 0);
    }
}

internal sealed partial class WindowsFileSystem
{
    private const int FileObject = 1;
    private const uint DaclInformation = 4;

    private static unsafe FsError ReadDacl(SafeFileHandle handle, out FileDacl? result)
    {
        result = null;
        nint list, descriptor;
        var error = Native.GetSecurityInfo(handle, FileObject, DaclInformation, null, null, &list, null, &descriptor);
        if (error != 0) return FsError.OfWin32(error);
        try
        {
            // A null DACL would grant everyone access. An empty but valid DACL is quite different.
            if (descriptor == 0 || list == 0 || !Native.IsValidAcl(list)) return new(FsKind.Other);
            ushort control;
            uint revision;
            if (!Native.GetSecurityDescriptorControl(descriptor, &control, &revision))
            {
                error = Marshal.GetLastPInvokeError();
                return error == 0 ? new(FsKind.Other) : FsError.OfWin32(error);
            }
            if (revision != 1) return new(FsKind.Other);
            result = FileDacl.Read(new ReadOnlySpan<byte>((void*)list, ((ushort*)list)[1]), control);
            return result is null ? new(FsKind.Other) : default;
        }
        finally { Native.LocalFree(descriptor); }
    }

    private static unsafe FsError SetDacl(SafeFileHandle writer, FileDacl wanted)
    {
        const uint protect = 0x8000_0000, unprotect = 0x2000_0000;
        var flags = DaclInformation | (wanted.Protected ? protect : unprotect);
        fixed (byte* list = wanted.Bytes)
            return FsError.OfWin32(Native.SetSecurityInfo(writer, FileObject, flags, 0, 0, (nint)list, 0));
    }

    public FsError MakePrivate(IHeld copy)
    {
        try
        {
            // The copy still writes through this handle, so it is opened once more for the list only.
            const uint all = Native.ShareRead | Native.ShareWrite | Native.ShareDelete;
            const uint rights = Native.ReadControl | Native.WriteDac;
            var held = Of(copy);
            var opened = Reopen(held, rights, all, Native.OpenReparsePoint, out var again);
            if (!opened.Ok) return opened;
            using (again)
                return FileDacl.ProtectCopy((out FileDacl? list) => ReadDacl(again!, out list),
                    wanted => SetDacl(again!, wanted), Probe, Empty);

            bool Empty() => WindowsFiles.ReadStamp(held, out var stamp) == 0
                && WindowsFiles.Streams(held, out var streams) == 0 && PermissionPair.EmptyCopy(stamp, streams);

            FsError Probe()
            {
                // A server may keep the line and not honour it. Then the file could not be finished or removed later.
                const uint later = Native.Delete | Native.FileReadAttributes | Native.FileWriteAttributes;
                var error = Reopen(held, later, all, Native.OpenReparsePoint, out var probe);
                probe?.Dispose();
                return error;
            }
        }
        catch (ObjectDisposedException) { return new(FsKind.Other); }
    }

    public FsError ReadExactAccess(IHeld item, out FileDacl? list)
    {
        list = null;
        try
        {
            var error = ReadDacl(Of(item), out list);
            if (error.Kind != FsKind.AccessDenied) return error;
            // A handle that was not opened to read the list.
            const uint all = Native.ShareRead | Native.ShareWrite | Native.ShareDelete;
            error = Reopen(Of(item), Native.ReadControl, all, Native.OpenReparsePoint, out var again);
            if (!error.Ok) return error;
            using (again) return ReadDacl(again!, out list);
        }
        catch (ObjectDisposedException) { return new(FsKind.Other); }
    }

    public FsError MatchPermissions(IHeld original, IHeld copy, bool apply)
    {
        if (original is not Held guard || !guard.HeldFor(Use.ReadForMove)
            || copy is not Held temp || !temp.HeldFor(Use.Finish)) return new(FsKind.Other);
        try
        {
            var error = Stamp(guard, out var old);
            if (!error.Ok) return error;
            error = Stamp(temp, out var made);
            if (!error.Ok) return error;
            if (!PermissionPair.CanMatch(old, made)) return new(FsKind.Other);
            error = ReadDacl(guard.Handle, out var wanted);
            if (!error.Ok) return error;
            error = VisitCopy(null, out var initial);
            if (!error.Ok) return error;
            if (!wanted!.Matches(initial))
            {
                if (!apply) return new(FsKind.Other);
                error = VisitCopy(initial, out _);
                if (!error.Ok) return error;
                error = VisitCopy(null, out var final);
                if (!error.Ok) return error;
                if (!wanted.Matches(final)) return new(FsKind.Other);
            }
            error = Stamp(temp, out var now);
            if (!error.Ok) return error;
            if (!temp.HeldFor(Use.Finish) || !SameCopy(now)) return new(FsKind.Other);
            return CheckOriginal();

            bool SameCopy(ItemStamp? seen) => PermissionPair.PlainFile(seen)
                // Reopened from the held copy, so without an id only the form of the answer can be compared.
                && made!.Id == seen!.Id && made.Id.OnServer == seen.Id.OnServer;

            FsError CheckOriginal()
            {
                var read = ReadDacl(guard.Handle, out var current);
                if (!read.Ok) return read;
                read = Stamp(guard, out var latest);
                if (!read.Ok) return read;
                return guard.HeldFor(Use.ReadForMove) && wanted!.Matches(current)
                    && old == latest && old!.Id.OnServer == latest!.Id.OnServer ? default : new(FsKind.Other);
            }

            // A write requires the very list we observed before asking for WRITE_DAC. All opens go through
            // the held copy. Its Finish handle stays open and excludes writers and renames the whole time.
            FsError VisitCopy(FileDacl? expected, out FileDacl? list)
            {
                list = null;
                const uint all = Native.ShareRead | Native.ShareWrite | Native.ShareDelete;
                var rights = Native.FileReadAttributes | Native.ReadControl | (expected is null ? 0 : Native.WriteDac);
                var opened = Reopen(temp.Handle, rights, all, Native.OpenReparsePoint, out var again);
                if (!opened.Ok) return opened;
                using (again)
                {
                    var code = WindowsFiles.ReadStamp(again!, out var seen);
                    if (code != 0) return FsError.OfWin32(code);
                    if (!SameCopy(seen)) return new(FsKind.Other);
                    var read = ReadDacl(again!, out list);
                    if (!read.Ok || expected is null) return read;
                    if (!expected.Matches(list)) return new(FsKind.Other);
                    var check = CheckOriginal();
                    if (!check.Ok) return check;
                    check = Stamp(temp, out var current);
                    if (!check.Ok) return check;
                    if (!temp.HeldFor(Use.Finish) || !SameCopy(current)) return new(FsKind.Other);
                    return SetDacl(again!, wanted!);
                }
            }
        }
        catch (ObjectDisposedException) { return new(FsKind.Other); }
    }
}

using Microsoft.Win32.SafeHandles;

namespace FastFiles.Core.Operations;

internal static partial class WindowsFiles
{
    // A root is the only path supplied by the caller. File contents and duplicates are strictly local.
    internal static SafeFileHandle? OpenSearchRoot(string folder, bool localOnly)
    {
        if (DeviceDirectory(folder) is { } physical)
            return OpenSearchFolder(null, physical, localOnly, physicalRoot: true);
        // A user can explicitly request names on a share or mapped drive. Windows can resolve the
        // components leading to that starting directory. We check the directory itself and always
        // guard relative opens below it. Never retry a refused local open this way.
        if (localOnly || SafeNames.NtPath(folder) is not { } path) return null;
        return OpenSearchFolder(null, path, localOnly: false);
    }

    internal static SafeFileHandle? OpenSearchChild(SafeFileHandle parent, string name, bool localOnly) =>
        SafeNames.IsReachable(name) ? OpenSearchFolder(parent, name, localOnly) : null;

    private static SafeFileHandle? OpenSearchFolder(SafeFileHandle? parent, string path, bool localOnly,
        bool physicalRoot = false)
    {
        const uint metadata = Native.FileReadAttributes | Native.Synchronize;
        const uint share = Native.ShareRead | Native.ShareWrite | Native.ShareDelete;
        const uint options = Native.OpenReparsePoint | Native.OpenNoRecall;
        const uint guarded = Native.ObjectCaseInsensitive | Native.ObjectDontReparse;
        var attributes = physicalRoot || localOnly || parent is not null ? guarded : Native.ObjectCaseInsensitive;
        var status = Create(parent, path, metadata, share, Native.FileOpen, options, attributes, out var first);
        using (first)
        {
            if (!NtStatus.Ok(status) || Inspect(first) is not { } before) return null;
            // Directory-list access has the same numeric value as file-data access. Request it only
            // on the directory just checked, through its handle and an empty relative name. Name-only
            // searches can rely on that reopen even on a server that supplies no file IDs.
            status = Create(first, string.Empty, metadata | Native.FileListDirectory, share, Native.FileOpen,
                options, guarded, out var listing);
            var keep = false;
            try
            {
                if (!NtStatus.Ok(status) || Inspect(listing) is not { } now
                    || before.Id != now.Id || before.Id.OnServer != now.Id.OnServer) return null;
                keep = true;
                return listing;
            }
            finally { if (!keep) listing.Dispose(); }
        }

        ItemStamp? Inspect(SafeFileHandle handle)
        {
            const uint disk = 1;
            return Native.GetFileType(handle) == disk && ReadStamp(handle, out var stamp) == 0
                && SearchListing.CanList(stamp, localOnly, physicalRoot) ? stamp : null;
        }
    }
}

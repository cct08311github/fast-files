using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.Core.Operations;

/// <summary>Read an existing private file or create a new one. No overwrite, fallback or automatic cleanup.</summary>
internal static class LocalStateFiles
{
    internal static string Folder(string localData)
    {
        if (string.IsNullOrEmpty(localData) || localData.Length > 32_767 || !SafeNames.IsWellFormedUtf16(localData)
            || Settings.FileIn(localData) is not { } settings)
            throw new IOException();
        var folder = Path.GetDirectoryName(settings)!;
        if (OperatingSystem.IsWindows()) return folder.Replace('/', '\\');

        // Test hosts also use a private, existing directory. Do not follow static links.
        if (Path.GetFullPath(folder) != folder) throw new IOException();
        for (var parent = new DirectoryInfo(folder); parent is not null; parent = parent.Parent)
            if (!PreviewFile.Ordinary(parent.Attributes)) throw new IOException();
        return folder;
    }

    internal static FileStream Open(string localData, string name, bool create, bool prepareFolder = false, bool removable = false)
    {
        if (!SafeNames.IsNewName(name)) throw new IOException();
        var folder = Folder(localData);
        if (OperatingSystem.IsWindows()) return OpenWindows(folder, name, create, create && prepareFolder, create && removable);

        var path = Path.Combine(folder, name);
        if (!create)
        {
            var file = new FileInfo(path);
            if (!PreviewFile.Ordinary(file.Attributes) || file.Attributes.HasFlag(FileAttributes.Directory)) throw new IOException();
            if (file.Length == 0) throw new InvalidDataException();
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }
        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Read,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
    }

    // The ordinary NTFS profile grants access to the user, Local System (S-1-5-18) and the local
    // Administrators group (S-1-5-32-544). AccessList uses their binary SIDs in hex, never account names.
    internal static bool Private(AccessList? access, string user)
    {
        const string system = "010100000000000512000000", admins = "01020000000000052000000020020000";
        bool Trusted(string sid) => sid == user || sid is system or admins;
        return user.Length > 0 && access is not null && Trusted(access.Owner)
            && access.Aces.All(ace => ace.Deny || ace.Mask == 0 || Trusted(ace.Sid));
    }

    [SupportedOSPlatform("windows")]
    private static string CurrentUser() => new WindowsFileSystem().CurrentUser()?.User ?? throw new IOException();

    // Check the held object itself before the header and again before every record. An inherited list might
    // change while the application is running. Never try to fix a user's permissions or reopen by name.
    internal static void CheckOutput(FileStream output)
    {
        if (OperatingSystem.IsWindows()) CheckHandle(output.SafeFileHandle, folder: false, CurrentUser());
    }

    [SupportedOSPlatform("windows")]
    private static void CheckHandle(SafeFileHandle handle, bool folder, string user)
    {
        const uint disk = 1;
        if (Native.GetFileType(handle) != disk || WindowsFiles.ReadStamp(handle, out var stamp) != 0
            || stamp is not { Id.IsKnown: true, Id.OnServer: false, ReparseTag: 0 }
            || stamp.IsFolder != folder || !folder && stamp.Links != 1 || !PreviewFile.Ordinary(stamp.Attributes)
            || !Private(WindowsFiles.ReadAccess(handle), user)) throw new IOException();
    }

    [SupportedOSPlatform("windows")]
    private static SafeFileHandle OpenFolder(string folder, string physical, string user, bool prepareFolder)
    {
        try { return WindowsFiles.OpenStateFolder(physical); }
        catch (IOException e) when (prepareFolder && unchecked((uint)e.HResult) == NtStatus.ObjectNameNotFound)
        {
            // First run, before settings have been saved. Only create the fixed child of an existing,
            // private data directory. Another process winning the race can wait for the next report.
            const string child = "FastFiles";
            var root = WindowsFiles.DeviceDirectory(Path.GetDirectoryName(folder)!) ?? throw new IOException();
            if (WindowsFiles.Join(root, child) != physical) throw new IOException();
            using var data = WindowsFiles.OpenStateFolder(root);
            CheckHandle(data, folder: true, user);
            if (WindowsFiles.FinalPath(data, Native.VolumeNameNt, out var actual) != 0 || actual != root)
                throw new IOException();
            var status = WindowsFiles.Open(data, child, Native.FileReadAttributes | Native.ReadControl,
                Native.ShareRead | Native.ShareWrite, out var created, Native.FileCreate, Native.DirectoryFile,
                refuseReparse: true);
            if (NtStatus.Ok(status)) return created;
            created.Dispose();
            throw new IOException("Cannot create the local folder.", unchecked((int)status));
        }
    }

    [SupportedOSPlatform("windows")]
    private static void CheckFolder(SafeFileHandle folder, string physical, string user)
    {
        CheckHandle(folder, folder: true, user);
        if (WindowsFiles.FinalPath(folder, Native.VolumeNameNt, out var actual) != 0 || actual != physical)
            throw new IOException();
    }

    [SupportedOSPlatform("windows")]
    internal static SafeFileHandle OpenListing(string folder)
    {
        var user = CurrentUser();
        var physical = WindowsFiles.DeviceDirectory(folder) ?? throw new IOException();
        using var parent = WindowsFiles.OpenStateFolder(physical);
        CheckFolder(parent, physical, user);
        var status = WindowsFiles.ReopenStateFolder(parent, out var listing);
        try
        {
            if (!NtStatus.Ok(status)) throw new IOException();
            CheckFolder(listing, physical, user);
            return listing;
        }
        catch
        {
            listing.Dispose();
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static FileStream OpenWindows(string folder, string name, bool create, bool prepareFolder, bool removable)
    {
        var user = CurrentUser();
        var physical = WindowsFiles.DeviceDirectory(folder) ?? throw new IOException();
        using var parent = OpenFolder(folder, physical, user, prepareFolder);
        CheckFolder(parent, physical, user);

        const uint metadata = Native.FileReadAttributes | Native.ReadControl;
        var status = WindowsFiles.Open(parent, name, create ? metadata | Native.FileWriteData | (removable ? Native.Delete : 0) : metadata,
            create ? Native.ShareRead : Native.ShareRead | Native.ShareWrite,
            out var file, create ? Native.FileCreate : Native.FileOpen,
            Native.NonDirectoryFile | Native.OpenNoRecall, refuseReparse: true);
        try
        {
            if (!NtStatus.Ok(status)) throw new IOException("Cannot open the local file.", unchecked((int)status));
            CheckHandle(file, folder: false, user);
            if (!WindowsFiles.PreviewPathStillMatches(file, folder, name, WindowsFiles.Join(physical, name)))
                throw new IOException();
            if (!create)
            {
                // Ask for data only after checking the metadata and the ACL. The empty name reopens this object.
                status = WindowsFiles.ReopenPreview(file, out var input);
                file.Dispose();
                file = input;
                if (!NtStatus.Ok(status)) throw new IOException();
            }
            return new FileStream(file, create ? FileAccess.Write : FileAccess.Read);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }
}

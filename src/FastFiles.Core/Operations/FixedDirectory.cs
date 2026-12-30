using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.Core.Operations;

/// <summary>A checked parent on a fixed NTFS volume. No ancestor traversal via aliases or reparse points.</summary>
internal sealed partial class FixedDirectory : IDisposable
{
    private readonly string _physical, _root;
    private readonly WindowsFileSystem.Held _parent;

    [SupportedOSPlatform("windows")]
    private FixedDirectory(string folder, string physical, string root, Guid volume, ItemStamp original,
        WindowsFileSystem.Held parent) =>
        (Folder, _physical, _root, Volume, Original, _parent) = (folder, physical, root, volume, original, parent);

    internal string Folder { get; }
    internal string Device => _physical[..^(Folder.Length - 2)];
    internal Guid Volume { get; }
    internal ItemStamp Original { get; }
    [SupportedOSPlatform("windows")]
    internal SafeFileHandle Handle => _parent.Handle;

    // Callers expose placeholders for the entire synchronous operation.
    [SupportedOSPlatform("windows")]
    internal static FixedDirectory? Open(string folder, CancellationToken stop)
    {
        if (stop.IsCancellationRequested || folder.Contains('/') || folder.Length > 3 && folder[^1] == '\\'
            || WindowsFiles.DeviceDirectory(folder) is not { } physical) return null;
        using var initial = new WindowsFileSystem.Held(WindowsFiles.OpenStateFolder(physical));
        if (Stamp(initial, directory: true) is not { } original
            || WindowsFiles.FinalPath(initial.Handle, Native.VolumeNameGuid, out var path) != 0
            || !VolumeRoot(path, out var root, out var volume)
            || GetDriveTypeW(root) != DriveType.Fixed
            || !PathsMatch(initial.Handle, folder, physical, root)
            || stop.IsCancellationRequested) return null;

        // Attribute access alone does not exclude a rename. Reopen this same directory for listing.
        var status = WindowsFiles.ReopenStateFolder(initial.Handle, out var listing);
        var parent = new WindowsFileSystem.Held(listing);
        var keep = false;
        try
        {
            if (!NtStatus.Ok(status) || Stamp(parent, directory: true) != original
                || !PathsMatch(listing, folder, physical, root) || WindowsFiles.DeviceDirectory(folder) != physical
                || stop.IsCancellationRequested) return null;
            var held = new FixedDirectory(folder, physical, root, volume, original, parent);
            keep = true;
            return held;
        }
        finally { if (!keep) parent.Dispose(); }
    }

    [SupportedOSPlatform("windows")]
    internal bool Current() => Stamp(_parent, directory: true) == Original && PathsMatch(Handle, Folder, _physical, _root)
        && SameDrive();

    [SupportedOSPlatform("windows")]
    internal bool SameDrive() => WindowsFiles.DeviceDirectory(Folder) == _physical;

    [SupportedOSPlatform("windows")]
    internal bool Matches(WindowsFileSystem.Held file, string name, ItemStamp original) =>
        file.KeepsWritersOut && Stamp(file, directory: false) == original
        && PathsMatch(file.Handle, WindowsFiles.Join(Folder, name), WindowsFiles.Join(_physical, name), _root);

    // Creating a temporary file changes directory times. Check the held object and all path forms
    // without using those times. A failed GUID lookup must never fall back to a DOS path.
    [SupportedOSPlatform("windows")]
    internal bool Location(WindowsFileSystem.Held opened, out string path)
    {
        path = _root + Folder[3..];
        return Stamp(opened, directory: true) is { } now && now.Id.IsSameAs(Original.Id)
            && now.Created == Original.Created && PathsMatch(opened.Handle, Folder, _physical, _root) && SameDrive();
    }

    // Inspect metadata before asking for data access. Neither open follows a link. No protection for other streams.
    [SupportedOSPlatform("windows")]
    internal WindowsFileSystem.Held? OpenFile(FileEntry entry, CancellationToken stop, out ItemStamp? seen)
    {
        seen = null;
        if (stop.IsCancellationRequested || !Launching.CanSendName(entry.Name) || entry.IsFolder
            || !PreviewFile.Ordinary(entry.Attributes)) return null;
        const uint options = Native.NonDirectoryFile | Native.OpenNoRecall;
        var status = WindowsFiles.Open(Handle, entry.Name, Native.FileReadAttributes,
            Native.ShareRead | Native.ShareWrite | Native.ShareDelete, out var first, options: options, refuseReparse: true);
        using var metadata = new WindowsFileSystem.Held(first);
        if (!NtStatus.Ok(status) || Stamp(metadata, directory: false) is not { } original
            || !PreviewFile.Matches(entry, original, null) || original.Id.Volume != Original.Id.Volume
            || original.Id.IsSameAs(Original.Id)
            || !PathsMatch(first, WindowsFiles.Join(Folder, entry.Name), WindowsFiles.Join(_physical, entry.Name), _root)
            || stop.IsCancellationRequested) return null;

        const uint read = Native.FileReadData | Native.FileReadAttributes;
        status = WindowsFiles.Open(Handle, entry.Name, read, Native.ShareRead, out var handle, options: options, refuseReparse: true);
        var file = new WindowsFileSystem.Held(handle, read, Native.ShareRead);
        try
        {
            if (!NtStatus.Ok(status) || !Matches(file, entry.Name, original) || stop.IsCancellationRequested) return null;
            seen = original;
            return file;
        }
        finally { if (seen is null) file.Dispose(); }
    }

    [SupportedOSPlatform("windows")]
    private static unsafe ItemStamp? Stamp(WindowsFileSystem.Held item, bool directory)
    {
        const uint disk = 1;
        Native.StandardInfo standard;
        if (Native.GetFileType(item.Handle) != disk || WindowsFiles.FileSystemName(item.Handle, out var system) != 0
            || !string.Equals(system, "NTFS", StringComparison.OrdinalIgnoreCase)
            || WindowsFiles.ReadStamp(item.Handle, out var stamp) != 0
            || stamp is not { Id.IsKnown: true, Id.OnServer: false, ReparseTag: 0, Links: 1 }
            || stamp.IsFolder != directory || !PreviewFile.Ordinary(stamp.Attributes)
            || !Native.GetFileInformationByHandleEx(item.Handle, Native.FileStandardInfo, &standard, (uint)sizeof(Native.StandardInfo))
            || standard.DeletePending != 0 || standard.NumberOfLinks != 1 || (standard.Directory != 0) != directory
            || !directory && standard.EndOfFile != stamp.Size) return null;
        return stamp;
    }

    [SupportedOSPlatform("windows")]
    private static bool PathsMatch(SafeFileHandle handle, string dos, string physical, string root) =>
        WindowsFiles.FinalPath(handle, Native.VolumeNameNt, out var nt) == 0 && nt == physical
        && WindowsFiles.FinalPath(handle, Native.VolumeNameDos, out var drive) == 0 && drive == @"\\?\" + dos
        && WindowsFiles.FinalPath(handle, Native.VolumeNameGuid, out var volume) == 0 && volume == root + dos[3..];

    internal static bool VolumeRoot(string path, out string root, out Guid volume)
    {
        const string prefix = @"\\?\Volume{";
        var end = prefix.Length + 36;
        root = "";
        volume = default;
        if (path.Length < end + 2 || !path.StartsWith(prefix, StringComparison.Ordinal)
            || path[end] != '}' || path[end + 1] != '\\') return false;
        var text = path.AsSpan(prefix.Length, 36);
        if (!Guid.TryParseExact(text, "D", out var id) || id == Guid.Empty
            || !text.Equals(id.ToString("D").AsSpan(), StringComparison.OrdinalIgnoreCase)) return false;
        volume = id;
        root = path[..(end + 2)];
        return true;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial DriveType GetDriveTypeW(string root);

    public void Dispose()
    {
        if (OperatingSystem.IsWindows()) _parent.Dispose();
    }
}

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.Core.Operations;

/// <summary>
/// A read-only snapshot for the Windows checks. It has no live handles and cannot authorise a deletion.
/// The absence of a policy veto says nothing about per-volume preferences, space or a Windows warning.
/// </summary>
internal static partial class RecycleInspection
{
    // Even when the policy or elevation blocks the candidate, the test can check what the handles showed.
    internal static RecycleInput? Inspect(Listing? listing, ReadOnlySpan<int> indexes, out RecycleObservation? evidence,
        CancellationToken stop = default, Action? beforeFinalCheck = null)
    {
        evidence = null;
        if (!OperatingSystem.IsWindows() || stop.IsCancellationRequested || indexes is not [var index]
            || listing is not { Complete: true, Problem: null, Folder: { } folder }
            || Selection.From(listing, [index], out _) is not { Items: [{ HasCaseTwin: false } selected] }
            || !PreviewFile.LocalPath(folder) || folder.Contains('/') || folder.Length > 3 && folder[^1] == '\\'
            || !Launching.CanSendName(selected.Name) || WindowsFiles.Join(folder, selected.Name).Length >= 260
            || listing[index].IsFolder || !PreviewFile.Ordinary(selected.Attributes)) return null;

        try
        {
            // Work synchronously on the same thread, exposing placeholders for the entire inspection.
            const sbyte expose = 2;
            var previous = Native.RtlSetThreadPlaceholderCompatibilityMode(expose);
            if (previous < 0) return null;
            RecycleObservation? found;
            bool restored;
            try { found = Observe(folder, listing[index], stop, beforeFinalCheck); }
            finally { restored = Native.RtlSetThreadPlaceholderCompatibilityMode(previous) == expose; }
            if (!restored || found is null || stop.IsCancellationRequested) return null;
            var candidate = RecycleInput.Preflight(listing, [index], found);
            if (stop.IsCancellationRequested) return null;
            evidence = found;
            return candidate;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or System.ComponentModel.Win32Exception or EntryPointNotFoundException or NotSupportedException)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static RecycleObservation? Observe(string folder, FileEntry entry, CancellationToken stop, Action? beforeFinalCheck)
    {
        if (WindowsFiles.DeviceDirectory(folder) is not { } physical || stop.IsCancellationRequested) return null;
        // Resolve the drive first. Open the NT device path without following links, never a drive alias.
        IFileSystem files = new WindowsFileSystem();
        using var initial = new WindowsFileSystem.Held(WindowsFiles.OpenStateFolder(physical));
        if (Stamp(files, initial, directory: true) is not { } originalParent
            || WindowsFiles.FinalPath(initial.Handle, Native.VolumeNameGuid, out var path) != 0
            || !VolumeRoot(path, out var root, out var volume)
            || GetDriveTypeW(root) != DriveType.Fixed
            || !PathsMatch(initial.Handle, folder, physical, root)
            || stop.IsCancellationRequested) return null;

        // Attribute access alone does not exclude a rename. Reopen this same directory for listing,
        // sharing reads and writes but not deletes, and hold it until both final checks finish.
        var status = WindowsFiles.ReopenStateFolder(initial.Handle, out var listing);
        using var parent = new WindowsFileSystem.Held(listing);
        if (!NtStatus.Ok(status) || Stamp(files, parent, directory: true) != originalParent
            || !PathsMatch(listing, folder, physical, root)
            || stop.IsCancellationRequested) return null;

        // Inspect the leaf's metadata before asking for a read handle. Neither open follows a link.
        const uint options = Native.NonDirectoryFile | Native.OpenNoRecall;
        status = WindowsFiles.Open(parent.Handle, entry.Name, Native.FileReadAttributes,
            Native.ShareRead | Native.ShareWrite | Native.ShareDelete, out var first, options: options, refuseReparse: true);
        using var metadata = new WindowsFileSystem.Held(first);
        var full = WindowsFiles.Join(folder, entry.Name);
        var native = WindowsFiles.Join(physical, entry.Name);
        if (!NtStatus.Ok(status) || Stamp(files, metadata, directory: false) is not { } original
            || !PreviewFile.Matches(entry, original, null) || original.Id.Volume != originalParent.Id.Volume
            || original.Id.IsSameAs(originalParent.Id) || !PathsMatch(first, full, native, root)
            || stop.IsCancellationRequested) return null;

        // Share reads only while checking the main stream. No file data is read. This does not guard other streams.
        const uint read = Native.FileReadData | Native.FileReadAttributes;
        status = WindowsFiles.Open(parent.Handle, entry.Name, read, Native.ShareRead, out var handle,
            options: options, refuseReparse: true);
        using var file = new WindowsFileSystem.Held(handle, read, Native.ShareRead);
        if (!NtStatus.Ok(status) || !file.KeepsWritersOut || Stamp(files, file, directory: false) != original
            || !PathsMatch(handle, full, native, root) || stop.IsCancellationRequested) return null;

        var (policy, elevated) = ReadSettings();
        beforeFinalCheck?.Invoke(); // The Windows test requests rename access while both objects must still be held.
        if (Stamp(files, parent, directory: true) != originalParent || !PathsMatch(parent.Handle, folder, physical, root)
            || Stamp(files, file, directory: false) != original || !PathsMatch(handle, full, native, root)
            || WindowsFiles.DeviceDirectory(folder) != physical || stop.IsCancellationRequested) return null;
        var device = physical[..^(folder.Length - 2)];
        return new(folder, full, originalParent, original, device, DriveType.Fixed, "NTFS", policy, elevated, volume);
    }

    [SupportedOSPlatform("windows")]
    private static unsafe ItemStamp? Stamp(IFileSystem files, WindowsFileSystem.Held item, bool directory)
    {
        const uint disk = 1;
        Native.StandardInfo standard;
        if (Native.GetFileType(item.Handle) != disk || !files.FileSystem(item, out var system).Ok
            || !string.Equals(system, "NTFS", StringComparison.OrdinalIgnoreCase)
            || !files.Stamp(item, out var stamp).Ok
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

    [SupportedOSPlatform("windows")]
    private static (bool? Policy, bool? Elevated) ReadSettings()
    {
        // HKCU and the elevation flag must describe this process's user, not an impersonated one.
        using var other = WindowsIdentity.GetCurrent(ifImpersonating: true);
        if (other is not null) return (null, null);
        using var current = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        // TokenElevationTypeDefault says only that there is no linked token.
        // Ask for actual elevation, including on systems without split tokens.
        const int tokenElevation = 20;
        var success = GetTokenInformation(current.AccessToken, tokenElevation, out var elevated,
            sizeof(int), out var size);
        var raised = Elevation(success, size, elevated);

        // ADMX_WindowsExplorer/NoRecycleFiles is a user policy. Never write or create the key.
        const string explorer = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
        const uint dwordOnly = 0x10;
        nint user = unchecked((int)0x8000_0001); // HKEY_CURRENT_USER
        uint length = sizeof(uint);
        var status = RegGetValueW(user, explorer, "NoRecycleFiles", dwordOnly, out var type, out var value, ref length);
        return (Policy(status, type, length, value), raised);
    }

    internal static bool? Elevation(int success, int returned, int value) =>
        success == 0 || returned != sizeof(int) ? null : value != 0;

    // ERROR_FILE_NOT_FOUND means unconfigured. An access failure or malformed value is not an absent policy.
    internal static bool? Policy(int status, uint type, uint length, uint value) => status switch
    {
        2 => false,
        0 when type == 4 && length == sizeof(uint) && value <= 1 => value == 1,
        _ => null,
    };

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial DriveType GetDriveTypeW(string root);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32")]
    private static partial int GetTokenInformation(SafeAccessTokenHandle token, int kind, out int value, int size, out int needed);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegGetValueW(nint key, string subkey, string name, uint flags, out uint type,
        out uint data, ref uint bytes);
}

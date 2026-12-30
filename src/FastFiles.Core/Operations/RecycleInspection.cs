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
        using var parent = FixedDirectory.Open(folder, stop);
        if (parent is null) return null;
        using var file = parent.OpenFile(entry, stop, out var original);
        if (file is null || original is null) return null;

        var (policy, elevated) = ReadSettings();
        beforeFinalCheck?.Invoke(); // The Windows test requests rename access while both objects must still be held.
        if (!parent.Current() || !parent.Matches(file, entry.Name, original)
            || !parent.SameDrive() || stop.IsCancellationRequested) return null;
        return new(folder, WindowsFiles.Join(folder, entry.Name), parent.Original, original, parent.Device, DriveType.Fixed,
            "NTFS", policy, elevated, parent.Volume);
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
    [LibraryImport("advapi32")]
    private static partial int GetTokenInformation(SafeAccessTokenHandle token, int kind, out int value, int size, out int needed);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegGetValueW(nint key, string subkey, string name, uint flags, out uint type,
        out uint data, ref uint bytes);
}

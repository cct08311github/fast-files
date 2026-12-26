using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using FastFiles.Core;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.App;

/// <summary>
/// The folder of the user who runs this program. Asked from the part of Windows that keeps user profiles, for the
/// token of this process: the usual way loads much of the Windows shell first, which is slow on office computers.
/// Never taken from an environment variable here; only a moved data folder written with one is asked from Windows.
/// </summary>
internal static unsafe partial class UserFolder
{
    public static string Find()
    {
        if (OperatingSystem.IsWindows() && OfThisToken() is { } folder) return folder;
        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
    }

    /// <summary>
    /// The folder for local program data, also when it was moved elsewhere, read from where Windows keeps that: the
    /// usual way loads the shell. Null when it cannot be told.
    /// </summary>
    public static string? LocalData(string home)
    {
        if (!OperatingSystem.IsWindows()) return Path.Combine(home, ".local", "share");
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
            if (key?.GetValue("Local AppData", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string value)
                return Path.Combine(home, "AppData", "Local");
            return LocalFolder.FromRegistry(value, home,
                () => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    /// <summary>Whether Windows has loaded its shell into this process. Only looks, loads nothing.</summary>
    public static bool ShellLoaded => OperatingSystem.IsWindows() && GetModuleHandleW("shell32.dll") != 0;

    [SupportedOSPlatform("windows")]
    private static string? OfThisToken()
    {
        const int most = 1024;
        var path = stackalloc char[most];
        var length = most;
        using var user = WindowsIdentity.GetCurrent();
        if (GetUserProfileDirectoryW(user.AccessToken, path, &length) == 0) return null;
        var folder = new string(path);
        return Settings.IsLocalFull(folder) ? folder : null;
    }

    [LibraryImport("userenv"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetUserProfileDirectoryW(SafeAccessTokenHandle token, char* folder, int* length);

    [LibraryImport("kernel32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string name);
}

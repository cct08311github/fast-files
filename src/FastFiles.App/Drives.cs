using System.Runtime.InteropServices;

namespace FastFiles.App;

/// <summary>
/// The drives and their free space, always asked on a thread of its own: a drive or server that does not answer can
/// hold the question for a minute.
/// </summary>
internal static partial class Drives
{
    public sealed record Drive(string Name, bool Network, bool Fixed);

    /// <summary>A thread of its own, because a server that is gone can hold it for a minute.</summary>
    public static Task<T> Elsewhere<T>(Func<T> work) =>
        Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>Only the letter and the kind: asking for more makes Windows wait for servers that are gone.</summary>
    public static List<Drive> List()
    {
        var drives = new List<Drive>();
        if (!OperatingSystem.IsWindows()) return drives;
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                var kind = drive.DriveType;
                drives.Add(new Drive(drive.Name, kind == DriveType.Network, kind == DriveType.Fixed));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return drives;
    }

    /// <summary>"可用 1.2 GB / 4.0 GB", or nothing when Windows does not tell. Ask only about what the user has chosen.</summary>
    public static Task<string> SpaceOf(string folder) => Elsewhere(() =>
    {
        long free, total;
        if (OperatingSystem.IsWindows())
        {
            if (GetDiskFreeSpaceExW(folder, out free, out total, out _) == 0) return "";
        }
        else
        {
            try
            {
                var drive = new DriveInfo(folder);
                (free, total) = (drive.AvailableFreeSpace, drive.TotalSize);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return ""; }
        }
        return $"可用 {FileList.ShowSize(free)} / {FileList.ShowSize(total)}";
    });

    [LibraryImport("kernel32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetDiskFreeSpaceExW(string folder, out long free, out long total, out long totalFree);
}

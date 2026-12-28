using System.Runtime.InteropServices;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class RecycleContextFacts
{
    private static string TestDevicePath(SafeFileHandle root)
    {
        Assert.Equal(0, WindowsFiles.FinalPath(root, Native.VolumeNameNt, out var path));
        Assert.True(path.EndsWith('\\') && PreviewFile.LocalVolume(path.AsSpan(0, path.Length - 1)));
        return path;
    }

    // Only query names for the new disk. Never use a returned mapping for an open.
    private static unsafe (int Letter, int Volume) CheckDriveNames(string drive, Guid volume, string root)
    {
        if (drive is not [>= 'G' and <= 'Z', ':', '\\'] || volume == Guid.Empty) return (-1, -1);
        var physical = WindowsFiles.DeviceDirectory(drive);
        var letter = physical is null ? Read(drive[..2]) : TrialTrace.Result(0, physical == root);
        // A second successful query cannot turn the first refusal into approval.
        if (physical is null && letter == 0) letter = -2;
        return (letter, Read($"Volume{{{volume:D}}}"));

        int Read(string name)
        {
            var buffer = stackalloc char[512];
            var size = ReadMapping(name, buffer, 512);
            var error = Marshal.GetLastPInvokeError();
            if (size == 0) return TrialTrace.Result(error, null);
            if (size > 512) return -2;
            return TrialTrace.Result(0, TrialTrace.MatchesRoot(new ReadOnlySpan<char>(buffer, (int)size), root));
        }
    }

    // A single read-only observation after rejection, never an alternate way to admit a folder.
    // No returned path is passed on to an open. Compare names here, emit only numbers.
    private static unsafe void ObserveRejectedFolder(string folder, Guid volume, TrialTrace trace, CancellationToken stop)
    {
        trace.Record(TrialField.Stopped, stop.IsCancellationRequested ? 1 : 0);
        if (stop.IsCancellationRequested || volume == Guid.Empty) return;
        try
        {
            var physical = WindowsFiles.DeviceDirectory(folder);
            if (physical is null)
            {
                var drive = stackalloc char[512];
                var size = ReadMapping(folder[..2], drive, 512);
                trace.Record(TrialField.Device, size == 0 ? Marshal.GetLastPInvokeError() : -1);
                return;
            }
            trace.Record(TrialField.Device, 0);
            var guid = $"Volume{{{volume:D}}}";
            var names = stackalloc char[512];
            var length = ReadMapping(guid, names, 512);
            var error = Marshal.GetLastPInvokeError();
            if (length > 512) { trace.Record(TrialField.VolumeMap, -2); return; }
            var list = new ReadOnlySpan<char>(names, (int)length);
            var end = list.IndexOf('\0');
            var same = end > 0 && PreviewFile.LocalVolume(list[..end])
                && physical == string.Concat(list[..end], folder.AsSpan(2));
            trace.Record(TrialField.VolumeMap, TrialTrace.Result(length == 0 ? error : 0, same));
            if (!same) return;
            var root = @"\\?\" + guid + @"\";
            using var initial = WindowsFiles.OpenStateFolder(physical);
            trace.Record(TrialField.Type, (int)Native.GetFileType(initial));
            var fs = WindowsFiles.FileSystemName(initial, out var system);
            trace.Record(TrialField.SystemName, TrialTrace.Result(fs, system.Equals("NTFS", StringComparison.OrdinalIgnoreCase)));
            var read = WindowsFiles.ReadStamp(initial, out var stamp);
            trace.Record(TrialField.Stamp, TrialTrace.Result(read, stamp is null ? null :
                stamp is { IsFolder: true, Links: 1, ReparseTag: 0, Id.IsKnown: true, Id.OnServer: false }
                && PreviewFile.Ordinary(stamp.Attributes)));
            Native.StandardInfo details;
            var got = Native.GetFileInformationByHandleEx(initial, Native.FileStandardInfo, &details, (uint)sizeof(Native.StandardInfo));
            error = Marshal.GetLastPInvokeError();
            trace.Record(TrialField.Standard, TrialTrace.Result(got ? 0 : error,
                got ? details.DeletePending == 0 && details.NumberOfLinks == 1 && details.Directory != 0 : null));
            var expected = root + folder[3..];
            trace.Record(TrialField.GuidPath, PathStatus(initial, Native.VolumeNameGuid, expected));
            trace.Record(TrialField.NtPath, PathStatus(initial, Native.VolumeNameNt, physical));
            trace.Record(TrialField.DosPath, PathStatus(initial, Native.VolumeNameDos, @"\\?\" + folder));
            trace.Record(TrialField.DriveType, (int)FolderDriveType(root));
            if (stamp is not { IsFolder: true, ReparseTag: 0 } || stop.IsCancellationRequested) return;
            var status = WindowsFiles.ReopenStateFolder(initial, out var listing);
            using (listing)
            {
                trace.Record(TrialField.Reopen, unchecked((int)status));
                if (!NtStatus.Ok(status)) return;
                read = WindowsFiles.ReadStamp(listing, out var next);
                trace.Record(TrialField.SameStamp, TrialTrace.Result(read, next == stamp));
                trace.Record(TrialField.SamePath, TrialTrace.Result(0,
                    PathStatus(listing, Native.VolumeNameGuid, expected) == 0
                    && PathStatus(listing, Native.VolumeNameNt, physical) == 0
                    && PathStatus(listing, Native.VolumeNameDos, @"\\?\" + folder) == 0));
                trace.Record(TrialField.SameDevice, TrialTrace.Result(0, physical == WindowsFiles.DeviceDirectory(folder)));
            }
        }
        catch (Exception error) { trace.Record(TrialField.FolderError, error.HResult); }

        static int PathStatus(SafeFileHandle handle, uint type, string expected)
        {
            var error = WindowsFiles.FinalPath(handle, type, out var actual);
            return TrialTrace.Result(error, actual.Length == 0 ? null : actual == expected);
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial uint ReadMapping(string name, char* data, uint capacity);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDriveTypeW", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial DriveType FolderDriveType(string path);
}

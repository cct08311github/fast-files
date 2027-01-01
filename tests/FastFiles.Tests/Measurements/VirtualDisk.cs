using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FastFiles.Core.Operations;
using FastFiles.Tests.Facts;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.Tests.Measurements;

/// <summary>
/// Takes a disk that <see cref="TestDisk"/> made away at once, as if its cable were pulled, and brings it back. DiskPart
/// is far too slow for that. No handle of this class stays open, or the disk could not come back.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class VirtualDisk
{
    private const string Marker = "volume.marker";
    private readonly string _image, _mount;

    public VirtualDisk(string image, string mount)
    {
        if (!Path.GetExtension(image).Equals(".vhd", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The test disk must be a VHD.");
        (_image, _mount) = (image, mount);
        var name = stackalloc char[60];
        if (!GetVolumeNameForVolumeMountPointW(mount + @"\", name, 60))
            throw new InvalidOperationException($"No volume name: error {Marshal.GetLastPInvokeError()}");
        VolumeName = new string(name);
        File.WriteAllText(Path.Combine(mount, Marker), "");
    }

    /// <summary>\\?\Volume{...}\ with the last backslash.</summary>
    public string VolumeName { get; }

    public bool Detached { get; private set; }

    /// <param name="first">What runs once the disk is ready to be removed, so that opening it takes no time later.</param>
    public void Detach(Action? first = null)
    {
        using var disk = Open();
        first?.Invoke();
        Check("detach", DetachVirtualDisk(disk, 0, 0));
        Detached = true;
    }

    /// <summary>Attaches again and waits for the volume to be back in its folder.</summary>
    public void Attach()
    {
        const uint noDriveLetter = 0x2, permanent = 0x4;
        using (var disk = Open()) Check("attach", AttachVirtualDisk(disk, 0, noDriveLetter | permanent, 0, null, 0));
        Detached = false;
        if (Arrives()) return;
        // Only unmount the test volume. An unexpected volume must not be touched.
        if (Mounted()) Run.Program("mountvol.exe", [_mount + @"\", "/D"]);
        Run.Program("mountvol.exe", [_mount + @"\", VolumeName]);
        if (!Arrives()) throw new InvalidOperationException("The volume did not come back to its folder.");
    }

    /// <summary>Writes everything of the volume to the disk, so that only what comes after can be lost.</summary>
    public void Flush()
    {
        const uint readWrite = 0xC000_0000;
        var error = Other.Open(VolumeName.TrimEnd('\\'), readWrite, Other.All, out var volume);
        using (volume)
            if (error != 0 || !Native.FlushFileBuffers(volume))
                throw new InvalidOperationException($"Volume not flushed: error {(error != 0 ? error : Marshal.GetLastPInvokeError())}");
    }

    private bool Arrives()
    {
        var watch = Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(_mount, Marker)))
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(20)) return false;
            Thread.Sleep(100);
        }
        if (!Mounted()) throw new InvalidOperationException("The test volume could not be verified.");
        return true;
    }

    private bool Mounted()
    {
        var name = stackalloc char[60];
        if (!GetVolumeNameForVolumeMountPointW(_mount + @"\", name, 60)) return false;
        if (!VolumeName.Equals(new string(name), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The test volume could not be verified.");
        return true;
    }

    private SafeFileHandle Open()
    {
        // VIRTUAL_STORAGE_TYPE: a VHD of Microsoft. Access: attach to read and write, detach, ask.
        var kind = new StorageType { DeviceId = 2, VendorId = new Guid("EC984AEC-A0F9-47E9-901F-71415A66345B") };
        const uint access = 0x0002_0000 | 0x0004_0000 | 0x0008_0000;
        var error = OpenVirtualDisk(&kind, _image, access, 0, null, out var disk);
        if (error != 0) disk.Dispose();
        Check("open", error);
        return disk;
    }

    private static void Check(string what, uint error)
    {
        if (error != 0) throw new InvalidOperationException($"Virtual disk {what}: error {error}");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StorageType
    {
        public uint DeviceId;
        public Guid VendorId;
    }

    [LibraryImport("virtdisk", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint OpenVirtualDisk(StorageType* kind, string path, uint access, uint flags, void* parameters,
        out SafeFileHandle disk);
    [LibraryImport("virtdisk")]
    private static partial uint AttachVirtualDisk(SafeFileHandle disk, nint security, uint flags, uint providerFlags,
        void* parameters, nint overlapped);
    [LibraryImport("virtdisk")]
    private static partial uint DetachVirtualDisk(SafeFileHandle disk, uint flags, uint providerFlags);
    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeNameForVolumeMountPointW(string folder, char* name, uint size);
}

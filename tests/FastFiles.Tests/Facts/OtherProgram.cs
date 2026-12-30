using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.Tests.Facts;

/// <summary>
/// What another program, or a later commit, does with ordinary Windows calls: open with a chosen sharing, rename,
/// copy, make junctions, move permissions. Calls give the Windows error code, 0 for success.
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class Other
{
    public const uint All = 7; // Shares everything.

    /// <summary>The path with the prefix that stops Windows from changing names on the way.</summary>
    public static string Exact(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..]
        : @"\\?\" + path;

    public static int Open(string path, uint access, uint share, out SafeFileHandle handle)
    {
        // OPEN_EXISTING, with FILE_FLAG_BACKUP_SEMANTICS for folders and FILE_FLAG_OPEN_REPARSE_POINT.
        handle = CreateFileW(Exact(path), access, share, 0, 3, 0x0220_0000, 0);
        return handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
    }

    /// <summary>Opens and closes at once: whether it would be let in.</summary>
    public static int TryOpen(string path, uint access, uint share = All)
    {
        var error = Open(path, access, share, out var handle);
        handle.Dispose();
        return error;
    }

    public static int Move(string from, string to) => MoveFileExW(Exact(from), Exact(to), 0) ? 0 : Marshal.GetLastPInvokeError();

    public static int RemoveFolder(string path) => RemoveDirectoryW(Exact(path)) ? 0 : Marshal.GetLastPInvokeError();

    public static int DeleteFile(string path) => DeleteFileW(Exact(path)) ? 0 : Marshal.GetLastPInvokeError();

    /// <summary>Deletes by handle so that the name goes at once, also while the file is open elsewhere.</summary>
    public static int DeletePosix(string path)
    {
        var error = Open(path, 0x0001_0000, All, out var handle); // DELETE
        using (handle)
        {
            if (error != 0) return error;
            uint flags = 0x1 | 0x2; // FILE_DISPOSITION_FLAG_DELETE and _POSIX_SEMANTICS
            const int dispositionInfoEx = 21;
            return SetFileInformationByHandle(handle, dispositionInfoEx, &flags, sizeof(uint)) ? 0 : Marshal.GetLastPInvokeError();
        }
    }

    public static void HardLink(string name, string existing)
    {
        if (!CreateHardLinkW(Exact(name), Exact(existing), 0))
            throw new InvalidOperationException($"No hard link: error {Marshal.GetLastPInvokeError()}");
    }

    /// <summary>Turns an empty folder into a junction, with only the access that is asked for.</summary>
    public static int MakeJunction(string folder, string target, uint access = 0x100)
    {
        var error = Open(folder, access, All, out var handle);
        using (handle)
        {
            if (error != 0) return error;
            var print = Path.GetFullPath(target);
            var substitute = @"\??\" + print;
            // MS-FSCC 2.1.2.5: tag, length, reserved, two offset and length pairs, then both names with a zero each.
            var data = new byte[16 + (substitute.Length + print.Length + 2) * 2];
            var writer = new BinaryWriter(new MemoryStream(data));
            writer.Write(0xA000_0003u);
            writer.Write((ushort)(data.Length - 8));
            writer.Write((ushort)0);
            writer.Write((ushort)0);
            writer.Write((ushort)(substitute.Length * 2));
            writer.Write((ushort)((substitute.Length + 1) * 2));
            writer.Write((ushort)(print.Length * 2));
            writer.Write(System.Text.Encoding.Unicode.GetBytes(substitute + "\0" + print + "\0"));
            fixed (byte* start = data)
            {
                uint returned;
                // FSCTL_SET_REPARSE_POINT.
                return DeviceIoControl(handle, 0x000900A4, start, (uint)data.Length, null, 0, &returned, 0) ? 0 : Marshal.GetLastPInvokeError();
            }
        }
    }

    public static void Junction(string name, string target)
    {
        Directory.CreateDirectory(name);
        var error = MakeJunction(name, target);
        if (error != 0) throw new InvalidOperationException($"No junction: error {error}");
    }

    /// <summary>NTFS compression of one file or folder.</summary>
    public static void Compress(string path)
    {
        var error = Open(path, 0x3, All, out var handle); // FSCTL_SET_COMPRESSION needs read and write.
        using (handle)
        {
            ushort format = 1; // COMPRESSION_FORMAT_DEFAULT
            uint returned;
            if (error != 0 || !DeviceIoControl(handle, 0x0009C040, &format, 2, null, 0, &returned, 0))
                throw new InvalidOperationException($"Could not compress: error {(error != 0 ? error : Marshal.GetLastPInvokeError())}");
        }
    }

    /// <summary>Lets the file have holes, so that a long run of zeros takes no space.</summary>
    public static void Sparse(SafeFileHandle handle)
    {
        uint returned;
        if (!DeviceIoControl(handle, 0x000900C4, null, 0, null, 0, &returned, 0)) // FSCTL_SET_SPARSE
            throw new InvalidOperationException($"Could not make the file sparse: error {Marshal.GetLastPInvokeError()}");
    }

    /// <summary>Gives the second item the access list of the first, with its protection against inheritance.</summary>
    public static int CopyDacl(SafeFileHandle from, SafeFileHandle to)
    {
        const int fileObject = 1;
        const uint dacl = 0x4, protect = 0x8000_0000, unprotect = 0x2000_0000;
        nint list, descriptor;
        var error = GetSecurityInfo(from, fileObject, dacl, null, null, &list, null, &descriptor);
        if (error != 0) return error;
        try
        {
            ushort control;
            uint revision;
            if (!GetSecurityDescriptorControl(descriptor, &control, &revision)) return Marshal.GetLastPInvokeError();
            var isProtected = (control & 0x1000) != 0; // SE_DACL_PROTECTED
            return SetSecurityInfo(to, fileObject, dacl | (isProtected ? protect : unprotect), 0, 0, list, 0);
        }
        finally
        {
            LocalFree(descriptor);
        }
    }

    /// <summary>The 64-bit number of GetFileInformationByHandle, or the error.</summary>
    public static string FileIndex(SafeFileHandle handle)
    {
        // BY_HANDLE_FILE_INFORMATION is 13 numbers of 32 bits; the last two are the index, high first.
        var numbers = stackalloc uint[13];
        return GetFileInformationByHandle(handle, numbers) ? $"{((ulong)numbers[11] << 32) | numbers[12]:X}"
            : $"error {Marshal.GetLastPInvokeError()}";
    }

    /// <summary>The path in 8.3 names, or empty when Windows gives none.</summary>
    public static string ShortPath(string path)
    {
        var buffer = new char[1024];
        fixed (char* start = buffer)
        {
            var length = GetShortPathNameW(path, start, (uint)buffer.Length);
            return length > 0 && length < buffer.Length ? new string(start, 0, (int)length) : "";
        }
    }

    private static Action? _whileCopying;

    /// <summary>
    /// CopyFile2 that never replaces a file. Gives the HRESULT. The action runs once, at the third report of progress,
    /// or at the first when the copy is small.
    /// </summary>
    public static int Copy(string from, string to, Action? whileCopying = null)
    {
        _whileCopying = whileCopying;
        _reports = 0;
        _reportToActAt = whileCopying is not null && new FileInfo(from).Length > 4 << 20 ? 3 : 1;
        var parameters = new CopyParameters
        {
            Size = (uint)sizeof(CopyParameters),
            Flags = 0x1, // COPY_FILE_FAIL_IF_EXISTS
            Progress = whileCopying is null ? null : &Report,
        };
        return CopyFile2(from, to, &parameters);
    }

    private static int _reports, _reportToActAt;

    [UnmanagedCallersOnly]
    private static int Report(void* message, void* context)
    {
        if (Interlocked.Increment(ref _reports) == _reportToActAt)
            try { _whileCopying!(); }
            catch (Exception e)
            {
                // Nothing may leave a callback; the copy is cancelled and the test sees it.
                Console.Error.WriteLine(e);
                return 1; // COPYFILE2_PROGRESS_CANCEL
            }
        return 0; // COPYFILE2_PROGRESS_CONTINUE
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CopyParameters
    {
        public uint Size, Flags;
        public int* Cancel;
        public delegate* unmanaged<void*, void*, int> Progress;
        public void* Context;
    }

    [LibraryImport("kernel32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CopyFile2(string from, string to, CopyParameters* parameters);
    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)] private static partial bool MoveFileExW(string from, string to, uint flags);
    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)] private static partial bool RemoveDirectoryW(string path);
    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteFileW(string path);
    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CreateHardLinkW(string name, string existing, nint security);
    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle handle, int kind, void* information, uint size);
    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle handle, uint code, void* input, uint inputSize, void* output, uint outputSize, uint* returned, nint overlapped);
    [LibraryImport("advapi32")]
    private static partial int GetSecurityInfo(SafeFileHandle handle, int kind, uint what, nint* owner, nint* group, nint* dacl, nint* sacl, nint* descriptor);
    [LibraryImport("advapi32")]
    private static partial int SetSecurityInfo(SafeFileHandle handle, int kind, uint what, nint owner, nint group, nint dacl, nint sacl);
    [LibraryImport("advapi32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetSecurityDescriptorControl(nint descriptor, ushort* control, uint* revision);
    [LibraryImport("kernel32")] private static partial nint LocalFree(nint memory);
    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetFileInformationByHandle(SafeFileHandle handle, uint* information);
    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetShortPathNameW(string path, char* shortPath, uint size);
}

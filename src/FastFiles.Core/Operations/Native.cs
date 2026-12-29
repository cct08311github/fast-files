using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.Core.Operations;

/// <summary>
/// The Windows calls and structures of file operations. A wrong size or right here can lose data, so each follows the
/// documented C declaration field by field.
/// </summary>
internal static unsafe partial class Native
{
    // Access rights (winnt.h).
    public const uint FileListDirectory = 0x1, FileReadData = 0x1, FileWriteData = 0x2, FileTraverse = 0x20,
        FileReadAttributes = 0x80, FileWriteAttributes = 0x100, Delete = 0x0001_0000, ReadControl = 0x0002_0000,
        WriteDac = 0x0004_0000, Synchronize = 0x0010_0000;

    public const uint ShareNone = 0, ShareRead = 1, ShareWrite = 2, ShareDelete = 4;

    // NtCreateFile: CreateDisposition, CreateOptions, OBJECT_ATTRIBUTES.Attributes.
    public const uint FileOpen = 1, FileCreate = 2;
    public const uint DirectoryFile = 0x1, WriteThrough = 0x2, SynchronousIoNonAlert = 0x20, NonDirectoryFile = 0x40,
        OpenReparsePoint = 0x0020_0000, OpenNoRecall = 0x0040_0000;
    public const uint NoIntermediateBuffering = 0x8, SequentialOnly = 0x4;
    public const uint ObjectCaseInsensitive = 0x40, ObjectDontReparse = 0x1000;

    /// <summary>FILE_REMOTE_PROTOCOL_INFO: the query works only for files on a server.</summary>
    public const int FileRemoteProtocolInfo = 13, RemoteProtocolInfoSize = 116;

    // FILE_INFORMATION_CLASS of NtSetInformationFile.
    public const int FileRenameInformation = 10, FileDispositionInformation = 13, FileRenameInformationEx = 65;

    // FILE_RENAME_INFORMATION.Flags.
    public const uint RenameReplaceIfExists = 0x1, RenamePosixSemantics = 0x2;

    // FILE_INFO_BY_HANDLE_CLASS of GetFileInformationByHandleEx.
    public const int FileBasicInfo = 0, FileStandardInfo = 1, FileAttributeTagInfo = 9, FileIdInfo = 18;

    public const uint FileNamedStreams = 0x0004_0000, FilePersistentAcls = 0x8;
    public const int FileStreamInfo = 7, FileFullDirectoryInfo = 14, FileFullDirectoryRestartInfo = 15;
    public const uint DeleteOnClose = 0x1000, CopyFailIfExists = 0x1;
    public const uint CopyOpenAndCopyReparsePoint = 0x0020_0000;

    /// <summary>COPYFILE2_EXTENDED_PARAMETERS.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CopyParameters
    {
        public uint Size, Flags;
        public int* Cancel;
        public delegate* unmanaged<byte*, void*, int> Progress;
        public void* Context;
    }

    [LibraryImport("kernel32", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int CopyFile2(string from, string to, CopyParameters* parameters);

    [LibraryImport("kernel32", SetLastError = true)]
    public static partial SafeFileHandle ReOpenFile(SafeFileHandle item, uint access, uint share, uint flags);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetFileInformationByHandle(SafeFileHandle handle, int kind, void* information, uint size);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FlushFileBuffers(SafeFileHandle handle);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ReadFile(SafeFileHandle handle, byte* buffer, uint length, uint* read, void* overlapped);
    public const uint FileNameOpened = 0x8, VolumeNameDos = 0x0, VolumeNameGuid = 0x1, VolumeNameNt = 0x2;

    [StructLayout(LayoutKind.Sequential)]
    public struct UnicodeString
    {
        public ushort Length, MaximumLength; // In bytes.
        public char* Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ObjectAttributes
    {
        public uint Length;
        public nint RootDirectory;
        public UnicodeString* ObjectName;
        public uint Attributes;
        public void* SecurityDescriptor, SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IoStatusBlock
    {
        public nint Status; // A union of NTSTATUS and a pointer.
        public nuint Information;
    }

    /// <summary>The start of FILE_RENAME_INFORMATION; the name goes on from <see cref="FileName"/>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RenameInformation
    {
        public uint Flags; // A union with BOOLEAN ReplaceIfExists.
        public nint RootDirectory;
        public uint FileNameLength; // In bytes.
        public char FileName;
    }

    /// <summary>FILE_ID_INFO. The 128-bit id is two numbers here, because UInt128 would be aligned to 16 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct IdInfo
    {
        public ulong VolumeSerialNumber, FileIdLow, FileIdHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BasicInfo
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct StandardInfo
    {
        public long AllocationSize, EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending, Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct AttributeTagInfo
    {
        public uint FileAttributes, ReparseTag;
    }

    /// <summary>FS_INFORMATION_CLASS of NtQueryVolumeInformationFile.</summary>
    public const int FileFsFullSizeInformation = 7;

    /// <summary>FILE_FS_FULL_SIZE_INFORMATION.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct FullSizeInformation
    {
        public long TotalAllocationUnits, CallerAvailableAllocationUnits, ActualAvailableAllocationUnits;
        public uint SectorsPerAllocationUnit, BytesPerSector;

        /// <summary>What the caller may still use, kept from 0 to the largest number.</summary>
        public readonly long CallerAvailableBytes => CallerAvailableAllocationUnits <= 0 ? 0 : (long)UInt128.Min(
            (UInt128)(ulong)CallerAvailableAllocationUnits * SectorsPerAllocationUnit * BytesPerSector, long.MaxValue);
    }

    [LibraryImport("ntdll")]
    public static partial uint NtQueryVolumeInformationFile(SafeFileHandle handle, IoStatusBlock* status, void* information,
        uint length, int kind);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WriteFile(SafeFileHandle handle, byte* buffer, uint length, uint* written, void* overlapped);

    [LibraryImport("ntdll")]
    public static partial sbyte RtlSetThreadPlaceholderCompatibilityMode(sbyte mode);

    [LibraryImport("ntdll")]
    public static partial uint NtCreateFile(out SafeFileHandle handle, uint access, ObjectAttributes* attributes, IoStatusBlock* status,
        long* allocationSize, uint fileAttributes, uint share, uint disposition, uint options, void* ea, uint eaLength);

    [LibraryImport("ntdll")]
    public static partial uint NtSetInformationFile(SafeFileHandle handle, IoStatusBlock* status, void* information, uint length, int kind);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, void* information, uint size);

    [LibraryImport("kernel32", StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint QueryDosDeviceW(string drive, char* target, uint count);

    [LibraryImport("kernel32")]
    public static partial uint GetFileType(SafeFileHandle handle);

    [LibraryImport("kernel32", SetLastError = true)]
    public static partial uint GetFinalPathNameByHandleW(SafeFileHandle handle, char* path, uint size, uint flags);

    [LibraryImport("advapi32")]
    public static partial int GetSecurityInfo(SafeFileHandle handle, int kind, uint what, nint* owner, nint* group, nint* dacl,
        nint* sacl, nint* descriptor);

    [LibraryImport("advapi32")]
    public static partial int SetSecurityInfo(SafeFileHandle handle, int kind, uint what, nint owner, nint group, nint dacl,
        nint sacl);

    [LibraryImport("advapi32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetSecurityDescriptorControl(nint descriptor, ushort* control, uint* revision);

    [LibraryImport("advapi32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsValidAcl(nint acl);

    [LibraryImport("kernel32")]
    public static partial nint LocalFree(nint memory);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetVolumeInformationByHandleW(SafeFileHandle handle, char* volumeName, uint volumeNameSize,
        uint* serial, uint* longestName, uint* flags, char* fileSystem, uint fileSystemSize);
}

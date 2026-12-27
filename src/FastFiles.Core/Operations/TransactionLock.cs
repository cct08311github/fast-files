using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.Core.Operations;

/// <summary>Ask the filesystem which transaction holds this file. A successful open alone is insufficient.</summary>
internal static partial class TransactionLock
{
    internal static bool ActiveOwner(Guid expected, Guid actual, uint state, uint returned) =>
        expected != Guid.Empty && actual == expected && state == 1 && returned == Metadata.Size;

    [SupportedOSPlatform("windows")]
    internal static FsError Check(SafeFileHandle transaction, SafeFileHandle file)
    {
        if (transaction.IsInvalid || transaction.IsClosed || file.IsInvalid || file.IsClosed)
            return FsError.OfWin32(6); // ERROR_INVALID_HANDLE
        if (!GetTransactionId(transaction, out var expected)) return Failure();
        if (expected == Guid.Empty) return new(FsKind.Other);
        // FSCTL_TXFS_GET_METADATA_INFO = CTL_CODE(FILE_DEVICE_FILE_SYSTEM, 91, METHOD_BUFFERED, FILE_READ_DATA).
        const uint query = (9u << 16) | (1u << 14) | (91u << 2);
        if (!DeviceIoControl(file, query, 0, 0, out var data, Metadata.Size, out var returned, 0)) return Failure();
        return ActiveOwner(expected, data.Transaction, data.State, returned) ? default : new(FsKind.Other);
    }

    private static FsError Failure() => new(FsKind.Other, Marshal.GetLastPInvokeError());

    // TXFS_GET_METADATA_INFO_OUT in winioctl.h. Two 64-bit IDs precede the GUID, the last LSN follows it.
    [StructLayout(LayoutKind.Explicit, Size = Size)]
    private struct Metadata
    {
        public const int Size = 48;
        [FieldOffset(16)] public Guid Transaction;
        [FieldOffset(40)] public uint State;
    }

    [LibraryImport("KtmW32", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTransactionId(SafeFileHandle transaction, out Guid id);

    [LibraryImport("kernel32", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle file, uint code, nint input, uint sizeIn,
        out Metadata result, uint sizeOut, out uint returned, nint overlapped);
}

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.Core.Operations;

internal static unsafe partial class WindowsFiles
{
    private const int LargestWrite = 16 << 20;

    /// <summary>Writes all of it at a place, or says why not.</summary>
    public static FsError Write(SafeFileHandle file, long at, ReadOnlySpan<byte> bytes)
    {
        // Windows reads a place of -1 as "at the end".
        ArgumentOutOfRangeException.ThrowIfNegative(at);
        RequireOpen(file);
        // Reject the whole range before the first chunk could be written.
        if (bytes.Length > long.MaxValue - at) return new(FsKind.DiskFull);
        while (!bytes.IsEmpty)
        {
            uint written = 0;
            bool done;
            // On a handle that waits for each call, this structure only says where to write.
            var place = new NativeOverlapped { OffsetLow = unchecked((int)at), OffsetHigh = (int)(at >> 32) };
            fixed (byte* start = bytes)
                done = Native.WriteFile(file, start, (uint)Math.Min(bytes.Length, LargestWrite), &written, &place);
            if (!done)
            {
                var error = Marshal.GetLastPInvokeError();
                return error == 0 ? new(FsKind.Other) : FsError.OfWin32(error);
            }
            // No progress and no error would go on for ever.
            if (written == 0) return new(FsKind.Other);
            at += written;
            bytes = bytes[(int)written..];
        }
        return default;
    }

    /// <summary>Makes a new stream of a held file, relative to its handle, so that no name is looked up.</summary>
    public static uint CreateStream(SafeFileHandle file, string stream, out SafeFileHandle content)
    {
        if (stream.Length == 0 || stream[0] != ':' || stream.AsSpan().ContainsAny('\\', '/'))
            throw new ArgumentException("Not the name of a stream.", nameof(stream));
        RequireOpen(file);
        return Create(file, stream, Native.FileWriteData | Native.Synchronize, Native.ShareRead | Native.ShareDelete,
            Native.FileCreate, Native.NonDirectoryFile, Native.ObjectCaseInsensitive, out content);
    }

    /// <summary>The bytes that the caller may still use on the volume of the held item.</summary>
    public static uint FreeSpace(SafeFileHandle item, out long bytes)
    {
        Native.FullSizeInformation about;
        Native.IoStatusBlock io;
        var status = Native.NtQueryVolumeInformationFile(item, &io, &about, (uint)sizeof(Native.FullSizeInformation),
            Native.FileFsFullSizeInformation);
        bytes = NtStatus.Ok(status) ? about.CallerAvailableBytes : 0;
        return status;
    }
}

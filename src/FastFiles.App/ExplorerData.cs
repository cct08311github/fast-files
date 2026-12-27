using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>One borrowed OLE IDataObject. Never open the clipboard or ask for virtual file contents.</summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class ExplorerData
{
    private const ushort FileDrop = 15;
    private const uint Global = 1, Content = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Format
    {
        internal ushort Number;
        internal nint Device;
        internal uint Aspect;
        internal int Index;
        internal uint Medium;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Storage
    {
        internal uint Kind;
        internal nint Block;
        internal nint Owner;
    }

    private static Format Files => new() { Number = FileDrop, Aspect = Content, Index = -1, Medium = Global };

    private static int Query(nint data, Format format)
    {
        var query = (delegate* unmanaged[Stdcall]<nint, Format*, int>)(*(nint**)data)[5];
        return query(data, &format);
    }

    internal static bool OffersFiles(nint data) => data != 0 && Query(data, Files) == 0;

    // Query only. Never render a descriptor or file contents, even if the source offers both kinds.
    internal static bool NoVirtualFiles(nint data)
    {
        if (data == 0) return false;
        return Absent("FileGroupDescriptorW", -1, Global) && Absent("FileGroupDescriptor", -1, Global)
            && Absent("FileContents", 0, Global | 4 | 8);

        bool Absent(string name, int index, uint medium)
        {
            var number = RegisterClipboardFormatW(name);
            if (number is 0 or > ushort.MaxValue) return false;
            var status = Query(data, new Format { Number = (ushort)number, Aspect = Content, Index = index, Medium = medium });
            const int wrongFormat = unchecked((int)0x80040064), wrongClipboardFormat = unchecked((int)0x8004006A);
            return status is wrongFormat or wrongClipboardFormat;
        }
    }

    internal static byte[]? ReadList(nint data) => Snapshot(data, FileOperations.MaximumDropBytes);

    // Only on drop. Copy into our own bounded buffer before returning to the source.
    internal static byte[]? Snapshot(nint data, int limit)
    {
        if (limit < 20 || !OffersFiles(data)) return null;
        var format = Files;
        Storage value = default;
        var get = (delegate* unmanaged[Stdcall]<nint, Format*, Storage*, int>)(*(nint**)data)[3];
        if (get(data, &format, &value) != 0) return null;
        if (value.Kind != Global)
        {
            // A nonconforming provider must never make us delete a file by returning TYMED_FILE.
            // ReleaseStgMedium can delete it when the provider has supplied no owner.
            const uint file = 2, stream = 4, storage = 8, bitmap = 16, metafile = 32, enhanced = 64;
            if (value.Kind == 0 && value.Owner != 0) Marshal.Release(value.Owner);
            else if (value.Kind == file && value.Owner == 0) Marshal.FreeCoTaskMem(value.Block);
            else if (value.Kind is file or stream or storage or bitmap or metafile or enhanced)
                ReleaseStgMedium(&value);
            return null;
        }
        try
        {
            if (value.Block == 0) return null;
            var address = GlobalLock(value.Block);
            if (address == 0) return null;
            bool released;
            byte[] bytes;
            try
            {
                var size = GlobalSize(value.Block);
                if (size < 20 || size > (nuint)limit) return null;
                bytes = new ReadOnlySpan<byte>((void*)address, (int)size).ToArray();
            }
            finally { released = GlobalUnlock(value.Block) != 0 || Marshal.GetLastPInvokeError() == 0; }
            return released ? bytes : null;
        }
        finally { ReleaseStgMedium(&value); }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterClipboardFormatW(string name);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ole32")] private static partial void ReleaseStgMedium(Storage* value);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32")] private static partial nuint GlobalSize(nint memory);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32")] private static partial nint GlobalLock(nint memory);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32", SetLastError = true)] private static partial int GlobalUnlock(nint memory);
}

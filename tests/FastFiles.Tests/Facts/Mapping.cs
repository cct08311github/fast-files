using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.Tests.Facts;

/// <summary>
/// A mapped file whose file handle and section handle are both closed: only the view is left. Writing through a
/// writable view still changes the file; a view made with <c>readOnly</c> only reads it.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class Mapping : IDisposable
{
    private nint _view;

    public Mapping(string path, bool readOnly = false)
    {
        const uint pageRead = 0x02, pageReadWrite = 0x04, mapRead = 0x0004, mapWrite = 0x0002;
        using var file = File.OpenHandle(path, FileMode.Open, readOnly ? FileAccess.Read : FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete);
        var section = CreateFileMappingW(file, 0, readOnly ? pageRead : pageReadWrite, 0, 0, 0);
        if (section == 0) throw new InvalidOperationException($"No mapping: error {Marshal.GetLastPInvokeError()}");
        _view = MapViewOfFile(section, readOnly ? mapRead : mapWrite, 0, 0, 0);
        var error = Marshal.GetLastPInvokeError();
        if (!CloseHandle(section))
        {
            var closeError = Marshal.GetLastPInvokeError();
            var mappingFailed = _view == 0;
            Dispose();
            throw new InvalidOperationException(mappingFailed
                ? $"Mapping failed, error {error}. Section close failed, error {closeError}"
                : $"Section close failed, error {closeError}");
        }
        if (_view == 0) throw new InvalidOperationException($"No view: error {error}");
    }

    public void Write(int at, byte[] data) => Marshal.Copy(data, 0, _view + at, data.Length);

    public void Dispose()
    {
        if (_view != 0) UnmapViewOfFile(_view);
        _view = 0;
    }

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial nint CreateFileMappingW(SafeFileHandle file, nint security, uint protect, uint sizeHigh, uint sizeLow, nint name);

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial nint MapViewOfFile(nint section, uint access, uint offsetHigh, uint offsetLow, nuint bytes);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnmapViewOfFile(nint view);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}

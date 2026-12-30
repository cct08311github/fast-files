using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Threading;
using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>One window's explicit file selection. Never treat an external paste as a file operation.</summary>
internal sealed partial class PaneClipboard(TopLevel window)
{
    private PasteTicket.Request? _pending;
    private PasteTicket? _ticket;
    private bool _busy;

    /// <summary>Discard only local state. Never empty somebody else's clipboard to cancel a cut.</summary>
    public void Forget()
    {
        _pending?.Forget();
        _pending = null;
        _ticket?.Forget();
        _ticket = null;
    }

    private nint Owner()
    {
        if (_busy || !OperatingSystem.IsWindows() || !Dispatcher.UIThread.CheckAccess()) return 0;
        try { return window.IsVisible ? window.TryGetPlatformHandle()?.Handle ?? 0 : 0; }
        catch (Exception error) { Program.Reports?.Report(DiagnosticStage.Clipboard, error); return 0; }
    }

    /// <summary>Called on the window thread before even mapping the listing on the worker.</summary>
    public (nint Owner, uint Sequence) Observe()
    {
        Forget();
        var owner = Owner();
        if (owner == 0) return default;
        try { return (owner, GetClipboardSequenceNumber()); }
        catch (Exception error) { Program.Reports?.Report(DiagnosticStage.Clipboard, error); return default; }
    }

    public PasteTicket.Request? Begin(OperationKind kind, Selection items, (nint Owner, uint Sequence) observed)
    {
        if (observed.Owner == 0 || Owner() != observed.Owner) return null;
        try
        {
            if (observed.Sequence != GetClipboardSequenceNumber()) return null;
            return _pending = PasteTicket.Begin(kind, items, observed.Owner, observed.Sequence);
        }
        catch (Exception error) { Program.Reports?.Report(DiagnosticStage.Clipboard, error); return null; }
    }

    /// <summary>Call on the window thread only after checking that the pane and its selection are still current.</summary>
    public ClipboardPublication Publish(PasteTicket.Request request, FileOperations.PasteSelection saved)
    {
        // A late worker cannot cancel a newer request or replace a newer clipboard.
        if (_pending is null || !ReferenceEquals(_pending, request)) return ClipboardPublication.Unchanged;
        _pending = null;
        var owner = Owner();
        if (owner == 0)
        {
            request.Forget();
            return ClipboardPublication.Unchanged;
        }
        _busy = true;
        var result = ClipboardPublication.Unchanged;
        try
        {
            if (request.Complete(saved, owner, Board.Sequence) is not { } ticket) return result;
            _ticket = ticket;
            // Once publication starts, an unexpected exception cannot prove that the clipboard was left alone.
            result = ClipboardPublication.Unconfirmed;
            result = ticket.Publish(Board, Program.Reports);
        }
        catch (Exception error) { Program.Reports?.Report(DiagnosticStage.Clipboard, error); }
        finally { _busy = false; }
        if (result != ClipboardPublication.Published) Forget();
        return result;
    }

    public sealed record Intent(FileOperations.PasteSelection Selection, nint Owner, uint Sequence);

    public bool Current(Intent intent)
    {
        if (intent.Sequence == 0 || intent.Owner == 0 || Owner() != intent.Owner) return false;
        try { return Board.Owner == intent.Owner && Board.Sequence == intent.Sequence; }
        catch (Exception error) { Program.Reports?.Report(DiagnosticStage.Clipboard, error); return false; }
    }

    /// <summary>Only an intent. Prepare a new plan and validate it against this capture before any questions.</summary>
    public Intent? Take()
    {
        if (_ticket is not { } ticket) return null;
        var owner = Owner();
        if (owner == 0)
        {
            Forget();
            return null;
        }
        _busy = true;
        try
        {
            var before = Board.Sequence;
            var saved = ticket.Read(Board, owner, Program.Reports);
            if (saved is null || before == 0 || before != Board.Sequence || Board.Owner != owner)
            {
                Forget();
                return null;
            }
            if (saved.Kind != OperationKind.Copy) Forget();
            return new Intent(saved, owner, before);
        }
        catch (Exception error)
        {
            Forget();
            Program.Reports?.Report(DiagnosticStage.Clipboard, error);
            return null;
        }
        finally { _busy = false; }
    }

    private static readonly WindowsBoard Board = new();

    private sealed class WindowsBoard : PasteTicket.IClipboard
    {
        public uint Sequence => GetClipboardSequenceNumber();
        public nint Owner => GetClipboardOwner();
        public int Count => CountClipboardFormats();
        public uint Register(string name) => RegisterClipboardFormatW(name);
        public bool Open(nint owner) => OpenClipboard(owner) != 0;
        public bool Empty() => EmptyClipboard() != 0;
        public bool Close() => CloseClipboard() != 0;
        public bool Send(uint format, nint block) => block != 0 && SetClipboardData(format, block) != 0;
        public bool Check(uint format, ReadOnlySpan<byte> value) => Access(GetClipboardData(format), value, write: false);
        public void Free(nint block) => _ = GlobalFree(block);

        public nint Allocate(ReadOnlySpan<byte> value)
        {
            const uint movableAndZeroed = 0x42;
            var block = GlobalAlloc(movableAndZeroed, (nuint)value.Length);
            if (block == 0) return 0;
            var ready = false;
            try
            {
                ready = Access(block, value, write: true);
                return ready ? block : 0;
            }
            finally { if (!ready) Free(block); }
        }

        // Only the expected, locally bounded length is inspected. No clipboard-supplied path is followed.
        private static unsafe bool Access(nint block, ReadOnlySpan<byte> expected, bool write)
        {
            if (block == 0 || GlobalSize(block) < (nuint)expected.Length) return false;
            var address = GlobalLock(block);
            if (address == 0) return false;
            bool valid;
            bool released;
            try
            {
                var data = new Span<byte>((void*)address, expected.Length);
                if (write) expected.CopyTo(data);
                valid = data.SequenceEqual(expected);
            }
            finally { released = GlobalUnlock(block) != 0 || Marshal.GetLastPInvokeError() == 0; }
            return released && valid;
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32")] private static partial uint GetClipboardSequenceNumber();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32")] private static partial nint GetClipboardOwner();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32")] private static partial int OpenClipboard(nint window);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32")] private static partial int EmptyClipboard();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32")] private static partial int CloseClipboard();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32")] private static partial int CountClipboardFormats();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterClipboardFormatW(string name);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32")] private static partial nint SetClipboardData(uint format, nint memory);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32")] private static partial nint GetClipboardData(uint format);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32")] private static partial nint GlobalAlloc(uint flags, nuint bytes);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32")] private static partial nuint GlobalSize(nint memory);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32")] private static partial nint GlobalLock(nint memory);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32", SetLastError = true)] private static partial int GlobalUnlock(nint memory);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32")] private static partial nint GlobalFree(nint memory);
}

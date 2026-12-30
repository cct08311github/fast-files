using System.Runtime.InteropServices;
using System.Text;
using FastFiles.Core;

namespace FastFiles.Shell;

/// <summary>
/// "menu x y" shows the Windows menu for files at a place on the screen and says which command was chosen. It never runs
/// the command. The output is "shown" when the menu can be seen, and then the text of the chosen command, or an empty line.
/// "open" opens one file with its usual program. The first line of the input is the folder, each further line is a name.
/// </summary>
internal static unsafe partial class Program
{
    private const uint InitPopup = 0x0117, MeasureItem = 0x002C, DrawItem = 0x002B, MenuChar = 0x0120, EnterIdle = 0x0121;
    private static nint _menu2, _menu3;
    private static bool _shown;
    private static TextWriter _output = TextWriter.Null;

    [STAThread]
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return 2;
        int x = 0, y = 0;
        var open = args is ["open"];
        if (!open && !(args is ["menu", var left, var top] && int.TryParse(left, out x) && int.TryParse(top, out y))) return 1;
        _output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        using var input = Console.OpenStandardInput();
        var request = ShellInput.Read(input, open);
        if (request is null) return 2;
        if (OleInitialize(0) < 0) return 3;
        var result = open ? Open(request.Folder, request.Names[0]) : ShowMenu(request.Folder, request.Names, x, y);
        // Parts of other companies can hang while a process ends in the usual way.
        TerminateProcess(-1, (uint)result);
        return result;
    }

    private static int ShowMenu(string folder, IReadOnlyList<string> names, int x, int y)
    {
        nint folderId, shellFolder, contextMenu;
        fixed (char* path = folder) if (SHParseDisplayName(path, 0, &folderId, 0, null) < 0) return 4;
        var shellFolderId = new Guid("000214E6-0000-0000-C000-000000000046");
        if (SHBindToObject(0, folderId, 0, &shellFolderId, &shellFolder) < 0) return 5;

        var items = new nint[names.Count];
        for (var i = 0; i < items.Length; i++)
        {
            nint item;
            // IShellFolder.ParseDisplayName
            var parse = (delegate* unmanaged[Stdcall]<nint, nint, nint, char*, uint*, nint*, uint*, int>)Method(shellFolder, 3);
            fixed (char* name = names[i]) if (parse(shellFolder, 0, 0, name, null, &item, null) < 0) return 6;
            items[i] = item;
        }

        var window = CreateOwner();
        if (window == 0) return 7;
        var contextMenuId = new Guid("000214E4-0000-0000-C000-000000000046");
        // IShellFolder.GetUIObjectOf
        var getMenu = (delegate* unmanaged[Stdcall]<nint, nint, uint, nint*, Guid*, uint*, nint*, int>)Method(shellFolder, 10);
        fixed (nint* first = items) if (getMenu(shellFolder, window, (uint)items.Length, first, &contextMenuId, null, &contextMenu) < 0) return 8;
        _menu2 = Ask(contextMenu, new Guid("000214F4-0000-0000-C000-000000000046"));
        _menu3 = Ask(contextMenu, new Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719"));

        const uint firstCommand = 1, lastCommand = 0x7FFF, returnCommand = 0x100, rightButton = 0x2;
        var menu = CreatePopupMenu();
        // IContextMenu.QueryContextMenu
        var fill = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, int>)Method(contextMenu, 3);
        if (fill(contextMenu, menu, 0, firstCommand, lastCommand, 0) < 0) return 9;
        SetForegroundWindow(window);
        var chosen = TrackPopupMenuEx(menu, returnCommand | rightButton, x, y, window, 0);
        if (!_shown) return 10;
        // The program that asked may have ended meanwhile; then nobody is left to tell.
        try { _output.WriteLine(chosen == 0 ? "" : TextOf(menu, (uint)chosen)); }
        catch (IOException) { }
        return 0;
    }

    /// <summary>Windows keeps its own questions, such as the one for programs that came from the internet.</summary>
    private static int Open(string folder, string name)
    {
        const uint wait = 0x100;
        const int normal = 1, cancelledError = 1223, cancelled = 20;
        fixed (char* path = Path.Combine(folder, name), place = folder)
        {
            var request = new ExecuteInfo { Size = (uint)sizeof(ExecuteInfo), Mask = wait, Window = CreateOwner(), File = path, Folder = place, Show = normal };
            if (ShellExecuteExW(&request) != 0) return 0;
            return Marshal.GetLastPInvokeError() == cancelledError ? cancelled : 21;
        }
    }

    private static string TextOf(nint menu, uint command)
    {
        const int size = 256;
        var text = stackalloc char[size];
        var length = GetMenuStringW(menu, command, text, size, 0);
        // The part behind a tab is the key, and & marks the letter that is underlined.
        var name = ShellInput.MenuText(new string(text, 0, length).Split('\t')[0]).ReplaceLineEndings(" ").Trim();
        return name.Length > 0 ? name : "沒有文字的項目";
    }

    private static nint Method(nint instance, int number) => (*(nint**)instance)[number];

    private static nint Ask(nint instance, Guid id)
    {
        nint found;
        var ask = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Method(instance, 0);
        return ask(instance, &id, &found) < 0 ? 0 : found;
    }

    /// <summary>
    /// The menu belongs to a window of this process that nobody sees. Were it the window of the file manager, Windows
    /// would tie both together, and a hanging menu would freeze the file manager.
    /// </summary>
    private static nint CreateOwner()
    {
        const uint popup = 0x80000000, toolWindow = 0x80;
        fixed (char* name = "FastFilesMenuOwner")
        {
            var kind = new WindowClass { Size = (uint)sizeof(WindowClass), Procedure = &OnMessage, Name = name };
            return RegisterClassExW(&kind) == 0 ? 0 : CreateWindowExW(toolWindow, name, null, popup, 0, 0, 0, 0, 0, 0, 0, 0);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static nint OnMessage(nint window, uint message, nint w, nint l)
    {
        if (message == EnterIdle && !_shown)
        {
            _shown = true;
            // An exception must not leave a call from Windows. Without the program that asked, the menu just ends.
            try { _output.WriteLine("shown"); }
            catch (IOException) { TerminateProcess(-1, 0); }
        }
        if (message is InitPopup or MeasureItem or DrawItem or MenuChar)
        {
            nint answer = 0;
            if (_menu3 != 0)
            {
                var handle = (delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint*, int>)Method(_menu3, 7);
                if (handle(_menu3, message, w, l, &answer) >= 0) return message is MeasureItem or DrawItem ? 1 : answer;
            }
            else if (_menu2 != 0 && message != MenuChar)
            {
                var handle = (delegate* unmanaged[Stdcall]<nint, uint, nint, nint, int>)Method(_menu2, 6);
                if (handle(_menu2, message, w, l) >= 0) return message == InitPopup ? 0 : 1;
            }
        }
        return DefWindowProcW(window, message, w, l);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowClass
    {
        public uint Size, Style;
        public delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint> Procedure;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public char* MenuName, Name;
        public nint SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExecuteInfo
    {
        public uint Size, Mask;
        public nint Window;
        public char* Verb, File, Parameters, Folder;
        public int Show;
        public nint Instance, Id;
        public char* Class;
        public nint ClassKey;
        public uint HotKey;
        public nint Icon, Process;
    }

    [LibraryImport("shell32", SetLastError = true)] private static partial int ShellExecuteExW(ExecuteInfo* request);
    [LibraryImport("ole32")] private static partial int OleInitialize(nint reserved);
    [LibraryImport("shell32")] private static partial int SHParseDisplayName(char* name, nint context, nint* id, uint ask, uint* attributes);
    [LibraryImport("shell32")] private static partial int SHBindToObject(nint parent, nint id, nint context, Guid* kind, nint* found);
    [LibraryImport("user32")] private static partial ushort RegisterClassExW(WindowClass* kind);
    [LibraryImport("user32")] private static partial nint CreateWindowExW(uint extended, char* kind, char* title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [LibraryImport("user32")] private static partial nint DefWindowProcW(nint window, uint message, nint w, nint l);
    [LibraryImport("user32")] private static partial nint CreatePopupMenu();
    [LibraryImport("user32")] private static partial int SetForegroundWindow(nint window);
    [LibraryImport("user32")] private static partial int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint window, nint area);
    [LibraryImport("user32")] private static partial int GetMenuStringW(nint menu, uint item, char* text, int size, uint flags);
    [LibraryImport("kernel32")] private static partial int TerminateProcess(nint process, uint result);
}

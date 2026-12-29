// Compiled by the hosted Windows check only. Pass a fixed, fictitious DROPFILES block directly to OLE.
#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace FastFilesCheck
{
    [ComVisible(true), Guid("00000121-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IDropSource
    {
        [PreserveSig] int QueryContinueDrag(int escape, uint keys);
        [PreserveSig] int GiveFeedback(uint effect);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class DropDriver : IDropSource, IDataObject
    {
        const int Drop = 0x40100, Cancel = 0x40101, DefaultCursor = 0x40102;
        const int Unsupported = unchecked((int)0x80040064), No = unchecked((int)0x80004001);
        readonly IntPtr root, pad;
        readonly uint process;
        readonly string test;
        readonly Action<string>? stage;
        readonly Stopwatch timer = new Stopwatch();
        // Both messages must be queued. Only the callbacks OLE actually requests are visible here.
        // pressed is diagnostic. The acceptance checks verify the drop, cancellation and payload instead.
        bool started, feedback, offered, refused, sent, pulse, pressed;
        int queries;
        int reads, writes, premature;
        long firstOffer;
        // Copy only: real paths, what the target last showed, and what the coordinator wants next (0 keeps dragging).
        string[]? files;
        int shown, command;

        [StructLayout(LayoutKind.Sequential)]
        struct Point { internal int X, Y; }
        [StructLayout(LayoutKind.Sequential)]
        struct Rect { internal int Left, Top, Right, Bottom; }
        delegate bool Child(IntPtr window, IntPtr arg);

        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr window, Child each, IntPtr arg);
        [DllImport("user32.dll")] static extern int GetDlgCtrlID(IntPtr window);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr window);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern IntPtr GetCapture();
        [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr window, ref Point point);
        [DllImport("user32.dll")] static extern bool PostMessageW(IntPtr window, uint message, IntPtr wparam, IntPtr lparam);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out Rect rect);
        [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr window, out Rect rect);
        [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr window, ref Point point);
        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("user32.dll")] static extern uint SendInput(uint count, MouseInput[] inputs, int size);
        [DllImport("user32.dll")] static extern bool GetCursorPos(out Point point);
        [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] static extern bool PostThreadMessageW(uint thread, uint message, IntPtr wparam, IntPtr lparam);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr window);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr window, IntPtr context);
        [DllImport("gdi32.dll")] static extern uint GetPixel(IntPtr context, int x, int y);
        [DllImport("ole32.dll")] static extern int OleInitialize(IntPtr reserved);
        [DllImport("ole32.dll")] static extern void OleUninitialize();
        [DllImport("ole32.dll")] static extern int DoDragDrop(
            [MarshalAs(UnmanagedType.Interface)] IDataObject data, [MarshalAs(UnmanagedType.Interface)] IDropSource source,
            uint allowed, out uint effect);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalAlloc(uint flags, UIntPtr size);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr memory);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GlobalUnlock(IntPtr memory);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalFree(IntPtr memory);

        DropDriver(IntPtr parent, IntPtr target, uint pid, string scenario, Action<string>? trace = null)
        {
            root = parent;
            pad = target;
            process = pid;
            test = scenario;
            stage = trace;
        }

        static bool Belongs(IntPtr window, uint pid) => window != IntPtr.Zero && pid != 0 &&
            GetWindowThreadProcessId(window, out uint found) != 0 && found == pid;

        bool Here(Point at) => GetForegroundWindow() == root && Belongs(root, process) && Belongs(pad, process)
            && GetAncestor(pad, 2) == root && IsWindowVisible(pad) && IsWindowEnabled(pad) && WindowFromPoint(at) == pad;

        static bool Idle(bool holdingLeft = false)
        {
            if ((GetAsyncKeyState(1) < 0) != holdingLeft) return false;
            foreach (var key in new[] { 2, 4, 5, 6, 16, 17, 18, 27, 91, 92 })
                if (GetAsyncKeyState(key) < 0) return false;
            return true;
        }

        public int QueryContinueDrag(int escape, uint keys)
        {
            if (files != null)
            {
                if (escape != 0 || timer.ElapsedMilliseconds > 15000) return Cancel;
                var next = Volatile.Read(ref command);
                // Never let go anywhere but over a target of the tested window.
                return next == Drop && (!GetCursorPos(out var now) || PadAt(root, process, now) == IntPtr.Zero)
                    ? Cancel : next;
            }
            queries++;
            if (queries == 1) stage?.Invoke(test + " first drag query");
            if (escape != 0 || refused || timer.ElapsedMilliseconds > 4000 ||
                !Idle() || !GetCursorPos(out var at) || !Here(at))
            {
                refused = true;
                return Cancel;
            }
            return Continue(keys);
        }

        // The host has checked that no physical keys or buttons are down. The held state on a private
        // motion message may arrive before the first offer. Only a later release can finish the drag.
        int Continue(uint keys)
        {
            if (keys == 1 && started && !sent)
            {
                pressed = true;
                stage?.Invoke(test + (feedback ? " waiting for release" : " waiting for offer"));
                return 0;
            }
            if (keys != 0 || sent) { refused = true; return Cancel; }
            if (!feedback || !pulse)
            {
                stage?.Invoke(test + " awaiting feedback");
                return 0;
            }
            stage?.Invoke(test + " released");
            if (test == "cancel" || test == "refuse") return Cancel;
            sent = true;
            return Drop;
        }

        static IntPtr Position(int x, int y) => unchecked((nint)((uint)(ushort)x | ((uint)(ushort)y << 16)));

        // Queue a transition on this private STA only. Never send a click to the target or desktop.
        static bool Pulse(Point at, out bool captured)
        {
            var capture = GetCapture();
            var point = at;
            if (capture != IntPtr.Zero && (GetWindowThreadProcessId(capture, out _) != GetCurrentThreadId()
                || !ScreenToClient(capture, ref point))) capture = IntPtr.Zero;
            if (capture == IntPtr.Zero) point = at; // null posts to the calling thread
            captured = capture != IntPtr.Zero;
            var position = Position(point.X, point.Y);
            const uint down = 0x0201, up = 0x0202;
            return PostMessageW(capture, down, (IntPtr)1, position) && PostMessageW(capture, up, IntPtr.Zero, position);
        }

        public int GiveFeedback(uint effect)
        {
            if (files != null)
            {
                Volatile.Write(ref shown, (int)effect);
                if (!pulse && Volatile.Read(ref command) != 0 && GetCursorPos(out var now)) pulse = Pulse(now, out _);
                return DefaultCursor;
            }
            if (!feedback) stage?.Invoke(test + " first feedback");
            // The target deliberately never queries a provider on hover, even for the missing format.
            // Never send desktop input. Wake only this private OLE loop, including on refusal.
            if (!GetCursorPos(out var at) || !Here(at) || effect != (test == "refuse" ? 0u : 1u)) refused = true;
            if (!feedback)
            {
                feedback = true;
                firstOffer = timer.ElapsedMilliseconds;
                offered = effect == 1;
                // A lone up with no button initially held need not produce a state change in DoDragDrop.
                pulse = Pulse(at, out var captured);
                if (!pulse) refused = true;
                stage?.Invoke($"{test} feedback {effect} capture {captured} queued {pulse}");
            }
            return DefaultCursor;
        }

        public int QueryGetData(ref FORMATETC format) => test != "missing" && format.cfFormat == 15 &&
            format.dwAspect == DVASPECT.DVASPECT_CONTENT && format.lindex == -1 && format.ptd == IntPtr.Zero &&
            (format.tymed & TYMED.TYMED_HGLOBAL) != 0 ? 0 : Unsupported;

        public void GetData(ref FORMATETC format, out STGMEDIUM medium)
        {
            medium = default;
            // OLE may request its own metadata. Count file-list reads even if the format is unavailable.
            // The desktop under a copy drag may read a real list while it passes over.
            if (format.cfFormat == 15 && !sent && files == null) { premature++; throw new COMException(null, Unsupported); }
            if (QueryGetData(ref format) != 0) throw new COMException(null, Unsupported);
            reads++;
            stage?.Invoke(test + " read");
            if (test == "slow") Thread.Sleep(2350);
            // Match the receiver's fixed-size fixture, including its zero-filled tail.
            var names = files != null ? string.Join("\0", files) + "\0\0"
                : test == "pair" ? "C:\\Orchard\\梨.bin\0C:\\Orchard\\青松𠮷.txt\0\0" : "C:\\Orchard\\elm.bin\0\0";
            var bytes = new byte[files != null ? 20 + Encoding.Unicode.GetByteCount(names) : 128];
            bytes[0] = 20;
            bytes[16] = 1;
            if (Encoding.Unicode.GetByteCount(names) > bytes.Length - 20)
                throw new InvalidOperationException("Fixture is too large.");
            Encoding.Unicode.GetBytes(names, 0, names.Length, bytes, 20);
            var block = GlobalAlloc(0x42, (UIntPtr)bytes.Length);
            if (block == IntPtr.Zero) throw new OutOfMemoryException();
            try
            {
                var address = GlobalLock(block);
                if (address == IntPtr.Zero) throw new InvalidOperationException();
                bool unlocked;
                try { Marshal.Copy(bytes, 0, address, bytes.Length); }
                finally { unlocked = !GlobalUnlock(block) && Marshal.GetLastWin32Error() == 0; }
                if (!unlocked) throw new InvalidOperationException("Cannot unlock drop data.");
                medium.tymed = TYMED.TYMED_HGLOBAL;
                medium.unionmember = block;
                block = IntPtr.Zero;
            }
            finally { if (block != IntPtr.Zero) GlobalFree(block); }
        }

        public void SetData(ref FORMATETC format, ref STGMEDIUM data, bool release)
        {
            writes++;
            throw new COMException(null, No);
        }
        public void GetDataHere(ref FORMATETC format, ref STGMEDIUM data)
        {
            if (format.cfFormat == 15 && !sent) premature++;
            throw new COMException(null, No);
        }
        public int GetCanonicalFormatEtc(ref FORMATETC format, out FORMATETC result) { result = default; return No; }
        public IEnumFORMATETC EnumFormatEtc(DATADIR direction) => throw new COMException(null, No);
        public int DAdvise(ref FORMATETC format, ADVF flags, IAdviseSink sink, out int id) { id = 0; return No; }
        public void DUnadvise(int id) => throw new COMException(null, No);
        // No enumerator is returned on E_NOTIMPL. The COM signature has a non-nullable out parameter.
        public int EnumDAdvise(out IEnumSTATDATA result) { result = null!; return No; }

        // The coordinator alone positions and restores the cursor, even if an OLE thread times out.
        void Aim()
        {
            if (!Idle()) throw new InvalidOperationException("Desktop not idle.");
            if (!GetWindowRect(pad, out var rect)) throw new InvalidOperationException("No pad bounds.");
            var point = new Point { X = (rect.Left + rect.Right) / 2, Y = (rect.Top + rect.Bottom) / 2 };
            if (!Here(point) || !SetCursorPos(point.X, point.Y) || !GetCursorPos(out var now) || !Here(now))
                throw new InvalidOperationException("Pad hit test failed.");
        }

        string Run()
        {
            if (!Idle() || !GetCursorPos(out var now) || !Here(now))
                throw new InvalidOperationException("Desktop changed before OLE.");
            // Aim ran on the coordinator before this STA existed. Wake the new queue at the very
            // first offer, not just after GiveFeedback. A null HWND posts to this thread only.
            const uint move = 0x0200;
            started = PostMessageW(IntPtr.Zero, move, (IntPtr)1, Position(now.X, now.Y));
            if (!started) throw new InvalidOperationException("Cannot queue private drag motion.");
            stage?.Invoke(test + " entering OLE with private motion");
            timer.Start();
            // A move-only offer is a negative control. It can never release data.
            bool deny = test == "refuse", cancel = deny || test == "cancel";
            var hr = DoDragDrop(this, this, deny ? 2u : 1u, out uint result);
            timer.Stop();
            stage?.Invoke(test + " returned from OLE");
            var report = $"{test} hr {hr:X8} effect {result} pulse {pulse} pressed {pressed} queries {queries} copy {offered} refused {refused} early {premature} reads {reads} writes {writes} hover {firstOffer} ms total {timer.ElapsedMilliseconds} ms";
            if (!feedback || !pulse || offered == deny || refused || result != 0 || firstOffer >= 2000
                || premature != 0 || writes != 0 || hr != (cancel ? Cancel : Drop) || sent == cancel
                || reads != (cancel || test == "missing" ? 0 : 1) || cancel && timer.ElapsedMilliseconds > 4000)
                throw new InvalidOperationException(report);
            return report;
        }

        internal static void CheckFormats()
        {
            CheckRelease();
            if (Marshal.SizeOf<MouseInput>() != (IntPtr.Size == 8 ? 40 : 28))
                throw new InvalidOperationException("Unexpected mouse input size.");
            if (!TimedOut("pair starting OLE").Message.Contains("pair starting OLE"))
                throw new InvalidOperationException("Timeout lost its stage.");
            foreach (var x in new[] { -32768, -1, 0, 32767 })
            foreach (var y in new[] { -32768, -1, 0, 32767 })
            {
                var packed = Position(x, y).ToInt64();
                if (unchecked((short)packed) != x || unchecked((short)(packed >> 16)) != y
                    || IntPtr.Size == 8 && packed >> 32 != 0)
                    throw new InvalidOperationException("Incorrect drop coordinate packing.");
            }
            foreach (var scenario in new[] { "refuse", "cancel", "one" })
            {
                var source = new DropDriver(IntPtr.Zero, IntPtr.Zero, 0, scenario) { started = true };
                if (source.Continue(0) != 0 || source.Continue(1) != 0 || !source.pressed || source.sent)
                    throw new InvalidOperationException("Unexpected drop before feedback.");
                source.feedback = true;
                if (source.Continue(0) != 0 || source.sent)
                    throw new InvalidOperationException("Unexpected drop before queuing release.");
                source.pulse = true;
                if (source.Continue(1) != 0 || source.sent || source.Continue(0) != (scenario == "one" ? Drop : Cancel)
                    || source.sent != (scenario == "one") || source.refused)
                    throw new InvalidOperationException("Incorrect private release.");
            }
            foreach (uint keys in new uint[] { 1, 2, 3, 4, 8, 16 })
            {
                var source = new DropDriver(IntPtr.Zero, IntPtr.Zero, 0, "one") { started = keys != 1 };
                if (source.Continue(keys) != Cancel || !source.refused || source.sent)
                    throw new InvalidOperationException("Unexpected input accepted.");
            }
            var format = new FORMATETC { cfFormat = 15, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1,
                tymed = TYMED.TYMED_HGLOBAL | TYMED.TYMED_ISTREAM };
            foreach (var scenario in new[] { "one", "missing" })
            {
                var sample = new DropDriver(IntPtr.Zero, IntPtr.Zero, 0, scenario);
                if (sample.QueryGetData(ref format) != (scenario == "one" ? 0 : Unsupported))
                    throw new InvalidOperationException("Incorrect format negotiation.");
                var other = format;
                other.cfFormat = 13;
                ExpectRefused(other, 0);
                ExpectRefused(format, 1);
                // Even an invalid attempt to fetch a file list before release must fail the desktop check.
                other = format;
                other.tymed = TYMED.TYMED_ISTREAM;
                if (sample.QueryGetData(ref other) != Unsupported)
                    throw new InvalidOperationException("Unexpected stream support.");
                ExpectRefused(other, 2);
                var storage = new STGMEDIUM();
                try { sample.GetDataHere(ref format, ref storage); }
                catch (COMException e) when (e.ErrorCode == No && sample.premature == 3 && sample.reads == 0)
                {
                    continue;
                }
                throw new InvalidOperationException("Expected early GetDataHere to be counted and refused.");

                void ExpectRefused(FORMATETC request, int count)
                {
                    try { sample.GetData(ref request, out _); }
                    catch (COMException e) when (e.ErrorCode == Unsupported && sample.premature == count && sample.reads == 0)
                    {
                        return;
                    }
                    throw new InvalidOperationException("Incorrect early file-list access.");
                }
            }
        }

        static TimeoutException TimedOut(string stage, Exception? failure = null) =>
            new($"Drop driver did not finish at {stage}.", failure);

        internal static void Finish(bool finished, Exception? failure, bool restored, string stage = "unknown")
        {
            var error = finished ? failure : TimedOut(stage, failure);
            if (!restored)
            {
                var cursor = new InvalidOperationException("Cannot restore cursor.");
                if (error != null) throw new AggregateException("Drop test and cursor restoration failed.", error, cursor);
                throw cursor;
            }
            if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
        }

        static List<IntPtr> WaitForPads(IntPtr root, uint process)
        {
            // Exercise both IDs assigned by DropPad in the fresh, two-pad measurement process.
            // Input idle can precede native layout. Do not move the cursor until both pads are ready.
            var clock = Stopwatch.StartNew();
            var pads = new List<IntPtr>();
            while (clock.ElapsedMilliseconds < 3000 && Belongs(root, process))
            {
                pads.Clear();
                EnumChildWindows(root, (window, unused) =>
                {
                    var id = GetDlgCtrlID(window);
                    if ((id == 0x1231 || id == 0x1232) && Belongs(window, process) && IsWindowVisible(window))
                        pads.Add(window);
                    return true;
                }, IntPtr.Zero);
                if (GetForegroundWindow() == root && pads.Count == 2 && GetDlgCtrlID(pads[0]) != GetDlgCtrlID(pads[1])
                    && GetWindowRect(pads[0], out var a) && GetWindowRect(pads[1], out var b)
                    && a.Right - a.Left > 1 && b.Right - b.Left > 1 && a.Bottom - a.Top > 1 && b.Bottom - b.Top > 1
                    && (a.Right <= b.Left || b.Right <= a.Left))
                {
                    if (a.Left > b.Left) pads.Reverse();
                    return pads;
                }
                Thread.Sleep(50);
            }
            throw new InvalidOperationException("Expected two distinct targets in the foreground.");
        }

        static bool IsPad(IntPtr window, uint pid)
        {
            var id = GetDlgCtrlID(window);
            return (id == 0x1231 || id == 0x1232) && Belongs(window, pid) && IsWindowVisible(window);
        }

        static IntPtr PadAt(IntPtr root, uint pid, Point at)
        {
            var window = WindowFromPoint(at);
            return IsPad(window, pid) && GetAncestor(window, 2) == root ? window : IntPtr.Zero;
        }

        static bool AnyPad(IntPtr root, uint pid)
        {
            var found = false;
            EnumChildWindows(root, (window, unused) =>
            {
                found |= IsPad(window, pid);
                return true;
            }, IntPtr.Zero);
            return found;
        }

        // A point near the lower corner of the pad, away from the line of text in the middle of the hint.
        static uint ColourAt(IntPtr target)
        {
            if (!GetWindowRect(target, out var rect)) throw new InvalidOperationException("No pad bounds.");
            var screen = GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero) throw new InvalidOperationException("No screen.");
            try
            {
                var colour = GetPixel(screen, rect.Left + 6, rect.Bottom - 6);
                if (colour == 0xFFFFFFFF) throw new InvalidOperationException("No pixel.");
                return colour;
            }
            finally { ReleaseDC(IntPtr.Zero, screen); }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Mouse { public int X, Y, Data, Flags, Time; public UIntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)]
        struct MouseInput { public uint Type; public Mouse Mouse; }

        static void Button(int flags)
        {
            var input = new MouseInput[1];
            input[0].Mouse.Flags = flags;
            if (SendInput(1, input, Marshal.SizeOf<MouseInput>()) != 1)
                throw new InvalidOperationException("Could not send a mouse button transition.");
        }

        // Only retry a failed up. Moving back to the saved point while still dragging could offer
        // the files to a different window. Leave the pointer in place and fail the desktop check.
        static void FinishOutgoing(Exception? failure, Action? up, Action waitForEnd, Action drain, Func<bool> restore)
        {
            if (up != null)
            {
                var errors = new List<Exception>();
                for (var attempt = 1; ; attempt++)
                {
                    try { up(); break; }
                    catch (Exception error)
                    {
                        errors.Add(error);
                        if (attempt == 3)
                        {
                            if (failure != null) errors.Insert(0, failure);
                            throw new AggregateException("Left button may still be down. Cursor not restored.", errors);
                        }
                        Thread.Sleep(20);
                    }
                }
                if (failure == null)
                {
                    try { waitForEnd(); }
                    catch (Exception error) { failure = error; }
                }
                if (failure != null)
                {
                    try { drain(); }
                    catch (Exception error) { failure = new AggregateException("Drag and message drain failed.", failure, error); }
                }
            }
            Finish(true, failure, restore());
        }

        // No desktop input. Exercise recovery and check that no restoration precedes the end of the drag.
        static void CheckRelease()
        {
            int attempts = 0, waits = 0, drains = 0, restores = 0;
            void Wait() => waits++;
            void Drain() => drains++;
            bool Restore() { restores++; return true; }
            void Retry() { if (++attempts < 3) throw new InvalidOperationException(); }
            FinishOutgoing(null, Retry, Wait, Drain, Restore);
            if (attempts != 3 || waits != 1 || drains != 0 || restores != 1)
                throw new InvalidOperationException("Incorrect release retry.");

            attempts = waits = drains = restores = 0;
            var original = new InvalidOperationException("drag");
            var drainError = new InvalidOperationException("drain");
            foreach (var alreadyFailed in new[] { false, true })
            foreach (var failDrain in new[] { false, true })
            {
                var order = "";
                var expected = alreadyFailed ? "up drain restore" : "up wait drain restore";
                void Up() => order += "up ";
                void WaitFails() { order += "wait "; throw original; }
                void DrainOnce()
                {
                    order += "drain ";
                    if (failDrain) throw drainError;
                }
                bool ReturnCursor() { order += "restore"; return true; }
                try { FinishOutgoing(alreadyFailed ? original : null, Up, WaitFails, DrainOnce, ReturnCursor); }
                catch (InvalidOperationException error) when (!failDrain && error == original && order == expected)
                { continue; }
                catch (AggregateException error) when (failDrain && order == expected && error.InnerExceptions.Count == 2
                    && error.InnerExceptions[0] == original && error.InnerExceptions[1] == drainError) { continue; }
                throw new InvalidOperationException("A failed drag skipped the drain or lost its error.");
            }
            void Fail() { attempts++; throw new InvalidOperationException("release"); }
            try { FinishOutgoing(original, Fail, Wait, Drain, Restore); }
            catch (AggregateException error) when (attempts == 3 && waits == 0 && drains == 0 && restores == 0
                && error.InnerExceptions.Count == 4 && error.InnerExceptions[0] == original) { return; }
            throw new InvalidOperationException("A failed release lost the drag error or moved the cursor.");
        }

        // The receiver belongs to this check. It covers part of the other pane, never the row being dragged.
        public static void DragOut(IntPtr root, uint process, IntPtr receiver, Func<int> pump, Action drain, bool leave)
        {
            var self = (uint)Environment.ProcessId;
            bool InLeftPane()
            {
                var origin = new Point();
                return GetClientRect(root, out var area) && ClientToScreen(root, ref origin) && GetWindowRect(receiver, out var bounds)
                    && bounds.Right - bounds.Left == 200 && bounds.Bottom - bounds.Top == 140
                    && bounds.Left >= origin.X && bounds.Right <= origin.X + area.Right / 2
                    && bounds.Top >= origin.Y && bounds.Bottom <= origin.Y + area.Bottom;
            }
            bool Ready() => GetForegroundWindow() == root && Belongs(root, process) && Belongs(receiver, self)
                && IsWindowVisible(root) && IsWindowEnabled(root) && IsWindowVisible(receiver) && IsWindowEnabled(receiver)
                && InLeftPane();
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
                Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
                Environment.GetEnvironmentVariable("CI") != "true" || self == process || !Ready() || !Idle()
                || !GetClientRect(root, out var pane) || !GetWindowRect(receiver, out var box)
                || !GetCursorPos(out var saved))
                throw new InvalidOperationException("Outgoing drag needs the hosted desktop and both windows.");

            // Below the top bar, pane bar, tabs, column headings and parent row, in the first marked file.
            var dpi = GetDpiForWindow(root);
            if (dpi == 0) throw new InvalidOperationException("Cannot measure the row.");
            var from = new Point { X = pane.Right * 3 / 4, Y = (int)Math.Round(132 * dpi / 96.0) };
            if (!ClientToScreen(root, ref from)) throw new InvalidOperationException("Cannot locate the row.");
            string Surface(IntPtr hit) => hit == root ? "source" : hit == receiver ? "receiver" :
                Belongs(hit, process) ? "source child" : Belongs(hit, self) ? "test child" : "other";
            // Allow the nonactivating form to process its initial layout and become hit-testable.
            var showing = Stopwatch.StartNew();
            Point to;
            while (true)
            {
                if (pump() != 0 || !Ready() || !Idle() || !GetWindowRect(receiver, out box))
                    throw new InvalidOperationException("The desktop changed while showing the receiver.");
                to = new Point { X = (box.Left + box.Right) / 2, Y = (box.Top + box.Bottom) / 2 };
                var start = WindowFromPoint(from);
                var end = WindowFromPoint(to);
                if (start == root && end == receiver) break;
                if (showing.ElapsedMilliseconds >= 2000)
                    throw new InvalidOperationException($"Drag hits: row {Surface(start)}, destination {Surface(end)}.");
                Thread.Sleep(20);
            }
            var near = new Point { X = from.X - 32, Y = from.Y };
            bool At(IntPtr window, Point point, bool held) => Ready() && Idle(held) &&
                GetCursorPos(out var at) && at.X == point.X && at.Y == point.Y && WindowFromPoint(at) == window;
            void Move(IntPtr window, Point point, bool held)
            {
                if (!Ready() || WindowFromPoint(point) != window || !SetCursorPos(point.X, point.Y)
                    || !At(window, point, held)) throw new InvalidOperationException("The drag destination changed.");
            }

            var sequence = GetClipboardSequenceNumber();
            Exception? failure = null;
            var buttonDown = false;
            try
            {
                Move(root, from, false);
                Thread.Sleep(100);
                if (!At(root, from, false) || WindowFromPoint(to) != receiver || sequence == 0)
                    throw new InvalidOperationException("The drag source, receiver or clipboard is unavailable.");
                Button(2);
                buttonDown = true;
                Thread.Sleep(100);
                Move(root, near, true);
                Thread.Sleep(200);
                Move(receiver, to, true);
                var clock = Stopwatch.StartNew();
                while (pump() == 0)
                {
                    if (clock.ElapsedMilliseconds > 4000 || !At(receiver, to, true))
                        throw new InvalidOperationException("No outgoing drag reached the test receiver.");
                    Thread.Sleep(20);
                }
                if (leave)
                {
                    // Observe DragLeave while still holding the button. A refused release can also cause it.
                    Move(root, near, true);
                    clock.Restart();
                    while (pump() < 2)
                    {
                        if (clock.ElapsedMilliseconds > 4000 || !At(root, near, true))
                            throw new InvalidOperationException("No DragLeave before release.");
                        Thread.Sleep(20);
                    }
                }
                if (!(leave ? At(root, near, true) : At(receiver, to, true)))
                    throw new InvalidOperationException("The drag target changed before release.");
            }
            catch (Exception error) { failure = error; }

            void Drain()
            {
                // Service pending calls on this STA without rechecking a failed offer or event count.
                var finish = Stopwatch.StartNew();
                do { drain(); Thread.Sleep(20); } while (finish.ElapsedMilliseconds < 300);
            }
            void WaitForEnd()
            {
                // Keep pumping this STA while the source calls the receiver synchronously.
                var finish = Stopwatch.StartNew();
                while (pump() < 2 || finish.ElapsedMilliseconds < 700)
                {
                    if (finish.ElapsedMilliseconds > 4000)
                        throw new InvalidOperationException("The drag did not end on the receiver.");
                    Thread.Sleep(20);
                }
            }
            // On a failed check, aim at our own row before releasing if it is still available.
            if (buttonDown && failure != null && Belongs(root, process) && WindowFromPoint(from) == root)
                SetCursorPos(from.X, from.Y);
            FinishOutgoing(failure, buttonDown ? () => Button(4) : null, WaitForEnd, Drain, () => SetCursorPos(saved.X, saved.Y));
            if (!Ready() || !Idle() || sequence != GetClipboardSequenceNumber())
                throw new InvalidOperationException("The foreground, input or clipboard changed during the drag.");
        }

        // Drags real files from a point outside the window onto a list, then drops them, or moves out again and
        // cancels. Returns "result effect red green blue", the colour being what is seen on the target.
        public static string Copy(IntPtr root, uint process, string[] paths, int fromX, int fromY, int toX, int toY,
            bool leave)
        {
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
                Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
                Environment.GetEnvironmentVariable("CI") != "true" || !Belongs(root, process))
                throw new InvalidOperationException("Dedicated desktop required.");
            var from = new Point { X = fromX, Y = fromY };
            var to = new Point { X = toX, Y = toY };
            if (!Idle() || GetForegroundWindow() != root || GetAncestor(WindowFromPoint(from), 2) == root
                || GetAncestor(WindowFromPoint(to), 2) != root)
                throw new InvalidOperationException("Desktop not ready for a copy drag.");
            if (!GetCursorPos(out var saved)) throw new InvalidOperationException("No cursor.");
            var source = new DropDriver(root, IntPtr.Zero, process, "copy") { files = paths };
            const uint move = 0x0200;
            uint thread = 0, effect = 0, colour = 0;
            var hr = 0;
            var step = 0;
            Exception? failure = null;
            var queued = new ManualResetEventSlim();
            var sta = new Thread(() =>
            {
                try
                {
                    if (OleInitialize(IntPtr.Zero) < 0) throw new InvalidOperationException("Cannot start OLE.");
                    try
                    {
                        thread = GetCurrentThreadId();
                        if (!PostMessageW(IntPtr.Zero, move, (IntPtr)1, Position(fromX, fromY)))
                            throw new InvalidOperationException("Cannot queue private drag motion.");
                        queued.Set();
                        source.timer.Start();
                        hr = DoDragDrop(source, source, 1u, out effect);
                    }
                    finally { OleUninitialize(); }
                }
                catch (Exception error) { Volatile.Write(ref failure, error); }
            }) { IsBackground = true };
            sta.SetApartmentState(ApartmentState.STA);
            var finished = false;
            try
            {
                if (!SetCursorPos(fromX, fromY)) throw new InvalidOperationException("Cannot move the cursor.");
                sta.Start();
                if (!queued.Wait(5000)) throw TimedOut("copy starting OLE", Volatile.Read(ref failure));
                var clock = Stopwatch.StartNew();
                long since = 0;
                while (!(finished = sta.Join(50)) && clock.ElapsedMilliseconds < 20000)
                {
                    var target = PadAt(root, process, to);
                    if (step == 0 && clock.ElapsedMilliseconds > 300)
                    {
                        if (!SetCursorPos(toX, toY)) throw new InvalidOperationException("Cannot move the cursor.");
                        step = 1;
                    }
                    else if (step == 1 && target != IntPtr.Zero && Volatile.Read(ref source.shown) == 1)
                    {
                        since = clock.ElapsedMilliseconds;
                        step = 2;
                    }
                    else if (step == 2 && target != IntPtr.Zero && clock.ElapsedMilliseconds - since > 500)
                    {
                        // By now the hint has been drawn.
                        colour = ColourAt(target);
                        if (leave)
                        {
                            if (!SetCursorPos(fromX, fromY)) throw new InvalidOperationException("Cannot move the cursor.");
                            step = 3;
                        }
                        else { Volatile.Write(ref source.command, Drop); step = 4; }
                    }
                    else if (step == 3 && !AnyPad(root, process)) { Volatile.Write(ref source.command, Cancel); step = 4; }
                    if (GetCursorPos(out var at)) PostThreadMessageW(thread, move, (IntPtr)1, Position(at.X, at.Y));
                }
            }
            catch (Exception error) { Volatile.Write(ref failure, error); }
            if (!finished && sta.IsAlive)
            {
                Volatile.Write(ref source.command, Cancel);
                PostThreadMessageW(thread, move, (IntPtr)1, Position(fromX, fromY));
                sta.Join(3000);
            }
            Finish(finished, Volatile.Read(ref failure), SetCursorPos(saved.X, saved.Y), "copy step " + step);
            if (step != 4) throw new InvalidOperationException($"The copy drag ended early at step {step}, hr {hr:X8}, effect {effect}");
            return $"{hr:X8} {effect} {colour & 0xFF} {colour >> 8 & 0xFF} {colour >> 16 & 0xFF}";
        }

        public static string Exercise(IntPtr root, uint process)
        {
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
                Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
                Environment.GetEnvironmentVariable("CI") != "true" || !Belongs(root, process))
                throw new InvalidOperationException("Dedicated desktop required.");
            CheckFormats();
            var pads = WaitForPads(root, process);
            if (!GetCursorPos(out var saved)) throw new InvalidOperationException("No cursor.");
            uint clipboard = GetClipboardSequenceNumber();
            if (clipboard == 0) throw new InvalidOperationException("No clipboard sequence.");
            var logs = new List<string>();
            Exception? failure = null;
            string last = "starting OLE";
            void Trace(string stage) => Volatile.Write(ref last, stage);
            // Give each offer its own STA. Any remaining private mouse messages die with that thread.
            var budget = Stopwatch.StartNew();
            bool finished = true;
            try
            {
                foreach (var test in new[] { "refuse", "cancel", "pair", "one", "missing", "slow", "again" })
                {
                    Trace(test + " queued");
                    if (budget.ElapsedMilliseconds >= 28000) { finished = false; break; }
                    var right = test == "pair" || test == "missing" || test == "again";
                    Trace(test + " hit test");
                    var pad = pads[right ? 1 : 0];
                    new DropDriver(root, pad, process, test).Aim();
                    Trace(test + " starting OLE");
                    var sta = new Thread(() =>
                    {
                        try
                        {
                            if (OleInitialize(IntPtr.Zero) < 0) throw new InvalidOperationException("Cannot start OLE.");
                            try
                            {
                                if (budget.ElapsedMilliseconds >= 28000) throw TimedOut(Volatile.Read(ref last));
                                var source = new DropDriver(root, pad, process, test, Trace);
                                logs.Add(source.Run());
                                Trace(test + " finished");
                            }
                            finally { OleUninitialize(); }
                        }
                        catch (Exception error) { Volatile.Write(ref failure, error); }
                    }) { IsBackground = true };
                    sta.SetApartmentState(ApartmentState.STA);
                    var remaining = 28000 - budget.ElapsedMilliseconds;
                    if (remaining <= 0) { finished = false; break; }
                    sta.Start();
                    finished = sta.Join((int)remaining);
                    if (!finished || Volatile.Read(ref failure) != null) break;
                }
            }
            catch (Exception error) { failure = error; }
            Finish(finished, Volatile.Read(ref failure), SetCursorPos(saved.X, saved.Y), Volatile.Read(ref last));
            if (clipboard != GetClipboardSequenceNumber()) throw new InvalidOperationException("Clipboard changed.");
            return string.Join("\n", logs);
        }
    }
}

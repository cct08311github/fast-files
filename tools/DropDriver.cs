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
        [DllImport("user32.dll")] static extern bool GetCursorPos(out Point point);
        [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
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

        static bool Idle()
        {
            foreach (var key in new[] { 1, 2, 4, 5, 6, 16, 17, 18, 27 })
                if (GetAsyncKeyState(key) < 0) return false;
            return true;
        }

        public int QueryContinueDrag(int escape, uint keys)
        {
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

        public int GiveFeedback(uint effect)
        {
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
                // Queue a transition on this private STA only. Never send a click to the target or desktop.
                var capture = GetCapture();
                var point = at;
                if (capture != IntPtr.Zero && (GetWindowThreadProcessId(capture, out _) != GetCurrentThreadId()
                    || !ScreenToClient(capture, ref point))) capture = IntPtr.Zero;
                if (capture == IntPtr.Zero) point = at; // null posts to the calling thread
                var position = Position(point.X, point.Y);
                const uint down = 0x0201, up = 0x0202;
                pulse = PostMessageW(capture, down, (IntPtr)1, position) && PostMessageW(capture, up, IntPtr.Zero, position);
                if (!pulse) refused = true;
                stage?.Invoke($"{test} feedback {effect} capture {capture != IntPtr.Zero} queued {pulse}");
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
            if (format.cfFormat == 15 && !sent) { premature++; throw new COMException(null, Unsupported); }
            if (QueryGetData(ref format) != 0) throw new COMException(null, Unsupported);
            reads++;
            stage?.Invoke(test + " read");
            if (test == "slow") Thread.Sleep(2350);
            // Match the receiver's fixed-size fixture, including its zero-filled tail.
            var bytes = new byte[128];
            bytes[0] = 20;
            bytes[16] = 1;
            var names = test == "pair" ? "C:\\Orchard\\梨.bin\0C:\\Orchard\\青松𠮷.txt\0\0" : "C:\\Orchard\\elm.bin\0\0";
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

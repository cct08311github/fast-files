using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class RecycleContextFacts
{
    // Exercise UI Automation and its native interface without invoking a control or calling the Shell.
    [Fact]
    public void F156_IdentifyOnlyTheSameWarningAndNegativeButton()
    {
        bool same = false, distinct = false, duplicateRefused = false, unrelatedRefused = false;
        var views = new TrialChoice[5];
        OnExampleDesktop((one, two, duplicate, unrelated) =>
        {
            WithAutomation((automation, condition) =>
            {
                using var first = ReadWarning(automation, condition, one, out views[0]);
                using var again = ReadWarning(automation, condition, one, out views[1]);
                using var other = ReadWarning(automation, condition, two, out views[2]);
                using var ambiguous = ReadWarning(automation, condition, duplicate, out views[3]);
                using var wrong = ReadWarning(automation, condition, unrelated, out views[4]);
                same = first is not null && again is not null && SameWarning(automation, first, again);
                distinct = first is not null && other is not null
                    && SameElement(automation, first.Root, other.Root) == false
                    && SameElement(automation, first.Button, other.Button) == false
                    && !SameWarning(automation, first, other);
                duplicateRefused = ambiguous is null && views[3] == TrialChoice.Ambiguous;
                unrelatedRefused = wrong is null && views[4] == TrialChoice.Unrelated;
                return true;
            });
        });
        Expect("same dialog and button", "identified", $"{views[0]}, {views[1]}, same {same}", same);
        Expect("same text on another window", "distinct", $"{views[2]}, distinct {distinct}", distinct);
        Expect("two negative buttons", "ambiguous", $"{views[3]}", duplicateRefused);
        Expect("ordinary question", "unrelated", $"{views[4]}", unrelatedRefused);
    }

    private static void OnExampleDesktop(Action<nint, nint, nint, nint> inspect, TrialClicks? clicks = null)
    {
        if (!HostedRunner) Assert.Skip("Requires the disposable Windows desktop.");
        var name = DesktopName(Guid.NewGuid());
        var desktop = NewDesktop(name, inspect: true);
        try
        {
            ExceptionDispatchInfo? failure = null;
            var owner = new Thread(() =>
            {
                try
                {
                    Attach();
                    WithExamples((one, two, duplicate, unrelated) =>
                    {
                        Attach();
                        inspect(one, two, duplicate, unrelated);
                    }, clicks);
                }
                catch (Exception e) { failure = ExceptionDispatchInfo.Capture(e); }
            }) { IsBackground = true };
            // This thread owns only Win32 controls. Attach before creating any COM apartment windows.
            owner.Start();
            Assert.True(owner.Join(TimeSpan.FromSeconds(40)));
            failure?.Throw();
        }
        finally { Assert.NotEqual(0, CloseDesktop(desktop)); }

        void Attach()
        {
            Assert.NotEqual(0, SetThreadDesktop(desktop));
            Assert.True(ObjectName(GetThreadDesktop(GetCurrentThreadId())) == name);
        }
    }

    // Both new threads leave the user's desktop before creating windows or using UI Automation.
    private static void WithExamples(Action<nint, nint, nint, nint> inspect, TrialClicks? clicks)
    {
        var windows = new List<nint>();
        try
        {
            const string warning = "Too large to recycle. Permanently delete?";
            var first = Make(0, 0, warning);
            var other = Make(315, 0, warning);
            var duplicate = Make(0, 160, warning, extra: true);
            var unrelated = Make(315, 160, "Continue?");
            clicks?.Watch(windows, other);
            ExceptionDispatchInfo? failure = null;
            using var done = new ManualResetEvent(false);
            var observer = new Thread(() =>
            {
                try { inspect(first, other, duplicate, unrelated); }
                catch (Exception e) { failure = ExceptionDispatchInfo.Capture(e); }
                finally
                {
                    try { done.Set(); }
                    catch (ObjectDisposedException) { } // Owner already timed out.
                }
            }) { IsBackground = true };
            observer.SetApartmentState(ApartmentState.MTA);
            observer.Start();
            DispatchUntilDone(done);
            Assert.True(observer.Join(TimeSpan.FromSeconds(2)));
            failure?.Throw();
        }
        finally
        {
            var closed = clicks?.Stop() ?? true;
            foreach (var window in windows) closed &= DestroyWindow(window) != 0;
            Assert.True(closed);
        }

        nint Make(int x, int y, string title, bool extra = false)
        {
            // System dialog class, no activation and no application code behind its controls.
            const uint toolNoActivate = 0x08000080, popupCaption = 0x80C00000, childVisible = 0x50000000;
            var root = CreateWindowExW(toolNoActivate, "#32770", title, popupCaption, x, y, 310, 150, 0, 0, 0, 0);
            Assert.NotEqual(0, root);
            windows.Add(root);
            Assert.NotEqual(0, CreateWindowExW(0, "STATIC", Leaf, childVisible, 10, 10, 250, 25, root, 101, 0, 0));
            Assert.NotEqual(0, CreateWindowExW(0, "BUTTON", "No", childVisible, 10, 45, 90, 30, root, 102, 0, 0));
            if (extra)
                Assert.NotEqual(0, CreateWindowExW(0, "BUTTON", "Cancel", childVisible, 110, 45, 90, 30, root, 103, 0, 0));
            ShowWindow(root, 4); // SW_SHOWNOACTIVATE
            Assert.True(OurWindow(root));
            return root;
        }
    }

    // The control providers on the owning thread must be able to answer the MTA.
    private static unsafe void DispatchUntilDone(ManualResetEvent done)
    {
        const uint allInput = 0x04ff, inputAvailable = 4, remove = 1;
        var handle = done.SafeWaitHandle.DangerousGetHandle();
        var elapsed = Stopwatch.StartNew();
        while (elapsed.ElapsedMilliseconds < 25000)
        {
            var remaining = (uint)Math.Max(1, 25000 - elapsed.ElapsedMilliseconds);
            var status = MsgWaitForMultipleObjectsEx(1, &handle, remaining, allInput, inputAvailable);
            if (status == 0) return;
            Assert.Equal(1u, status);
            if (PeekMessageW(out var message, 0, 0, 0, remove) != 0) DispatchMessageW(in message);
        }
        throw new TimeoutException();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrialMessage
    {
        internal nint Window;
        internal uint Code;
        internal nuint WParam;
        internal nint LParam;
        internal uint Time;
        internal int X, Y;
        internal uint Reserved;
    }

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int SetThreadDesktop(nint desktop);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint CreateWindowExW(uint ex, string type, string title, uint style, int x, int y,
        int width, int height, nint parent, nint id, nint instance, nint extra);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int ShowWindow(nint window, int command);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int DestroyWindow(nint window);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial uint MsgWaitForMultipleObjectsEx(uint count, nint* handles, uint timeout,
        uint wakeMask, uint flags);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int PeekMessageW(out TrialMessage message, nint window, uint first, uint last, uint remove);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint DispatchMessageW(in TrialMessage message);
}

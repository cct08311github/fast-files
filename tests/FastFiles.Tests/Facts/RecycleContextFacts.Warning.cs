using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class RecycleContextFacts
{
    // UI Automation runs in a separate MTA, never on the thread that can own the dialog.
    // No desktop search, global keys, focus change, default button, or affirmative input.
    private static TrialCompletion WatchWarning(TrialFile file, Func<TrialCompletion> perform, Action<string> mark,
        TrialTrace trace, nint owner)
    {
        using var done = new ManualResetEventSlim();
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ExceptionDispatchInfo? failure = null;
        var declined = false;
        var watch = new Thread(() =>
        {
            try { declined = ObserveWarning(file, done, mark, trace, ready, owner); }
            catch (Exception error)
            {
                failure = ExceptionDispatchInfo.Capture(error);
                try
                {
                    trace.Record(TrialField.WatchFailure, error.HResult);
                    if (error is System.ComponentModel.Win32Exception native)
                        trace.Record(TrialField.WatchWin32, native.NativeErrorCode);
                }
                catch (Exception) { } // Never let a diagnostic write hide the original failure on this worker.
            }
            finally { ready.TrySetResult(false); }
        }) { IsBackground = true };
        watch.SetApartmentState(ApartmentState.MTA);
        watch.Start();
        TrialCompletion result;
        try
        {
            Assert.True(ready.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult());
            result = perform();
        }
        finally
        {
            done.Set();
            Assert.True(watch.Join(TimeSpan.FromSeconds(10)));
        }
        failure?.Throw();
        Assert.True(declined);
        return result with { WarningDeclined = true };
    }

    private static bool ObserveWarning(TrialFile file, ManualResetEventSlim done, Action<string> mark,
        TrialTrace trace, TaskCompletionSource<bool> ready, nint owner)
    {
        trace.Record(TrialField.Watch, 1);
        return WithAutomation((automation, condition) =>
        {
            trace.Record(TrialField.Watch, 2);
            Assert.Contains(owner, VisibleWindows(owner, trace));
            trace.Record(TrialField.Watch, 3);
            ready.SetResult(true);
            var observed = false;
            while (!done.Wait(200))
            {
                var windows = VisibleWindows(owner);
                trace.Record(TrialField.Watch, 4);
                trace.Record(TrialField.Modal, IsWindowEnabled(owner) == 0 ? 1 : 0);
                if (windows.Length == 0 || windows.Contains(owner)) continue;
                if (!observed)
                {
                    mark("window");
                    observed = true;
                }
                using var first = ReadOneWarning(automation, condition, windows, out var choice);
                trace.Record(TrialField.Choice, (int)choice);
                if (choice == TrialChoice.Ambiguous || done.IsSet) return false;
                if (first is not null) return DeclineWarning(automation, condition, first, file, done, mark, owner);
            }
            return false;
        });
    }

    private static unsafe nint[] VisibleWindows(nint owner, TrialTrace? trace = null)
    {
        var ownerThread = GetWindowThreadProcessId(owner, out var pid);
        Assert.True(ownerThread != 0 && pid == Environment.ProcessId);
        var windows = stackalloc nint[TrialWarningText.MaxWindows + 1];
        windows[0] = 0;
        var enumerated = EnumThreadWindows(ownerThread, &RememberVisibleWindow, (nint)windows);
        if (windows[0] > TrialWarningText.MaxWindows) throw new InvalidOperationException("Too many trial windows.");
        var found = new ReadOnlySpan<nint>(windows + 1, (int)windows[0]).Contains(owner);
        trace?.Record(ownerThread == GetCurrentThreadId() ? TrialField.OwnerThread : TrialField.ObserverThread,
            enumerated == 0 ? 0 : found ? 2 : 1);
        using var process = Process.GetCurrentProcess();
        foreach (ProcessThread thread in process.Threads)
        {
            // A thread with no windows also returns zero. The callback reports overflow separately.
            using (thread)
            {
                if ((uint)thread.Id == ownerThread) continue;
                EnumThreadWindows((uint)thread.Id, &RememberVisibleWindow, (nint)windows);
            }
            if (windows[0] > TrialWarningText.MaxWindows) throw new InvalidOperationException("Too many trial windows.");
        }
        return new ReadOnlySpan<nint>(windows + 1, (int)windows[0]).ToArray();
    }

    private static unsafe bool WithAutomation(Func<nint, nint, bool> read)
    {
        var automationClass = new Guid("ff48dba4-60ef-4201-aa87-54103eef594e");
        var automationId = new Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");
        nint automation = 0, condition = 0;
        Assert.True(CoInitializeEx(0, 0) >= 0);
        try
        {
            Assert.Equal(0, CoCreateInstance(&automationClass, 0, 1, &automationId, &automation));
            Assert.NotEqual(0, automation);
            var all = (delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)automation)[21];
            Assert.Equal(0, all(automation, &condition));
            Assert.NotEqual(0, condition);
            return read(automation, condition);
        }
        finally
        {
            if (condition != 0) Marshal.Release(condition);
            if (automation != 0) Marshal.Release(automation);
            CoUninitialize();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe int RememberVisibleWindow(nint window, nint data)
    {
        var windows = (nint*)data;
        if (!OurWindow(window)) return 1;
        if (++windows[0] > TrialWarningText.MaxWindows) return 0;
        windows[(int)windows[0]] = window;
        return 1;
    }

    private static bool OurWindow(nint window) =>
        GetWindowThreadProcessId(window, out var process) != 0 && process == Environment.ProcessId && IsWindowVisible(window) != 0;

    private sealed class WarningControls(nint window, nint root, nint button, string label) : IDisposable
    {
        internal nint Window => window;
        internal nint Root => root;
        internal nint Button => button;
        internal string Label => label;

        public void Dispose()
        {
            Marshal.Release(button);
            Marshal.Release(root);
        }
    }

    private static WarningControls? ReadOneWarning(nint automation, nint condition, ReadOnlySpan<nint> windows,
        out TrialChoice choice)
    {
        choice = TrialChoice.Incomplete;
        if (windows.Length is < 1 or > TrialWarningText.MaxWindows) return null;
        var controls = new WarningControls?[windows.Length];
        Span<TrialChoice> views = stackalloc TrialChoice[windows.Length];
        try
        {
            for (var i = 0; i < windows.Length; i++)
                controls[i] = ReadWarning(automation, condition, windows[i], out views[i]);
            var index = TrialWarningText.Window(views, out choice);
            if (index < 0) return null;
            var result = controls[index];
            controls[index] = null;
            return result;
        }
        finally { foreach (var control in controls) control?.Dispose(); }
    }

    // Returns two owned references. Keep only the verified negative caption, never the dialog text.
    private static unsafe WarningControls? ReadWarning(nint automation, nint condition, nint window, out TrialChoice choice)
    {
        choice = TrialChoice.NoRoot;
        if (!OurWindow(window)) return null;
        nint root = 0, children = 0, button = 0;
        try
        {
            var element = (delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)(*(nint**)automation)[6];
            if (element(automation, window, &root) != 0 || root == 0 || Property(root, 20) != Environment.ProcessId)
                return null;
            var title = Caption(root);
            choice = TrialChoice.NoControls;
            var find = (delegate* unmanaged[Stdcall]<nint, int, nint, nint*, int>)(*(nint**)root)[6];
            if (find(root, 4, condition, &children) != 0 || children == 0) return null;
            var count = Property(children, 3);
            if (count is not (>= 1 and <= TrialWarningText.MaxControls)) return null;
            var get = (delegate* unmanaged[Stdcall]<nint, int, nint*, int>)(*(nint**)children)[4];
            var controls = new TrialControl[count.Value];
            choice = TrialChoice.Incomplete;
            for (var i = 0; i < controls.Length; i++)
            {
                nint child = 0;
                try
                {
                    if (get(children, i, &child) != 0 || child == 0 || Property(child, 20) != Environment.ProcessId)
                        return null;
                    var offscreen = Property(child, 38);
                    if (offscreen is null) return null;
                    controls[i] = offscreen != 0 ? new(null, true, false, null, null)
                        : new(Caption(child), true, true,
                            Property(child, 21) is { } type ? type == 50000 : null,
                            Property(child, 28) is { } enabled ? enabled == 1 : null);
                }
                finally { if (child != 0) Marshal.Release(child); }
            }
            var index = TrialWarningText.Button(title, Leaf, controls, out choice);
            if (index < 0) return null;
            choice = TrialChoice.NoButton;
            if (get(children, index, &button) != 0 || button == 0) return null;
            var label = controls[index].Caption!;
            if (!OurWindow(window) || !Negative(button, label)) return null;
            var result = new WarningControls(window, root, button, label);
            choice = TrialChoice.Matched;
            root = button = 0; // ownership passed to result
            return result;
        }
        finally
        {
            if (button != 0) Marshal.Release(button);
            if (children != 0) Marshal.Release(children);
            if (root != 0) Marshal.Release(root);
        }
    }

    private static unsafe bool? SameElement(nint automation, nint first, nint second)
    {
        // IUIAutomation::CompareElements, not an address comparison of the two interface pointers.
        var compare = (delegate* unmanaged[Stdcall]<nint, nint, nint, int*, int>)(*(nint**)automation)[3];
        int same = 0;
        return compare(automation, first, second, &same) == 0 ? same != 0 : null;
    }

    private static bool SameWarning(nint automation, WarningControls first, WarningControls second) =>
        TrialWarningText.SameChoice(first.Label, second.Label, SameElement(automation, first.Root, second.Root),
            SameElement(automation, first.Button, second.Button));

    private static bool DeclineWarning(nint automation, nint condition, WarningControls first, TrialFile file,
        ManualResetEventSlim done, Action<string> mark, nint owner)
    {
        file.WarningSeen = true;
        mark("size-warning");
        Assert.True(file.InspectSource() == RecycleSource.Unchanged);
        CheckLarge(file.Path);
        Assert.True(file.InspectSource() == RecycleSource.Unchanged);
        mark("intact-during-warning");

        // The file check can take time. Never act on a stale element or search for a substitute.
        var current = VisibleWindows(owner);
        Assert.DoesNotContain(owner, current);
        Assert.True(TryDecline(automation, condition, current, first, done, out _));
        mark("declined");
        return true;
    }

    private static unsafe bool TryDecline(nint automation, nint condition, ReadOnlySpan<nint> windows, WarningControls first,
        ManualResetEventSlim done, out TrialChoice choice)
    {
        choice = TrialChoice.Incomplete;
        if (done.IsSet) return false;
        using var current = ReadOneWarning(automation, condition, windows, out choice);
        if (current is null || first.Window != current.Window || !SameWarning(automation, first, current) || done.IsSet)
            return false;
        var button = current.Button;
        nint invoke = 0;
        try
        {
            // GetCurrentPatternAs(UIA_InvokePatternId, IID_IUIAutomationInvokePattern).
            var iid = new Guid("fb377fbe-8ea6-46d5-9c73-6499642d3059");
            var pattern = (delegate* unmanaged[Stdcall]<nint, int, Guid*, nint*, int>)(*(nint**)button)[14];
            Assert.Equal(0, pattern(button, 10000, &iid, &invoke));
            Assert.True(invoke != 0 && OurWindow(current.Window) && Negative(button, current.Label) && !done.IsSet);
            var decline = (delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)invoke)[3];
            Assert.Equal(0, decline(invoke));
            return true;
        }
        finally { if (invoke != 0) Marshal.Release(invoke); }
    }

    // CurrentName, CurrentProcessId, CurrentControlType, CurrentIsEnabled and CurrentIsOffscreen.
    private static bool Negative(nint element, string expected) =>
        Property(element, 20) == Environment.ProcessId && Caption(element) == expected &&
        TrialWarningText.CanDecline(expected, true, Property(element, 21) == 50000,
            Property(element, 28) == 1, Property(element, 38) == 0);

    private static unsafe int? Property(nint obj, int slot)
    {
        var get = (delegate* unmanaged[Stdcall]<nint, int*, int>)(*(nint**)obj)[slot];
        int value;
        return get(obj, &value) == 0 ? value : null;
    }

    private static unsafe string? Caption(nint obj)
    {
        var get = (delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)obj)[23];
        nint text = 0;
        try
        {
            if (get(obj, &text) != 0) return null;
            return text == 0 ? "" : Marshal.PtrToStringBSTR(text);
        }
        finally { if (text != 0) Marshal.FreeBSTR(text); }
    }

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int EnumThreadWindows(uint thread, delegate* unmanaged[Stdcall]<nint, nint, int> action,
        nint context);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetWindowThreadProcessId(nint window, out uint process);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int IsWindowVisible(nint window);

    [LibraryImport("ole32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CoInitializeEx(nint reserved, uint options);

    [LibraryImport("ole32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial void CoUninitialize();
}

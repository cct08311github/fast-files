using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class RecycleContextFacts
{
    // Only the four fixtures in WithExamples. Even a positive result here says nothing about the Shell.
    [Fact]
    public void F159_OnlyTheOriginalNegativeButtonReceivesOneCommand()
    {
        var clicks = new TrialClicks();
        var before = -1;
        OnExampleDesktop((one, two, duplicate, _) =>
        {
            WithAutomation((automation, condition) =>
            {
                using var first = ReadWarning(automation, condition, one, out var initial);
                using var second = ReadWarning(automation, condition, two, out var other);
                Assert.True(initial == TrialChoice.Matched && first is not null);
                Assert.True(other == TrialChoice.Matched && second is not null);
                using var finished = new ManualResetEventSlim(true);
                using var pending = new ManualResetEventSlim(false);

                Assert.False(TryDecline(automation, condition, one, first, finished, out var stopped));
                Assert.Equal(TrialChoice.Incomplete, stopped);
                Assert.False(TryDecline(automation, condition, two, first, pending, out var replaced));
                Assert.Equal(TrialChoice.Matched, replaced);
                Assert.False(TryDecline(automation, condition, duplicate, first, pending, out var extra));
                Assert.Equal(TrialChoice.Ambiguous, extra);
                Assert.True(OurWindow(one) && SetWindowTextW(one, "Continue?") != 0);
                Assert.False(TryDecline(automation, condition, one, first, pending, out var changed));
                Assert.Equal(TrialChoice.Unrelated, changed);
                before = clicks.Count;
                Assert.Equal(0, before);

                Assert.True(TryDecline(automation, condition, two, second, pending, out var accepted));
                Assert.Equal(TrialChoice.Matched, accepted);
                // An Invoke provider can return before the owner has received the command.
                Assert.True(SpinWait.SpinUntil(() => clicks.Count != 0, TimeSpan.FromSeconds(3)));
                return true;
            });
        }, clicks);
        Expect("finished, replaced, ambiguous and changed warnings", "no command", $"commands {before}", before == 0);
        Expect("original No button", "one command", $"commands {clicks.Count}, expected control {clicks.Correct}",
            clicks.Count == 1 && clicks.Correct);
    }

    // SetWindowSubclass and its removal run on the creating thread. Never retain pointers to managed objects.
    [ThreadStatic] private static TrialClicks? _listening;

    private sealed class TrialClicks
    {
        private readonly List<nint> _watched = [];
        private nint _window, _button;
        private int _count;
        internal int Count => Volatile.Read(ref _count);
        internal bool Correct { get; private set; } = true;

        internal unsafe void Watch(List<nint> windows, nint expected)
        {
            Assert.Null(_listening);
            _window = expected;
            _button = GetDlgItem(expected, 102);
            Assert.NotEqual(0, _button);
            _listening = this;
            foreach (var window in windows)
            {
                Assert.True(OurWindow(window));
                Assert.NotEqual(0, SetWindowSubclass(window, &Record, 1, 0));
                _watched.Add(window);
            }
        }

        internal unsafe bool Stop()
        {
            var removed = true;
            foreach (var window in _watched) removed &= RemoveWindowSubclass(window, &Record, 1) != 0;
            _listening = null;
            return removed;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static nint Record(nint window, uint message, nuint word, nint child, nuint id, nuint data)
        {
            if (message != 0x0111 || _listening is not { } log) return DefSubclassProc(window, message, word, child);
            // WM_COMMAND from a button. BN_CLICKED is zero in the upper word, the lower word is its ID.
            log.Correct &= window == log._window && word == 102 && child == log._button;
            Interlocked.Increment(ref log._count);
            return 0;
        }
    }

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetDlgItem(nint parent, int id);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int SetWindowTextW(nint window, string title);

    [LibraryImport("comctl32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int SetWindowSubclass(nint window,
        delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nuint, nuint, nint> callback, nuint id, nuint data);

    [LibraryImport("comctl32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int RemoveWindowSubclass(nint window,
        delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nuint, nuint, nint> callback, nuint id);

    [LibraryImport("comctl32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint DefSubclassProc(nint window, uint message, nuint word, nint child);
}

using System.Runtime.InteropServices;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class RecycleContextFacts
{
    // Only the STA of the ordinary child on its isolated desktop. Never the runner's desktop.
    private sealed class TrialOwner : IDisposable
    {
        internal nint Window { get; }

        internal TrialOwner(TrialTrace trace)
        {
            const uint toolNoActivate = 0x08000080, popupCaption = 0x80C00000;
            Window = CreateWindowExW(toolNoActivate, "#32770", "", popupCaption, 0, 0, 180, 90, 0, 0, 0, 0);
            Assert.NotEqual(0, Window);
            try
            {
                Assert.True(GetWindowThreadProcessId(Window, out var pid) == GetCurrentThreadId()
                    && pid == Environment.ProcessId);
                trace.Record(TrialField.Owner, 1);
                ShowWindow(Window, 0); // Consume any launcher-supplied initial show state.
                ShowWindow(Window, 4); // SW_SHOWNOACTIVATE, no buttons or content.
                const int style = -16, visible = 0x10000000;
                trace.Record(TrialField.VisibleStyle, (GetWindowLongW(Window, style) & visible) != 0 ? 1 : 0);
                Assert.True(OurWindow(Window));
                trace.Record(TrialField.Owner, 5);
                Assert.Contains(Window, VisibleWindows(Window, trace));
                trace.Record(TrialField.Owner, 2);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal void Hide(TrialTrace trace)
        {
            Assert.True(GetWindowThreadProcessId(Window, out var pid) == GetCurrentThreadId()
                && pid == Environment.ProcessId);
            ShowWindow(Window, 0); // SW_HIDE before queueing any item.
            Assert.Equal(0, IsWindowVisible(Window));
            Assert.NotEqual(0, IsWindowEnabled(Window));
            Assert.DoesNotContain(Window, VisibleWindows(Window));
            trace.Record(TrialField.Owner, 3);
        }

        public void Dispose() => Assert.NotEqual(0, DestroyWindow(Window));
    }

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetWindowLongW(nint window, int index);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int IsWindowEnabled(nint window);
}

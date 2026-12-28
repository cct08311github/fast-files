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
            const uint toolNoActivate = 0x08000080, popup = 0x80000000;
            Window = CreateWindowExW(toolNoActivate, "STATIC", "", popup, 0, 0, 80, 48, 0, 0, 0, 0);
            Assert.NotEqual(0, Window);
            try
            {
                Assert.True(GetWindowThreadProcessId(Window, out var pid) == GetCurrentThreadId()
                    && pid == Environment.ProcessId);
                trace.Record(TrialField.Owner, 1);
                ShowWindow(Window, 4); // SW_SHOWNOACTIVATE, no buttons or content.
                Assert.True(OurWindow(Window));
                Assert.Contains(Window, VisibleWindows());
                trace.Record(TrialField.Owner, 2);
                ShowWindow(Window, 0); // SW_HIDE before starting observation or queueing any item.
                Assert.Equal(0, IsWindowVisible(Window));
                Assert.True(IsWindowEnabled(Window) != 0 && !VisibleWindows().Contains(Window));
                trace.Record(TrialField.Owner, 3);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose() => Assert.NotEqual(0, DestroyWindow(Window));
    }

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int IsWindowEnabled(nint window);
}

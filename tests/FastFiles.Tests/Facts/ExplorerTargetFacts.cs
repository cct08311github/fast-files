using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using FastFiles.App;
using Xunit;

namespace FastFiles.Tests.Facts;

[SupportedOSPlatform("windows")]
public sealed partial class ExplorerTargetFacts : WindowsFacts
{
    [Fact]
    public async Task F106_NativeTargetAcceptsOnlyARequestForReview()
    {
        Assert.Equal(Architecture.X64, RuntimeInformation.ProcessArchitecture);
        var requests = await OnSta(Exercise);
        Expect("native entry, leave, drop and retirement", "one review", $"{requests} review", requests == 1);
    }

    private static async Task<int> OnSta(Func<int> run)
    {
        var result = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sta = new Thread(() =>
        {
            try { result.SetResult(run()); }
            catch (Exception error) { result.SetException(error); }
        }) { IsBackground = true };
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        return await result.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task F107_TwoPrivateChildrenHaveIndependentRegistrations()
    {
        var calls = await OnSta(Register);
        Expect("two child registrations, duplicate, wrong thread and reattach", "no callbacks", $"{calls} callbacks", calls == 0);
    }

    private static int Register()
    {
        const int already = unchecked((int)0x80040101), absent = unchecked((int)0x80040100);
        var calls = 0;
        DropRegistration Attach(nint window, int id) =>
            DropRegistration.Attach(window, id, () => { calls++; return null; }, _ => calls++);
        Assert.True(OleInitialize(0) >= 0);
        nint parent = 0;
        try
        {
            // Only hidden windows on this STA. No input, clipboard, visible drop target or actual file.
            parent = CreateWindowExW(0, "STATIC", null, 0x80000000, 0, 0, 80, 40, 0, 0, 0, 0);
            Assert.NotEqual(0, parent);
            var left = CreateWindowExW(0, "BUTTON", null, 0x40000000, 0, 0, 40, 40, parent, 101, 0, 0);
            var right = CreateWindowExW(0, "BUTTON", null, 0x40000000, 40, 0, 40, 40, parent, 102, 0, 0);
            Assert.NotEqual(0, left);
            Assert.NotEqual(0, right);
            Assert.Throws<InvalidOperationException>(() => Attach(0, 101));
            Assert.Throws<InvalidOperationException>(() => Attach(parent, 101));
            Assert.Throws<InvalidOperationException>(() => Attach(left, 102));
            using var one = Attach(left, 101);
            using var two = Attach(right, 102);
            Assert.Equal(already, Assert.Throws<COMException>(() => Attach(left, 101)).HResult);
            var refused = false;
            var other = new Thread(() =>
            {
                try { one.Dispose(); }
                catch (InvalidOperationException) { refused = true; }
                catch (Exception) { }
            }) { IsBackground = true };
            other.Start();
            Assert.True(other.Join(TimeSpan.FromSeconds(5)));
            Assert.True(refused);
            Assert.Equal(already, Assert.Throws<COMException>(() => Attach(left, 101)).HResult);
            one.Dispose();
            one.Dispose();
            Assert.Equal(absent, RevokeDragDrop(left));
            Assert.Equal(already, Assert.Throws<COMException>(() => Attach(right, 102)).HResult);
            using (Attach(left, 101))
            {
                one.Dispose();
                Assert.Equal(already, Assert.Throws<COMException>(() => Attach(left, 101)).HResult);
            }
            // Simulate losing a child without leaving a registered window behind.
            using var lost = Attach(left, 101);
            Assert.Equal(0, RevokeDragDrop(left));
            Assert.NotEqual(0, DestroyWindow(left));
            Assert.Throws<InvalidOperationException>(() => lost.Dispose());
            lost.Dispose();
            Assert.Equal(already, Assert.Throws<COMException>(() => Attach(right, 102)).HResult);
            two.Dispose();
            Assert.Equal(absent, RevokeDragDrop(right));
            Assert.Equal(absent, RevokeDragDrop(parent));
            return calls;
        }
        finally
        {
            var destroyed = parent == 0 || DestroyWindow(parent) != 0;
            OleUninitialize();
            Assert.True(destroyed);
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowExW(uint ex, string type, string? title, uint style, int x, int y,
        int width, int height, nint parent, nint id, nint instance, nint extra);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32")] private static partial int DestroyWindow(nint window);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ole32")] private static partial int RevokeDragDrop(nint window);

    private static unsafe int Exercise()
    {
        var seen = new List<DropPoint>();
        var received = new List<byte[]?>();
        var errors = 0;
        var target = new ExplorerTarget(() => new DropVisit(p => { seen.Add(p); return true; }, received.Add), _ => errors++,
            data => BitConverter.GetBytes((long)data));
        var iid = new Guid("00000122-0000-0000-C000-000000000046");
        Assert.True(OleInitialize(0) >= 0);
        void* original = null;
        nint ptr = 0;
        try
        {
            original = ComInterfaceMarshaller<IExplorerTarget>.ConvertToUnmanaged(target);
            Assert.True(original != null);
            Assert.Equal(0, Marshal.QueryInterface((nint)original, in iid, out ptr));
            Assert.NotEqual(0, ptr);
            // Use raw POINTL bits and guard the adjacent words. The fake receiver only records a token.
            var table = *(nint**)ptr;
            var enter = (delegate* unmanaged[Stdcall]<nint, nint, uint, long, uint*, int>)table[3];
            var over = (delegate* unmanaged[Stdcall]<nint, uint, long, uint*, int>)table[4];
            var leave = (delegate* unmanaged[Stdcall]<nint, int>)table[5];
            var drop = (delegate* unmanaged[Stdcall]<nint, nint, uint, long, uint*, int>)table[6];
            var first = new DropPoint(-310, 780);
            var last = new DropPoint(158, -902);
            uint* words = stackalloc uint[] { 0x12345678, 7, 0x87654321 };
            var effect = words + 1;
            Assert.Equal(0, enter(ptr, ptr, 1, Pack(first), effect));
            Assert.Equal(1u, *effect);
            Assert.Equal(0, leave(ptr));
            *effect = 7;
            Assert.Equal(0, drop(ptr, ptr, 0, Pack(last), effect));
            Assert.Equal(0u, *effect);
            Assert.Empty(received);
            *effect = 7;
            Assert.Equal(0, enter(ptr, ptr, 1, Pack(first), effect));
            Assert.Equal(1u, *effect);
            *effect = 7;
            Assert.Equal(0, over(ptr, 9, Pack(last), effect));
            Assert.Equal(1u, *effect);
            Assert.Empty(received);
            *effect = 7;
            Assert.Equal(0, drop(ptr, ptr, 8, Pack(last), effect));
            Assert.Equal(0u, *effect);
            Assert.Equal(BitConverter.GetBytes((long)ptr), Assert.Single(received));
            Assert.True(enter(ptr, ptr, 1, Pack(first), null) < 0);
            target.Retire();
            *effect = 7;
            Assert.Equal(0, enter(ptr, ptr, 1, Pack(first), effect));
            Assert.Equal(0u, *effect);
            *effect = 7;
            Assert.Equal(0, drop(ptr, ptr, 0, Pack(last), effect));
            Assert.Equal(0u, *effect);
            Assert.Equal(0x12345678u, words[0]);
            Assert.Equal(0x87654321u, words[2]);
            Assert.Equal([first, first, last, last, last], seen);
            Assert.Equal(0, errors);
            return received.Count;
        }
        finally
        {
            if (ptr != 0) Marshal.Release(ptr);
            if (original != null) ComInterfaceMarshaller<IExplorerTarget>.Free(original);
            OleUninitialize();
        }

        static long Pack(DropPoint point) => ((long)point.Y << 32) | unchecked((uint)point.X);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ole32")] private static partial int OleInitialize(nint reserved);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ole32")] private static partial void OleUninitialize();
}

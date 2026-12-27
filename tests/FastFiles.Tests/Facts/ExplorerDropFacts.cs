using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using FastFiles.App;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

[SupportedOSPlatform("windows")]
public sealed partial class ExplorerDropFacts : WindowsFacts
{
    // Ask the Windows file-system folder for its actual data object. No clipboard or drop target.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F93_WindowsFolderSuppliesACompleteUnicodeList(bool several)
    {
        var result = await FromShell(several, false);
        Expect("system list", "accepted", result.Accepted ? "accepted" : "refused", result.Accepted);
        Expect("folder and ordered names", "all exact", "checked", result.Exact);
        Expect("source unchanged", "all files and bytes", "checked", result.Preserved);
        Note("virtual formats absent", result.NoVirtual ? "yes" : "not established");
        Note("format queries", result.Offers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F108_OnlyTheDropReadsTheWindowsFileList(bool several)
    {
        var result = await FromShell(several, true);
        Expect("drop reads shell list", "one complete snapshot", result.Accepted ? "accepted" : "refused",
            result.Accepted && result.Exact);
        Expect("source retained", "all files and bytes", "checked", result.Preserved);
        Note("synchronous drop", result.Offers);
    }

    private static async Task<(bool Accepted, bool Exact, bool Preserved, bool NoVirtual, string Offers)> FromShell(
        bool several, bool throughTarget)
    {
        var done = new TaskCompletionSource<(bool Accepted, bool Exact, bool Preserved, bool NoVirtual, string Offers)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var sta = new Thread(() =>
        {
            // The worker owns its sandbox also if a shell extension does not return before the timeout.
            try { done.SetResult(Sample(several, throughTarget)); }
            catch (Exception error) { done.SetException(error); }
        }) { IsBackground = true };
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        return await done.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
    }

    private static (bool, bool, bool, bool, string) Sample(bool several, bool throughTarget)
    {
        using var box = Sandbox.Create();
        var folder = box.Folder("fruit");
        string[] names = several ? ["梨𠮷.txt", "peach.bin", "一 片葉.bin"] : ["pear.txt"];
        foreach (var name in names) box.File(folder, name, "fruit");
        var drop = Collect(folder, names, throughTarget, out var noVirtual, out var offers);
        return (drop is not null, drop?.Folder == folder && names.SequenceEqual(drop.Names),
            Directory.GetFileSystemEntries(folder).Length == names.Length
            && names.All(name => File.ReadAllBytes(Path.Combine(folder, name)).AsSpan().SequenceEqual("fruit"u8)), noVirtual, offers);
    }

    private static unsafe ExplorerDrop? Collect(string folder, string[] names, bool throughTarget, out bool noVirtual,
        out string offers)
    {
        // All interfaces and item IDs remain in this apartment.
        nint folderId = 0, parent = 0, data = 0;
        var children = new nint[names.Length];
        var folderInterface = new Guid("000214E6-0000-0000-C000-000000000046");
        var dataInterface = new Guid("0000010E-0000-0000-C000-000000000046");
        Assert.True(OleInitialize(0) >= 0);
        try
        {
            fixed (char* path = folder) Assert.Equal(0, SHParseDisplayName(path, 0, &folderId, 0, null));
            Assert.NotEqual(0, folderId);
            Assert.Equal(0, SHBindToObject(0, folderId, 0, &folderInterface, &parent));
            Assert.NotEqual(0, parent);
            var parse = (delegate* unmanaged[Stdcall]<nint, nint, nint, char*, uint*, nint*, uint*, int>)(*(nint**)parent)[3];
            var get = (delegate* unmanaged[Stdcall]<nint, nint, uint, nint*, Guid*, uint*, nint*, int>)(*(nint**)parent)[10];
            fixed (nint* first = children)
            {
                for (var i = 0; i < children.Length; i++)
                {
                    fixed (char* name = names[i]) Assert.Equal(0, parse(parent, 0, 0, name, null, first + i, null));
                    Assert.NotEqual(0, children[i]);
                }
                Assert.Equal(0, get(parent, 0, (uint)children.Length, first, &dataInterface, null, &data));
            }
            Assert.NotEqual(0, data);
            if (throughTarget)
            {
                noVirtual = false;
                return Receive(data, out offers);
            }
            Assert.True(ExplorerData.OffersFiles(data));
            noVirtual = ExplorerData.NoVirtualFiles(data);
            offers = ObserveOffers(data);
            Assert.Null(ExplorerData.Snapshot(data, 20));
            var bytes = ExplorerData.Snapshot(data, ExplorerDrop.MaxBytes);
            Assert.NotNull(bytes);
            return ExplorerDrop.Read(bytes);
        }
        finally
        {
            if (data != 0) Marshal.Release(data);
            foreach (var child in children) Marshal.FreeCoTaskMem(child);
            if (parent != 0) Marshal.Release(parent);
            Marshal.FreeCoTaskMem(folderId);
            OleUninitialize();
        }
    }

    // This uses a real shell data object on the test STA. No clipboard, registration, cursor or cross-process calls.
    private static unsafe ExplorerDrop? Receive(nint data, out string timing)
    {
        var reads = 0;
        var errors = 0;
        var replies = new List<byte[]?>();
        var target = new ExplorerTarget(() => new DropVisit(_ => true, replies.Add), _ => errors++,
            item => { reads++; return ExplorerData.ReadList(item); });
        uint effect = 7;
        Assert.Equal(0, target.DragEnter(data, 1, default, &effect));
        Assert.Equal(1u, effect);
        effect = 7;
        Assert.Equal(0, target.DragOver(1, default, &effect));
        Assert.Equal(1u, effect);
        Assert.Equal(0, reads);
        Assert.Empty(replies);
        effect = 7;
        var start = Stopwatch.GetTimestamp();
        Assert.Equal(0, target.Drop(data, 0, default, &effect));
        timing = $"{Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2} ms";
        Assert.Equal(0u, effect);
        Assert.Equal(0, errors);
        Assert.Equal(1, reads);
        var bytes = Assert.Single(replies);
        target.Retire();
        return bytes is null ? null : ExplorerDrop.Read(bytes);
    }

    // Observations only. Ask about available representations, never request virtual content or set a mode.
    private static unsafe string ObserveOffers(nint data)
    {
        var wide = StatusOf("FileGroupDescriptorW", -1, TYMED.TYMED_HGLOBAL);
        var narrow = StatusOf("FileGroupDescriptor", -1, TYMED.TYMED_HGLOBAL);
        var content = StatusOf("FileContents", 0, TYMED.TYMED_HGLOBAL | TYMED.TYMED_ISTREAM | TYMED.TYMED_ISTORAGE);
        var prefix = $"wide {wide:X8}, narrow {narrow:X8}, contents {content:X8}";
        var iid = new Guid("3D8B0590-F691-11D2-8EA9-006097DF5BD4");
        var status = Marshal.QueryInterface(data, in iid, out var capability);
        if (status != 0 || capability == 0) return $"{prefix}, no async interface {status:X8}";
        try
        {
            var mode = 0;
            var getMode = (delegate* unmanaged[Stdcall]<nint, int*, int>)(*(nint**)capability)[4];
            status = getMode(capability, &mode);
            return $"{prefix}, async query {status:X8}, enabled {mode != 0}";
        }
        finally { Marshal.Release(capability); }

        int StatusOf(string name, int index, TYMED medium)
        {
            var number = RegisterClipboardFormatW(name);
            Assert.InRange(number, 1u, (uint)ushort.MaxValue);
            var format = new FORMATETC
            {
                cfFormat = unchecked((short)number), dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = index, tymed = medium,
            };
            var query = (delegate* unmanaged[Stdcall]<nint, FORMATETC*, int>)(*(nint**)data)[5];
            return query(data, &format);
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterClipboardFormatW(string name);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ole32")] private static partial int OleInitialize(nint reserved);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ole32")] private static partial void OleUninitialize();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("shell32")] private static unsafe partial int SHParseDisplayName(char* name, nint context, nint* id, uint ask, uint* attributes);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("shell32")] private static unsafe partial int SHBindToObject(nint parent, nint id, nint context, Guid* kind, nint* found);
}

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FastFiles.App;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

[SupportedOSPlatform("windows")]
public sealed unsafe partial class ExplorerDataFacts : WindowsFacts
{
    // A synchronous, borrowed IDataObject for the calls under test. No real clipboard or external provider.
    private struct Source
    {
        internal nint* Table;
        internal int QueryStatus, GetStatus;
        internal int Queries, Requests, Releases, Unexpected;
        internal uint Kind;
        internal nint Value, Owner;
    }

    private static bool FileList(byte* format) =>
        *(ushort*)format == 15 && *(nint*)(format + 8) == 0 && *(uint*)(format + 16) == 1
        && *(int*)(format + 20) == -1 && *(uint*)(format + 24) == 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Query(Source* self, byte* format)
    {
        self->Queries++;
        if (!FileList(format)) self->Unexpected++;
        return self->QueryStatus;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Get(Source* self, byte* format, byte* storage)
    {
        self->Requests++;
        if (!FileList(format)) self->Unexpected++;
        if (self->GetStatus == 0)
        {
            *(uint*)storage = self->Kind;
            *(nint*)(storage + 8) = self->Value;
            *(nint*)(storage + 16) = self->Owner;
        }
        return self->GetStatus;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint Release(Source* self)
    {
        self->Releases++;
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Unsupported(Source* self, Guid* id, nint* result)
    {
        self->Unexpected++;
        if (result != null) *result = 0;
        return unchecked((int)0x80004002);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint AddReference(Source* self)
    {
        self->Unexpected++;
        return 2;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int UnexpectedWrite(Source* self, byte* format, byte* storage)
    {
        self->Unexpected++;
        return unchecked((int)0x80004001);
    }

    [Fact]
    public void F94_MalformedOrOversizedStorageIsRefusedAndOwnedStorageIsReleasedOnce()
    {
        Assert.Equal(8, IntPtr.Size); // FORMATETC and STGMEDIUM offsets above are for the shipping win-x64 target.
        var table = stackalloc nint[6];
        table[0] = (nint)(delegate* unmanaged[Stdcall]<Source*, Guid*, nint*, int>)&Unsupported;
        table[1] = (nint)(delegate* unmanaged[Stdcall]<Source*, uint>)&AddReference;
        table[4] = (nint)(delegate* unmanaged[Stdcall]<Source*, byte*, byte*, int>)&UnexpectedWrite;
        table[2] = (nint)(delegate* unmanaged[Stdcall]<Source*, uint>)&Release;
        table[3] = (nint)(delegate* unmanaged[Stdcall]<Source*, byte*, byte*, int>)&Get;
        table[5] = (nint)(delegate* unmanaged[Stdcall]<Source*, byte*, int>)&Query;
        const int failure = unchecked((int)0x80004005);
        Source source = new() { Table = table, QueryStatus = failure };
        var address = (nint)(&source);
        const int limit = ExplorerDrop.MaxBytes;
        Assert.False(ExplorerData.OffersFiles(0));
        Assert.Null(ExplorerData.Snapshot(0, limit));
        Assert.Null(ExplorerData.Snapshot(address, limit));
        Expect("query failed", "no rendering", "checked", source is { Queries: 1, Requests: 0, Releases: 0 });
        Assert.False(ExplorerData.OffersFiles(address));
        source.QueryStatus = 0;
        Assert.True(ExplorerData.OffersFiles(address));
        source.GetStatus = failure;
        Assert.Null(ExplorerData.Snapshot(address, limit));
        Expect("rendering failed", "no release", "checked", source is { Requests: 1, Releases: 0 });
        source.GetStatus = 0;
        source.Kind = 1;
        source.Owner = address;
        Assert.Null(ExplorerData.Snapshot(address, limit));
        Expect("null block", "owner released once", "checked", source.Releases == 1);
        foreach (var size in new[] { 8, 64, limit, limit + 32 })
        {
            var block = GlobalAlloc(0x42, (nuint)size); // movable, zeroed
            Assert.NotEqual(0, block);
            try
            {
                var actual = GlobalSize(block);
                // GlobalAlloc may round up. The block size reported by Windows is the input boundary.
                Assert.True(actual >= (nuint)size);
                if (size == 8) Assert.True(actual < 20);
                if (size == 64) Assert.True(actual <= limit);
                source.Value = block;
                var before = source.Releases;
                var bytes = ExplorerData.Snapshot(address, limit);
                if (actual is >= 20 and <= limit)
                {
                    Assert.NotNull(bytes);
                    Assert.Equal((int)actual, bytes.Length);
                    Assert.False(bytes.AsSpan().ContainsAnyExcept((byte)0));
                }
                else Assert.Null(bytes);
                Expect($"global block requested {size}, allocated {actual}", "unlocked and owner released once", "checked",
                    source.Releases == before + 1 && (GlobalFlags(block) & 0xff) == 0 && GlobalSize(block) == actual);
            }
            finally { Assert.Equal(0, GlobalFree(block)); }
        }

        source.Owner = 0;
        source.Value = GlobalAlloc(0x42, 64);
        Assert.NotEqual(0, source.Value);
        // This request transfers ownership. Query the movable handle, never touch its memory or free it again.
        var transferred = ExplorerData.Snapshot(address, limit);
        var flags = GlobalFlags(source.Value);
        const uint invalidHandle = 0x8000;
        Expect("transferred storage", "independent copy and original released", "checked",
            transferred is { Length: >= 64 } && flags == invalidHandle);
        source.Value = address;
        foreach (var kind in new[] { 4u, 8u })
        {
            source.Kind = kind;
            var before = source.Releases;
            Assert.Null(ExplorerData.Snapshot(address, limit));
            Expect($"unexpected medium {kind}", "released once", "checked", source.Releases == before + 1);
        }

        var path = Box.File(Box.Root, "fruit.bin", "pear");
        source.Kind = 2;
        source.Value = Marshal.StringToCoTaskMemUni(path);
        Assert.Null(ExplorerData.Snapshot(address, limit));
        Expect("unexpected file medium", "file retained", "checked", File.ReadAllBytes(path).AsSpan().SequenceEqual("pear"u8));
        var releases = source.Releases;
        source.Owner = address;
        source.Value = Marshal.StringToCoTaskMemUni(path);
        Assert.Null(ExplorerData.Snapshot(address, limit));
        Expect("file medium with owner", "owner released once and file retained", "checked",
            source.Releases == releases + 1 && File.ReadAllBytes(path).AsSpan().SequenceEqual("pear"u8));
        source.Kind = 0;
        source.Value = 0;
        Assert.Null(ExplorerData.Snapshot(address, limit));
        Expect("null medium with owner", "owner released once", "checked", source.Releases == releases + 2);
        Expect("format requests", "only CF_HDROP in global memory", "checked", source.Unexpected == 0);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32")] private static partial nint GlobalAlloc(uint flags, nuint size);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32")] private static partial nuint GlobalSize(nint block);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32")] private static partial uint GlobalFlags(nint block);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32")] private static partial nint GlobalFree(nint block);
}

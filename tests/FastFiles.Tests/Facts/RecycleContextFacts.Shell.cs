using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class RecycleContextFacts
{
    // Available only inside the isolated Windows facts. All interfaces stay in this apartment.
    // The caller supplies its freshly created sample and keeps the checked directory and file held.
    private static unsafe TrialCompletion Perform(TrialFile file, TrialProgress progress, Action queued,
        TrialTrace trace, nint owner)
    {
        var operationClass = new Guid("3ad05575-8857-4850-9277-11b85bdb8e09");
        var operationId = new Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8");
        var itemId = new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe");
        const uint inProcess = 1;
        const uint recycleOnDelete = 0x00080000, addUndoRecord = 0x20000000, wantNukeWarning = 0x4000,
            noConnectedElements = 0x2000, noCopyHooks = 0x00800000;
        nint operation = 0, item = 0;
        void* sink = null;
        try
        {
            Assert.Equal(0, CoCreateInstance(&operationClass, 0, inProcess, &operationId, &operation));
            Assert.NotEqual(0, operation);
            // IFileOperation, counting the three IUnknown entries.
            var table = *(nint**)operation;
            var advise = (delegate* unmanaged[Stdcall]<nint, void*, uint*, int>)table[3];
            var unadvise = (delegate* unmanaged[Stdcall]<nint, uint, int>)table[4];
            var flags = (delegate* unmanaged[Stdcall]<nint, uint, int>)table[5];
            var setOwner = (delegate* unmanaged[Stdcall]<nint, nint, int>)table[9];
            var enqueue = (delegate* unmanaged[Stdcall]<nint, nint, nint, int>)table[18];
            var perform = (delegate* unmanaged[Stdcall]<nint, int>)table[21];
            var aborted = (delegate* unmanaged[Stdcall]<nint, int*, int>)table[22];
            Assert.Equal(0, flags(operation,
                recycleOnDelete | addUndoRecord | wantNukeWarning | noConnectedElements | noCopyHooks));
            Assert.Equal(0, setOwner(operation, owner));
            trace.Record(TrialField.Owner, 4);
            Assert.True(file.Current());
            fixed (char* path = file.NameFromHandle()) Assert.Equal(0, SHCreateItemFromParsingName(path, 0, &itemId, &item));
            Assert.True(item != 0 && ItemPath(item) == file.Path && file.Current());
            sink = ComInterfaceMarshaller<ITrialProgress>.ConvertToUnmanaged(progress);
            Assert.True(sink != null);
            uint cookie;
            Assert.Equal(0, advise(operation, sink, &cookie));
            try
            {
                // DeleteItem only queues the operation. Advise already covers this item.
                Assert.Equal(0, enqueue(operation, item, 0));
                queued();
                Assert.True(file.Current());
                progress.BeginPerform();
                var result = perform(operation);
                progress.Stop();
                int stopped = -1;
                var query = aborted(operation, &stopped);
                trace.Record(TrialField.Perform, result);
                trace.Record(TrialField.Query, query);
                if (query == 0 && stopped != -1) trace.Record(TrialField.Aborted, stopped);
                return new(result, query == 0 && stopped != -1 ? stopped != 0 : null);
            }
            finally
            {
                progress.Stop();
                Assert.Equal(0, unadvise(operation, cookie));
            }
        }
        finally
        {
            if (sink != null) ComInterfaceMarshaller<ITrialProgress>.Free(sink);
            if (item != 0) Marshal.Release(item);
            if (operation != 0) Marshal.Release(operation);
        }
    }

    private static unsafe string? ItemPath(nint item)
    {
        if (item == 0) return null;
        const uint fileSystemPath = 0x80058000; // SIGDN_FILESYSPATH
        var name = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(nint**)item)[5];
        nint text = 0;
        try { return name(item, fileSystemPath, &text) == 0 ? Marshal.PtrToStringUni(text) : null; }
        finally { Marshal.FreeCoTaskMem(text); }
    }

    // shellapi.h packs only on 32-bit Windows. The x64 runner uses natural alignment.
    [StructLayout(LayoutKind.Sequential)]
    private struct Bin
    {
        internal uint Size;
        internal long Bytes, Items;
    }

    private static unsafe Bin Query(string root)
    {
        Assert.True(Environment.Is64BitProcess && sizeof(Bin) == 24
            && Marshal.OffsetOf<Bin>(nameof(Bin.Bytes)) == 8 && Marshal.OffsetOf<Bin>(nameof(Bin.Items)) == 16);
        Assert.True(root is [>= 'G' and <= 'Z', ':', '\\'] && TestDrive(root));
        var info = new Bin { Size = (uint)sizeof(Bin), Bytes = -1, Items = -1 };
        Assert.Equal(0, SHQueryRecycleBinW(root, ref info));
        Assert.True(info.Bytes >= 0 && info.Items >= 0);
        return info;
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int SHQueryRecycleBinW(string root, ref Bin info);

    [LibraryImport("shell32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int SHCreateItemFromParsingName(char* path, nint context, Guid* iid, nint* item);

    [LibraryImport("ole32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int CoCreateInstance(Guid* clsid, nint outer, uint context, Guid* iid, nint* instance);

    [LibraryImport("ole32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int OleInitialize(nint reserved);

    [LibraryImport("ole32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial void OleUninitialize();
}

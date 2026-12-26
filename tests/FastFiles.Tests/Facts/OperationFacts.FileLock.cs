using System.Runtime.InteropServices;
using FastFiles.Core.Operations;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    // TxF is deprecated. This is an isolated observation, never a prerequisite for a file operation.
    // See Microsoft Learn, Programming Considerations for Transacted File I/O, "Named Streams".
    [Fact]
    public void F69_OneTransactedWriterAndTheStreamsOfALocalFile()
    {
        const string seed = "seed.bin", control = "control.bin", probe = "probe.bin";
        const string first = ":first", second = ":second";
        const uint access = ForGuard | Native.FileReadData | Native.FileWriteAttributes;
        const uint flags = Native.OpenReparsePoint | 0x0010_0000; // Win32 FILE_FLAG_OPEN_NO_RECALL.
        const uint createNew = 1, openExisting = 3;
        const int sharingViolation = 32;
        var directory = Box.Folder("lock");
        using var folder = HeldFolder(directory);
        var volume = Stamp(folder, Files).Id;
        Assert.True(volume.IsKnown && !volume.OnServer);
        Assert.True(Files.FileSystem(folder, out var system).Ok);
        Assert.Equal("NTFS", system, ignoreCase: true);
        var parent = ((WindowsFileSystem.Held)folder).Handle;
        var local = FinalPath(parent);
        var original = WindowsFiles.Join(local, seed);
        var ordinary = WindowsFiles.Join(local, control);
        var path = WindowsFiles.Join(local, probe);
        byte[] main = [3, 5, 8, 13, 21], extra = [34, 55, 89];
        MakeNew(original, main);
        MakeNew(original + first, extra);
        File.Copy(original, ordinary);
        File.Copy(original, path);
        var source = Check(seed, original);
        var before = Check(probe, path);
        var comparison = Check(control, ordinary);
        Assert.False(source.Id.MayBeSameAs(before.Id));
        Assert.False(comparison.Id.MayBeSameAs(before.Id) || comparison.Id.MayBeSameAs(source.Id));

        // Identical rights and sharing without a transaction. Only this control should gain a stream.
        using (var normal = Child(parent, control, access, Native.ShareRead))
        {
            Assert.True(comparison.Id.IsSameAs(Stamp(normal).Id));
            ExpectError("ordinary guard, main writer", sharingViolation, Writer(ordinary, openExisting));
            ExpectError("ordinary guard, existing stream writer", 0, Writer(ordinary + first, openExisting));
            ExpectError("ordinary guard, new stream writer", 0, Writer(ordinary + second, createNew));
        }
        Assert.Empty(File.ReadAllBytes(ordinary + second));
        Writable("before");
        // Inspect both files and the released lock even after an unexpected probe failure.
        // Preserve each original exception instead of masking it with a later assertion.
        var failures = new List<Exception>();
        Observe(Investigate);
        Observe(() => ExpectNames("retained files", directory, seed, control, probe));
        Observe(() => Unchanged(seed, original, source));
        Observe(() => Unchanged(probe, path, before));
        Observe(() => Writable("after"));
        if (failures.Count != 0) throw new AggregateException(failures);

        void Observe(Action check)
        {
            try { check(); }
            catch (Exception error) { failures.Add(error); }
        }

        void Unchanged(string name, string file, ItemStamp initial)
        {
            var after = Check(name, file);
            Expect($"unchanged {name}", "same ID, stamp, stream list and bytes",
                $"same stamp {initial == after}", initial == after);
        }

        void Investigate()
        {
            using var transaction = CreateTransaction(0, 0, 0, 0, 0, 30_000, 0);
            if (transaction.IsInvalid)
            {
                Unavailable("CreateTransaction", Marshal.GetLastPInvokeError(), false);
                return;
            }
            try
            {
                // ReadForMove plus write attributes, without writing even one attribute.
                using var handle = CreateFileTransactedW(path, access, Native.ShareRead, 0, openExisting,
                    flags, 0, transaction, 0, 0);
                if (handle.IsInvalid)
                {
                    Unavailable("CreateFileTransactedW", Marshal.GetLastPInvokeError(), true);
                    return;
                }
                using var held = new WindowsFileSystem.Held(handle, access, Native.ShareRead);
                var current = Stamp(held, Files);
                Assert.True(before.Id.IsSameAs(current.Id) && !current.Id.OnServer);
                Assert.True(current is { IsFolder: false, ReparseTag: 0, Links: 1 });

                // No stream reader is open yet. A competing OPEN_EXISTING asks for FILE_WRITE_DATA
                // without truncating. Even a successful CREATE_NEW can affect only the disposable copy.
                ExpectError("TxF, main writer", sharingViolation, Writer(path, openExisting));
                ExpectError("TxF, existing stream writer", sharingViolation, Writer(path + first, openExisting));
                ExpectError("TxF, new stream writer", sharingViolation, Writer(path + second, createNew));

                var bytes = new byte[main.Length + 1];
                var error = WindowsFiles.Read(handle, 0, bytes, out var read);
                Expect("direct read on the transacted handle", "original bytes", $"error {error}, {read} bytes",
                    error == 0 && read == main.Length && bytes.AsSpan(0, read).SequenceEqual(main));
                // Both secondary opens are relative to the held file. No ambient transaction or path fallback.
                ReadRelative(held, "", main);
                ReadRelative(held, first + ":$DATA", extra);
                Note("transaction availability", "open succeeded, see the three writer checks");
            }
            finally
            {
                var rolledBack = RollbackTransaction(transaction);
                var error = rolledBack ? 0 : Marshal.GetLastPInvokeError();
                Expect("explicit rollback", "success", $"error {error}", rolledBack);
            }
        }

        void Unavailable(string step, int error, bool opening)
        {
            // ERROR_NOT_SUPPORTED, ERROR_CALL_NOT_IMPLEMENTED, or an explicitly unsupported TxF operation.
            if (error is 50 or 120 || (opening && error == 6853))
                Note("transaction availability", $"{step} unsupported, error {error}. No protection established");
            else
                Expect(step, "success or explicitly unsupported", $"error {error}", false);
        }

        void ReadRelative(IHeld held, string stream, byte[] expected)
        {
            var (bytes, error) = PastCache(held, stream);
            Expect(stream.Length == 0 ? "relative main read" : "relative named stream read",
                "original bytes", $"error {error}, {bytes?.Length} bytes",
                error == 0 && bytes is not null && bytes.AsSpan().SequenceEqual(expected));
        }

        ItemStamp Check(string name, string file)
        {
            using var item = Item(folder, name, Use.Read);
            var stamp = Stamp(item, Files);
            Assert.True(stamp.Id.IsKnown && !stamp.Id.OnServer && stamp.Id.Volume == volume.Volume);
            Assert.True(stamp is { IsFolder: false, ReparseTag: 0, Links: 1 });
            Assert.Equal(main.LongLength, stamp.Size);
            Assert.True(Files.Streams(item, out var streams).Ok);
            var expected = new NamedStream(first + ":$DATA", extra.LongLength);
            Expect($"{name} stream list", $"one original stream of {extra.Length} bytes",
                $"{streams.Count} streams, original present {streams.Contains(expected)}",
                streams.Count == 1 && streams[0] == expected);
            Assert.Equal(expected, Assert.Single(streams));
            Assert.Equal(main, File.ReadAllBytes(file));
            Assert.Equal(extra, File.ReadAllBytes(file + first));
            return stamp;
        }

        void Writable(string step)
        {
            ExpectError($"{step}, main writable", 0, Writer(path, openExisting));
            ExpectError($"{step}, named stream writable", 0, Writer(path + first, openExisting));
        }

        static int Writer(string file, uint disposition)
        {
            using var writer = OpenStreamWriter(file, Native.FileWriteData, Other.All, 0, disposition, flags, 0);
            if (!writer.IsInvalid) return 0;
            var error = Marshal.GetLastPInvokeError();
            Assert.NotEqual(0, error);
            return error;
        }

        static void MakeNew(string file, byte[] bytes)
        {
            using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
            output.Write(bytes);
        }
    }

    [LibraryImport("KtmW32", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial SafeFileHandle CreateTransaction(nint attributes, nint unitOfWork, uint options,
        uint isolationLevel, uint isolationFlags, uint timeout, nint description);

    [LibraryImport("KtmW32", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RollbackTransaction(SafeFileHandle transaction);

    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileTransactedW(string path, uint access, uint share, nint attributes,
        uint disposition, uint flags, nint template, SafeFileHandle transaction, nint miniVersion, nint extended);

    [LibraryImport("kernel32", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle OpenStreamWriter(string path, uint access, uint share,
        nint attributes, uint disposition, uint flags, nint template);
}

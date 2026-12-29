using System.Runtime.InteropServices;
using FastFiles.Core.Operations;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    [Theory]
    [InlineData("fat32")]
    [InlineData("exfat")]
    public void F56_FilesWithoutNumbersOnASmallLocalVolume(string fileSystem)
    {
        var disk = Keep(new TestDisk(Box, fileSystem, 256));
        var from = Directory.CreateDirectory(Path.Combine(disk.Root, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Combine(disk.Root, "to")).FullName;
        var folder = Hold(from);
        Assert.Equal(0, WindowsFiles.FileSystemName(folder, out var actual));
        Assert.True(fileSystem.Equals(actual, StringComparison.OrdinalIgnoreCase), $"Unexpected volume: {actual}");

        var path = Box.File(from, "probe.bin", "test data");
        using (var item = Child(folder, "probe.bin", Native.FileReadAttributes))
        {
            var id = Stamp(item).Id;
            var (volume, parent) = (VolumeSerial(item), VolumeSerial(folder));
            Expect("file identity from FileIdInfo", "unknown", $"file {id.File:X}, volume {id.Volume:X}", !id.IsKnown);
            Expect("volume serial by file and folder", "equal", $"{volume:X} and {parent:X}",
                volume == parent);
            Note("older file index before rename", Other.FileIndex(item));
            Note("access by the mount point", id.OnServer ? "server or unknown" : "local");
        }
        CheckTimePrecision(folder, path);
        CheckCopyHandle(from, to);

        // The file handle and the section handle are both closed while the view can still change the file.
        using (var view = new Mapping(path))
        {
            var open = Other.TryOpen(path, Native.FileReadData, Native.ShareRead);
            Expect("opening while only a writable view remains", "opened or sharing violation",
                open == 0 ? "allowed" : $"error {open}", open is 0 or 32);
            view.Write(0, [42]);
        }
        var first = File.ReadAllBytes(path)[0];
        Expect("the view actually wrote", "42", $"{first}", first == 42);

        var renamed = Path.Combine(from, "longer-probe-name.bin");
        using (var held = Item(HeldFolder(from), "probe.bin", Use.Read))
        {
            ExpectError("write while held", 32, Other.TryOpen(path, Native.FileWriteData));
            ExpectError("rename while held", 32, Other.Move(path, renamed));
            ExpectError("delete while held", 32, Other.DeleteFile(path));
        }
        ExpectError("write after release", 0, Other.TryOpen(path, Native.FileWriteData));
        ExpectError("rename after release", 0, Other.Move(path, renamed));
        using (var again = Child(folder, Path.GetFileName(renamed), Native.FileReadAttributes))
        {
            Note("older file index after rename", Other.FileIndex(again));
            var after = Stamp(again).Id;
            Expect("file identity after rename", "unknown", $"file {after.File:X}, volume {after.Volume:X}", !after.IsKnown);
        }
        ExpectError("delete after release", 0, Other.DeleteFile(renamed));

        // Exercise ordinary copy and same-volume move only. No replacement or removal after copying.
        var data = new byte[65_537];
        new Random(56).NextBytes(data);
        File.WriteAllBytes(Path.Combine(from, "copy.bin"), data);
        File.WriteAllBytes(Path.Combine(from, "move.bin"), data);
        ExpectItem("copy on this volume", Outcome.Done, Reason.None, Do(Copying(from, to, "copy.bin")));
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(from, "copy.bin")));
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(to, "copy.bin")));
        using (var original = Item(HeldFolder(from), "copy.bin", Use.Read))
        using (var copy = Item(HeldFolder(to), "copy.bin", Use.Finish))
        {
            var (proof, why) = ReplaceProof.RemovalProof.Compare(Files, original, Stamp(original, Files), copy,
                true, default, null, default);
            proof?.Dispose();
            // Without ids the two handles held are what tells the files apart.
            Expect("a proof by the handles alone", "given", $"{why}", proof is not null && why == Reason.None);
        }
        var confirmed = new Answers(new Dictionary<int, ConflictChoice>(), Confirmed.KeepsOldPermissions);
        var moved = ExpectItem("move on this volume", Outcome.Done, Reason.None, Do(Moving(from, to, "move.bin"), confirmed));
        Expect("no undo without identity", "none", moved.Undo is null ? "none" : "offered", moved.Undo is null);
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(to, "move.bin")));
        ExpectNames("source after both operations", from, "copy.bin");
        ExpectNames("target after both operations", to, "copy.bin", "move.bin");

        const string readOnly = "readonly.bin";
        var originalPath = Path.Combine(from, readOnly);
        var targetPath = Path.Combine(to, readOnly);
        File.WriteAllBytes(originalPath, data);
        File.SetAttributes(originalPath, FileAttributes.ReadOnly);
        try
        {
            ExpectItem("copy a read-only file on this volume", Outcome.Done, Reason.None, Do(Copying(from, to, readOnly)));
            foreach (var file in new[] { originalPath, targetPath })
            {
                Assert.True(File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly));
                Assert.Equal(data, File.ReadAllBytes(file));
            }
        }
        finally
        {
            File.SetAttributes(originalPath, FileAttributes.Normal);
            if (File.Exists(targetPath)) File.SetAttributes(targetPath, FileAttributes.Normal);
        }
    }

    // An extra handle to the first stream must outlive CopyFile2 and allow a fresh open through the object.
    private void CheckCopyHandle(string from, string to)
    {
        const uint all = Native.ShareRead | Native.ShareWrite | Native.ShareDelete;
        const uint finish = Native.FileReadAttributes | Native.FileWriteAttributes | Native.FileWriteData | Native.Delete;
        var target = Path.Combine(to, "held.bin");
        var moved = Path.Combine(to, "moved.bin");
        SafeFileHandle? held = null;
        var error = 0;
        var source = HeldFolder(from);
        var folder = HeldFolder(to);
        WindowsFiles.CopyHandle = first =>
        {
            held = Native.ReOpenFile(first, Native.FileReadAttributes, all, Native.OpenReparsePoint);
            error = held.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
        };
        try
        {
            var copy = Files.Copy(source, "probe.bin", folder, "held.bin", new Silent());
            Expect("copy with an extra attributes handle", "done", $"error {copy.Code}", copy.Ok);
            ExpectError("reopen the first stream during the copy", 0, error);
            Assert.NotNull(held);
            Assert.False(held.IsInvalid);
            using (var next = Native.ReOpenFile(held, finish, Native.ShareRead, 0x80000000 | Native.OpenReparsePoint))
            {
                ExpectError("reopen to finish after the copy", 0, next.IsInvalid ? Marshal.GetLastPInvokeError() : 0);
                Assert.EndsWith(@"\held.bin", FinalPath(next), StringComparison.Ordinal);
            }
            File.Move(target, moved);
            using var again = Native.ReOpenFile(held, Native.FileReadAttributes, all, Native.OpenReparsePoint);
            ExpectError("reopen by object after rename", 0, again.IsInvalid ? Marshal.GetLastPInvokeError() : 0);
            Assert.EndsWith(@"\moved.bin", FinalPath(again), StringComparison.Ordinal);
            Assert.Equal("test data", File.ReadAllText(moved));
        }
        finally
        {
            WindowsFiles.CopyHandle = null;
            held?.Dispose();
        }
        File.Delete(moved);
    }

    private static unsafe uint VolumeSerial(SafeFileHandle item)
    {
        uint serial;
        var ok = Native.GetVolumeInformationByHandleW(item, null, 0, &serial, null, null, null, 0);
        Assert.True(ok, $"Reading the test volume serial failed: {Marshal.GetLastPInvokeError()}");
        return serial;
    }

    private void CheckTimePrecision(SafeFileHandle folder, string path)
    {
        // Measure through a fresh handle so the observations include the rounding done on close.
        var start = new DateTime(2024, 1, 2, 12, 0, 0, DateTimeKind.Utc);
        foreach (var offset in new long[] { 0, 1, 10_000, 100_000, 10_000_000, 19_999_999, 20_000_000 })
        {
            File.SetLastWriteTimeUtc(path, start.AddTicks(offset));
            using var item = Child(folder, Path.GetFileName(path), Native.FileReadAttributes);
            var stored = Stamp(item).Modified - start.Ticks;
            Expect($"last write at +{offset} ticks", "within two seconds", $"+{stored} ticks",
                Math.Abs(stored - offset) <= 2 * TimeSpan.TicksPerSecond);
        }
    }
}

using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    // Only synthetic files on the test volume. No production caller opts into the new flag yet.
    [Theory]
    [InlineData(0)]
    [InlineData(513)]
    public unsafe void F98_OrdinaryCopyWithAReparseGuardAndAnIndependentLinkControl(int length)
    {
        Assert.True(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041));
        const string name = "pear.bin", temporary = "new.tmp";
        var folder = Box.Folder("fruit");
        var basket = Box.Folder("basket");
        var source = Path.Combine(folder, name);
        var copy = Path.Combine(basket, temporary);
        var data = new byte[length];
        new Random(98).NextBytes(data);
        File.WriteAllBytes(source, data);
        File.WriteAllText(source + ":twig", "leaf");
        var stop = TestContext.Current.CancellationToken;
        var rows = FolderReader.Read(folder, default, null, stop);
        Assert.True(rows.Complete && rows.Count == 1 && rows[0].Name == name);
        var previous = Native.RtlSetThreadPlaceholderCompatibilityMode(2);
        Assert.InRange((int)previous, 0, 2);
        try
        {
            using var from = FixedDirectory.Open(folder, stop);
            using var to = FixedDirectory.Open(basket, stop);
            Assert.NotNull(from);
            Assert.NotNull(to);
            using var file = from.OpenFile(rows[0], stop, out var before);
            Assert.NotNull(file);
            Assert.NotNull(before);
            var original = WindowsFiles.Join(FinalPath(from.Handle), name);
            var destination = WindowsFiles.Join(FinalPath(to.Handle), temporary);
            var watch = new ObservedCopy(before, temporary);
            var result = WindowsFiles.Copy(original, destination, watch, to.Handle, openReparsePoint: true);
            Expect("guarded copy", "success and different ID", $"result 0x{result:X8}",
                result == 0 && watch.Made.IsKnown && !watch.Made.MayBeSameAs(before.Id));
            Assert.Equal(0, result);
            using (var created = Child(to.Handle, temporary, Native.FileReadAttributes))
                Expect("observed new object", "ordinary file in held folder", "checked",
                    watch.Made.IsSameAs(Stamp(created).Id) && Stamp(created).ReparseTag == 0);
            Expect("original unchanged", "same held file", "checked", from.Current() && from.Matches(file, name, before));
            var retry = WindowsFiles.Copy(original, destination, new ObservedCopy(before, temporary), to.Handle,
                openReparsePoint: true);
            Expect("name already taken", "file exists", $"result 0x{retry:X8}",
                retry is unchecked((int)0x80070050) or unchecked((int)0x800700B7));
            Expect("original and new file", "both main and named streams intact", "checked",
                new[] { source, copy }.All(path => File.ReadAllBytes(path).SequenceEqual(data)
                    && File.ReadAllText(path + ":twig") == "leaf"));
        }
        finally { Native.RtlSetThreadPlaceholderCompatibilityMode(previous); }

        // Test the operating system flag separately. With the target exclusively held, copying its data must fail.
        // Even a successful copy of the link is not a supported drop. No link belongs in the input selection.
        var target = Box.File(folder, "original.bin", "keep");
        var link = Path.Combine(folder, "link.bin");
        var made = Path.Combine(basket, "link.bin");
        File.CreateSymbolicLink(link, target);
        var expected = new FileInfo(link).LinkTarget;
        Assert.False(string.IsNullOrEmpty(expected));
        var wrapped = Path.Combine(basket, "wrapped.bin");
        var directory = Hold(basket);
        var settings = new Native.CopyParameters
        {
            Size = (uint)sizeof(Native.CopyParameters),
            Flags = Native.CopyFailIfExists | Native.CopyOpenAndCopyReparsePoint,
        };
        using (File.Open(target, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var status = Native.CopyFile2(link, made, &settings);
            Expect("locked link target", "only the link copied", $"result 0x{status:X8}", status == 0
                && (File.GetAttributes(made) & FileAttributes.ReparsePoint) != 0
                && new FileInfo(made).LinkTarget == expected);
            var viaWrapper = WindowsFiles.Copy(link, wrapped, new Silent(), directory, openReparsePoint: true);
            Expect("same test through the wrapper", "only the link copied", $"result 0x{viaWrapper:X8}",
                viaWrapper == 0 && (File.GetAttributes(wrapped) & FileAttributes.ReparsePoint) != 0
                && new FileInfo(wrapped).LinkTarget == expected);
        }
        Expect("link target", "intact", "checked", File.ReadAllText(target) == "keep");
    }
}

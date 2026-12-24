using System.Runtime.Versioning;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

/// <summary>Design 2.2: names relative to a held folder are taken as they are, and links are opened themselves.</summary>
[SupportedOSPlatform("windows")]
public sealed class NameFacts : WindowsFacts
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F07_OddNamesStayTheFilesTheyAre(bool share)
    {
        var (local, seen) = Place(share);
        var held = Hold(seen);
        string[] names = ["a.txt", "a.txt.", "a.txt ", "NUL", "CON.txt", "COM1", "中文 名稱.txt"];
        foreach (var name in names)
        {
            var status = WindowsFiles.Open(held, name, Native.FileWriteData, Other.All, out var file, Native.FileCreate);
            using (file)
                if (NtStatus.Ok(status)) RandomAccess.Write(file, System.Text.Encoding.UTF8.GetBytes("this is " + name), 0);
            ExpectStatus($"create \"{name}\"", NtStatus.Success, status);
        }
        var all = "[" + string.Join("][", names.Order(StringComparer.Ordinal)) + "]";
        Expect("names on the disk", all, Names(local), Names(local) == all);
        Expect("names as listed by the way used", all, Names(seen), Names(seen) == all);
        foreach (var name in names)
        {
            var status = WindowsFiles.Open(held, name, Native.FileReadData, Other.All, out var file);
            var bytes = new byte[100];
            string text;
            using (file) text = NtStatus.Ok(status) ? System.Text.Encoding.UTF8.GetString(bytes, 0, RandomAccess.Read(file, bytes, 0)) : Status(status);
            Expect($"content of \"{name}\"", "this is " + name, text, text == "this is " + name);
        }
        foreach (var name in new[] { "a.txt.", "a.txt ", "NUL" })
        {
            var status = WindowsFiles.Open(held, name, ForChange, Other.All, out var file);
            using (file)
                if (NtStatus.Ok(status)) status = WindowsFiles.Delete(file);
            ExpectStatus($"delete \"{name}\"", NtStatus.Success, status);
        }
        var left = "[" + string.Join("][", new[] { "CON.txt", "COM1", "a.txt", "中文 名稱.txt" }.Order(StringComparer.Ordinal)) + "]";
        Expect("left after deleting three of them", left, Names(local), Names(local) == left);
        var still = Text(held, "a.txt");
        Expect("\"a.txt\" after deleting \"a.txt.\"", "this is a.txt", still, still == "this is a.txt");
    }

    [Fact]
    public void F08_ReparsePointsOnTheWay()
    {
        var work = Box.Folder("work");
        var real = Box.Folder("work", "real");
        var inner = Box.File(real, "file.txt");
        Other.Junction(Path.Combine(work, "junction"), real);
        var held = Hold(work);

        // The drive letter is itself a link of the object manager, so the flag cannot be used on whole paths.
        var whole = OpenWhole(@"\??\" + inner);
        ExpectStatus("whole drive path with OBJ_DONT_REPARSE", NtStatus.ReparsePointEncountered, whole);

        var status = WindowsFiles.HoldChild(held, "real", out var child);
        child.Dispose();
        ExpectStatus("holding an ordinary subfolder", NtStatus.Success, status);
        status = WindowsFiles.HoldChild(held, "junction", out child);
        child.Dispose();
        ExpectStatus("holding a subfolder that is a junction", NtStatus.ReparsePointEncountered, status);

        status = WindowsFiles.Open(held, "junction", Native.FileReadAttributes, Other.All, out var link);
        using (link)
        {
            ExpectStatus("opening the junction itself", NtStatus.Success, status);
            if (NtStatus.Ok(status))
            {
                var stamp = Stamp(link);
                Expect("its tag", "0xA0000003, a link", $"{Status(stamp.ReparseTag)}, link: {stamp.IsLink}",
                    stamp.ReparseTag == 0xA000_0003 && stamp.IsLink);
            }
        }
    }

    private static unsafe uint OpenWhole(string path)
    {
        fixed (char* text = path)
        {
            var name = new Native.UnicodeString { Buffer = text, Length = (ushort)(path.Length * 2), MaximumLength = (ushort)(path.Length * 2) };
            var about = new Native.ObjectAttributes
            {
                Length = (uint)sizeof(Native.ObjectAttributes), ObjectName = &name,
                Attributes = Native.ObjectCaseInsensitive | Native.ObjectDontReparse,
            };
            Native.IoStatusBlock io;
            var status = Native.NtCreateFile(out var handle, Native.FileReadAttributes | Native.Synchronize, &about, &io, null, 0,
                Other.All, Native.FileOpen, Native.SynchronousIoNonAlert, null, 0);
            handle.Dispose();
            return status;
        }
    }
}

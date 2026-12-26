using System.Runtime.Versioning;
using FastFiles.Core.Operations;
using Microsoft.Win32.SafeHandles;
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
        // A server of Windows keeps the names of devices to itself: it refuses them and touches nothing else. Such names
        // are reported as not possible there, never retried under another name.
        string[] refused = share ? ["NUL", "COM1"] : [];
        uint Answer(string name) => refused.Contains(name) ? NtStatus.AccessDenied : NtStatus.Success;
        static string Listed(IEnumerable<string> names) => "[" + string.Join("][", names.Order(StringComparer.Ordinal)) + "]";

        foreach (var name in names)
        {
            var status = WindowsFiles.Open(held, name, Native.FileWriteData, Other.All, out var file, Native.FileCreate);
            using (file)
                if (NtStatus.Ok(status)) RandomAccess.Write(file, System.Text.Encoding.UTF8.GetBytes("this is " + name), 0);
            ExpectStatus($"create \"{name}\"", Answer(name), status);
        }
        var all = Listed(names.Except(refused));
        Expect("names on the disk", all, Names(local), Names(local) == all);
        Expect("names as listed by the way used", all, Names(seen), Names(seen) == all);
        foreach (var name in names)
        {
            var status = WindowsFiles.Open(held, name, Native.FileReadData, Other.All, out var file);
            var bytes = new byte[100];
            string text;
            using (file) text = NtStatus.Ok(status) ? System.Text.Encoding.UTF8.GetString(bytes, 0, RandomAccess.Read(file, bytes, 0)) : Status(status);
            var expected = refused.Contains(name) ? Status(NtStatus.AccessDenied) : "this is " + name;
            Expect($"content of \"{name}\"", expected, text, text == expected);
        }
        string[] gone = share ? ["a.txt.", "a.txt ", "NUL", "COM1"] : ["a.txt.", "a.txt ", "NUL"];
        foreach (var name in gone)
        {
            var status = WindowsFiles.Open(held, name, ForChange, Other.All, out var file);
            using (file)
                if (NtStatus.Ok(status)) status = WindowsFiles.Delete(file);
            ExpectStatus($"delete \"{name}\"", Answer(name), status);
        }
        var left = Listed(names.Except(refused).Except(gone));
        Expect("left after deleting", left, Names(local), Names(local) == left);
        var still = Text(held, "a.txt");
        Expect("\"a.txt\" after deleting \"a.txt.\"", "this is a.txt", still, still == "this is a.txt");
    }

    [Fact]
    public void F08_ReparsePointsOnTheWay()
    {
        var work = Box.Folder("work");
        var real = Box.Folder("work", "real");
        var inner = Box.File(real, "file.txt");
        var junction = Path.Combine(work, "junction");
        Other.Junction(junction, real);
        var link = Path.Combine(work, "link");
        Directory.CreateSymbolicLink(link, real);
        var held = Hold(work);
        var subst = Keep(new Subst(work));

        FileIdentity file, folder;
        using (var opened = Child(held, "real", Native.FileReadAttributes)) folder = Stamp(opened).Id;
        using (var opened = Child(held, "real", Native.FileReadAttributes))
        using (var item = Child(opened, "file.txt", Native.FileReadAttributes))
            file = Stamp(item).Id;

        // What OBJ_DONT_REPARSE refuses by itself, always next to the same open without it.
        (uint Status, string Reached) Raw(string path, SafeFileHandle? root, bool flag, bool itself)
        {
            var status = OpenRaw(path, root, flag, itself, out var handle);
            using (handle)
            {
                if (!NtStatus.Ok(status)) return (status, "nothing");
                var stamp = Stamp(handle);
                return (status, stamp.IsLink ? "the link itself"
                    : stamp.Id.IsSameAs(file) ? "the file in the target"
                    : stamp.Id.IsSameAs(folder) ? "the target folder" : "another item");
            }
        }

        void Measure(string what, string path, SafeFileHandle? root, uint? expected, bool itself = false,
            string? reaching = null)
        {
            var (status, reached) = Raw(path, root, false, itself);
            Expect($"{what}, without the flag", Status(NtStatus.Success), $"{Status(status)}, reached {reached}", NtStatus.Ok(status));
            (status, reached) = Raw(path, root, true, itself);
            var observed = $"{Status(status)}, reached {reached}";
            if (expected is { } wanted)
                Expect($"{what}, with OBJ_DONT_REPARSE", reaching is null ? Status(wanted) : $"{Status(wanted)}, reached {reaching}",
                    observed, status == wanted && (reaching is null || reached == reaching));
            else Note($"{what}, with OBJ_DONT_REPARSE", observed);
        }

        // Measured on the first run: the drive letter, a link of the object manager, does not make the flag refuse.
        Measure("a) whole path, ordinary folders only", @"\??\" + inner, null, NtStatus.Success);
        Measure("b) whole path, junction in the middle", @"\??\" + Path.Combine(junction, "file.txt"), null,
            NtStatus.ReparsePointEncountered);
        Measure("c) whole path, folder symlink in the middle", @"\??\" + Path.Combine(link, "file.txt"), null,
            NtStatus.ReparsePointEncountered);
        Measure("d) whole path, junction last, followed", @"\??\" + junction, null, null);
        Measure("d) whole path, junction last, opened itself", @"\??\" + junction, null, NtStatus.Success, itself: true,
            reaching: "the link itself");
        Measure("e) below a held folder, junction last, followed", "junction", held, null);
        // The flag does not refuse a link that is opened itself, so for children only the tag protects.
        Measure("e) below a held folder, junction last, opened itself", "junction", held, NtStatus.Success, itself: true,
            reaching: "the link itself");
        Measure("e) below a held folder, junction in the middle", @"junction\file.txt", held, NtStatus.ReparsePointEncountered);
        Measure("f) whole path through a subst drive", @"\??\" + subst.Drive + @"\real\file.txt", null, null);

        var status = WindowsFiles.HoldChild(held, "real", out var child);
        child.Dispose();
        ExpectStatus("holding an ordinary subfolder", NtStatus.Success, status);
        foreach (var name in new[] { "junction", "link" })
        {
            status = WindowsFiles.HoldChild(held, name, out child);
            child.Dispose();
            ExpectStatus($"holding \"{name}\"", NtStatus.ReparsePointEncountered, status);
            // Without the flag the open itself succeeds, so this refusal is the tag check of the program alone.
            status = WindowsFiles.HoldChild(held, name, Native.ObjectCaseInsensitive, out child);
            child.Dispose();
            ExpectStatus($"holding \"{name}\" without OBJ_DONT_REPARSE", NtStatus.ReparsePointEncountered, status);
        }

        status = WindowsFiles.Open(held, "junction", Native.FileReadAttributes, Other.All, out var itemItself);
        using (itemItself)
        {
            ExpectStatus("opening the junction itself", NtStatus.Success, status);
            if (NtStatus.Ok(status))
            {
                var stamp = Stamp(itemItself);
                Expect("its tag", "0xA0000003, a link", $"{Status(stamp.ReparseTag)}, link: {stamp.IsLink}",
                    stamp.ReparseTag == 0xA000_0003 && stamp.IsLink);
            }
        }
    }

    /// <summary>An open with nothing of the program in between: by a whole path, or by a path below a folder.</summary>
    private static unsafe uint OpenRaw(string path, SafeFileHandle? root, bool dontReparse, bool itself, out SafeFileHandle handle)
    {
        fixed (char* text = path)
        {
            var name = new Native.UnicodeString { Buffer = text, Length = (ushort)(path.Length * 2), MaximumLength = (ushort)(path.Length * 2) };
            var about = new Native.ObjectAttributes
            {
                Length = (uint)sizeof(Native.ObjectAttributes), ObjectName = &name,
                RootDirectory = root?.DangerousGetHandle() ?? 0,
                Attributes = Native.ObjectCaseInsensitive | (dontReparse ? Native.ObjectDontReparse : 0),
            };
            Native.IoStatusBlock io;
            var status = Native.NtCreateFile(out handle, Native.FileReadAttributes | Native.Synchronize, &about, &io, null, 0,
                Other.All, Native.FileOpen, Native.SynchronousIoNonAlert | (itself ? Native.OpenReparsePoint : 0), null, 0);
            GC.KeepAlive(root);
            return status;
        }
    }
}

using Xunit;

namespace FastFiles.Tests.Facts;

/// <summary>
/// Symbolic links need a right that an ordinary Windows account may not have. Only that one failure skips a test,
/// so that any other trouble with links still fails it.
/// </summary>
internal static class Links
{
    private const int PrivilegeNotHeld = 1314;

    public static void Folder(string link, string target) => Make(() => Directory.CreateSymbolicLink(link, target));

    public static void File(string link, string target) => Make(() => System.IO.File.CreateSymbolicLink(link, target));

    private static void Make(Func<FileSystemInfo> make)
    {
        try { make(); }
        catch (IOException e) when (OperatingSystem.IsWindows() && (e.HResult & 0xFFFF) == PrivilegeNotHeld)
        {
            Assert.Skip("This account may not create symbolic links.");
        }
    }
}

/// <summary>
/// A folder that one test owns. It is removed only when its marker is there, and removal never goes through a link,
/// so that a test can never delete anything it did not make.
/// </summary>
internal sealed class Sandbox : IDisposable
{
    public const string Marker = "fastfiles-test.marker";

    private Sandbox(string root) => Root = root;

    public string Root { get; }

    public static Sandbox Create()
    {
        // Keep the fixtures beside this test build, including on a hosted runner.
        var root = Path.Combine(AppContext.BaseDirectory, "fftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        System.IO.File.WriteAllText(Path.Combine(root, Marker), "");
        return new Sandbox(root);
    }

    public string Folder(params string[] parts) => Directory.CreateDirectory(Path.Combine([Root, .. parts])).FullName;

    public string File(string folder, string name, string content = "content")
    {
        var path = Path.Combine(folder, name);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    public void Dispose() => Remove(Root);

    public static void Remove(string root)
    {
        if (!System.IO.File.Exists(Path.Combine(root, Marker)))
            throw new InvalidOperationException($"Not removed, no marker: {root}");
        // With this prefix Windows takes names as they are, also "a.txt." and names beyond 260 characters.
        var exact = OperatingSystem.IsWindows() && root is [_, ':', ..] ? @"\\?\" + root : root;
        Empty(exact, keep: Path.Combine(exact, Marker));
        System.IO.File.Delete(Path.Combine(exact, Marker));
        Directory.Delete(exact);
    }

    private static void Empty(string folder, string? keep)
    {
        var all = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        foreach (var path in Directory.GetFileSystemEntries(folder, "*", all))
        {
            if (path == keep) continue;
            var attributes = System.IO.File.GetAttributes(path);
            // A read-only folder or link is not removed by Windows. Elsewhere the attributes of a link are those of
            // what it leads to, which is not ours to change.
            if ((attributes & FileAttributes.ReadOnly) != 0
                && (OperatingSystem.IsWindows() || (attributes & FileAttributes.ReparsePoint) == 0))
            {
                var rest = attributes & ~FileAttributes.ReadOnly;
                System.IO.File.SetAttributes(path, rest == 0 ? FileAttributes.Normal : rest);
            }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                // The link itself goes.
                if ((attributes & FileAttributes.Directory) != 0) Directory.Delete(path, false);
                else System.IO.File.Delete(path);
            }
            else if ((attributes & FileAttributes.Directory) != 0)
            {
                Empty(path, null);
                Directory.Delete(path, false);
            }
            else System.IO.File.Delete(path);
        }
    }
}

namespace FastFiles.Tests.Facts;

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
        var below = Environment.GetEnvironmentVariable("RUNNER_TEMP") is { Length: > 0 } runner ? runner : AppContext.BaseDirectory;
        var root = Path.Combine(Path.GetFullPath(below), "fftest-" + Guid.NewGuid().ToString("N")[..12]);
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
            else
            {
                if ((attributes & FileAttributes.ReadOnly) != 0) System.IO.File.SetAttributes(path, FileAttributes.Normal);
                System.IO.File.Delete(path);
            }
        }
    }
}

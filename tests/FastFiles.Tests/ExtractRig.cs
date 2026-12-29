using System.Text;
using FastFiles.Core.Archives;
using FastFiles.Core.Operations;
using FastFiles.Tests.Archives;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

/// <summary>An archive in one folder, another to unpack into with things that must stay, and what every run has to keep.</summary>
internal sealed class ExtractRig
{
    public const string In = @"C:\in", Out = @"C:\out", Stream = ":Zone.Identifier:$DATA";
    public const string Mark = "[ZoneTransfer]\r\nZoneId=3\r\n";

    public readonly FakeFiles Disk = new();
    public readonly MemoryJournal Journal = new();
    public readonly FakeFiles.Node Zip;
    public readonly List<TimeSpan> Waits = [];
    public (Reason Reason, ZipProblem Problem) Refusal { get; private set; }
    private SortedDictionary<string, string> _before = [];

    public ExtractRig(ZipBytes zip, string name = "a.zip", string? mark = null)
    {
        Disk.AddFolder(@"C:\", "in");
        Disk.AddFolder(@"C:\", "out");
        Disk.AddFile(Out, "kept.txt", "kept");
        Disk.AddFolder(Out, "kept");
        Disk.AddFile(Out + @"\kept", "inside.txt", "inside");
        Zip = Disk.AddFile(In, name, "");
        Zip.Data = zip.Build();
        if (mark is not null) Zip.Streams[Stream] = Encoding.UTF8.GetBytes(mark);
        Remember();
    }

    public void Remember() => _before = Disk.Snapshot();

    public FileOperations Engine(IFileSystem? files = null, IOperationJournal? journal = null) =>
        new(files ?? Disk, journal ?? Journal) { Pause = Waits.Add };

    public ArchiveOpening Open(FileOperations engine, CancellationToken stop = default) =>
        engine.OpenArchive(Disk.Choose(In, Zip.Name), stop);

    public static ZipContents Contents(HeldArchive archive) =>
        ZipContents.Build(archive.Reader, ZipNames.For(archive.Reader.Entries, ZipNameCoding.Automatic, 437), default);

    /// <summary>Open, prepare and run; null where it did not come to a run.</summary>
    public ExtractResult? Extract(FileOperations engine, CancellationToken stop = default, Func<ZipContents, ZipNode[]>? select = null,
        IProgress<OperationProgress>? progress = null)
    {
        Refusal = default;
        var opening = Open(engine, stop);
        if (opening.Archive is not { } archive) return Refused(opening.Reason, opening.Problem);
        using (archive)
        {
            var contents = Contents(archive);
            var plan = engine.PrepareExtract(archive, contents, select?.Invoke(contents), Out, stop);
            return plan.Refused != Reason.None ? Refused(plan.Refused) : engine.RunExtract(plan, progress, stop);
        }

        ExtractResult? Refused(Reason reason, ZipProblem problem = ZipProblem.None)
        {
            Assert.True(reason != Reason.None || problem != ZipProblem.None);
            Refusal = (reason, problem);
            return null;
        }
    }

    public ExtractResult Extract(Func<ZipContents, ZipNode[]>? select = null)
    {
        var result = Extract(Engine(), default, select);
        Assert.NotNull(result);
        Kept();
        Assert.Equal(0, Disk.OpenHandles);
        return result;
    }

    /// <summary>The single new folder of the target, if any.</summary>
    public FakeFiles.Node? Made => Disk.Find(Out)!.Children.SingleOrDefault(c => c.Name != "kept.txt" && c.Name != "kept"
        && !_before.ContainsKey(c.Path));

    /// <summary>Keep the original tree. Only our new folder and an explicit name collision may be added.</summary>
    public void Kept(string destination = Out, FakeFiles.Node? taken = null) => CheckKept(destination, taken, sourceChanged: false);

    public void KeptDestination() => CheckKept(Out, null, sourceChanged: true);

    private void CheckKept(string destination, FakeFiles.Node? taken, bool sourceChanged)
    {
        var after = Disk.Snapshot();
        foreach (var (path, was) in _before)
        {
            if (sourceChanged && path == Zip.Path) continue;
            Assert.True(after.TryGetValue(path, out var now), "gone: " + path);
            Assert.Equal((path, was), (path, now));
        }

        // Folder snapshots omit their children. Check additions on the entire disk, even if the ZIP changed.
        var target = Disk.Find(destination)!;
        if (taken is not null)
        {
            Assert.Same(target, taken.Parent);
            Assert.False(taken.IsFolder);
        }
        var made = target.Children.SingleOrDefault(child => child != taken && !_before.ContainsKey(child.Path));
        if (made is not null) Assert.True(made.IsFolder);
        var root = made?.Path;
        var prefix = root + "\\";
        var occupied = taken?.Path;
        foreach (var path in after.Keys)
        {
            if (_before.ContainsKey(path) || path == occupied) continue;
            Assert.True(root is not null && (path == root || path.StartsWith(prefix, StringComparison.Ordinal)),
                "outside the new folder: " + path);
        }
    }

    /// <summary>The files below a folder by their relative paths.</summary>
    public static Dictionary<string, FakeFiles.Node> Below(FakeFiles.Node folder)
    {
        var all = new Dictionary<string, FakeFiles.Node>(StringComparer.Ordinal);
        Walk(folder, "");
        return all;
        void Walk(FakeFiles.Node at, string path)
        {
            foreach (var child in at.Children)
                if (child.IsFolder) Walk(child, path + child.Name + '\\');
                else all.Add(path + child.Name, child);
        }
    }
}

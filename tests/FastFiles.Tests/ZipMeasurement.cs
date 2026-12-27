using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using FastFiles.Core;
using FastFiles.Core.Archives;
using FastFiles.Core.Operations;
using FastFiles.Tests.Facts;
using Xunit;

namespace FastFiles.Tests;

/// <summary>
/// How long packing and unpacking take beside what Windows brings, on synthetic files. A measurement and no test:
/// there is no limit to meet. A test only because the engine is internal; the Windows workflow runs it in Release.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ZipMeasurement
{
    // All of it, the making of the sources too. A run that no longer fits is left out and said to be.
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(270);

    private sealed class Entry(string label, Func<int, double> run)
    {
        public string Label => label;
        public Func<int, double> Run => run;
        public List<double> Times { get; } = [];
        public double Cost;
        public string? Stopped;
    }

    private sealed record Data(string Name, string Source, string Zip, int Files, long Bytes);

    private readonly Stopwatch _watch = Stopwatch.StartNew();
    private string _results = "";
    private Sandbox _box = null!;
    private int _runs;

    [Fact]
    public void MeasureZip()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("FASTFILES_MEASURE_ZIP") == "1",
            "Runs on Windows with FASTFILES_MEASURE_ZIP=1.");
        _results = Environment.GetEnvironmentVariable("FASTFILES_MEASURE_ZIP_RESULTS") is { Length: > 0 } named
            ? named : Path.Combine(AppContext.BaseDirectory, "measure-zip.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_results))!);
        File.WriteAllText(_results, "");
#if DEBUG
        const string configuration = "Debug";
#else
        const string configuration = "Release";
#endif
        Say($"{RuntimeInformation.OSDescription}, {Environment.ProcessorCount} processors, " +
            $"{RuntimeInformation.FrameworkDescription}, {RuntimeInformation.ProcessArchitecture}, {configuration}, " +
            (RuntimeFeature.IsDynamicCodeCompiled ? "JIT" : "no JIT"));
        Say("FastFiles: in one warmed-up process; packing includes reading the new ZIP back. PowerShell: the command alone, " +
            "without the start of PowerShell. tar.exe: the whole process. Explorer: until the result no longer changes. " +
            "All unpacking is of the ZIP that FastFiles made. Virus scanning is as the computer has it.");
        using var box = _box = Sandbox.Create();

        WarmUp();
        var big = Big();
        var small = Small();
        Say($"sources made after {_watch.Elapsed.TotalSeconds:F0} s");

        Entry[] entries =
        [
            Packing(big), Unpacking(big), Packing(small), Unpacking(small),
            Tar(big), Tar(small),
            Expanding(big), Expanding(small),
            Compressing(big), Compressing(small),
            ExplorerUnpacking(big), ExplorerUnpacking(small),
            ExplorerPacking(big), ExplorerPacking(small),
        ];
        // One run of each before the second of any.
        for (var round = 1; round <= 3; round++)
            foreach (var entry in entries)
                Once(entry, round);

        Say("median:");
        foreach (var entry in entries)
        {
            var times = entry.Times.Order().ToList();
            var median = times.Count == 0 ? "not measured"
                : $"{(times[(times.Count - 1) / 2] + times[times.Count / 2]) / 2 / 1000:F2} s of {times.Count} run(s)";
            Say($"{entry.Label}: {median}{(entry.Stopped is null ? "" : $" ({entry.Stopped})")}");
        }
        Say($"whole measurement {_watch.Elapsed.TotalSeconds:F0} s");
    }

    private void Say(string line)
    {
        File.AppendAllText(_results, line + Environment.NewLine);
        TestContext.Current.TestOutputHelper?.WriteLine(line);
    }

    private void Once(Entry entry, int round)
    {
        if (entry.Stopped is not null) return;
        var left = Budget - _watch.Elapsed;
        // What the last run took with its cleaning up, and some room.
        if (left.TotalSeconds < Math.Max(15, entry.Cost * 1.2 + 3))
        {
            entry.Stopped = "no time for more runs";
            return;
        }
        var started = _watch.Elapsed;
        try
        {
            var time = entry.Run((int)Math.Min(left.TotalMilliseconds, 120_000));
            entry.Times.Add(time);
            Say($"run {round}, {entry.Label}: {(time / 1000).ToString("F2", CultureInfo.InvariantCulture)} s");
        }
        catch (Exception e)
        {
            var why = e.Message.ReplaceLineEndings(" ");
            entry.Stopped = why.Length > 200 ? why[..200] : why;
            Say($"run {round}, {entry.Label}: failed: {entry.Stopped}");
        }
        entry.Cost = (_watch.Elapsed - started).TotalSeconds;
    }

    private static byte[] Text(int seed, int length)
    {
        string[] words = ["會議紀錄", "報告", "invoice", "budget", "專案計畫", "附件", "total", "2026", "\r\n", ", "];
        var random = new Random(seed);
        var text = new StringBuilder();
        while (text.Length < length) text.Append(words[random.Next(words.Length)]).Append(random.Next(1000)).Append(' ');
        return Encoding.UTF8.GetBytes(text.ToString())[..length];
    }

    // 1 GB: the first half of text, the second of random bytes.
    private Data Big()
    {
        const int block = 1 << 20, blocks = 1024;
        var source = _box.Folder("big");
        var texts = Enumerable.Range(0, 8).Select(i => Text(i, block)).ToArray();
        var noise = new byte[block];
        var random = new Random(1);
        using (var file = File.Create(Path.Combine(source, "big.bin")))
            for (var i = 0; i < blocks; i++)
            {
                if (i >= blocks / 2) random.NextBytes(noise);
                file.Write(i < blocks / 2 ? texts[i % texts.Length] : noise);
            }
        return new("1 GB file", source, Path.Combine(_box.Folder("zips"), "big.zip"), 1, (long)block * blocks);
    }

    private Data Small()
    {
        const int size = 4096, count = 10_000;
        var source = _box.Folder("small");
        var random = new Random(2);
        var noise = new byte[size];
        for (var i = 0; i < count; i++)
        {
            if (i % 2 == 1) random.NextBytes(noise);
            File.WriteAllBytes(Path.Combine(source, $"file{i:D5}.bin"), i % 2 == 0 ? Text(i, size) : noise);
        }
        return new("10,000 files of 4 KB", source, Path.Combine(_box.Folder("zips"), "small.zip"), count, (long)size * count);
    }

    /// <summary>A new empty folder for one run, removed after it.</summary>
    private double InNewFolder(Func<string, double> run)
    {
        var folder = _box.Folder("run" + ++_runs);
        try { return run(folder); }
        finally
        {
            try { Directory.Delete(folder, recursive: true); }
            // Something still has a file open; the sandbox takes it later.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void AllThere(Data data, string folder)
    {
        var files = new DirectoryInfo(folder).GetFiles("*", SearchOption.AllDirectories);
        if (files.Length != data.Files || files.Sum(file => file.Length) != data.Bytes)
            throw new InvalidOperationException($"Not all was unpacked: {files.Length} files.");
    }

    private static double Pack(string source, string to, string name)
    {
        var listing = FolderReader.Read(Path.GetDirectoryName(source)!, new SortOrder(SortColumn.Name, false), null, default);
        var index = Enumerable.Range(0, listing.Count).Single(i => listing[i].Name == Path.GetFileName(source));
        var items = Selection.From(listing, [index], out _)!;
        var engine = FileOperations.ForWindows(new MemoryJournal());
        var watch = Stopwatch.StartNew();
        var plan = engine.PreparePack(items, to, name, null, default);
        var result = engine.RunPack(plan, null, default);
        var time = watch.Elapsed.TotalMilliseconds;
        return result.Outcome == PackOutcome.Complete ? time
            : throw new InvalidOperationException($"Not packed: {plan.Refused}, {result.Outcome}, {result.Reason}.");
    }

    private static double Unpack(string zip, string to)
    {
        var listing = FolderReader.Read(Path.GetDirectoryName(zip)!, new SortOrder(SortColumn.Name, false), null, default);
        var index = Enumerable.Range(0, listing.Count).Single(i => listing[i].Name == Path.GetFileName(zip));
        var items = Selection.From(listing, [index], out _)!;
        var engine = FileOperations.ForWindows(new MemoryJournal());
        var watch = Stopwatch.StartNew();
        using var archive = engine.OpenArchive(items, default).Archive
            ?? throw new InvalidOperationException("Not opened.");
        var contents = ZipContents.Build(archive.Reader,
            ZipNames.For(archive.Reader.Entries, ZipNameCoding.Automatic, ZipNames.OemPage()), default);
        var plan = engine.PrepareExtract(archive, contents, null, to, default);
        var result = engine.RunExtract(plan, null, default);
        var time = watch.Elapsed.TotalMilliseconds;
        return result.Outcome == ExtractOutcome.Complete ? time
            : throw new InvalidOperationException($"Not unpacked: {plan.Refused}, {result.Outcome}, {result.Reason}.");
    }

    // So that the first run does not carry the compiling.
    private void WarmUp()
    {
        var source = _box.Folder("warm", "source");
        for (var i = 0; i < 20; i++) File.WriteAllBytes(Path.Combine(source, $"{i}.txt"), Text(i, 100_000));
        var zips = _box.Folder("warm", "zips");
        Pack(source, zips, "warm.zip");
        Unpack(Path.Combine(zips, "warm.zip"), _box.Folder("warm", "out"));
    }

    // Each packs anew; the first of ours stays as what all of them unpack.
    private Entry Packing(Data data) => new($"{data.Name}, pack, FastFiles", _ => InNewFolder(folder =>
    {
        var time = Pack(data.Source, folder, "a.zip");
        if (!File.Exists(data.Zip)) File.Move(Path.Combine(folder, "a.zip"), data.Zip);
        return time;
    }));

    private Entry Unpacking(Data data) =>
        new($"{data.Name}, unpack, FastFiles", _ => InNewFolder(folder =>
        {
            var time = Unpack(data.Zip, folder);
            AllThere(data, folder);
            return time;
        }));

    private Entry Tar(Data data) => new($"{data.Name}, unpack, tar.exe -xf", limit => InNewFolder(folder =>
    {
        var watch = Stopwatch.StartNew();
        Run.Within(limit, "tar.exe", ["-xf", data.Zip, "-C", folder]);
        var time = watch.Elapsed.TotalMilliseconds;
        AllThere(data, folder);
        return time;
    }));

    private Entry Expanding(Data data) => new($"{data.Name}, unpack, Expand-Archive", limit => InNewFolder(folder =>
    {
        var time = ZipShell.Expand(data.Zip, folder, limit);
        AllThere(data, folder);
        return time;
    }));

    private Entry Compressing(Data data) => new($"{data.Name}, pack, Compress-Archive", limit =>
        InNewFolder(folder => ZipShell.Compress(data.Source, Path.Combine(folder, "a.zip"), limit)));

    private Entry ExplorerUnpacking(Data data) => new($"{data.Name}, unpack, Explorer CopyHere", limit => InNewFolder(folder =>
    {
        var result = ZipShell.ExplorerExtract(data.Zip, folder, data.Files, data.Bytes, Math.Max(1000, limit - 15_000));
        var time = Milliseconds(result);
        // The ZIP has the folder of the source in it.
        AllThere(data, folder);
        return time;
    }));

    private Entry ExplorerPacking(Data data) => new($"{data.Name}, pack, Explorer CopyHere", limit => InNewFolder(folder =>
        Milliseconds(ZipShell.ExplorerCreate(data.Source, Path.Combine(folder, "a.zip"), data.Files,
            Math.Max(1000, limit - 15_000)))));

    private static double Milliseconds(string result) => result.StartsWith("done ", StringComparison.Ordinal)
        ? double.Parse(result[5..], CultureInfo.InvariantCulture) : throw new InvalidOperationException(result);
}

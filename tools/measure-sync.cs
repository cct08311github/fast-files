#:project ../src/FastFiles.Core/FastFiles.Core.csproj
#:property PublishAot=true
#:property NuGetLockFilePath=packages.measure-sync.lock.json

// A standalone measurement for a disposable Windows runner. No paths from the command line,
// no operation queue, no cleanup of existing files. The machine and samples are discarded together.
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FastFiles.Core.Operations;

if (!OperatingSystem.IsWindows() || args.Length != 0 || RuntimeFeature.IsDynamicCodeSupported
    || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true"
    || Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted"
    || Environment.GetEnvironmentVariable("FASTFILES_MEASURE_SYNC") != "1"
    || Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") is not { Length: > 0 } workspace)
    return 2;

const int folders = 1000, files = 999, missing = 100;
Require(Path.IsPathFullyQualified(workspace) && workspace.Length >= 3 && char.IsAsciiLetter(workspace[0])
    && workspace[1] == ':' && workspace[2] == '\\', "Requires an absolute path on a local drive.");
var temp = Path.Combine(workspace, "artifacts", "measure-sync");
var drive = new DriveInfo(Path.GetPathRoot(temp)!);
Require(drive.DriveType == DriveType.Fixed && drive.DriveFormat == "NTFS"
    && drive.AvailableFreeSpace >= 6L * 1024 * 1024 * 1024
    && Path.TrimEndingDirectorySeparator(Path.GetTempPath()) == temp
    && Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) == temp
    && new[] { workspace, Path.Combine(workspace, "artifacts"), temp }.All(Plain),
    "Requires a fresh build directory on local NTFS with room for the samples.");
var root = Directory.CreateTempSubdirectory("scan-");
Require(root.Parent?.FullName == temp && Plain(root.FullName), "Unexpected sample location.");
var left = root.CreateSubdirectory("left").FullName;
var right = root.CreateSubdirectory("right").FullName;
using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(35));
var stop = limit.Token;
Console.WriteLine($"{RuntimeInformation.OSDescription}, {RuntimeInformation.FrameworkDescription}, " +
    $"{RuntimeInformation.ProcessArchitecture}, {Environment.ProcessorCount} processors, NTFS, Release Native AOT");
Console.WriteLine("Empty files with fixed times. Scan includes enumeration. Peak working set covers the whole process.");
var watch = Stopwatch.StartNew();
Fill(false);
Console.WriteLine($"Initial preparation: {watch.Elapsed.TotalSeconds:F2} s");
for (var pass = 1; pass <= 3; pass++) Measure(missing, pass);
watch.Restart();
Fill(true);
Console.WriteLine($"Finishing the right side: {watch.Elapsed.TotalSeconds:F2} s");
for (var pass = 1; pass <= 3; pass++) Measure(0, pass);
Console.WriteLine("Verified all six scans.");
return 0;

static bool Plain(string path) =>
    (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

static void Require(bool valid, string why)
{
    if (!valid) throw new InvalidDataException(why);
}

static string Folder(int group) => $"group{group:D4}";
static string Name(int file) => $"note{file:D4}.txt";

void Fill(bool complete)
{
    var time = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stop };
    Parallel.For(0, folders, options, group =>
    {
        var a = Path.Combine(left, Folder(group));
        var b = Path.Combine(right, Folder(group));
        if (!complete)
        {
            Directory.CreateDirectory(a);
            Directory.CreateDirectory(b);
        }
        Require(Plain(a) && Plain(b), "Invalid sample folder.");
        for (var i = complete ? files - missing : 0; i < files; i++)
        {
            stop.ThrowIfCancellationRequested();
            if (!complete) Add(a, i);
            if (complete || i < files - missing) Add(b, i);
        }
    });

    void Add(string folder, int index)
    {
        using var file = File.OpenHandle(Path.Combine(folder, Name(index)), FileMode.CreateNew, FileAccess.Write,
            FileShare.None);
        File.SetLastWriteTimeUtc(file, time);
    }
}

// Separate frames: the preceding result must not stay live when the next baseline is measured.
[MethodImpl(MethodImplOptions.NoInlining)]
[SupportedOSPlatform("windows")]
void Measure(int absent, int pass)
{
    var journal = new MemoryJournal();
    var engine = FileOperations.ForWindows(journal);
    var before = GC.GetTotalMemory(true);
    var clock = Stopwatch.StartNew();
    var scan = engine.ScanFolders(left, right, new(SyncDirection.LeftToRight, false), null, stop);
    clock.Stop();
    var delta = GC.GetTotalMemory(true) - before;
    using var process = Process.GetCurrentProcess();
    var peak = process.PeakWorkingSet64;
    Require(scan.State == SyncState.Complete && scan.Refusal == SyncRefusal.None && scan.NotListed == 0
        && scan.Visited == folders * (files + 1) && scan.SameTime == folders * (files - absent)
        && scan.Same == 0 && scan.Rows.Length == folders * absent && journal.Records.Count == 0,
        $"Unexpected scan: {scan.State}, {scan.Refusal}, {scan.Visited} visited, {scan.SameTime} alike, {scan.Rows.Length} rows.");
    var actual = new HashSet<string>(StringComparer.Ordinal);
    for (var i = 0; i < scan.Rows.Length; i++)
        Require(scan.Rows[i] is { Kind: SyncKind.Add, ToRight: true, CanRun: true } && actual.Add(scan.PathOf(i)),
            "Unexpected or duplicate row.");
    for (var group = 0; group < folders; group++)
        for (var i = files - absent; i < files; i++)
            Require(actual.Contains(Path.Combine(Folder(group), Name(i))), "A source name is missing.");
    Console.WriteLine($"Pass {pass}: {scan.Visited} visited, {scan.SameTime} alike, {scan.Rows.Length} additions, " +
        $"{clock.Elapsed.TotalMilliseconds:F0} ms, retained heap delta {delta} bytes, cumulative process peak {peak} bytes.");
    GC.KeepAlive(scan);
}

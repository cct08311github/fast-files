#:project ../src/FastFiles.Core/FastFiles.Core.csproj

// See the Windows workflow for the command. Keep the SDK's build cache under artifacts.
// The listings are synthetic. The measurements exclude enumeration and I/O.
using System.Diagnostics;
using System.Runtime.InteropServices;
using FastFiles.Core;

Console.WriteLine($"{RuntimeInformation.FrameworkDescription}, {RuntimeInformation.ProcessArchitecture}, {Environment.ProcessorCount} processors");
string[] words = ["會議紀錄", "報告", "合約", "invoice", "budget", "專案計畫", "附件", "對帳程序", "月結報表", "照片"];
string[] endings = [".docx", ".xlsx", ".pdf", ".sql", ".txt", ".csv", ".jpg", ".exe"];
string[] tails = ["", "_v2", " v1.3", "_20261224", " - 複製", " (2)", "_8", "(重跑)", "_final", "_1151224", "_202612", "（甲）"];
var random = new Random(1);
foreach (var (label, range) in new[] { ("mixed", 25_000), ("mostly distinct", 100_000_000), ("one base name", 1) })
{
    var entries = new FileEntry[100_000];
    for (var i = 0; i < entries.Length; i++)
    {
        var stem = range == 1 ? "對帳程序" : $"{words[random.Next(words.Length)]}{words[random.Next(words.Length)]}{random.Next(range)}項";
        // All version components fit the parser, even for the last entry. No component looks like a year.
        var tail = range == 1 ? $"_v{i / 1000}.{i % 1000}" : tails[random.Next(tails.Length)];
        var ending = range == 1 ? ".docx" : endings[random.Next(range == 25_000 ? 3 : endings.Length)];
        entries[i] = new FileEntry(stem + tail + ending, 1, random.Next(1000), FileAttributes.Normal);
    }

    if (range == 1 && entries.Any(file => Versions.Judge(entries[0].Name, file.Name) != VersionVerdict.Same))
        throw new InvalidOperationException("One of the generated versions has a different base name.");
    var listing = Listing.Create(entries, default);
    var warm = Versions.Find(listing);
    var times = new double[25];
    var bytes = new long[times.Length];
    for (var i = 0; i < times.Length; i++)
    {
        // Find works in parallel. Include allocations on the worker threads as well.
        var before = GC.GetTotalAllocatedBytes(true);
        var start = Stopwatch.GetTimestamp();
        var found = Versions.Find(listing);
        times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        bytes[i] = GC.GetTotalAllocatedBytes(true) - before;
        if (found.Stacks.Count != warm.Stacks.Count || found.Suggestions.Count != warm.Suggestions.Count)
            throw new InvalidOperationException("The same listing gave different counts.");
    }

    Array.Sort(times);
    Array.Sort(bytes);
    Console.WriteLine($"{label}, {listing.Count} names, {warm.Stacks.Count} stacks, {warm.Suggestions.Count} suggestions, " +
        $"median {bytes[12]} bytes, median {times[12]:F1} ms, p95 {times[23]:F1} ms");
}

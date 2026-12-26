using System.Diagnostics;

namespace FastFiles.Core;

/// <summary>One warm-up and 25 measurements on the same immutable listing, for both the app and the command-line tool.</summary>
public readonly record struct VersionTiming(int Stacks, int Suggestions, long MedianBytes, double MedianMs, double P95Ms, double MaximumMs)
{
    public static VersionTiming Measure(Listing listing)
    {
        var warm = Versions.Find(listing);
        var times = new double[25];
        var bytes = new long[times.Length];
        for (var i = 0; i < times.Length; i++)
        {
            // Find works in parallel. Count the entire process, including workers and any active window.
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
        return new(warm.Stacks.Count, warm.Suggestions.Count, bytes[12], times[12], times[23], times[^1]);
    }
}

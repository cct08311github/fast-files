using System.Diagnostics;

namespace FastFiles.App;

/// <summary>Knows how long the program has been running, also before Main.</summary>
internal static class Timing
{
    private static double _beforeMain;
    private static long _mainAt;

    public static void MarkStart()
    {
        _mainAt = Stopwatch.GetTimestamp();
        using var process = Process.GetCurrentProcess();
        _beforeMain = Math.Max(0, (DateTime.Now - process.StartTime).TotalMilliseconds);
    }

    /// <summary>Milliseconds since Windows created this process.</summary>
    public static double SinceProcessStart => _beforeMain + Stopwatch.GetElapsedTime(_mainAt).TotalMilliseconds;

    /// <summary>When the first folder was on the screen.</summary>
    public static double? FirstFolder { get; set; }
}

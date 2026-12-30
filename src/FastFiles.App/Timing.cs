using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FastFiles.App;

/// <summary>Knows how long the program has been running, also before Main.</summary>
internal static partial class Timing
{
    private static double _beforeMain;
    private static long _mainAt;
    private static readonly Period Steps = new();

    public static void MarkStart()
    {
        _mainAt = Stopwatch.GetTimestamp();
        _beforeMain = Math.Max(0, SinceCreation());
    }

    /// <summary>Milliseconds since Windows created this process, asked from Windows each time.</summary>
    public static double SinceCreation()
    {
        using var process = Process.GetCurrentProcess();
        return (DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalMilliseconds;
    }

    /// <summary>Milliseconds since Windows created this process.</summary>
    public static double SinceProcessStart => _beforeMain + Stopwatch.GetElapsedTime(_mainAt).TotalMilliseconds;

    /// <summary>How long Windows took before the first line of this program ran.</summary>
    public static double BeforeMain => _beforeMain;

    /// <summary>
    /// The stages of the start, to see on another computer where the time goes: the drawing system was ready, the window
    /// was begun, put together and opened by Windows, the first lines were read, and the first folder was on the screen.
    /// </summary>
    public static double FrameworkReady { get; set; }
    public static double WindowStarted { get; set; }
    public static double WindowBuilt { get; set; }
    public static double FirstContent { get; set; }
    public static double WindowOpened { get; set; }
    public static double? FirstFolder { get; set; }

    /// <summary>
    /// How long single parts took between Main and the finished window: the checks before drawing, the start of the
    /// windowing system, of drawing and of text shaping, the theme, and finding the user's folder.
    /// </summary>
    public static double Checks { get; set; }
    public static double Windowing { get; set; }
    public static double Rendering { get; set; }
    public static double TextShaping { get; set; }
    public static double Theme { get; set; }
    public static double HomeLookup { get; set; }

    /// <summary>
    /// Marks inside the rest of the start: the set-up of the screen system is described, its first step begins, its
    /// parts are ready, and the program object has its services. RuntimeServices is how long the first step took.
    /// </summary>
    public static double Configuring { get; set; }
    public static double SetupBegun { get; set; }
    public static double RuntimeServices { get; set; }
    public static double SubsystemsReady { get; set; }
    public static double Registered { get; set; }

    /// <summary>Whether the part of Windows for folders was already loaded when the user's folder was looked up.</summary>
    public static bool ShellWasLoaded { get; set; }

    /// <summary>
    /// Windows normally wakes a program in steps of 15.6 ms. Pictures are due every 16.7 ms, so many of them would come
    /// a whole step late. Exact steps need a little more power, so they are on only while the window is in use.
    /// </summary>
    public static void UseExactSteps(bool exact)
    {
        if (!OperatingSystem.IsWindows() || exact && Environment.GetEnvironmentVariable("FASTFILES_STEPS") == "coarse") return;
        Steps.Set(exact, timeBeginPeriod, timeEndPeriod);
    }

    // A failed start must not be paired with an end, and a failed end must not stack another start.
    internal sealed class Period
    {
        private readonly Lock _gate = new();
        private bool _active;

        internal void Set(bool active, Func<uint, uint> begin, Func<uint, uint> end)
        {
            lock (_gate)
            {
                if (active == _active) return;
                if ((active ? begin(1) : end(1)) == 0) _active = active;
            }
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("winmm")] private static partial uint timeBeginPeriod(uint milliseconds);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("winmm")] private static partial uint timeEndPeriod(uint milliseconds);
}

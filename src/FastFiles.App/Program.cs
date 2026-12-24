using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace FastFiles.App;

/// <summary>What the command line asked for: up to two folders, and maybe a file for measured times.</summary>
internal sealed record StartOptions(string[] Folders, string? BenchFile, string Mode)
{
    public static StartOptions Parse(string[] args)
    {
        var bench = args.Length >= 2 && args[0] is ("--bench" or "--time-start" or "--drawing" or "--compare") ? Path.GetFullPath(args[1]) : null;
        return new StartOptions([.. (bench is null ? args : args[2..]).Select(Path.GetFullPath)], bench, bench is null ? "" : args[0]);
    }
}

internal static partial class Program
{
    /// <summary>How this window is drawn.</summary>
    public static string Drawing { get; private set; } = "";

    public static string Version { get; } = typeof(Program).Assembly.GetName().Version!.ToString(3);

    [STAThread]
    public static int Main(string[] args)
    {
        // Before everything else: this start is only timed, and the number is all it gives back.
        if (args is ["--start-only"]) return (int)Math.Clamp(Timing.SinceCreation(), 0, 60_000);
        Timing.MarkStart();
        var checks = Stopwatch.GetTimestamp();
        if (OperatingSystem.IsWindows())
        {
            // From a server, others could replace parts of the program, and the protection against that stops it anyway.
            if (IsOnServer(AppContext.BaseDirectory))
            {
                _ = MessageBoxW(0, "請先把整個資料夾複製到本機磁碟，再執行 FastFiles。", "FastFiles", 0x30);
                return 1;
            }
            ProcessHardening.Apply();
        }
        Timing.Checks = Stopwatch.GetElapsedTime(checks).TotalMilliseconds;
        var options = StartOptions.Parse(args);
        Timing.UseExactSteps(true);
        var builder = AppBuilder.Configure(() => new FastFilesApp(options))
            .UsePlatformDetect()
            .With(WindowsDrawing());
        // The same parts in the same order, each with a clock around it.
        return builder
            .UseWindowingSubsystem(Timed(builder.WindowingSubsystemInitializer!, took => Timing.Windowing = took), builder.WindowingSubsystemName!)
            .UseRenderingSubsystem(Timed(builder.RenderingSubsystemInitializer!, took => Timing.Rendering = took), builder.RenderingSubsystemName!)
            .UseTextShapingSubsystem(Timed(builder.TextShapingSubsystemInitializer!, took => Timing.TextShaping = took), builder.TextShapingSubsystemName!)
            .StartWithClassicDesktopLifetime([], ShutdownMode.OnMainWindowClose);
    }

    private static Action Timed(Action start, Action<double> keep) => () =>
    {
        var at = Stopwatch.GetTimestamp();
        start();
        keep(Stopwatch.GetElapsedTime(at).TotalMilliseconds);
    };

    /// <summary>
    /// Drawing without the graphics card starts faster on ordinary screens; very large ones need the card.
    /// FASTFILES_DRAWING ("software", "graphics" or "composition") overrides the choice, to compare both on one computer.
    /// </summary>
    private static Win32PlatformOptions WindowsDrawing()
    {
        const long largeScreen = 5_000_000;
        var wanted = Environment.GetEnvironmentVariable("FASTFILES_DRAWING");
        Drawing = wanted switch
        {
            "software" or "graphics" or "composition" => wanted,
            _ => OperatingSystem.IsWindows() && (long)GetSystemMetrics(0) * GetSystemMetrics(1) < largeScreen ? "software" : "graphics",
        };
        return Drawing switch
        {
            "software" => new Win32PlatformOptions { RenderingMode = [Win32RenderingMode.Software] },
            "graphics" => new Win32PlatformOptions { CompositionMode = [Win32CompositionMode.RedirectionSurface] },
            _ => new Win32PlatformOptions(),
        };
    }

    public static bool IsOnServer(string folder)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (folder.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        return Path.GetPathRoot(folder) is { Length: > 0 } root && new DriveInfo(root).DriveType == DriveType.Network;
    }

    [LibraryImport("user32")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(nint window, string text, string title, uint kind);
}

internal sealed class FastFilesApp(StartOptions options) : Application
{
    public override void Initialize()
    {
        var at = Stopwatch.GetTimestamp();
        RequestedThemeVariant = ThemeVariant.Default;
        Styles.Add(new FluentTheme());
        Timing.Theme = Stopwatch.GetElapsedTime(at).TotalMilliseconds;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        Timing.FrameworkReady = Timing.SinceProcessStart;
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Timing.WindowStarted = Timing.SinceProcessStart;
            desktop.MainWindow = new MainWindow(options);
        }
        base.OnFrameworkInitializationCompleted();
    }
}

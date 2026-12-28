using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using FastFiles.Core;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.App;

/// <summary>What the command line asked for: folders or a measurement that replies only on a pipe.</summary>
internal sealed record StartOptions(string[] Folders, MeasurementMode Mode)
{
    /// <summary>Set by test programs, which must never write to the clipboard of the computer they run on.</summary>
    public IClipboardText? Clipboard { get; init; }

    /// <summary>Set only by test programs, so that they never touch what the user has kept. No command line sets it.</summary>
    public string? DataFolder { get; init; }

    public bool Measuring => Mode != MeasurementMode.None;
}

internal static partial class Program
{
    /// <summary>Whether this window was raised, and so starts no other program. Asked once, at the start.</summary>
    public static bool Raised { get; internal set; }

    /// <summary>How this window is drawn.</summary>
    public static string Drawing { get; private set; } = "";

    public static string Version { get; } = typeof(Program).Assembly.GetName().Version!.ToString(3);

    // Only a normal window started by Main installs the handlers. In-process tests create windows
    // without touching the profile. A report never takes a directory or a name from the command line.
    internal static DiagnosticEvents? Reports { get; private set; }

    private static void StartReports()
    {
        var reports = new DiagnosticEvents(static () =>
            new DiagnosticLog(UserFolder.LocalData(UserFolder.Find()), typeof(Program).Assembly.GetName().Version));
        AppDomain.CurrentDomain.UnhandledException += reports.Unhandled;
        TaskScheduler.UnobservedTaskException += reports.Unobserved;
        Reports = reports;
    }

    [STAThread]
    public static int Main(string[] args)
    {
        // Before everything else: this start is only timed, and the number is all it gives back.
        if (args is ["--start-only"]) return (int)Math.Clamp(Timing.SinceCreation(), 0, 60_000);
        Timing.MarkStart();
        // An empty argument names no folder.
        args = [.. args.Where(a => a.Length > 0)];
        var checks = Stopwatch.GetTimestamp();
        // FILE_TYPE_PIPE only. A command line cannot name a file, even by redirecting stdout to a disk handle.
        var pipe = OperatingSystem.IsWindows() && GetFileType(GetStdHandle(-11)) == 3;
        var mode = Measurement.Parse(args, pipe, Environment.GetEnvironmentVariable("FASTFILES_DRAWING"));
        if (mode == MeasurementMode.Invalid) return 2;
        if (OperatingSystem.IsWindows())
        {
            // From a server, others could replace parts of the program, and the protection against that stops it anyway.
            if (IsOnServer(AppContext.BaseDirectory))
            {
                _ = MessageBoxW(0, "請先把整個資料夾複製到本機磁碟，再執行 FastFiles。", "FastFiles", 0x30);
                return 1;
            }
            var refused = ProcessHardening.Apply();
            Raised = IsRaised();
            if (Raised && mode != MeasurementMode.None) return 2;
            if (!Raised && mode == MeasurementMode.None)
            {
                StartReports();
                if (refused.Count > 0) Reports?.Report(DiagnosticStage.Protection);
            }
        }
        // Only a plain start: a request for folders or a measurement has a program of its own, which ends when it is closed.
        // So does a program that was given more rights than an ordinary start has.
        SingleInstance? instance = null;
        if (OperatingSystem.IsWindows() && args.Length == 0 && !Raised)
        {
            instance = SingleInstance.Claim(out var handedOver);
            if (handedOver) return 0;
        }
        Timing.Checks = Stopwatch.GetElapsedTime(checks).TotalMilliseconds;
        var folders = mode == MeasurementMode.None ? args : args[1..];
        var options = new StartOptions([.. folders.Select(Path.GetFullPath)], mode);
        Timing.UseExactSteps(true);
        Timing.Configuring = Timing.SinceProcessStart;
        var builder = AppBuilder.Configure(() => new FastFilesApp(options, instance))
            .UsePlatformDetect()
            .With(WindowsDrawing());
        // The same parts in the same order, each with a clock around it.
        return builder
            .UseRuntimePlatformSubsystem(Timed(builder.RuntimePlatformServicesInitializer!, took =>
            {
                Timing.RuntimeServices = took;
                Timing.SetupBegun = Timing.SinceProcessStart - took;
            }), builder.RuntimePlatformServicesName!)
            .AfterPlatformServicesSetup(_ => Timing.SubsystemsReady = Timing.SinceProcessStart)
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

    /// <summary>
    /// Whether this program got more rights than an ordinary start of the same user, by the question of Windows for an
    /// administrator. Only then could an ordinary start call up a window that may do more than itself; where that
    /// question is switched off, every start of the user has the same rights. When Windows does not say, yes.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static bool IsRaised()
    {
        // TOKEN_INFORMATION_CLASS.TokenElevationType and TOKEN_ELEVATION_TYPE.TokenElevationTypeFull of Windows.
        const int elevationType = 18, full = 2;
        using var user = WindowsIdentity.GetCurrent();
        return GetTokenInformation(user.AccessToken, elevationType, out var type, sizeof(int), out _) == 0 || type == full;
    }

    [LibraryImport("advapi32")]
    private static partial int GetTokenInformation(SafeAccessTokenHandle token, int kind, out int value, int size, out int needed);

    public static bool IsOnServer(string folder)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (folder.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        return Path.GetPathRoot(folder) is { Length: > 0 } root && new DriveInfo(root).DriveType == DriveType.Network;
    }

    [LibraryImport("kernel32")]
    private static partial nint GetStdHandle(int kind);

    [LibraryImport("kernel32")]
    private static partial uint GetFileType(nint handle);

    [LibraryImport("user32")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(nint window, string text, string title, uint kind);
}

internal sealed class FastFilesApp(StartOptions options, SingleInstance? instance) : Application
{
    public override void RegisterServices()
    {
        base.RegisterServices();
        Timing.Registered = Timing.SinceProcessStart;
    }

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
            desktop.MainWindow =
#if FASTFILES_MEASURE
                OperatingSystem.IsWindows() && options.Mode == MeasurementMode.Drop ? new DropProbeWindow() :
                OperatingSystem.IsWindows() && options.Mode == MeasurementMode.ComparisonCheck ? new ComparisonProbeWindow() :
                OperatingSystem.IsWindows() && options.Mode == MeasurementMode.ZipContrastCheck ? new ZipContrastProbeWindow() :
#endif
                new MainWindow(options, instance);
            if (Program.Reports is { } reports)
            {
                reports.Stage = DiagnosticStage.Interface;
                desktop.Exit += (_, _) => reports.Stage = DiagnosticStage.Shutdown;
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}

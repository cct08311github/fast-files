using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace FastFiles.App;

/// <summary>What the command line asked for: up to two folders, and maybe a file for measured times.</summary>
internal sealed record StartOptions(string[] Folders, string? BenchFile, bool OnlyStart)
{
    public static StartOptions Parse(string[] args)
    {
        var onlyStart = args.Length >= 2 && args[0] == "--time-start";
        var bench = onlyStart || args.Length >= 2 && args[0] == "--bench" ? Path.GetFullPath(args[1]) : null;
        return new StartOptions([.. (bench is null ? args : args[2..]).Select(Path.GetFullPath)], bench, onlyStart);
    }
}

internal static partial class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        Timing.MarkStart();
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
        var options = StartOptions.Parse(args);
        return AppBuilder.Configure(() => new FastFilesApp(options))
            .UsePlatformDetect()
            .With(WindowsDrawing())
            .StartWithClassicDesktopLifetime([], ShutdownMode.OnMainWindowClose);
    }

    /// <summary>
    /// Drawing without the graphics card starts faster on ordinary screens; very large ones need the card.
    /// FASTFILES_DRAWING ("software" or "graphics") overrides the choice, to compare both on one computer.
    /// </summary>
    private static Win32PlatformOptions WindowsDrawing()
    {
        const long largeScreen = 5_000_000;
        var software = Environment.GetEnvironmentVariable("FASTFILES_DRAWING") switch
        {
            "software" => true,
            "graphics" => false,
            _ => OperatingSystem.IsWindows() && (long)GetSystemMetrics(0) * GetSystemMetrics(1) < largeScreen,
        };
        return software
            ? new Win32PlatformOptions { RenderingMode = [Win32RenderingMode.Software] }
            : new Win32PlatformOptions { CompositionMode = [Win32CompositionMode.RedirectionSurface] };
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
        RequestedThemeVariant = ThemeVariant.Default;
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.MainWindow = new MainWindow(options);
        base.OnFrameworkInitializationCompleted();
    }
}

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>
/// Everything that makes Windows load parts of other companies happens in a small program of its own: the menu for
/// files, and opening a file. When one of them hangs or crashes, this window goes on.
/// </summary>
internal static partial class Helper
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(8);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static Process? _menu;
    private static nint _job;
    private static int _menuRound;

    public static string ShellProgram => Path.Combine(AppContext.BaseDirectory, "FastFiles.Shell.exe");

    /// <summary>Shows the menu. Returns a text for the user, or null when it was closed without a choice.</summary>
    public static async Task<string?> ShowMenu(string folder, string[] names, int x, int y)
    {
        // Only one menu at a time, also when the last one hangs.
        CloseMenu();
        if (names.Length > Launching.MenuLimit) return $"右鍵選單一次最多可處理 {Launching.MenuLimit:N0} 個項目，請減少選取數量。";
        var round = _menuRound;
        var shown = false;
        Process? process = null;
        try
        {
            // Covers starting, writing and the first answer.
            using var waiting = new CancellationTokenSource(Patience);
            var starting = Start(["menu", $"{x}", $"{y}"], folder, names, true, waiting.Token, started =>
            {
                // Closed, or followed by another menu, while Windows was still starting it.
                if (round != _menuRound) throw new OperationCanceledException();
                _menu = process = started;
            });
            try { process = await starting.WaitAsync(waiting.Token); }
            catch (OperationCanceledException) when (!starting.IsCompleted)
            {
                End(process);
                if (process == _menu) _menu = null;
                // Start ends and releases what it has not handed over. The pipes are still in use until then.
                process = null;
                _ = starting.ContinueWith(static late =>
                {
                    if (!late.IsCompletedSuccessfully) { _ = late.Exception; return; }
                    End(late.Result);
                    late.Result.Dispose();
                }, TaskScheduler.Default);
                throw;
            }
            // Reading a pipe cannot be cancelled; only waiting for it can.
            var first = process.StandardOutput.ReadLineAsync();
            string? answer;
            try { answer = await first.WaitAsync(waiting.Token); }
            catch (OperationCanceledException)
            {
                var abandoned = process;
                End(abandoned);
                if (abandoned == _menu) _menu = null;
                process = null;
                _ = first.ContinueWith(read =>
                {
                    _ = read.Exception;
                    abandoned.Dispose();
                }, TaskScheduler.Default);
                throw;
            }
            if (answer != "shown")
            {
                if (process != _menu) return null;
                Program.Reports?.Report(DiagnosticStage.Menu, code: MenuStatus(process));
                return "這個項目沒有右鍵選單。";
            }
            shown = true;
            // From here on the user decides how long it takes.
            var chosen = await process.StandardOutput.ReadLineAsync();
            if (process != _menu) return null;
            if (chosen is null)
            {
                Program.Reports?.Report(DiagnosticStage.MenuExit, code: MenuStatus(process));
                return "右鍵選單的小程式異常結束，主程式不受影響。";
            }
            return chosen.Length == 0 ? null : $"你選了「{SafeNames.Shown(chosen)}」。試作版只顯示選單，不會執行。";
        }
        catch (OperationCanceledException e)
        {
            if (round != _menuRound) return null;
            Program.Reports?.Report(DiagnosticStage.Menu, e);
            return "右鍵選單太久沒有回應，已經關掉。";
        }
        catch (Exception e) when (Failed(e))
        {
            if (round != _menuRound) return null;
            Program.Reports?.Report(shown ? DiagnosticStage.MenuExit : DiagnosticStage.Menu, e);
            return "右鍵選單無法開啟。";
        }
        finally
        {
            End(process);
            if (process == _menu) _menu = null;
            process?.Dispose();
        }
    }

    private static int? MenuStatus(Process process)
    {
        try { return process.HasExited ? process.ExitCode : null; }
        catch (Exception) { return null; }
    }

    public static void CloseMenu()
    {
        _menuRound++;
        End(_menu);
        _menu = null;
    }

    /// <summary>Opens a file with its usual program. Windows may ask first. Returns a text for the user when it failed.</summary>
    public static async Task<string?> Open(string folder, string name)
    {
        try
        {
            // No time limit: Windows may ask the user something first.
            using var process = await Start(["open"], folder, [name], false);
            await process.WaitForExitAsync();
            if (process.ExitCode is 0 or Cancelled) return null;
            Program.Reports?.Report(DiagnosticStage.Opening, code: process.ExitCode);
        }
        catch (Exception e) when (Failed(e)) { Program.Reports?.Report(DiagnosticStage.Opening, e); }
        return "無法開啟這個檔案。";
    }

    private static bool Failed(Exception e) =>
        e is Win32Exception or IOException or InvalidOperationException or EncoderFallbackException or DecoderFallbackException;

    private const int Cancelled = 20;

    // A stop that comes while Windows is still starting the program ends it as soon as it is there.
    private static async Task<Process> Start(string[] arguments, string folder, string[] names, bool endWithWindow,
        CancellationToken stop = default, Action<Process>? started = null)
    {
        // The last door: whatever asks, a raised window starts nothing.
        if (!OperatingSystem.IsWindows() || Program.Raised) throw new InvalidOperationException();
        // One to a line: what could be read as more, or as another file, is never passed on.
        var lines = Launching.Lines(folder, names);
        var process = new Process
        {
            StartInfo = new ProcessStartInfo(ShellProgram, arguments)
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
                StandardInputEncoding = StrictUtf8, StandardOutputEncoding = StrictUtf8, WorkingDirectory = AppContext.BaseDirectory,
            },
        };
        StreamWriter? input = null;
        try
        {
            // An antivirus program can take its time before it lets a program start.
            if (!await Task.Run(process.Start)) throw new InvalidOperationException();
            stop.ThrowIfCancellationRequested();
            if (endWithWindow) TieToThisProcess(process);
            // Without this, Windows does not let the menu close when somebody clicks elsewhere.
            _ = AllowSetForegroundWindow(process.Id);
            started?.Invoke(process);
            input = process.StandardInput;
            foreach (var line in lines) await input.WriteLineAsync(line);
            // Closing would write what is left on this thread.
            await input.FlushAsync(stop);
            input.Close();
            return process;
        }
        catch
        {
            // The helper acts at end of input. Stop it before closing a pipe with a partial request.
            End(process);
            try { input?.BaseStream.Dispose(); }
            finally { process.Dispose(); }
            throw;
        }
    }

    private static void End(Process? process)
    {
        try { process?.Kill(); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException) { }
    }

    /// <summary>Windows ends the menu when this program ends, however that happens.</summary>
    [SupportedOSPlatform("windows")]
    private static unsafe void TieToThisProcess(Process process)
    {
        const int extendedLimits = 9;
        const uint endWithJob = 0x2000;
        if (_job == 0)
        {
            var limits = new JobLimits { Flags = endWithJob };
            _job = CreateJobObjectW(0, 0);
            _ = SetInformationJobObject(_job, extendedLimits, &limits, (uint)sizeof(JobLimits));
        }
        _ = AssignProcessToJobObject(_job, process.Handle);
    }

    /// <summary>JOBOBJECT_EXTENDED_LIMIT_INFORMATION on 64-bit Windows, 144 bytes.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct JobLimits
    {
        [FieldOffset(16)] public uint Flags;
    }

    [LibraryImport("user32")] private static partial int AllowSetForegroundWindow(int process);
    [LibraryImport("kernel32")] private static partial nint CreateJobObjectW(nint security, nint name);
    [LibraryImport("kernel32")] private static unsafe partial int SetInformationJobObject(nint job, int kind, void* value, uint size);
    [LibraryImport("kernel32")] private static partial int AssignProcessToJobObject(nint job, nint process);
}

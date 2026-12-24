using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FastFiles.App;

/// <summary>
/// Shows the menu that Windows and other programs offer for files. It runs in a small program of its own, because
/// other companies' parts are loaded for it: when one of them hangs or crashes, this window goes on.
/// </summary>
internal static partial class ShellMenu
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(8);

    /// <summary>Returns a text for the user, or null when the menu was closed without a choice.</summary>
    public static async Task<string?> Show(string folder, string[] names, int x, int y)
    {
        var program = Path.Combine(AppContext.BaseDirectory, "FastFiles.Shell.exe");
        if (!OperatingSystem.IsWindows() || !File.Exists(program)) return "找不到顯示右鍵選單的程式。";
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(program, [$"{x}", $"{y}"])
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
                StandardInputEncoding = new System.Text.UTF8Encoding(false), StandardOutputEncoding = System.Text.Encoding.UTF8,
            },
        };
        try
        {
            // An antivirus program can take its time before it lets a program start.
            await Task.Run(process.Start);
            // Without this, Windows does not let the menu close when somebody clicks elsewhere.
            _ = AllowSetForegroundWindow(process.Id);
            await process.StandardInput.WriteLineAsync(folder);
            foreach (var name in names) await process.StandardInput.WriteLineAsync(name);
            process.StandardInput.Close();

            using var waiting = new CancellationTokenSource(Patience);
            if (await process.StandardOutput.ReadLineAsync(waiting.Token) != "shown") return "這個項目沒有右鍵選單。";
            // From here on the user decides how long it takes.
            var chosen = await process.StandardOutput.ReadLineAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) return "右鍵選單的小程式異常結束，主程式不受影響。";
            return string.IsNullOrEmpty(chosen) ? null : $"你選了「{chosen}」。試作版只顯示選單，不會執行。";
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            return "右鍵選單太久沒有回應，已經關掉。";
        }
        catch (Exception e) when (e is Win32Exception or IOException)
        {
            return "右鍵選單無法開啟。";
        }
    }

    [LibraryImport("user32")] private static partial int AllowSetForegroundWindow(int process);
}

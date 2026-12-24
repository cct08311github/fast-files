using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Rendering.Composition;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>
/// Measures the program on this computer, from the request until the picture is drawn. The result has times and
/// numbers of files, never a name.
/// </summary>
internal static class Bench
{
    private const int Rounds = 25;

    /// <summary>Ends when everything that changed until now has been drawn.</summary>
    public static async Task Rendered(Visual visual)
    {
        if (ElementComposition.GetElementVisual(visual)?.Compositor is { } compositor)
            await compositor.RequestCompositionBatchCommitAsync().Rendered;
    }

    public static async Task<string> Run(MainWindow window, IReadOnlyList<string> folders)
    {
        var pane = window.ActivePane;
        var text = new StringBuilder();
        void Line(FormattableString line) => text.AppendLine(line.ToString(CultureInfo.InvariantCulture));
        Line($"FastFiles {Program.Version}，{Environment.OSVersion.VersionString}，{Environment.ProcessorCount} 個處理器核心");
        Line($"單位是毫秒，每項 {Rounds} 次。「多數」是第 95 百分位，也就是 100 次有 95 次比它快。");
        var screen = window.Screens.ScreenFromWindow(window);
        Line($"螢幕 {screen?.Bounds.Width}×{screen?.Bounds.Height}，縮放 {screen?.Scaling * 100:F0}%，視窗 {window.ClientSize.Width * window.RenderScaling:F0}×{window.ClientSize.Height * window.RenderScaling:F0}，繪圖方式 {Program.Drawing}");
        Line($"啟動到看見第一個資料夾：{Timing.FirstFolder ?? 0:F0}（Windows 載入程式 {Timing.BeforeMain:F0}，準備好視窗 {Timing.WindowBuilt:F0}，視窗開啟 {Timing.WindowOpened:F0}）");
        var verifying = VerifyingLookup();
        var drives = "超過 5 秒";
        try
        {
            var (number, milliseconds) = await window.Drives.WaitAsync(TimeSpan.FromSeconds(5));
            drives = string.Create(CultureInfo.InvariantCulture, $"花 {milliseconds:F0}（{number} 個）");
        }
        catch (TimeoutException) { }
        Line($"啟動各階段：Main 開始 {Timing.BeforeMain:F0}，畫面系統準備好 {Timing.FrameworkReady:F0}，開始建立視窗 {Timing.WindowStarted:F0}，視窗建好 {Timing.WindowBuilt:F0}，視窗開啟 {Timing.WindowOpened:F0}，讀到第一批內容 {Timing.FirstContent:F0}，畫好第一個資料夾 {Timing.FirstFolder ?? 0:F0}；磁碟機清單{drives}");
        // The parts follow each other, so what is left of the whole is everything that has no clock of its own.
        var total = Timing.WindowBuilt - Timing.BeforeMain;
        var building = Timing.WindowBuilt - Timing.WindowStarted - Timing.HomeLookup;
        var rest = total - Timing.Checks - Timing.Windowing - Timing.Rendering - Timing.TextShaping - Timing.Theme - building - Timing.HomeLookup;
        Line($"主程式到視窗建好，各部分花費：繪圖前的檢查 {Timing.Checks:F0}，視窗系統 {Timing.Windowing:F0}，繪圖（Skia）{Timing.Rendering:F0}，文字排版（HarfBuzz）{Timing.TextShaping:F0}，佈景主題 {Timing.Theme:F0}，建立主視窗（不含下一項）{building:F0}，找使用者資料夾 {Timing.HomeLookup:F0}，其他 {rest:F0}；合計 {total:F0}。字型沒有另外計時。另外量：舊作法確認桌面和文件的位置{await verifying}");
        foreach (var folder in folders)
        {
            var first = new List<double>();
            var whole = new List<double>();
            for (var i = 0; i < Rounds; i++)
            {
                await pane.Go(Path.GetPathRoot(folder) ?? folder, fresh: false, remember: false);
                await Rendered(pane);
                var start = Stopwatch.GetTimestamp();
                // The lines that were kept in memory are not used, so that the disk is measured.
                await pane.Go(folder, fresh: true, remember: false);
                await Rendered(pane);
                first.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                await pane.Settled;
                await Rendered(pane);
                whole.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            var count = pane.List.Count;
            Line($"");
            Line($"資料夾，{count:N0} 項");
            Line($"  第一次打開：看見內容 {first[0]:F0}，全部讀完 {whole[0]:F0}");
            Line($"  再次讀取，看見內容：{Show(first[1..])}");
            Line($"  再次讀取，全部讀完：{Show(whole[1..])}");

            var again = new List<double>();
            for (var i = 0; i < Rounds; i++)
            {
                await pane.Go(Path.GetPathRoot(folder) ?? folder, remember: false);
                await Rendered(pane);
                var start = Stopwatch.GetTimestamp();
                await pane.Go(folder, remember: false);
                await Rendered(pane);
                again.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            Line($"  先顯示上次的內容：{Show(again)}");
            await pane.Go(folder, fresh: true, remember: false);
            await pane.Settled;

            var (search, drawn) = await Filtering(pane);
            Line($"  篩選，只算比對：{Show(search)}");
            Line($"  篩選，到畫面更新：{Show(drawn)}");
            foreach (var fast in (bool[])[false, true])
            {
                if (pane.List.MaxOffset <= 0) break;
                var (frames, drawings) = await Scrolling(pane, fast, 300);
                Line($"  {(fast ? "拖動捲軸" : "滾輪捲動")}，每格畫面：{Show(frames)}（其中程式計算：{Show(drawings)}）");
            }
        }
        Line($"");
        Line($"{await Task.Run(SearchMillion)}");
        return text.ToString();
    }

    private static async Task<(List<double> Search, List<double> Drawn)> Filtering(PaneView pane)
    {
        var (search, drawn) = (new List<double>(), new List<double>());
        foreach (var word in Words())
        {
            pane.FilterBy("");
            await Rendered(pane);
            var start = Stopwatch.GetTimestamp();
            search.Add(pane.FilterBy(word).TotalMilliseconds);
            await Rendered(pane);
            drawn.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        pane.FilterBy("");
        return (search, drawn);
    }

    private static async Task<(List<double> Frames, List<double> Drawings)> Scrolling(PaneView pane, bool fast, int count)
    {
        // Slow is three lines for each picture, like a mouse wheel that turns without a pause.
        var step = fast ? Math.Max(FileList.RowHeight * 20, pane.List.MaxOffset / count) : FileList.RowHeight * 3;
        var (frames, drawings) = (new List<double>(), new List<double>());
        pane.List.Offset = 0;
        await Rendered(pane);
        var last = Stopwatch.GetTimestamp();
        for (var i = 0; i < count; i++)
        {
            pane.List.Offset += step;
            if (pane.List.Offset >= pane.List.MaxOffset) pane.List.Offset = 0;
            await Rendered(pane);
            var now = Stopwatch.GetTimestamp();
            frames.Add(Stopwatch.GetElapsedTime(last, now).TotalMilliseconds);
            drawings.Add(pane.List.LastDrawing.TotalMilliseconds);
            last = now;
        }
        return (frames, drawings);
    }

    /// <summary>Numbers for one way of drawing, which <see cref="CompareDrawing"/> puts together.</summary>
    public static async Task<string> Drawing(MainWindow window)
    {
        var pane = window.ActivePane;
        var entries = new FileEntry[100_000];
        for (var i = 0; i < entries.Length; i++) entries[i] = new FileEntry($"專案計畫{i}.pdf", i * 1000L, 638_000_000_000_000_000 + i * 10_000_000L, FileAttributes.Normal);
        pane.ShowSample(Listing.Create(entries, default, true, null));
        await Rendered(pane);
        var (slow, _) = await Scrolling(pane, false, 120);
        var (fast, _) = await Scrolling(pane, true, 120);
        var (_, filter) = await Filtering(pane);
        double[] numbers = [Timing.BeforeMain, Timing.WindowBuilt, Timing.WindowOpened, Timing.FirstFolder ?? 0, At(slow, 0.5), At(slow, 0.95), slow.Max(), At(fast, 0.95), At(filter, 0.95)];
        return string.Join(' ', numbers.Select(n => n.ToString("F1", CultureInfo.InvariantCulture)));
    }

    /// <summary>Starts this program again with each way of drawing, because it can only be chosen at the start.</summary>
    public static async Task<string> CompareDrawing()
    {
        const int runs = 3;
        var text = new StringBuilder("\n比較繪圖方式，10 萬個虛構檔案，每種啟動 3 次取中間值：\n");
        foreach (var (name, drawing, steps) in ((string, string, string)[])[("軟體，舊計時", "software", "coarse"), ("軟體", "software", ""), ("顯示卡", "graphics", ""), ("顯示卡，桌面合成", "composition", "")])
        {
            var results = new List<double[]>();
            for (var i = 0; i < runs; i++)
            {
                var file = Path.Combine(Path.GetTempPath(), $"fastfiles-{Guid.NewGuid():N}.txt");
                var start = new ProcessStartInfo(Environment.ProcessPath!, ["--drawing", file]) { UseShellExecute = false };
                start.Environment["FASTFILES_DRAWING"] = drawing;
                start.Environment["FASTFILES_STEPS"] = steps;
                using var process = Process.Start(start)!;
                using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                try
                {
                    await process.WaitForExitAsync(patience.Token);
                    var numbers = (await File.ReadAllTextAsync(file)).Split(' ');
                    if (numbers.Length == 9) results.Add([.. numbers.Select(n => double.Parse(n, CultureInfo.InvariantCulture))]);
                }
                catch (Exception e) when (e is OperationCanceledException or IOException or FormatException)
                {
                    if (!process.HasExited) process.Kill();
                }
                try { File.Delete(file); }
                catch (IOException) { }
            }
            if (results.Count == 0)
            {
                text.AppendLine($"  {name}：無法量測");
                continue;
            }
            double Middle(int column) => At([.. results.Select(r => r[column])], 0.5);
            text.AppendLine(CultureInfo.InvariantCulture, $"  {name}：啟動 {Middle(3):F0}（載入 {Middle(0):F0}，準備 {Middle(1):F0}，開啟 {Middle(2):F0}）；滾輪每格 {Middle(4):F1}，多數 {Middle(5):F1}，最久 {Middle(6):F1}；拖動多數 {Middle(7):F1}；篩選多數 {Middle(8):F1}");
        }
        return text.ToString();
    }

    /// <summary>
    /// How long the start took when it still asked whether Desktop and Documents exist, which can mean asking a server.
    /// </summary>
    private static async Task<string> VerifyingLookup()
    {
        var lookup = Task.Factory.StartNew(() =>
        {
            var start = Stopwatch.GetTimestamp();
            _ = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            _ = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            var took = await lookup.WaitAsync(TimeSpan.FromSeconds(5));
            return string.Create(CultureInfo.InvariantCulture, $"花 {took:F0}");
        }
        catch (TimeoutException) { return "超過 5 秒"; }
    }

    /// <summary>
    /// Starts a small program of Windows and both programs of FastFiles, which do nothing then, to see whether starting
    /// any program is slow on this computer, or only one that is not signed, or only a large one.
    /// </summary>
    public static async Task<string> CompareStarts()
    {
        if (!OperatingSystem.IsWindows()) return "";
        const int runs = 5;
        var text = new StringBuilder($"\n啟動對照，每個啟動 {runs} 次取中間值：\n");
        foreach (var (name, program, arguments, tellsMain) in ((string, string, string[], bool)[])[
            ("Windows 的 sort", Path.Combine(Environment.SystemDirectory, "sort.exe"), ["/?"], false),
            ("FastFiles 不開視窗", Environment.ProcessPath!, ["--start-only"], true),
            // Without arguments it ends at once, before it loads anything for a menu.
            ("FastFiles 選單小程式", Helper.ShellProgram, [], false)])
        {
            var results = new List<(double Call, double Main, double End)>();
            for (var i = 0; i < runs; i++)
                if (await Task.Run(() => TimeStart(program, arguments)) is { } result) results.Add(result);
            if (results.Count == 0)
            {
                text.AppendLine($"  {name}：無法量測");
                continue;
            }
            double Middle(Func<(double Call, double Main, double End), double> value) => At([.. results.Select(value)], 0.5);
            var main = tellsMain ? string.Create(CultureInfo.InvariantCulture, $"，到主程式 {Middle(r => r.Main):F0}") : "";
            text.AppendLine(CultureInfo.InvariantCulture, $"  {name}：呼叫啟動 {Middle(r => r.Call):F0}{main}，到結束 {Middle(r => r.End):F0}；{results.Count} 次正常結束");
        }
        return text.ToString();
    }

    /// <summary>
    /// Null unless the program ended by itself and did not crash. Main is its exit code, which only "--start-only" uses
    /// for a time.
    /// </summary>
    private static (double Call, double Main, double End)? TimeStart(string program, string[] arguments)
    {
        var start = new ProcessStartInfo(program, arguments)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(program)!,
        };
        try
        {
            var at = Stopwatch.GetTimestamp();
            using var process = Process.Start(start)!;
            var call = Stopwatch.GetElapsedTime(at).TotalMilliseconds;
            // Disposing the process does not close these two.
            using var output = process.StandardOutput;
            using var error = process.StandardError;
            // What it writes is read away, so that a full pipe cannot hold it up, and kept nowhere.
            var read = Task.WhenAll(output.BaseStream.CopyToAsync(Stream.Null), error.BaseStream.CopyToAsync(Stream.Null));
            var ended = process.WaitForExit(TimeSpan.FromSeconds(20));
            if (!ended) process.Kill();
            // A moment for what is left in the pipes, and no longer: another program could hold them open. Never throws.
            Task.WaitAny([read], TimeSpan.FromSeconds(1));
            // A crash gives a number far outside this range.
            if (!ended || process.ExitCode is < 0 or > 60_000) return null;
            return (call, process.ExitCode, (process.ExitTime - process.StartTime).TotalMilliseconds);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return null; }
    }

    private static double At(IReadOnlyList<double> times, double part) => times.Order().ElementAt((int)Math.Ceiling(part * times.Count) - 1);

    private static IEnumerable<string> Words()
    {
        string[] words = ["a", "e", "1", "20", "計", "計畫", ".docx", "zz", "報告 1", "s"];
        for (var i = 0; i < Rounds; i++) yield return words[i % words.Length];
    }

    private static string SearchMillion()
    {
        const int count = 1_000_000;
        string[] words = ["會議紀錄", "報告", "合約", "invoice", "budget", "專案計畫", "附件", "draft", "final", "照片"];
        string[] ends = [".docx", ".xlsx", ".pdf", ".png", ".txt"];
        var random = new Random(1);
        var index = new NameIndex("");
        for (var i = 0; i < count; i++) index.Add($"{words[random.Next(10)]}_{words[random.Next(10)]}{random.Next(count)}{ends[random.Next(5)]}", -1);
        var times = new List<double>();
        foreach (var word in Words())
        {
            var start = Stopwatch.GetTimestamp();
            index.Search(new NameFilter(word));
            times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        return $"在 100 萬個虛構檔名中搜尋：{Show(times)}";
    }

    private static string Show(IReadOnlyList<double> times) =>
        string.Create(CultureInfo.InvariantCulture, $"中間值 {At(times, 0.5):F1}，多數 {At(times, 0.95):F1}，最久 {times.Max():F1}");
}

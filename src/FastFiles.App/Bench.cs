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
        var version = typeof(Bench).Assembly.GetName().Version;
        Line($"FastFiles {version?.ToString(3)}，{Environment.OSVersion.VersionString}，{Environment.ProcessorCount} 個處理器核心");
        Line($"單位是毫秒，每項 {Rounds} 次。「多數」是第 95 百分位，也就是 100 次有 95 次比它快。");
        Line($"啟動到看見第一個資料夾：{Timing.FirstFolder ?? 0:F0}");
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
                var all = pane.Go(folder, fresh: true, remember: false);
                while (pane.List.Count == 0 && !all.IsCompleted) await Task.Delay(1);
                await Rendered(pane);
                first.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                await all;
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
            Line($"  篩選，只算比對：{Show(search)}");
            Line($"  篩選，到畫面更新：{Show(drawn)}");

            foreach (var fast in (bool[])[false, true])
            {
                if (pane.List.MaxOffset <= 0) break;
                // Slow is three lines for each picture, like a mouse wheel that turns without a pause.
                var step = fast ? Math.Max(FileList.RowHeight * 20, pane.List.MaxOffset / 300) : FileList.RowHeight * 3;
                var (frames, drawings) = (new List<double>(), new List<double>());
                pane.List.Offset = 0;
                await Rendered(pane);
                var last = Stopwatch.GetTimestamp();
                for (var i = 0; i < 300; i++)
                {
                    pane.List.Offset += step;
                    if (pane.List.Offset >= pane.List.MaxOffset) pane.List.Offset = 0;
                    await Rendered(pane);
                    var now = Stopwatch.GetTimestamp();
                    frames.Add(Stopwatch.GetElapsedTime(last, now).TotalMilliseconds);
                    drawings.Add(pane.List.LastDrawing.TotalMilliseconds);
                    last = now;
                }
                Line($"  {(fast ? "拖動捲軸" : "滾輪捲動")}，每格畫面：{Show(frames)}（其中程式計算：{Show(drawings)}）");
            }
        }
        Line($"");
        Line($"{await Task.Run(SearchMillion)}");
        return text.ToString();
    }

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

    private static string Show(IReadOnlyList<double> times)
    {
        var sorted = times.Order().ToArray();
        double At(double part) => sorted[(int)Math.Ceiling(part * sorted.Length) - 1];
        return string.Create(CultureInfo.InvariantCulture, $"中間值 {At(0.5):F1}，多數 {At(0.95):F1}，最久 {sorted[^1]:F1}");
    }
}

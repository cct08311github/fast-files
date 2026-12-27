using System.Globalization;
using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>FFJ1 records steps, not the original command, failure reason or current state of the disk.</summary>
internal static class JournalText
{
    public static string Time(DateTime? utc) => utc is { Kind: DateTimeKind.Utc } date
        ? date.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture) : "時間不明";

    public static string Step(JournalRow row) => row.Step switch
    {
        JournalStep.Intended when row.RetainsFolder => "準備保留資料夾",
        JournalStep.Intended => "準備操作",
        JournalStep.TempComplete => "暫存檔寫入完成",
        JournalStep.Committed => "目的項目已就位",
        JournalStep.SourceRemoved => "來源已移除",
        JournalStep.Finished when row.RetainsFolder => "資料夾已保留",
        JournalStep.Finished => "操作完成",
        JournalStep.Failed => "操作未完成",
        JournalStep.Retaining => "準備保留資料夾",
        JournalStep.Retained => "資料夾已保留",
        JournalStep.SourceKept => "來源已保留",
        _ => "步驟不明",
    };

    public static string Result(JournalRow row, bool pending) => row.Step switch
    {
        JournalStep.SourceKept when !row.ContentsVerified => "待查。來源已保留，無法確認副本是否已完整核對。",
        JournalStep.Intended or JournalStep.Retaining when pending => "待查。目前僅讀到準備步驟，無法確認是否執行。",
        JournalStep.TempComplete when pending && row.ReplacementPlanned =>
            "待查。目的檔可能已被覆寫。請先核對來源、目的檔和暫存位置，勿直接重做。",
        JournalStep.TempComplete when pending => "待查。暫存檔寫入完成，無法確認是否已放到目的地。",
        JournalStep.Committed or JournalStep.SourceRemoved when pending => "待查。尚未讀到這次操作的結束紀錄。",
        _ when pending => "待查。無法確認這次操作的結果。",
        JournalStep.SourceKept => "副本已完整核對，來源仍保留。",
        JournalStep.Failed => "操作未完成。這份紀錄未記載原因。",
        JournalStep.Retained => "資料夾已另名保留，保留位置見下方。",
        JournalStep.Finished when row.RetainsFolder => "資料夾已另名保留，保留位置見下方。",
        JournalStep.Finished => row.DidReplace ? "操作完成，已取代原有項目。" : "操作完成。",
        JournalStep.Intended or JournalStep.Retaining or JournalStep.TempComplete
            or JournalStep.Committed or JournalStep.SourceRemoved => "這是過程中的步驟，請參照後續紀錄。",
        _ => "待查。無法辨識這個步驟。",
    };

    public static string Summary(JournalRuns page, long number) => page.Problem switch
    {
        JournalProblem.Unavailable when number == 1 && page.Runs.Count == 0 =>
            "無法讀取本機紀錄資料夾。首次使用時可能尚未建立，也可能沒有讀取權限。",
        JournalProblem.LimitReached when page.Runs.Count == 0 => "這一頁沒有紀錄檔，請繼續查看下一頁。",
        JournalProblem.LimitReached => $"本頁有 {page.Runs.Count} 個紀錄檔，後面還有項目。",
        JournalProblem.None when number == 1 && page.Runs.Count == 0 => "目前找不到可列出的操作紀錄檔。",
        JournalProblem.None => $"本頁有 {page.Runs.Count} 個紀錄檔，已到清單末端。",
        _ => "紀錄檔清單讀取不完整，僅列出可辨識的項目。",
    };

    public static string Summary(JournalPage page)
    {
        var text = page.Problem switch
        {
            JournalProblem.Damaged => "紀錄殘缺或損壞，僅顯示可讀部分。結果待查。",
            JournalProblem.Unavailable => "無法繼續讀取。紀錄檔或權限可能已變更，結果待查。",
            JournalProblem.LimitReached => "後面還有步驟，待查項目可能隨下一頁改變。",
            JournalProblem.None when page.Records.Count == 0 && page.Unfinished.Count == 0 && !page.EarlierUnfinished =>
                "這份紀錄尚無操作步驟。",
            JournalProblem.None => "已讀至開啟時的末端。",
            _ => "無法確認紀錄是否完整，結果待查。",
        };
        if (page.Unfinished.Count > 0) text += $" 目前列出 {page.Unfinished.Count} 項待查。";
        if (page.EarlierUnfinished) text += " 前頁另有待查項目，請從首頁逐頁查看。";
        return text;
    }

    // JournalBrowser already returns display strings. Bound the work of laying out even a forged long
    // field and mark omissions explicitly. Never join a name to its purported parent.
    public static string Field(string value, int keep = 512)
    {
        if (value.Length == 0) return "（空白）";
        if (value.Length <= keep * 2) return SafeNames.Shown(value);
        var end = SafeNames.TextBoundary(value, keep);
        var start = SafeNames.TextBoundary(value, value.Length - keep);
        if (start < value.Length - keep) start += StringInfo.GetNextTextElementLength(value.AsSpan(start));
        return SafeNames.Shown(value[..end]) + "…〔省略中段〕…" + SafeNames.Shown(value[start..]);
    }
}

/// <summary>
/// One owner on the window thread. A cursor only advances on a worker, even when seeking the first
/// page again. Hold just two adjacent pages. Never dispose a handle underneath a synchronous read.
/// </summary>
internal sealed class JournalPages<T>(Func<CancellationToken, IEnumerable<T>> open, Func<T, JournalProblem> problem,
    T unavailable, Action<Exception>? report = null) : IAsyncDisposable where T : class
{
    private readonly CancellationTokenSource _stop = new();
    private IEnumerator<T>? _source;
    private Task<T>? _reading;
    private T? _previous, _next;
    private bool _closed;

    public T? Current { get; private set; }
    public long Number { get; private set; }
    public bool CanBack => !_closed && _reading is null && _previous is not null;
    public bool CanNext => !_closed && _reading is null && (_next is not null || Current is null
        || problem(Current) == JournalProblem.LimitReached);

    public bool Back()
    {
        if (!CanBack) return false;
        (_next, Current, _previous) = (Current, _previous, null);
        Number--;
        return true;
    }

    public async Task<bool> Next(bool restart = false)
    {
        if (_closed || _reading is not null || !restart && !CanNext) return false;
        if (!restart && _next is not null)
        {
            (_previous, Current, _next) = (Current, _next, null);
            Number++;
            return true;
        }
        try
        {
            _reading = Task.Run(() => Read(restart, _stop.Token));
            var page = await _reading;
            if (_closed) return false;
            _previous = restart ? null : Current;
            _next = null;
            Current = page;
            Number = restart ? 1 : Number + 1;
            return true;
        }
        catch (OperationCanceledException) when (_closed) { return false; }
        finally { _reading = null; }
    }

    private T Read(bool restart, CancellationToken stop)
    {
        try
        {
            stop.ThrowIfCancellationRequested();
            if (restart) Release();
            _source ??= open(stop).GetEnumerator();
            if (!_source.MoveNext()) throw new InvalidDataException();
            var page = _source.Current;
            stop.ThrowIfCancellationRequested();
            if (problem(page) != JournalProblem.LimitReached) Release();
            return page;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            Release();
            Report(error);
            return unavailable;
        }
    }

    private void Report(Exception error)
    {
        try { report?.Invoke(error); }
        catch (Exception) { } // An unavailable diagnostic report cannot change the result of this read.
    }

    private void Release()
    {
        var source = _source;
        _source = null;
        try { source?.Dispose(); }
        catch (Exception error) { Report(error); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_closed) return;
        _closed = true;
        _stop.Cancel();
        if (_reading is { } reading)
        {
            try { await reading.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        await Task.Run(Release).ConfigureAwait(false);
        _stop.Dispose();
    }
}

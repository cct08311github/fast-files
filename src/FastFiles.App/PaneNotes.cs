using FastFiles.Core;

namespace FastFiles.App;

/// <summary>One pane. A late result cannot replace a newer message, even if the texts happen to match.</summary>
internal sealed class PaneNotes(Action changed)
{
    private Selection? _current;
    internal string? Text { get; private set; }

    internal void Set(string? text)
    {
        _current = null;
        Show(text);
    }

    private void Show(string? text)
    {
        Text = text;
        changed();
    }

    internal Selection Begin(Choice choice)
    {
        var hidden = choice.SaysLeftOut;
        var next = new Selection(this, choice.Items.Length, hidden);
        _current = next;
        if (Text != hidden) Show(hidden);
        return next;
    }

    // A slow close on a share is still part of the operation. It must finish even after cancellation.
    internal async Task WaitForClose(Task closing, Task delay, Func<bool> current, string message)
    {
        Selection? notice = null;
        try
        {
            if (await Task.WhenAny(closing, delay) != closing && !closing.IsCompleted
                && current() && Text is null && _current is null)
            {
                _current = notice = new Selection(this, 0, null);
                Show(message);
            }
        }
        finally
        {
            try { await closing; }
            finally { notice?.Finish(null); }
        }
    }

    // Never keep the selection or names alive while the menu, clipboard or another program has control.
    internal sealed class Selection(PaneNotes pane, int count, string? hidden) : IDisposable
    {
        private string? _excluded;
        private string? Omitted => _excluded is null ? hidden : hidden + _excluded;

        internal void Drag(int included)
        {
            var lost = count - included;
            Report(lost > 0 ? $"有 {lost:N0} 個項目的名稱不能交給其他程式，沒有放進拖曳。" : null);
        }

        internal void Menu(int included)
        {
            var left = count - included;
            Report(left > 0 ? $"有 {left:N0} 個項目的名稱會被 Windows 當成另一個檔案，沒有放進右鍵選單。" : null);
        }

        private void Report(string? excluded)
        {
            if (pane._current != this) return;
            _excluded = excluded;
            var text = Omitted;
            if (pane.Text != text) pane.Show(text);
        }

        internal void Copied() => Finish($"已複製 {count:N0} 個名稱到剪貼簿。");

        internal void Finish(string? result)
        {
            if (pane._current == this) pane.Set(string.IsNullOrEmpty(result) ? Omitted : result + Omitted);
        }

        // A drag can end without a result. Retire its right to report without clearing a warning.
        public void Dispose()
        {
            if (pane._current == this) pane._current = null;
        }
    }
}

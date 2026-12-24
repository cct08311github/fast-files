using Avalonia.Controls;
using Avalonia.Input.Platform;

namespace FastFiles.App;

/// <summary>The one way text leaves for the clipboard, so that checks can put a stand-in here.</summary>
internal interface IClipboardText
{
    Task Set(string text);
}

/// <summary>The clipboard of the computer, as the window knows it.</summary>
internal sealed class WindowClipboard(TopLevel window) : IClipboardText
{
    public Task Set(string text) => window.Clipboard?.SetTextAsync(text) ?? Task.FromException(new InvalidOperationException());
}

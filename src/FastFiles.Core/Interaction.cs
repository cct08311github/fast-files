namespace FastFiles.Core;

/// <summary>Tells a drag from a press that shook: it counts from a few units away, with the button held.</summary>
public struct DragStart
{
    public const double Distance = 6;
    private double _x, _y;
    private bool _armed, _going;

    public void Down(double x, double y) => (_x, _y, _armed, _going) = (x, y, true, false);

    public void Cancel() => _armed = _going = false;

    /// <summary>True while dragging. A button that is no longer down ends it: its release was never seen.</summary>
    public bool Move(double x, double y, bool buttonDown)
    {
        if (!buttonDown) Cancel();
        else if (_armed && (Math.Abs(x - _x) >= Distance || Math.Abs(y - _y) >= Distance)) _going = true;
        return _going;
    }
}

/// <summary>
/// What a press on a row was about, taken down at that moment: the list can be sorted or read again, and the folder
/// left, before the pointer moves or the button is let go.
/// </summary>
public sealed record Press<TSource>(TSource Source, string Folder, Lazy<Choice> Chosen, bool Right);

public sealed class PressTracker<TSource>
{
    private Press<TSource>? _press;
    private DragStart _drag;

    public Press<TSource>? Pressed => _press;

    /// <summary>The second press of a double click starts no drag: the first one may already have changed the folder.</summary>
    public void Down(Press<TSource>? press, double x, double y, int clickCount, bool marking = false)
    {
        _press = press is { Right: false } && (clickCount > 1 || marking) ? null : press;
        _drag.Down(x, y);
    }

    public void Cancel()
    {
        _press = null;
        _drag.Cancel();
    }

    /// <summary>The press to drag, once; null while there is nothing to drag.</summary>
    public Press<TSource>? Move(double x, double y, bool leftDown, string folderNow)
    {
        if (_press is not { Right: false } press) return null;
        if (!leftDown) Cancel();
        else if (_drag.Move(x, y, true))
        {
            Cancel();
            if (press.Folder == folderNow) return press;
        }
        return null;
    }

    /// <summary>The press to open a menu for, when the right button is let go in the folder where it was pressed.</summary>
    public Press<TSource>? Release(bool right, string folderNow)
    {
        var press = _press;
        Cancel();
        return right && press is { Right: true } && press.Folder == folderNow ? press : null;
    }
}

/// <summary>
/// One press of a key does one thing, also when the box or dialog that got the press is gone before the key is let go.
/// </summary>
public sealed class HeldKey
{
    private bool _held, _repeat;
    private object? _counted;

    /// <summary>
    /// True when the key was down already, so that this is a repeat. One event is one press, however many windows it
    /// passes: it goes through the window of a drop-down and the window behind it.
    /// </summary>
    public bool Down(object press)
    {
        if (!ReferenceEquals(press, _counted)) (_counted, _repeat, _held) = (press, _held, true);
        return _repeat;
    }

    // A key may have been pressed or released while another application had the keyboard.
    public void OnActivation(bool down) => (_held, _counted) = (down, null);
    public void Up() => OnActivation(false);
}

/// <summary>
/// Where the cursor goes when a list changes, and whether a command may act on it: not while it cannot be seen, and not
/// at once after what it stood on went away, because the neighbour that moved in was never chosen.
/// </summary>
public sealed class CursorGuard
{
    private bool _lost;
    internal bool Lost => _lost;

    /// <summary>The list changed by itself, not by a key or the mouse.</summary>
    public void Reread(bool itemGone, int marksBefore, int marksAfter)
    {
        if (itemGone || marksBefore > 0 && marksAfter == 0) _lost = true;
    }

    /// <summary>The user chose where the cursor is.</summary>
    public void Chosen() => _lost = false;

    /// <summary>Whether the next command only shows the cursor. Asked once: the second time it acts.</summary>
    public bool ShowFirst(bool seen, out bool lost)
    {
        lost = _lost;
        _lost = false;
        return lost || !seen;
    }

    /// <summary>A reading that ends starts at the top of a new folder, unless the user or a caller says otherwise.</summary>
    public static bool StartsAtTop(bool untouched, string? wanted, bool newFolder) => untouched && wanted is null && newFolder;

    /// <summary>The row when the wanted name is not there: the first for a new start, else the same row as before.</summary>
    public static int Row(int oldRow, int rows, int parents, bool top, bool filtering, bool filtered) =>
        filtering && filtered && rows > parents ? parents : top || filtering ? 0 : Math.Clamp(oldRow, 0, Math.Max(0, rows - 1));
}

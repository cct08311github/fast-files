using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace FastFiles.App;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct DropPoint(int X, int Y);

// Native IDropTarget. The IDataObject pointers belong to the caller for the duration of each method only.
[GeneratedComInterface(Options = ComInterfaceOptions.ManagedObjectWrapper)]
[Guid("00000122-0000-0000-C000-000000000046")]
internal unsafe partial interface IExplorerTarget
{
    [PreserveSig] int DragEnter(nint data, uint keys, DropPoint point, uint* effect);
    [PreserveSig] int DragOver(uint keys, DropPoint point, uint* effect);
    [PreserveSig] int DragLeave();
    [PreserveSig] int Drop(nint data, uint keys, DropPoint point, uint* effect);
}

/// <summary>The pane and listing seen on entry. Never retain an interface pointer or a path from the source.</summary>
/// <remarks>Ended is told once, after any review and once the target's own work of that call is over, but still before the
/// call returns to the source, so it must only do a little and never wait.</remarks>
internal sealed record DropVisit(Func<DropPoint, bool> Current, Action<byte[]?> Review, Action? Ended = null);

[GeneratedComClass]
internal sealed unsafe partial class ExplorerTarget : IExplorerTarget
{
    private const int Ok = 0, Fail = unchecked((int)0x80004005), Missing = unchecked((int)0x80004003);
    private const uint Copy = 1, Left = 1, Control = 8;

    private readonly TimeProvider _clock;
    private Func<nint, byte[]?>? _read;
    private readonly int _thread = Environment.CurrentManagedThreadId;
    private Func<DropVisit?>? _begin;
    private Action<Exception>? _report;
    private DropVisit? _visit;
    private readonly Action<Exception> _failedEnd;
    private Action? _ended;
    private int _wrongThread;
    private bool _inside, _interrupted, _offered;

    internal ExplorerTarget(Func<DropVisit?> begin, Action<Exception> report, Func<nint, byte[]?> read, TimeProvider? clock = null)
    {
        _begin = begin;
        _report = _failedEnd = report;
        _read = read;
        _clock = clock ?? TimeProvider.System;
    }

    // Detach before revoking. Even an outstanding reference held by another process is now inert.
    internal void Retire()
    {
        _begin = null;
        _report = null;
        _read = null;
        Clear();
        _interrupted = true;
        if (!_inside) TellEnded();
    }

    private void Clear()
    {
        _ended += _visit?.Ended;
        _visit = null;
        _offered = false;
    }

    // Only while no call is inside: whoever is told may call back in.
    private void TellEnded()
    {
        var ended = _ended;
        _ended = null;
        if (ended is null) return;
        foreach (var one in Delegate.EnumerateInvocationList(ended))
        {
            try { one(); }
            catch (Exception error)
            {
                try { _failedEnd(error); }
                catch (Exception) { }
            }
        }
    }

    private bool Current(DropVisit visit, DropPoint point) =>
        !_interrupted && Volatile.Read(ref _wrongThread) == 0 && visit.Current(point)
        && !_interrupted && Volatile.Read(ref _wrongThread) == 0;

    private enum Stage { Enter, Over, Leave, Drop }

    public int DragEnter(nint data, uint keys, DropPoint point, uint* effect) => Handle(Stage.Enter, data, keys, point, effect);
    public int DragOver(uint keys, DropPoint point, uint* effect) => Handle(Stage.Over, 0, keys, point, effect);
    public int DragLeave() => Handle(Stage.Leave, 0, 0, default, null);
    public int Drop(nint data, uint keys, DropPoint point, uint* effect) => Handle(Stage.Drop, data, keys, point, effect);

    private int Handle(Stage stage, nint data, uint keys, DropPoint point, uint* effect)
    {
        var allowed = effect == null ? 0u : *effect;
        if (effect != null) *effect = 0;
        if (_thread != Environment.CurrentManagedThreadId)
        {
            Interlocked.Exchange(ref _wrongThread, 1);
            return Fail;
        }
        if (Interlocked.Exchange(ref _wrongThread, 0) != 0) Clear();
        if (_inside)
        {
            _interrupted = true;
            Clear();
            return Fail;
        }
        // A new entry ends the earlier visit before the next one begins.
        if (stage == Stage.Enter)
        {
            Clear();
            TellEnded();
        }
        _inside = true;
        _interrupted = false;
        try
        {
            if (stage == Stage.Leave) { Clear(); return Ok; }
            if (effect == null || data == 0 && stage is Stage.Enter or Stage.Drop) { Clear(); return Missing; }
            if (_begin is null) return Ok;
            if (stage == Stage.Enter)
            {
                Clear();
                if ((allowed & Copy) == 0) return Ok;
                _visit = _begin();
            }
            // No COM calls or file system work on hover. A change of view invalidates the entire visit.
            if (_visit is not { } visit || !Current(visit, point))
            {
                Clear();
                return Ok;
            }
            var copy = (allowed & Copy) != 0 && (keys & ~(Left | Control)) == 0;
            if (stage != Stage.Drop)
            {
                _offered = copy;
                if (copy) *effect = Copy;
                return Ok;
            }

            var receive = _offered && copy;
            Clear();
            // A drop only requests a review. Never tell a source that a move or a copy has completed.
            if (receive && _read is { } read)
            {
                // Read synchronously while the pointer is borrowed. A provider can pump messages in this call.
                // The age check rejects a late result. It cannot interrupt a stalled provider.
                var start = _clock.GetTimestamp();
                var bytes = read(data);
                if (Current(visit, point))
                    visit.Review(_clock.GetElapsedTime(start) <= TimeSpan.FromSeconds(2) ? bytes : null);
            }
            return Ok;
        }
        catch (Exception error)
        {
            Clear();
            try { _report?.Invoke(error); }
            catch (Exception) { }
            return Fail;
        }
        finally
        {
            _inside = false;
            TellEnded();
        }
    }
}

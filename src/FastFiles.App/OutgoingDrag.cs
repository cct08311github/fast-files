namespace FastFiles.App;

/// <summary>Owned by the window thread. Storage providers can answer after a press has been cancelled.</summary>
internal sealed class OutgoingDrag<T>(Action releaseFailed) where T : class, IDisposable
{
    private Attempt? _active;
    internal bool Busy => _active is not null;

    internal Attempt? Begin(int visit)
    {
        if (Busy) return null;
        return _active = new Attempt(this, visit);
    }

    internal void Cancel()
    {
        // The platform itself releases pointer capture at the start of a drag.
        if (_active is { Started: false } pending) pending.Dispose();
    }

    private void Release(T item)
    {
        try { item.Dispose(); }
        catch (Exception) { releaseFailed(); }
    }

    internal sealed class Attempt(OutgoingDrag<T> owner, int visit) : IDisposable
    {
        private readonly List<T> _items = [];
        internal IReadOnlyList<T> Items => _items;
        internal bool Current => owner._active == this;
        internal bool Started { get; private set; }

        internal bool CurrentAt(int now, bool hidden, bool closed) =>
            Current && visit == now && !hidden && !closed;

        internal bool Received(T? item)
        {
            if (!Current || Started)
            {
                if (item is not null) owner.Release(item);
                return false;
            }
            if (item is not null) _items.Add(item);
            return true;
        }

        internal bool Start()
        {
            if (!Current || Started || _items.Count == 0) return false;
            Started = true;
            return true;
        }

        public void Dispose()
        {
            if (!Current) return;
            // Detach first. A provider may re-enter the window while releasing an item.
            owner._active = null;
            foreach (var item in _items) owner.Release(item);
            _items.Clear();
        }
    }
}

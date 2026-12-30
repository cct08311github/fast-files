namespace FastFiles.App;

// One button. A direct invocation has no press. A release clears only the input that started it.
internal sealed class RowPress<T> where T : class
{
    private sealed record Press(T? Row, int? PointerId = null);
    private Press? _pointer, _space;

    internal void PointerDown(T? row, int id) => _pointer ??= new(row, id);
    internal void PointerEnded(int id)
    {
        if (_pointer?.PointerId == id) _pointer = null;
    }

    internal void SpaceDown(T? row) => _space ??= new(row);
    internal void SpaceEnded() => _space = null;

    internal bool Matches(T? row) => row is not null
        && (_pointer is null || ReferenceEquals(row, _pointer.Row))
        && (_space is null || ReferenceEquals(row, _space.Row));
}

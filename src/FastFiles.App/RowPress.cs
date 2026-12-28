namespace FastFiles.App;

// One button. A direct invocation has no press. Losing capture or focus clears only that input.
internal sealed class RowPress<T> where T : class
{
    private sealed record Press(T? Row);
    private Press? _pointer, _space;

    internal void PointerDown(T? row) => _pointer ??= new(row);
    internal void PointerLost() => _pointer = null;
    internal void SpaceDown(T? row) => _space ??= new(row);
    internal void SpaceEnded() => _space = null;

    internal bool Matches(T? row) => row is not null
        && (_pointer is null || ReferenceEquals(row, _pointer.Row))
        && (_space is null || ReferenceEquals(row, _space.Row));
}

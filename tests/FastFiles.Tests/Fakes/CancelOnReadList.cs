namespace FastFiles.Tests.Fakes;

internal sealed class CancelOnReadList<T>(IReadOnlyList<T> entries, CancellationTokenSource stop) : IReadOnlyList<T>
{
    public int Reads { get; private set; }
    public int Count => entries.Count;
    public T this[int index]
    {
        get
        {
            Reads++;
            stop.Cancel();
            return entries[index];
        }
    }

    public IEnumerator<T> GetEnumerator()
    {
        for (var i = 0; i < Count; i++) yield return this[i];
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

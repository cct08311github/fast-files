namespace FastFiles.Core.Operations;

/// <summary>A journal that lives only as long as the program. The one on the disk comes later.</summary>
public sealed class MemoryJournal : IOperationJournal
{
    private readonly List<JournalRecord> _records = [];

    public IReadOnlyList<JournalRecord> Records => _records;

    public void Write(JournalRecord record) => _records.Add(record);
}

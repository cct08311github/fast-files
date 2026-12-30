using System.Buffers.Binary;
using System.Text;
using FastFiles.Core.Operations;
using FastFiles.Tests.Facts;
using Xunit;

namespace FastFiles.Tests;

public sealed class JournalBrowserTests : IDisposable
{
    private readonly Sandbox _box = Sandbox.Create();
    private readonly string _folder;

    public JournalBrowserTests() => _folder = FileJournalTests.CreateSettings(_box.Root);
    public void Dispose() => _box.Dispose();

    private static JournalRecord Intent()
    {
        var stamp = new ItemStamp(new(1, 2), 11, 12, 13, FileAttributes.Normal, 0, 1);
        return new(Guid.NewGuid(), 0, JournalStep.Intended, DateTime.UtcNow,
            new(@"C:\from", new(1, 3)), new(@"D:\into", new(4, 5)), "a.txt", "b.txt", null,
            stamp, null, null, false, false) { Attempt = Guid.NewGuid() };
    }

    [Fact]
    public void APreparedReplacementMayAlreadyHaveTakenEffectWhenConfirmationIsMissing()
    {
        using var journal = new FileJournal(_box.Root);
        var first = Intent();
        var record = first with { Replaced = first.Source with { Id = new(4, 8) }, TempName = "sprout.tmp" };
        journal.Write(record);
        journal.Write(record with { Step = JournalStep.TempComplete, Result = first.Source with { Id = new(4, 9) } });
        var page = Assert.Single(JournalBrowser.ReadPages(_box.Root, journal.Id));
        var pending = Assert.Single(page.Unfinished);
        Assert.True(pending.ReplacementPlanned);
        Assert.False(pending.DidReplace);
        Assert.Equal(JournalStep.TempComplete, pending.Step);
        Assert.Equal("sprout.tmp", pending.TempName);
    }

    [Fact]
    public void APreparedNewCopyDoesNotWarnAboutReplacement()
    {
        using var journal = new FileJournal(_box.Root);
        var record = Intent() with { TempName = "sprout.tmp" };
        journal.Write(record);
        journal.Write(record with { Step = JournalStep.TempComplete, Result = record.Source with { Id = new(4, 9) } });
        var pending = Assert.Single(Assert.Single(JournalBrowser.ReadPages(_box.Root, journal.Id)).Unfinished);
        Assert.False(pending.ReplacementPlanned);
        Assert.False(pending.DidReplace);
        Assert.Equal(JournalStep.TempComplete, pending.Step);
    }

    [Fact]
    public void ThePublicReaderTakesNoPathsAndReturnsNoOperationObjects()
    {
        var readers = typeof(JournalBrowser).GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
        Assert.Equal(2, readers.Length);
        Assert.All(readers, reader => Assert.All(reader.GetParameters(), parameter =>
            Assert.True(parameter.ParameterType == typeof(Guid) || parameter.ParameterType == typeof(CancellationToken))));
        Assert.All(typeof(JournalRow).GetProperties(), property =>
            Assert.True(property.PropertyType == typeof(string) || property.PropertyType == typeof(Guid)
                || property.PropertyType == typeof(int) || property.PropertyType == typeof(DateTime)
                || property.PropertyType == typeof(JournalStep) || property.PropertyType == typeof(bool)));
    }

    [Fact]
    public void ListsOnlyCanonicalNamesWithoutFollowingLinksOrExaminingTheirContents()
    {
        using var journal = new FileJournal(_box.Root);
        journal.Write(Intent());
        var bogus = Guid.NewGuid();
        var suspect = _box.File(_folder, $"operations-{bogus:N}.ffj", "short");
        var other = Guid.NewGuid();
        foreach (var name in new[] { "settings.txt", "state.txt", "error-001.log", $"operations-{other:D}.ffj",
                 $"operations-{other:N}.ffj.bak", $"operations-{Guid.Empty:N}.ffj", $"Operations-{other:N}.ffj",
                 "operations-ABCDEFABCDEFABCDEFABCDEFABCDEFAB.ffj", $"xoperations-{other:N}.ffj" })
            _box.File(_folder, name);
        Directory.CreateDirectory(Path.Combine(_folder, $"operations-{Guid.NewGuid():N}.ffj"));
        var before = Directory.GetFileSystemEntries(_folder).Order(StringComparer.Ordinal).ToArray();
        var page = Assert.Single(JournalBrowser.Runs(_box.Root));
        Assert.Equal(JournalProblem.None, page.Problem);
        Assert.Equal(new[] { journal.Id, bogus }.Order(), page.Runs.Select(run => run.Id).Order());
        Assert.All(page.Runs, run => Assert.Equal(DateTimeKind.Utc, run.ModifiedUtc?.Kind));
        Assert.Equal(JournalProblem.Damaged, Assert.Single(JournalBrowser.ReadPages(_box.Root, bogus)).Problem);
        Assert.Equal(before, Directory.GetFileSystemEntries(_folder).Order(StringComparer.Ordinal));
        Assert.Equal("short", File.ReadAllText(suspect));
    }

    [Fact]
    public void ALinkWithTheNameOfARunIsNeitherListedNorRead()
    {
        using var journal = new FileJournal(_box.Root);
        journal.Write(Intent());
        var suspect = _box.File(_folder, "other.txt", "short");
        var link = Guid.NewGuid();
        Links.File(Path.Combine(_folder, $"operations-{link:N}.ffj"), suspect);
        var page = Assert.Single(JournalBrowser.Runs(_box.Root));
        Assert.Equal(journal.Id, Assert.Single(page.Runs).Id);
        Assert.Equal(JournalProblem.Unavailable, Assert.Single(JournalBrowser.ReadPages(_box.Root, link)).Problem);
        Assert.Equal("short", File.ReadAllText(suspect));
    }

    [Fact]
    public void DirectoryMetadataIsBoundedAndNeverTurnsARejectedObjectIntoARun()
    {
        var id = Guid.NewGuid();
        var name = Encoding.Unicode.GetBytes($"operations-{id:N}.ffj");
        var entry = new byte[68 + name.Length];
        name.CopyTo(entry, 68);
        BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(60), name.Length);
        var now = DateTime.UtcNow;
        BinaryPrimitives.WriteInt64LittleEndian(entry.AsSpan(24), now.ToFileTimeUtc());
        Assert.Equal(new JournalRun(id, now), JournalBrowser.FromEntry(entry, out var next));
        Assert.Equal(0, next);
        BinaryPrimitives.WriteInt64LittleEndian(entry.AsSpan(24), long.MaxValue);
        Assert.Null(JournalBrowser.FromEntry(entry, out _)!.ModifiedUtc);
        foreach (var attributes in new[] { FileAttributes.Offline, FileAttributes.ReparsePoint, FileAttributes.Directory,
                     FileAttributes.Device, (FileAttributes)0x0004_0000, (FileAttributes)0x0040_0000 })
        {
            BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(56), (int)attributes);
            Assert.Null(JournalBrowser.FromEntry(entry, out _));
        }
        BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(56), 0);
        for (var size = 0; size < entry.Length; size++)
            Assert.Throws<InvalidDataException>(() => JournalBrowser.FromEntry(entry.AsSpan(0, size), out _));
        foreach (var offset in new[] { -1, 1, 8, 72, 168, int.MaxValue })
        {
            BinaryPrimitives.WriteInt32LittleEndian(entry, offset);
            Assert.Throws<InvalidDataException>(() => JournalBrowser.FromEntry(entry, out _));
        }
    }

    [Fact]
    public void ARedirectedSettingsFolderIsNotAHistorySource()
    {
        using var journal = new FileJournal(_box.Root);
        var other = _box.Folder("elsewhere");
        Links.Folder(Path.Combine(other, "FastFiles"), _folder);
        var page = Assert.Single(JournalBrowser.Runs(other));
        Assert.Equal(JournalProblem.Unavailable, page.Problem);
        Assert.Empty(page.Runs);
        Assert.Equal(JournalProblem.Unavailable, Assert.Single(JournalBrowser.ReadPages(other, journal.Id)).Problem);
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative")]
    [InlineData(@"\\server\share")]
    [InlineData("//server/share")]
    public void InvalidLocationsAreUnavailable(string folder)
    {
        Assert.Equal(JournalProblem.Unavailable, Assert.Single(JournalBrowser.Runs(folder)).Problem);
        Assert.Equal(JournalProblem.Unavailable, Assert.Single(JournalBrowser.ReadPages(folder, Guid.NewGuid())).Problem);
    }

    [Fact]
    public void MissingOrMisnamedRunsCannotBeRecreatedOrSubstituted()
    {
        var empty = _box.Folder("missing");
        Assert.Equal(JournalProblem.Unavailable, Assert.Single(JournalBrowser.Runs(empty)).Problem);
        Assert.False(Directory.Exists(Path.Combine(empty, "FastFiles")));
        Guid original;
        using (var file = new FileJournal(_box.Root))
        {
            original = file.Id;
            file.Write(Intent());
        }
        var other = Guid.NewGuid();
        File.Move(Assert.Single(Directory.GetFiles(_folder)), Path.Combine(_folder, $"operations-{other:N}.ffj"));
        Assert.Equal(JournalProblem.Unavailable, Assert.Single(JournalBrowser.ReadPages(_box.Root, original)).Problem);
        var wrong = Assert.Single(JournalBrowser.ReadPages(_box.Root, other));
        Assert.Equal(JournalProblem.Damaged, wrong.Problem);
        Assert.Empty(wrong.Records);
        Assert.Equal(JournalProblem.Unavailable, Assert.Single(JournalBrowser.ReadPages(_box.Root, Guid.Empty)).Problem);
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Fact]
    public void ScanWorkIsBoundedEvenWithoutMatchesAndCanBeCancelledBetweenPages()
    {
        for (var i = 0; i < JournalBrowser.ScanLimit + 1; i++) _box.File(_folder, $"note-{i}");
        using var stop = new CancellationTokenSource();
        using var pages = JournalBrowser.Runs(_box.Root, stop.Token).GetEnumerator();
        Assert.True(pages.MoveNext());
        Assert.Equal(JournalProblem.LimitReached, pages.Current.Problem);
        Assert.Empty(pages.Current.Runs);
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => pages.MoveNext());
        Assert.Throws<OperationCanceledException>(() => JournalBrowser.Runs(_box.Root, stop.Token).First());
        Assert.Throws<OperationCanceledException>(() => JournalBrowser.ReadPages(_box.Root, Guid.NewGuid(), stop.Token).First());
    }

    [Fact]
    public void FilenamesAndFoldersAreShownSeparatelyWithoutFollowingOrRepairingThem()
    {
        var entry = Intent() with
        {
            SourceFolder = new("\\\\server\\share\\\r", default), SourceName = "..\\a\u202E.cmd",
            TargetFolder = new("D:\\top\n", default), TargetName = "\0b\ud800.txt",
            TempName = "🌱\t\udfff", RetainsFolder = true
        };
        using var file = new FileJournal(_box.Root);
        file.Write(entry);
        var page = Assert.Single(JournalBrowser.ReadPages(_box.Root, file.Id));
        var row = Assert.Single(page.Records);
        Assert.Equal(row, Assert.Single(page.Unfinished));
        Assert.Equal((entry.Utc, entry.Step, entry.Operation, entry.Number, entry.Attempt),
            (row.Utc, row.Step, row.Operation, row.Number, row.Attempt));
        Assert.True(row.RetainsFolder);
        Assert.Equal(@"\\server\share\□", row.SourceFolder);
        Assert.Equal(@"..\a□.cmd", row.SourceName);
        Assert.Equal(@"D:\top□", row.TargetFolder);
        Assert.Equal("□b□.txt", row.TargetName);
        Assert.Equal("🌱□□", row.TempName);
        Assert.Equal(entry, Assert.Single(FileJournal.Read(_box.Root, file.Id).Records));
    }

    [Fact]
    public void ATruncatedEndKeepsBothTheValidPrefixAndItsPendingAttempt()
    {
        var entry = Intent();
        Guid id;
        using (var file = new FileJournal(_box.Root))
        {
            id = file.Id;
            file.Write(entry);
            file.Write(entry with { Step = JournalStep.Finished });
        }
        var path = Assert.Single(Directory.GetFiles(_folder));
        using (var file = File.OpenWrite(path)) file.SetLength(file.Length - 1);
        var bytes = File.ReadAllBytes(path);
        var page = Assert.Single(JournalBrowser.ReadPages(_box.Root, id));
        Assert.Equal(JournalProblem.Damaged, page.Problem);
        Assert.Equal(JournalStep.Intended, Assert.Single(page.Records).Step);
        Assert.Equal(entry.Attempt, Assert.Single(page.Unfinished).Attempt);
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyAnExplicitlyVerifiedKeptSourceClosesItsOwnAttemptAcrossPages(bool verified)
    {
        using var file = new FileJournal(_box.Root);
        var entry = Intent();
        var another = entry with { Attempt = Guid.NewGuid() };
        file.Write(entry);
        file.Write(another);
        for (var i = 2; i < JournalBrowser.PageSize; i++) file.Write(another with { Step = JournalStep.TempComplete });
        file.Write(another with { Step = JournalStep.SourceKept, Result = entry.Source, ContentsVerified = verified });
        using var stop = new CancellationTokenSource();
        using var pages = JournalBrowser.ReadPages(_box.Root, file.Id, stop.Token).GetEnumerator();
        Assert.True(pages.MoveNext());
        Assert.Equal(JournalProblem.LimitReached, pages.Current.Problem);
        Assert.Equal(JournalBrowser.PageSize, pages.Current.Records.Count);
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => pages.MoveNext());
        var last = JournalBrowser.ReadPages(_box.Root, file.Id).Last();
        Assert.Equal(JournalProblem.None, last.Problem);
        Assert.False(last.EarlierUnfinished);
        Assert.Equal(verified, Assert.Single(last.Records).ContentsVerified);
        Assert.Contains(last.Unfinished, row => row.Attempt == entry.Attempt);
        Assert.Equal(!verified, last.Unfinished.Any(row => row.Attempt == another.Attempt));
    }

    [Fact]
    public void LargeRecordsBreakAtAFrameBoundaryAndLaterWritesRequireAFreshView()
    {
        using var file = new FileJournal(_box.Root);
        var longText = new string('a', 32_767);
        var intent = Intent() with
        {
            SourceFolder = new(longText, default), TargetFolder = new(longText, default),
            SourceName = longText, TargetName = longText, TempName = longText
        };
        foreach (var step in new[] { JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed, JournalStep.SourceRemoved })
            file.Write(intent with { Step = step });
        using var pages = JournalBrowser.ReadPages(_box.Root, file.Id).GetEnumerator();
        Assert.True(pages.MoveNext());
        Assert.Equal(JournalProblem.LimitReached, pages.Current.Problem);
        Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed],
            pages.Current.Records.Select(row => row.Step));
        file.Write(intent with { Step = JournalStep.Finished });
        Assert.True(pages.MoveNext());
        Assert.Equal(JournalProblem.None, pages.Current.Problem);
        Assert.Equal(JournalStep.SourceRemoved, Assert.Single(pages.Current.Records).Step);
        Assert.Equal(JournalStep.SourceRemoved, Assert.Single(pages.Current.Unfinished).Step);
        Assert.False(pages.MoveNext());
        Assert.Empty(JournalBrowser.ReadPages(_box.Root, file.Id).Last().Unfinished);
    }

    [Fact]
    public void PendingTextCarriedIntoTheNextPageHasItsOwnByteLimit()
    {
        using var file = new FileJournal(_box.Root);
        var longText = new string('x', 32_767);
        for (var i = 0; i < 9; i++)
        {
            var row = Intent() with
            {
                SourceFolder = new(longText, default), TargetFolder = new(longText, default),
                SourceName = longText, TargetName = longText, TempName = longText
            };
            file.Write(row);
        }
        var pages = JournalBrowser.ReadPages(_box.Root, file.Id).ToArray();
        Assert.Equal(3, pages.Length);
        Assert.All(pages, page => Assert.Equal(3, page.Records.Count));
        Assert.Equal([3, 6, 6], pages.Select(page => page.Unfinished.Count));
        Assert.False(pages[1].EarlierUnfinished);
        Assert.True(pages[2].EarlierUnfinished);
        Assert.Equal(pages[1].Records.Concat(pages[2].Records), pages[2].Unfinished);
    }

    [Fact]
    public void DroppedPendingContextMustRemainVisibleEvenIfAllLaterRowsLookFinished()
    {
        using var file = new FileJournal(_box.Root);
        var entries = Enumerable.Range(0, JournalBrowser.PageSize * 2).Select(_ => Intent()).ToArray();
        foreach (var entry in entries) file.Write(entry);
        foreach (var entry in entries.Skip(JournalBrowser.PageSize)) file.Write(entry with { Step = JournalStep.Finished });
        var pages = JournalBrowser.ReadPages(_box.Root, file.Id).ToArray();
        Assert.Equal(3, pages.Length);
        Assert.Equal(entries.Length, pages[1].Unfinished.Count);
        Assert.Empty(pages[2].Unfinished);
        Assert.True(pages[2].EarlierUnfinished);
        Assert.Equal(JournalProblem.None, pages[2].Problem);
    }
}

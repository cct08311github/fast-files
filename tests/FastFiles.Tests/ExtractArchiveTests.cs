using System.Text;
using FastFiles.App;
using FastFiles.Core;
using FastFiles.Core.Archives;
using FastFiles.Core.Operations;
using FastFiles.Tests.Archives;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class ExtractArchiveTests
{
    private const string Out = ExtractRig.Out, Stream = ExtractRig.Stream;

    private static ZipBytes Zip(params string[] names)
    {
        var zip = new ZipBytes();
        foreach (var name in names) zip.Add(name, name.EndsWith('/') ? "" : "content of " + name);
        return zip;
    }

    [Theory]
    [InlineData(false, false, Reason.SourceChanged)]
    [InlineData(false, true, Reason.NoValidTime)]
    [InlineData(true, false, Reason.None)]
    public void CheckListedCreationTimeWhenOpeningTheArchive(bool missing, bool invalid, Reason expected)
    {
        var rig = new ExtractRig(Zip("one.txt"));
        if (missing) rig.Zip.Created = 0;
        var choice = rig.Disk.Choose(ExtractRig.In, rig.Zip.Name);
        rig.Zip.Created = invalid ? 0 : rig.Disk.Now();
        rig.Remember();
        var opened = rig.Engine().OpenArchive(choice, default);
        using (opened.Archive)
        {
            Assert.Equal(expected, opened.Reason);
            Assert.Equal(missing, opened.Archive is not null);
        }
        rig.Kept();
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    private static string[] Tree(FakeFiles.Node folder)
    {
        var all = new List<string>();
        Walk(folder, "");
        return [.. all.Order(StringComparer.Ordinal)];
        void Walk(FakeFiles.Node at, string path)
        {
            foreach (var child in at.Children)
            {
                all.Add(path + child.Name + (child.IsFolder ? "\\" : ""));
                Walk(child, path + child.Name + '\\');
            }
        }
    }

    private static ZipNode Node(ZipContents contents, string path) =>
        path.Split('/').Aggregate(contents.Root, (at, name) => at.Children.Single(c => c.Name == name));

    private static ExtractPlan Plan(ExtractRig rig, FileOperations engine, HeldArchive archive, params string[] selected)
    {
        var contents = ExtractRig.Contents(archive);
        return engine.PrepareExtract(archive, contents,
            selected.Length == 0 ? null : [.. selected.Select(p => Node(contents, p))], Out, default);
    }

    [Fact]
    public void OneFolderAtTheTopBecomesTheNewFolder()
    {
        var rig = new ExtractRig(Zip("top/", "top/a.txt", "top/sub/b.txt"));
        var result = rig.Extract();
        Assert.Equal(ExtractOutcome.Complete, result.Outcome);
        Assert.Equal(Out + @"\top", result.Location);
        Assert.Equal(["a.txt", @"sub\", @"sub\b.txt"], Tree(rig.Made!));
        Assert.Equal((2, 2 * "content of top/".Length + "a.txt".Length + "sub/b.txt".Length), (result.Files, result.Bytes));
    }

    [Fact]
    public void OneFileAtTheTopGetsAFolderNamedAfterTheArchive()
    {
        var rig = new ExtractRig(Zip("only.txt"), "report.v2.zip");
        var result = rig.Extract();
        Assert.Equal(Out + @"\report.v2", result.Location);
        Assert.Equal(["only.txt"], Tree(rig.Made!));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void EmptyFilesGetTheirTimeAndTheArchivesMarkEvenWithoutAWrite(bool deflated, bool marked)
    {
        var zip = new ZipBytes();
        var entry = zip.Add("empty.txt", method: deflated ? (ushort)8 : (ushort)0);
        (entry.DosDate, entry.DosTime) = (0x5821, 0x6000);
        var rig = new ExtractRig(zip, mark: marked ? ExtractRig.Mark : null);
        long modified;
        using (var held = Assert.IsType<HeldArchive>(rig.Open(rig.Engine()).Archive))
            modified = Assert.Single(held.Reader.Entries).ModifiedUtc;
        Assert.NotEqual(0, modified);
        var result = rig.Extract();
        Assert.Equal((ExtractOutcome.Complete, 1, 0L), (result.Outcome, result.Files, result.Bytes));
        var file = Assert.Single(rig.Made!.Children);
        Assert.False(file.IsFolder);
        Assert.Equal("empty.txt", file.Name);
        Assert.Empty(file.Data);
        Assert.Equal(FileAttributes.Archive, file.Attributes);
        Assert.Equal(modified, file.Modified);
        if (!marked) Assert.Empty(file.Streams);
        else
        {
            var pair = Assert.Single(file.Streams);
            Assert.Equal(Stream, pair.Key);
            Assert.Equal(ExtractRig.Mark, Encoding.ASCII.GetString(pair.Value));
        }
    }

    [Fact]
    public void SelectedItemsKeepTheirPlacesBelowTheNearestCommonFolder()
    {
        var zip = Zip("x/y/one.txt", "x/y/z/two.txt", "x/y/z/three.txt", "x/other.txt");
        var rig = new ExtractRig(zip);
        var result = rig.Extract(c => [Node(c, "x/y/one.txt"), Node(c, "x/y/z/two.txt")]);
        Assert.Equal(Out + @"\a", result.Location);
        Assert.Equal(["one.txt", @"z\", @"z\two.txt"], Tree(rig.Made!));
    }

    [Fact]
    public void SelectingAFolderAndWhatIsInItTakesTheFolderOnce()
    {
        var rig = new ExtractRig(Zip("top/y/one.txt", "top/y/two.txt", "top/other.txt"));
        var result = rig.Extract(c => [Node(c, "top/y/one.txt"), Node(c, "top/y"), Node(c, "top/y")]);
        Assert.Equal(ExtractOutcome.Complete, result.Outcome);
        // A selection never strips the first folder.
        Assert.Equal([@"y\", @"y\one.txt", @"y\two.txt"], Tree(rig.Made!));
        Assert.Empty(result.Failures);
    }

    [Fact]
    public void LeftOutIsAllOfItForAllAndOnlyTheRangeForASelection()
    {
        var zip = Zip("x/good.txt", "y/good.txt", "../bad.txt");
        zip.Add("x/locked.txt", "secret").Flags = 1;
        var rig = new ExtractRig(zip);
        var engine = rig.Engine();
        using var archive = rig.Open(engine).Archive!;
        Assert.Equal(["../bad.txt", "x/locked.txt"], Plan(rig, engine, archive).LeftOut.Select(l => l.Name).Order());
        Assert.Equal(["x/locked.txt"], Plan(rig, engine, archive, "x").LeftOut.Select(l => l.Name));
        Assert.Empty(Plan(rig, engine, archive, "y").LeftOut);
        Assert.Equal(Reason.NothingSelected, Plan(rig, engine, archive, "x/locked.txt").Refused);
    }

    [Fact]
    public void CaseConflictsLeaveOutBothSpellingsAndTheirContents()
    {
        var rig = new ExtractRig(Zip("File.txt", "file.txt", "Dir/one.txt", "dir/two.txt", "good.txt"));
        var result = rig.Extract();
        Assert.Equal((ExtractOutcome.Complete, 1), (result.Outcome, result.Files));
        Assert.Empty(result.Failures);
        Assert.Equal(["Dir/one.txt", "File.txt", "dir/two.txt", "file.txt"],
            result.LeftOut.Select(l => l.Name).Order(StringComparer.Ordinal));
        Assert.All(result.LeftOut, l => Assert.Equal(ZipRefusal.SameName, l.Why));
        Assert.Equal(["good.txt"], Tree(rig.Made!));
        Assert.Equal("content of good.txt", rig.Disk.Text(Assert.Single(rig.Made!.Children)));
    }

    [Fact]
    public void ASelectedChildDoesNotReportItsUnselectedParentsOwnEntry()
    {
        var zip = Zip("parent/good.txt");
        zip.Add("parent/", "").Flags = 1;
        var rig = new ExtractRig(zip);
        var engine = rig.Engine();
        using var archive = rig.Open(engine).Archive!;
        Assert.Single(Plan(rig, engine, archive).LeftOut);
        Assert.Single(Plan(rig, engine, archive, "parent").LeftOut);
        var child = Plan(rig, engine, archive, "parent/good.txt");
        Assert.Empty(child.LeftOut);
        Assert.Equal(ExtractOutcome.Complete, engine.RunExtract(child, null, default).Outcome);
        Assert.Equal(["good.txt"], Tree(rig.Made!));
        rig.Kept();
    }

    [Fact]
    public void NothingThatCanBeTakenIsNothingSelected()
    {
        var rig = new ExtractRig(Zip("../bad.txt"));
        var engine = rig.Engine();
        using var archive = rig.Open(engine).Archive!;
        var plan = Plan(rig, engine, archive);
        Assert.Equal(Reason.NothingSelected, plan.Refused);
        Assert.Equal(ExtractOutcome.Refused, engine.RunExtract(plan, null, default).Outcome);
        Assert.Null(rig.Made);
        Assert.Empty(rig.Journal.Records);
    }

    [Theory]
    [InlineData(".zip", "解壓縮"), InlineData("CON.zip", "解壓縮"), InlineData("name .zip", "解壓縮")]
    [InlineData("a\u202Eb.zip", "解壓縮"), InlineData("archive.bin", "archive"), InlineData("noending", "noending")]
    public void TheNewFolderIsNamedAfterTheArchiveWhereThatIsAName(string zip, string expected)
    {
        var rig = new ExtractRig(Zip("x.txt", "y.txt"), zip);
        Assert.Equal(Out + '\\' + expected, rig.Extract().Location);
    }

    [Fact]
    public void ATakenNameGetsANumberAndNothingThereIsUsed()
    {
        var rig = new ExtractRig(Zip("x.txt", "y.txt"));
        rig.Disk.AddFolder(Out, "a");
        rig.Disk.AddFile(Out + @"\a", "x.txt", "theirs");
        rig.Disk.AddFile(Out, "a (2)", "theirs too");
        rig.Remember();
        Assert.Equal(Out + @"\a (3)", rig.Extract().Location);
    }

    [Theory]
    [InlineData(ExtractRig.In)]
    [InlineData(Out + @"\kept")]
    public void TheSnapshotCheckDetectsAnAdditionOutsideTheOutput(string folder)
    {
        var rig = new ExtractRig(Zip("x.txt"));
        Assert.Equal(ExtractOutcome.Complete, rig.Extract().Outcome);
        var stray = rig.Disk.AddFile(folder, "stray.txt", "extra");
        Assert.Contains(stray.Path, Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => rig.Kept()).Message);
        Assert.Contains(stray.Path, Assert.ThrowsAny<Xunit.Sdk.XunitException>(rig.KeptDestination).Message);
    }

    [Fact]
    public void ALongNameIsCutToFitItsNumberAndItsMark()
    {
        var name = new string('n', 251);
        var rig = new ExtractRig(Zip("x.txt", "y.txt"), name + ".zip");
        Assert.Equal(Out + '\\' + name, rig.Extract().Location);
        rig.Remember();
        var numbered = rig.Extract();
        Assert.Equal(ExtractOutcome.Complete, numbered.Outcome);
        Assert.Equal(Out + '\\' + name + " (2)", numbered.Location);

        var zip = Zip("x.txt", "y.txt");
        zip.Items[1].Crc = 1;
        var broken = new ExtractRig(zip, name + ".zip");
        var result = broken.Extract();
        Assert.Equal(ExtractOutcome.Partial, result.Outcome);
        var expected = new string('n', 255 - "（解壓縮未完成）".Length) + "（解壓縮未完成）";
        Assert.Equal(Out + '\\' + expected, result.Location);
        broken.Remember();
        var again = broken.Extract();
        Assert.Equal(ExtractOutcome.Partial, again.Outcome);
        Assert.Equal(255, again.Location!.Length - Out.Length - 1);
        Assert.EndsWith(" (2)（解壓縮未完成）", again.Location);
    }

    [Fact]
    public void ContentThatIsNotRightIsReportedBeforeCreatingFilesWhileTheRestStays()
    {
        var zip = Zip("good.txt", "crc.txt", "short.txt", "long.txt", "surplus.txt", "headers.txt", "last.txt");
        zip.Items[1].Crc = 1;
        (zip.Items[2].Method, zip.Items[2].Size) = (8, 1000);
        (zip.Items[3].Method, zip.Items[3].Size) = (8, 2);
        (zip.Items[4].Method, zip.Items[4].Data) = (8, [.. ZipBytes.Deflated(zip.Items[4].Content), 1, 2, 3]);
        zip.Items[5].LocalName = Encoding.UTF8.GetBytes("HEADERS.txt");
        var folder = zip.Add("dir/");
        folder.LocalName = Encoding.UTF8.GetBytes("DIR/");
        zip.Add("dir/in.txt", "in");
        var rig = new ExtractRig(zip);
        var before = rig.Zip.Data.ToArray();
        var calls = new Faulty(rig.Disk, rig.Journal);
        var result = rig.Extract(rig.Engine(calls, calls));
        Assert.NotNull(result);
        rig.Kept();
        Assert.Equal(0, rig.Disk.OpenHandles);
        Assert.DoesNotContain("Delete", calls.Names);
        Assert.Equal(3, calls.Names.Count(name => name == "CreateFile"));
        Assert.Equal(ExtractOutcome.Partial, result.Outcome);
        Assert.Equal(Out + @"\a（解壓縮未完成）", result.Location);
        Assert.Equal([@"dir\", @"dir\in.txt", "good.txt", "last.txt"], Tree(rig.Made!));
        Assert.Equal(["crc.txt", "dir", "headers.txt", "long.txt", "short.txt", "surplus.txt"],
            result.Failures.Select(f => f.Path).Order(StringComparer.Ordinal));
        Assert.Equal([ZipFault.Crc, ZipFault.HeadersDiffer, ZipFault.HeadersDiffer, ZipFault.Size, ZipFault.Size, ZipFault.Surplus],
            result.Failures.OrderBy(f => f.Path, StringComparer.Ordinal).Select(f => f.Fault));
        Assert.Equal(before, rig.Zip.Data);
        Assert.Equal([JournalStep.Intended, JournalStep.Failed], rig.Journal.Records.Select(r => r.Step));
        Assert.Equal("a（解壓縮未完成）", rig.Journal.Records[1].TargetName);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    [InlineData(65537)]
    [InlineData(300000)]
    public void ACorruptFileDoesNotRequireRemovalOrDisplaceAValidFile(int size)
    {
        var zip = new ZipBytes();
        zip.Add("bad", new string('x', size), 8).Crc = 1;
        zip.Add("good", new string('y', size), 8);
        var rig = new ExtractRig(zip, mark: ExtractRig.Mark);
        var calls = new Faulty(rig.Disk, rig.Journal);
        var result = rig.Extract(rig.Engine(calls, calls));
        Assert.NotNull(result);
        Assert.Equal(ExtractOutcome.Partial, result.Outcome);
        Assert.Equal(ZipFault.Crc, Assert.Single(result.Failures).Fault);
        Assert.Equal(1, calls.Names.Count(name => name == "CreateFile"));
        Assert.DoesNotContain("Delete", calls.Names);
        var file = Assert.Single(rig.Made!.Children);
        Assert.Equal("good", file.Name);
        Assert.Equal(new string('y', size), Encoding.ASCII.GetString(file.Data));
        Assert.Equal(ExtractRig.Mark, Encoding.ASCII.GetString(file.Streams[Stream]));
        rig.Kept();
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Fact]
    public void CorruptionReadingALargeFileAgainStopsPlacementAndLeavesItsLocation()
    {
        var zip = new ZipBytes();
        zip.Add("large", new string('x', 300000));
        zip.Add("later", "content");
        var rig = new ExtractRig(zip);
        var calls = new Faulty(rig.Disk, rig.Journal);
        var changed = false;
        calls.WrongAtEnd = (held, stream, at, read) =>
        {
            if (changed || stream != "" || ((FakeFiles.Handle)held).Node != rig.Zip || read < 4096
                || rig.Made?.Children.Count != 1) return false;
            return changed = true;
        };
        var result = rig.Extract(rig.Engine(calls, calls));
        Assert.True(changed);
        Assert.NotNull(result);
        Assert.Equal((ExtractOutcome.Failed, Reason.SourceChanged), (result.Outcome, result.Reason));
        Assert.Equal(ZipFault.Crc, Assert.Single(result.Failures).Fault);
        Assert.Null(result.Location);
        Assert.Equal(rig.Made!.Path, result.Left);
        Assert.Equal("large", Assert.Single(rig.Made.Children).Name);
        Assert.DoesNotContain("Delete", calls.Names);
        Assert.DoesNotContain("Rename", calls.Names);
        rig.Kept();
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Fact]
    public void ADeflateStreamWithoutItsFinalBlockLeavesOnlyTheOtherFiles()
    {
        var zip = new ZipBytes();
        zip.Add("begin", "one", 8);
        zip.Add("cut", "abc", 8).Data = [0, 3, 0, 0xfc, 0xff, 97, 98, 99];
        zip.Add("end", "two", 8);
        var rig = new ExtractRig(zip, mark: ExtractRig.Mark);
        var result = rig.Extract();
        Assert.Equal(ExtractOutcome.Partial, result.Outcome);
        Assert.Equal(Out + @"\a（解壓縮未完成）", result.Location);
        Assert.Equal(["begin", "end"], Tree(rig.Made!));
        var error = Assert.Single(result.Failures);
        Assert.Equal(("cut", ZipFault.Data), (error.Path, error.Fault));
        Assert.Equal([JournalStep.Intended, JournalStep.Failed], rig.Journal.Records.Select(r => r.Step));
    }

    [Fact]
    public void AFinishedRunIsOnTheJournalFromBeforeAnythingIsMade()
    {
        var rig = new ExtractRig(Zip("x.txt", "y.txt"));
        var order = new List<string>();
        rig.Disk.Added = node => order.Add($"{rig.Journal.Records.Count}:{node.Name}");
        var result = rig.Extract();
        Assert.False(result.NotRecorded);
        Assert.Equal([JournalStep.Intended, JournalStep.Finished], rig.Journal.Records.Select(r => r.Step));
        var (first, last) = (rig.Journal.Records[0], rig.Journal.Records[1]);
        Assert.Equal([$"1:{first.TempName}", "1:x.txt", "1:y.txt"], order);
        Assert.Equal((ExtractRig.In, Out, "a.zip", "a", 0),
            (first.SourceFolder.FinalPath, first.TargetFolder.FinalPath, first.SourceName, first.TargetName, first.Number));
        Assert.Matches(@"^~ff-[0-9a-f]{32}\.tmp$", first.TempName);
        Assert.Equal(rig.Zip.Data.Length, first.Source.Size);
        Assert.Equal(rig.Made!.Id, (ulong)last.Result!.Id.File);
        Assert.Equal(first.Attempt, last.Attempt);
    }

    [Fact]
    public void AJournalThatTakesNothingMeansNothingIsMade()
    {
        var rig = new ExtractRig(Zip("x.txt"));
        var added = 0;
        rig.Disk.Added = _ => added++;
        var before = rig.Disk.Snapshot();
        var calls = new Faulty(rig.Disk, new Refusing());
        var result = rig.Extract(rig.Engine(calls, calls))!;
        Assert.Equal((ExtractOutcome.Failed, Reason.JournalFailed, true), (result.Outcome, result.Reason, result.NotRecorded));
        Assert.Equal(0, added);
        Assert.Contains("Journal Intended", calls.Names);
        Assert.DoesNotContain(calls.Names, n => n is "CreateFile" or "CreateFolder" or "Rename" or "Delete");
        Assert.Equal(before, rig.Disk.Snapshot());
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    private sealed class Refusing : IOperationJournal
    {
        public void Write(JournalRecord record) => throw new IOException();
    }

    [Fact]
    public void AnEndThatCannotBeWrittenIsToldAndChangesNothingElse()
    {
        var rig = new ExtractRig(Zip("x.txt"));
        var counting = new Faulty(rig.Disk, rig.Journal) { Busy = name => name == "Journal Finished" };
        var result = rig.Extract(rig.Engine(journal: counting));
        Assert.NotNull(result);
        Assert.Equal((ExtractOutcome.Complete, Reason.None, 0, true),
            (result.Outcome, result.Reason, result.WindowsError, result.NotRecorded));
        Assert.Equal(Out + @"\a", result.Location);
        Assert.Null(result.Left);
        Assert.Empty(result.Failures);
        Assert.Empty(result.LeftOut);
        var expected = "content of x.txt"u8.ToArray();
        Assert.Equal((1L, expected.LongLength), (result.Files, result.Bytes));
        Assert.Equal(["Journal Intended", "Journal Finished"], counting.Names);
        var intended = Assert.Single(rig.Journal.Records);
        Assert.Equal((JournalStep.Intended, "a.zip", "a"), (intended.Step, intended.SourceName, intended.TargetName));
        Assert.Matches(@"^~ff-[0-9a-f]{32}\.tmp$", intended.TempName);
        Assert.Null(intended.Result);
        Assert.NotNull(rig.Made);
        Assert.Equal(result.Location, rig.Made.Path);
        var file = Assert.Single(rig.Made.Children);
        Assert.False(file.IsFolder);
        Assert.Equal("x.txt", file.Name);
        Assert.Equal(expected, file.Data);
        Assert.Empty(file.Streams);
        rig.Kept();
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    // Marks.

    [Theory]
    [InlineData("[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://example.invalid/a\r\n", 3)]
    [InlineData("[ZoneTransfer]\r\nZoneId=1\r\n", 1)]
    [InlineData("[ZoneTransfer]\r\nZoneId=0\r\n", 0)]
    [InlineData("nothing that can be read", 4)]
    public void TheMarkGoesToEveryFileWithTheZoneAlone(string mark, int zone)
    {
        var rig = new ExtractRig(Zip("x.txt", "d/y.txt", "d/empty/"), mark: mark);
        var result = rig.Extract();
        Assert.Equal(ExtractOutcome.Complete, result.Outcome);
        var files = ExtractRig.Below(rig.Made!).Values.ToList();
        Assert.Equal(2, files.Count);
        Assert.All(files, f => Assert.Equal($"[ZoneTransfer]\r\nZoneId={zone}\r\n",
            Encoding.ASCII.GetString(Assert.Single(f.Streams, s => s.Key == Stream).Value)));
    }

    [Theory]
    [InlineData(0), InlineData(4)]
    public void AMarkThatIsTooLargeUsesTheMostRestrictedZone(int id)
    {
        var rig = new ExtractRig(Zip("x.txt"), mark: $"[ZoneTransfer]\r\nZoneId={id}\r\n" + new string(' ', 4096));
        using (var archive = rig.Open(rig.Engine()).Archive!)
            Assert.Equal((ZoneState.Marked, 4), (archive.Zone, archive.ZoneId));
        Assert.Equal(ExtractOutcome.Complete, rig.Extract().Outcome);
        Assert.Equal("[ZoneTransfer]\r\nZoneId=4\r\n"u8.ToArray(),
            Assert.Single(ExtractRig.Below(rig.Made!).Values).Streams[Stream]);
        rig.Kept();
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void WithoutAMarkOrStreamsNoFileIsMarked(bool server)
    {
        var expected = server ? ZoneState.NotKept : ZoneState.None;
        var rig = new ExtractRig(Zip("x.txt"));
        if (server)
        {
            rig.Disk.MakeServer(ExtractRig.In);
            rig.Zip.Volume.KeepsStreams = false;
        }
        using (var archive = rig.Open(rig.Engine()).Archive!) Assert.Equal(expected, archive.Zone);
        rig.Extract();
        Assert.Empty(ExtractRig.Below(rig.Made!).Values.Single().Streams);
    }

    [Fact]
    public void AnArchiveOnAServerPassesItsMarkOn()
    {
        var rig = new ExtractRig(Zip("x.txt"), mark: ExtractRig.Mark);
        rig.Disk.MakeServer(ExtractRig.In);
        rig.Remember();
        Assert.Equal(ExtractOutcome.Complete, rig.Extract().Outcome);
        var file = Assert.Single(ExtractRig.Below(rig.Made!).Values);
        Assert.Equal(ExtractRig.Mark, Encoding.ASCII.GetString(file.Streams[Stream]));
    }

    [Theory]
    [InlineData("KeepsStreams"), InlineData("Streams"), InlineData("OpenContent"), InlineData("Read")]
    public void AMarkThatMayBeThereAndCannotBeReadRefusesTheArchive(string call)
    {
        var rig = new ExtractRig(Zip("x.txt"), mark: ExtractRig.Mark);
        var opened = new List<string>();
        var faulty = new Faulty(rig.Disk, rig.Journal)
        {
            OpeningContent = (_, stream) => opened.Add(stream),
            Busy = name => name == call && (name is not ("OpenContent" or "Read") || opened.LastOrDefault() == Stream),
        };
        var opening = rig.Open(rig.Engine(faulty));
        Assert.Null(opening.Archive);
        Assert.Equal(Reason.InUse, opening.Reason);
        Assert.Equal(32, opening.WindowsError);
        Assert.Equal(call is "OpenContent" or "Read" ? [Stream] : Array.Empty<string>(), opened);
        Assert.Equal(call, faulty.Names[^1]);
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    private static int FirstMarkWrite()
    {
        var rig = new ExtractRig(Zip("x.txt", "y.txt"), mark: ExtractRig.Mark);
        var counting = new Faulty(rig.Disk, rig.Journal);
        Assert.Equal(ExtractOutcome.Complete, rig.Extract(rig.Engine(counting, counting))!.Outcome);
        // A file may take several writes. Each mark must precede at least one content write.
        var writes = counting.Names.Where(n => n is "Write" or "WriteStream");
        Assert.Matches(@"\AWriteStream(?: Write)+ WriteStream(?: Write)+\z", string.Join(' ', writes));
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
        return counting.Names.IndexOf("WriteStream") + 1;
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void AFileWhoseMarkCannotBeWrittenStopsPlacementBeforeAnyContent(bool full)
    {
        var at = FirstMarkWrite();
        var fresh = new ExtractRig(Zip("x.txt", "y.txt"), mark: ExtractRig.Mark);
        var faulty = new Faulty(fresh.Disk, fresh.Journal, at, full ? Fault.DiskFull : Fault.Refused);
        var result = fresh.Extract(fresh.Engine(faulty, faulty))!;
        fresh.Kept();
        Assert.Equal(0, fresh.Disk.OpenHandles);
        var failure = Assert.Single(result.Failures);
        Assert.Equal(("x.txt", full ? Reason.DiskFull : Reason.CannotKeepStreams, full ? 112 : 5),
            (failure.Path, failure.Reason, failure.WindowsError));
        Assert.Equal((ExtractOutcome.Failed, failure.Reason, failure.WindowsError),
            (result.Outcome, result.Reason, result.WindowsError));
        Assert.Null(result.Location);
        Assert.Equal(fresh.Made!.Path, result.Left);
        Assert.Equal(["x.txt"], Tree(fresh.Made));
        var file = Assert.Single(fresh.Made.Children);
        Assert.Empty(file.Data);
        Assert.Empty(file.Streams);
        Assert.DoesNotContain(faulty.Names, call => call is "Delete" or "Rename" or "Write");
        Assert.Equal([JournalStep.Intended, JournalStep.Failed], fresh.Journal.Records.Select(r => r.Step));
    }

    [Fact]
    public void ALostOrCancelledMarkStopsBeforeContentAndReportsTheOriginalError()
    {
        var at = FirstMarkWrite();
        foreach (var fault in (Fault?[])[Fault.Lost, Fault.LostAfter, null])
        {
            var rig = new ExtractRig(Zip("x.txt", "y.txt"), mark: ExtractRig.Mark);
            var calls = fault.HasValue ? new Faulty(rig.Disk, rig.Journal, at, fault.Value)
                : new Faulty(rig.Disk, rig.Journal) { CancelCall = call => call == "WriteStream" };
            var result = rig.Extract(rig.Engine(calls, calls))!;
            Assert.Equal(fault.HasValue ? (ExtractOutcome.Failed, Reason.ConnectionLost, 59)
                : (ExtractOutcome.Cancelled, Reason.Cancelled, 1235), (result.Outcome, result.Reason, result.WindowsError));
            if (fault.HasValue)
                Assert.Equal(new ExtractFailure("x.txt", false, ZipFault.None, Reason.ConnectionLost, 59),
                    Assert.Single(result.Failures));
            else Assert.Empty(result.Failures);
            Assert.DoesNotContain("Write", calls.Names);
            Assert.DoesNotContain("Rename", calls.Names);
            Assert.Null(result.Location);
            Assert.DoesNotContain("Delete", calls.Names);
            Assert.Equal(rig.Made!.Path, result.Left);
            var file = Assert.Single(rig.Made.Children);
            Assert.Equal("x.txt", file.Name);
            Assert.Empty(file.Data);
            if (fault == Fault.LostAfter) Assert.Equal(ExtractRig.Mark, Encoding.ASCII.GetString(file.Streams[Stream]));
            else Assert.Empty(file.Streams);
            Assert.Equal(0, rig.Disk.OpenHandles);
            rig.Kept();
        }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("[ZoneTransfer]", true)]
    [InlineData(ExtractRig.Mark, false)]
    public void AnUnconfirmedStreamIsPreservedWithItsFileAndEarlierSiblings(string value, bool failWrite)
    {
        var rig = new ExtractRig(Zip("a.txt", "b.txt"), mark: ExtractRig.Mark);
        var calls = new Faulty(rig.Disk, rig.Journal);
        FakeFiles.Node? unfinished = null;
        calls.Meanwhile = _ =>
        {
            if (calls.Names[^1] != "WriteStream" || rig.Made?.Children.Count != 2) return;
            unfinished = rig.Made.Children.Single(c => c.Name == "b.txt");
            unfinished.Streams.Add(Stream, Encoding.UTF8.GetBytes(value));
            if (failWrite) calls.Busy = name => name == "WriteStream";
        };
        var result = rig.Extract(rig.Engine(calls, calls))!;
        Assert.NotNull(unfinished);
        Assert.Equal((ExtractOutcome.Failed, Reason.CannotKeepStreams), (result.Outcome, result.Reason));
        Assert.Equal("b.txt", Assert.Single(result.Failures).Path);
        Assert.Null(result.Location);
        Assert.Equal(rig.Made!.Path, result.Left);
        Assert.DoesNotContain("Delete", calls.Names);
        Assert.Equal(["a.txt", "b.txt"], Tree(rig.Made));
        var first = rig.Made.Children.Single(n => n.Name == "a.txt");
        Assert.Equal("content of a.txt", rig.Disk.Text(first));
        Assert.Equal(ExtractRig.Mark, Encoding.ASCII.GetString(first.Streams[Stream]));
        Assert.Same(unfinished, rig.Made.Children.Single(n => n.Name == "b.txt"));
        Assert.Empty(unfinished.Data);
        Assert.Equal(value, Encoding.UTF8.GetString(unfinished.Streams[Stream]));
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Theory]
    [InlineData("", 4), InlineData("   \r\n", 4), InlineData("[ZoneTransfer]\r\nZoneId=0\r\n", 0)]
    [InlineData("[ZoneTransfer]\r\nZoneId=3\r\n", 3)]
    [InlineData("[zonetransfer]\nzoneid = 4 \n", 4), InlineData("[ZoneTransfer]\rZoneId=2", 2)]
    [InlineData("[ZoneTransfer]\r\nZoneId=1\r\nZoneId=1\r\n", 4), InlineData("[ZoneTransfer]\r\nZoneId=5\r\n", 4)]
    [InlineData("[ZoneTransfer]\r\nZoneId=12\r\n", 4), InlineData("[ZoneTransfer]\r\nZoneId=\r\n", 4)]
    [InlineData("ZoneId=0\r\n[ZoneTransfer]\r\n", 4), InlineData("[Other]\r\nZoneId=0\r\n", 4)]
    [InlineData("[ZoneTransfer]\r\n[ZoneTransfer]\r\nZoneId=0\r\n", 4), InlineData("[ZoneTransfer]\0\r\nZoneId=0", 4)]
    [InlineData("[ZoneTransfer]\r\nZoneId=4\r\nZoneId=3\r\n", 4)]
    [InlineData("[ZoneTransfer]\r\nZoneId=-1", 4)]
    [InlineData("[ZoneTransfer]\r\nZoneId=+0", 4)]
    [InlineData("[ZoneTransfer]\r\nZoneId=00", 4)]
    [InlineData("[ZoneTransfer]\r\nZoneId=3\r\n[Other]\r\nZoneId=0", 3)]
    public void ParsingAMark(string text, int zone)
    {
        Assert.Equal(zone, FileOperations.ParseZone(Encoding.UTF8.GetBytes(text)));
        Assert.Equal(zone, FileOperations.ParseZone([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(text)]));
        Assert.Equal(zone, FileOperations.ParseZone([0xFF, 0xFE, .. Encoding.Unicode.GetBytes(text)]));
    }

    [Fact]
    public void UnknownEncodingUsesTheMostRestrictedZone()
    {
        byte[] good = Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=0\r\n");
        Assert.Equal(4, FileOperations.ParseZone([.. good, 0xFF]));
        Assert.Equal(4, FileOperations.ParseZone([0xFF, 0xFE, .. Encoding.Unicode.GetBytes("[ZoneTransfer]\nZoneId=0"), 1]));
        Assert.Equal(4, FileOperations.ParseZone([0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes("[ZoneTransfer]\nZoneId=0")]));
        Assert.Equal(4, FileOperations.ParseZone(Encoding.Unicode.GetBytes("[ZoneTransfer]\nZoneId=0")));
    }

    [Theory]
    [InlineData("new mark")]
    [InlineData("zone zero")]
    [InlineData("restricted")]
    [InlineData("absent")]
    [InlineData("no support")]
    [InlineData("server")]
    [InlineData("unknown")]
    public void RecheckTheSourceZoneAfterConfirmationBeforeStarting(string change)
    {
        var marked = change is not ("new mark" or "zone zero" or "server");
        var rig = new ExtractRig(Zip("one.txt"), mark: marked ? ExtractRig.Mark : null);
        if (change is "server" or "no support") rig.Disk.MakeServer(ExtractRig.In);
        var faulty = new Faulty(rig.Disk, rig.Journal);
        var checking = rig.Engine();
        using (var archive = rig.Open(checking).Archive!)
        {
            var plan = Plan(rig, checking, archive);
            switch (change)
            {
                case "new mark" or "server": rig.Zip.Streams[Stream] = Encoding.ASCII.GetBytes(ExtractRig.Mark); break;
                case "zone zero": rig.Zip.Streams[Stream] = "[ZoneTransfer]\r\nZoneId=0\r\n"u8.ToArray(); break;
                case "restricted": rig.Zip.Streams[Stream][^3] = (byte)'4'; break;
                case "absent": rig.Zip.Streams.Clear(); break;
                case "no support": rig.Zip.Volume.KeepsStreams = false; break;
                case "unknown": faulty.Busy = call => call == "OpenContent"; break;
            }
            rig.Remember();
            var result = rig.Engine(faulty, faulty).RunExtract(plan, null, default);
            Assert.Equal(ExtractOutcome.Refused, result.Outcome);
            Assert.Equal(change == "unknown" ? Reason.InUse : Reason.SourceChanged, result.Reason);
            Assert.Null(result.Location);
            Assert.Null(result.Left);
            Assert.Empty(rig.Journal.Records);
            Assert.DoesNotContain("CreateFolder", faulty.Names);
            Assert.Null(rig.Made);
            rig.Kept();
        }
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANewSourceMarkDuringExtractionStopsPlacement(bool leaveModifiedOutput)
    {
        var rig = new ExtractRig(Zip("one.txt"));
        var changed = false;
        var result = rig.Extract(rig.Engine(), progress: new Listener(value =>
        {
            if (value is not { Phase: OperationPhase.Copying, Files: 1 }) return;
            rig.Zip.Streams.Add(Stream, Encoding.ASCII.GetBytes(ExtractRig.Mark));
            if (leaveModifiedOutput) rig.Made!.Children.Single().Streams.Add(":extra:$DATA", [9]);
            changed = true;
        }));
        Assert.True(changed);
        Assert.NotNull(result);
        Assert.Equal(ExtractOutcome.Failed, result.Outcome);
        Assert.Equal(leaveModifiedOutput ? Reason.CannotKeepStreams : Reason.SourceChanged, result.Reason);
        Assert.Null(result.Location);
        Assert.Equal([JournalStep.Intended, JournalStep.Failed], rig.Journal.Records.Select(r => r.Step));
        Assert.Equal(ExtractRig.Mark, Encoding.ASCII.GetString(rig.Zip.Streams[Stream]));
        rig.KeptDestination();
        Assert.Equal(rig.Made!.Path, result.Left);
        var file = Assert.Single(rig.Made.Children);
        Assert.Equal("content of one.txt", rig.Disk.Text(file));
        if (leaveModifiedOutput) Assert.Equal((byte)9, Assert.Single(file.Streams[":extra:$DATA"]));
        else Assert.Empty(file.Streams);
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void KeepTheSourceZoneReaderThroughTheRunOnly(bool cancel, bool oversized)
    {
        var mark = oversized ? new string('z', 4100) : ExtractRig.Mark + "HostUrl=https://example.invalid/source\r\n";
        var rig = new ExtractRig(Zip("one.txt", "two.txt", "three.txt"), mark: mark);
        var copying = new List<(long Files, bool Writable)>();
        using var stop = new CancellationTokenSource();
        var engine = rig.Engine();
        using (var archive = rig.Open(engine).Archive!)
        {
            Assert.True(rig.Disk.MayWrite(rig.Zip.Path, Stream));
            var result = engine.RunExtract(Plan(rig, engine, archive), new Listener(value =>
            {
                if (value.Phase != OperationPhase.Copying) return;
                copying.Add((value.Files, rig.Disk.MayWrite(rig.Zip.Path, Stream)));
                if (cancel && value.Files == 2) stop.Cancel();
            }), stop.Token);
            long[] expected = cancel ? [1, 2] : [1, 2, 3];
            Assert.Equal(expected, copying.Select(c => c.Files));
            Assert.All(copying, c => Assert.False(c.Writable));
            Assert.Equal(expected[^1], result.Files);
            Assert.Equal(cancel ? ExtractOutcome.Cancelled : ExtractOutcome.Complete, result.Outcome);
            Assert.True(rig.Disk.MayWrite(rig.Zip.Path, Stream));
            Assert.False(rig.Disk.MayWrite(rig.Zip.Path));
            if (cancel)
            {
                Assert.Equal(rig.Made!.Path, result.Left);
                Assert.Null(result.Location);
                Assert.Equal(["one.txt", "two.txt"], Tree(rig.Made));
            }
            else Assert.Equal(["one.txt", "three.txt", "two.txt"], Tree(rig.Made!));
            Assert.All(rig.Made!.Children, file => Assert.Equal(oversized ? "[ZoneTransfer]\r\nZoneId=4\r\n" : ExtractRig.Mark,
                Encoding.ASCII.GetString(file.Streams[Stream])));
        }
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    // Opening.

    [Fact]
    public void AChangeWhileOpeningTheContentRefusesTheArchiveAndClosesBothReaders()
    {
        var rig = new ExtractRig(Zip("one.txt"), mark: ExtractRig.Mark);
        var original = rig.Zip.Data.ToArray();
        var calls = new Faulty(rig.Disk, rig.Journal)
        {
            OpeningContent = (_, stream) =>
            {
                if (stream.Length == 0) rig.Zip.Modified++;
            },
        };
        var opening = rig.Open(rig.Engine(calls));
        using var archive = opening.Archive;
        Assert.Null(archive);
        Assert.Equal((Reason.SourceChanged, ZipProblem.None), (opening.Reason, opening.Problem));
        Assert.Equal(original, rig.Zip.Data);
        Assert.Equal(ExtractRig.Mark, Encoding.ASCII.GetString(rig.Zip.Streams[Stream]));
        Assert.Equal(0, rig.Disk.OpenHandles);
        Assert.True(rig.Disk.MayWrite(rig.Zip.Path));
        Assert.Null(rig.Made);
        rig.KeptDestination();
    }

    [Fact]
    public void WhileItIsOpenNobodyCanWriteOrDeleteTheArchive()
    {
        var rig = new ExtractRig(Zip("x.txt"));
        var archive = rig.Open(rig.Engine()).Archive!;
        Assert.False(rig.Disk.MayWrite(rig.Zip.Path));
        Assert.False(FakeFiles.Allows(rig.Zip, FakeFiles.Right.Delete));
        archive.Dispose();
        archive.Dispose();
        Assert.True(rig.Disk.MayWrite(rig.Zip.Path));
        Assert.True(FakeFiles.Allows(rig.Zip, FakeFiles.Right.Delete));
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Fact]
    public void AnArchiveThatSomebodyWritesIsNotOpened()
    {
        var rig = new ExtractRig(Zip("x.txt"));
        using var writer = new FakeFiles.Handle(rig.Zip, FakeFiles.Right.Write, FakeFiles.Right.All);
        var opening = rig.Open(rig.Engine());
        Assert.Equal((null, Reason.InUse), (opening.Archive, opening.Reason));
        Assert.Equal(1, rig.Disk.OpenHandles);
    }

    [Fact]
    public void WhatIsNotAnArchiveOrNotAPlainLocalFileIsNotOpened()
    {
        var rig = new ExtractRig(Zip("x.txt"));
        var engine = rig.Engine();
        rig.Zip.Data = Encoding.ASCII.GetBytes("this is only text, long enough to look at");
        Assert.Equal(ZipProblem.NotZip, rig.Open(engine).Problem);
        rig.Zip.Attributes |= FileAttributes.Offline;
        Assert.Equal(Reason.OnlineOnly, rig.Open(engine).Reason);
        rig.Zip.Attributes = FileAttributes.Archive | FileAttributes.ReparsePoint;
        rig.Zip.Tag = 0xA000_000C;
        Assert.Equal(Reason.UnsupportedLink, rig.Open(engine).Reason);
        var folder = rig.Disk.AddFolder(ExtractRig.In, "folder.zip");
        Assert.Equal(Reason.NotSupported, engine.OpenArchive(rig.Disk.Choose(ExtractRig.In, folder.Name), default).Reason);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => rig.Open(engine, stop.Token));
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    // Targets and plans.

    [Fact]
    public void CancelWhileReadingChecksStopsBeforeTheNextNodeOrTarget()
    {
        var rig = new ExtractRig(Zip("x.txt", "y.txt"));
        using var stop = new CancellationTokenSource();
        using (var archive = rig.Open(rig.Engine()).Archive!)
        {
            var contents = ExtractRig.Contents(archive);
            var calls = new Faulty(rig.Disk, rig.Journal);
            var selected = new CancelOnReadList<ZipNode>(contents.Root.Children, stop);
            var error = Assert.Throws<OperationCanceledException>(() =>
                rig.Engine(calls).PrepareExtract(archive, contents, selected, Out, stop.Token));
            Assert.Equal(stop.Token, error.CancellationToken);
            Assert.Equal(1, selected.Reads);
            Assert.Empty(calls.Names);
        }
        Assert.Equal(0, rig.Disk.OpenHandles);
        Assert.Empty(rig.Journal.Records);
        rig.Kept();
    }

    [Theory]
    [InlineData("FinalPath", false)]
    [InlineData("KeepsStreams", false)]
    [InlineData("Open Look", false)]
    [InlineData("FreeSpace", false)]
    [InlineData("FreeSpace", true)]
    [InlineData("Close", false)]
    public void CancelDuringTargetCheckKeepsNoPlanAndReleasesOnlyTheTarget(string when, bool fail)
    {
        var rig = new ExtractRig(Zip("top/x.txt", "top/y.txt"));
        using var stop = new CancellationTokenSource();
        using (var archive = rig.Open(rig.Engine()).Archive!)
        {
            var held = rig.Disk.OpenHandles;
            var contents = ExtractRig.Contents(archive);
            var calls = new Faulty(rig.Disk, rig.Journal);
            calls.Meanwhile = _ =>
            {
                if (calls.Names[^1] == when) stop.Cancel();
                if (when == "Close" && calls.Names[^1] == "FreeSpace")
                    rig.Disk.Find(Out)!.Open.Single().OnClose += stop.Cancel;
            };
            calls.Busy = name => fail && name == when;
            var engine = rig.Engine(calls);
            var error = Assert.Throws<OperationCanceledException>(() =>
                engine.PrepareExtract(archive, contents, null, Out, stop.Token));
            Assert.Equal(stop.Token, error.CancellationToken);
            Assert.Equal(when == "Close" ? "FreeSpace" : when, calls.Names[^1]);
            Assert.Equal(held, rig.Disk.OpenHandles);
            Assert.False(archive.Disposed);
            calls.Meanwhile = null;
            if (fail) Assert.Equal(Reason.InUse, engine.PrepareExtract(archive, contents, null, Out, default).Refused);
            calls.Busy = null;
            var retry = engine.PrepareExtract(archive, contents, [Node(contents, "top/x.txt"), contents.Root], Out, default);
            Assert.True(retry.Whole);
            Assert.Equal((Reason.None, "top", 2L), (retry.Refused, retry.Name, retry.Files));
        }
        Assert.Equal(0, rig.Disk.OpenHandles);
        Assert.Empty(rig.Journal.Records);
        Assert.Null(rig.Made);
        rig.Kept();
    }

    [Fact]
    public void RefuseChecksFromADifferentReadingBeforeLookingAtTheTarget()
    {
        var rig = new ExtractRig(Zip("x.txt", "y.txt"));
        using var archive = rig.Open(rig.Engine()).Archive!;
        var contents = ExtractRig.Contents(archive);
        var other = ExtractRig.Contents(archive);
        var calls = new Faulty(rig.Disk, rig.Journal);
        Assert.Throws<ArgumentException>(() => rig.Engine(calls).PrepareExtract(archive, contents,
            [Node(contents, "x.txt"), Node(other, "y.txt")], Out, default));
        Assert.Empty(calls.Names);
    }

    [Fact]
    public void TheTargetMustBeOnALocalNtfsVolumeWithRoom()
    {
        var rig = new ExtractRig(Zip("x.txt"));
        var engine = rig.Engine();
        using var archive = rig.Open(engine).Archive!;
        rig.Disk.MakeServer(Out);
        Assert.Equal(Reason.NotSupported, Plan(rig, engine, archive).Refused);
        var volume = rig.Disk.Find(Out)!.Volume;
        (volume.OnServer, volume.FileSystem) = (false, "exFAT");
        Assert.Equal(Reason.NotSupported, Plan(rig, engine, archive).Refused);
        (volume.FileSystem, volume.KeepsStreams) = ("NTFS", false);
        Assert.Equal(Reason.CannotKeepStreams, Plan(rig, engine, archive).Refused);
        (volume.KeepsStreams, volume.Free) = (true, 3);
        Assert.Equal(Reason.DiskFull, Plan(rig, engine, archive).Refused);
        volume.Free = 1000;
        var plan = Plan(rig, engine, archive);
        Assert.Equal((Reason.None, 1000L, 1L), (plan.Refused, plan.Free, plan.Files));
        volume.Free = 3;
        var result = engine.RunExtract(plan, null, default);
        Assert.Equal((ExtractOutcome.Refused, Reason.DiskFull), (result.Outcome, result.Reason));
        Assert.Empty(rig.Journal.Records);
    }

    [Fact]
    public void ATargetThatWasExchangedIsNotUsed()
    {
        var rig = new ExtractRig(Zip("x.txt"));
        var engine = rig.Engine();
        using var archive = rig.Open(engine).Archive!;
        var plan = Plan(rig, engine, archive);
        FakeFiles.Remove(rig.Disk.Find(Out)!);
        var other = rig.Disk.AddFolder(@"C:\", "out");
        var result = engine.RunExtract(plan, null, default);
        Assert.Equal((ExtractOutcome.Refused, Reason.TargetChanged), (result.Outcome, result.Reason));
        Assert.Empty(other.Children);
    }

    [Fact]
    public void APlanRunsOnceAndTheReaderIsNotEnteredAgain()
    {
        var rig = new ExtractRig(Zip("x.txt"));
        var engine = rig.Engine();
        using var archive = rig.Open(engine).Archive!;
        var plan = Plan(rig, engine, archive);
        var other = Plan(rig, engine, archive);
        Exception? inner = null;
        var listener = new Listener(_ => inner ??= Record.Exception(() => engine.RunExtract(other, null, default)));
        Assert.Equal(ExtractOutcome.Complete, engine.RunExtract(plan, listener, default).Outcome);
        Assert.IsType<InvalidOperationException>(inner);
        Assert.Throws<InvalidOperationException>(() => engine.RunExtract(plan, null, default));
        Assert.Throws<InvalidOperationException>(() => engine.RunExtract(plan with { Name = "b" }, null, default));
        // The refused entry did not use the other plan up.
        Assert.Equal(ExtractOutcome.Complete, engine.RunExtract(other, null, default).Outcome);
        var contents = ExtractRig.Contents(archive);
        archive.Dispose();
        Assert.Throws<ObjectDisposedException>(() => engine.PrepareExtract(archive, contents, null, Out, default));
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Fact]
    public void DisposeDuringExtractionWaitsToReleaseTheReaderAndTheSource()
    {
        var rig = new ExtractRig(Zip("x.txt", "y.txt"), mark: ExtractRig.Mark);
        var engine = rig.Engine();
        using var archive = rig.Open(engine).Archive!;
        var plan = Plan(rig, engine, archive);
        var second = Plan(rig, engine, archive);
        var requested = false;
        var held = false;
        var progress = new Listener(_ =>
        {
            if (requested) return;
            requested = true;
            var other = new Thread(archive.Dispose) { IsBackground = true };
            other.Start();
            if (!other.Join(TimeSpan.FromSeconds(10))) return;
            held = archive.Disposed && !rig.Disk.MayWrite(rig.Zip.Path);
            archive.Dispose();
        });
        Assert.Equal(ExtractOutcome.Complete, engine.RunExtract(plan, progress, default).Outcome);
        Assert.True(held);
        Assert.Throws<ObjectDisposedException>(() => engine.RunExtract(second, null, default));
        Assert.Equal(0, rig.Disk.OpenHandles);
        Assert.True(rig.Disk.MayWrite(rig.Zip.Path));
        rig.Kept();
    }

    private sealed class Listener(Action<OperationProgress> told) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => told(value);
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("unmarked")]
    [InlineData("busy")]
    [InlineData("corrupt read")]
    [InlineData("file identity")]
    [InlineData("folder identity")]
    [InlineData("folder stream")]
    [InlineData("folder streams unknown")]
    [InlineData("mark case")]
    [InlineData("empty mark read")]
    [InlineData("short mark read")]
    public void VerifyRecordedFilesAndFoldersAfterTheLastReport(string scenario)
    {
        var rig = new ExtractRig(Zip("one.txt", "dir/two.txt"), mark: scenario == "unmarked" ? null : ExtractRig.Mark);
        var faulty = new Faulty(rig.Disk, rig.Journal);
        var blockedFolder = false;
        var blockedChild = false;
        FakeFiles.Node? file = null;
        var result = rig.Extract(rig.Engine(faulty, faulty), progress: new Listener(value =>
        {
            if (value is not { Phase: OperationPhase.Copying, Files: 2 } || file is not null) return;
            var folder = rig.Made!.Children.Single(f => f.Name == "dir");
            file = folder.Children.Single();
            switch (scenario)
            {
                case "changed": file.Streams[Stream][^3] = (byte)'2'; break;
                case "mark case":
                    Assert.True(file.Streams.Remove(Stream, out var mark));
                    file.Streams.Add(Stream.ToUpperInvariant(), mark);
                    break;
                case "missing": file.Streams.Clear(); break;
                case "extra" or "unmarked": file.Streams.Add(":notes:$DATA", [7]); break;
                case "busy": faulty.Busy = call => call == "OpenContent" && file.Open.Count > 0; break;
                case "corrupt read": faulty.WrongFirstBit = (h, s) => s == Stream && ((FakeFiles.Handle)h).Node == file; break;
                case "empty mark read" or "short mark read":
                    // Change it after its size was reported, just before the read.
                    faulty.OpeningContent = (h, s) =>
                    {
                        if (s == Stream && ((FakeFiles.Handle)h).Node == file)
                            file.Streams[Stream] = scenario == "empty mark read" ? [] : "[Zone"u8.ToArray();
                    };
                    break;
                case "file identity": file.Id++; break;
                case "folder identity": folder.Created++; break;
                case "folder stream": folder.Streams.Add(":notes:$DATA", [8]); break;
                case "folder streams unknown":
                    // The directory cannot be verified. No child should be reopened for removal.
                    faulty.Busy = call =>
                    {
                        if (call != "Streams" || !folder.Open.Any(h => h.Use == Use.ChangeFolder)) return false;
                        if (file.Open.Any(h => h.Use == Use.ReadForMove)) blockedChild = true;
                        else blockedFolder = true;
                        return true;
                    };
                    break;
            }
        }));

        Assert.NotNull(file);
        Assert.NotNull(result);
        Assert.Equal(ExtractOutcome.Failed, result.Outcome);
        var directory = scenario is "folder identity" or "folder stream" or "folder streams unknown";
        var reason = scenario switch
        {
            "busy" or "folder streams unknown" => Reason.InUse,
            "file identity" or "folder identity" => Reason.TargetChanged,
            _ => Reason.CannotKeepStreams,
        };
        Assert.Equal(reason == Reason.InUse ? 5 : 0, rig.Waits.Count);
        var failed = Assert.Single(result.Failures);
        Assert.Equal((reason, directory ? "dir" : @"dir\two.txt", directory, reason),
            (result.Reason, failed.Path, failed.IsFolder, failed.Reason));
        Assert.Null(result.Location);
        Assert.NotNull(rig.Made);
        Assert.Equal(rig.Made.Path, result.Left);
        Assert.StartsWith("~ff-", rig.Made.Name);
        Assert.Equal([JournalStep.Intended, JournalStep.Failed], rig.Journal.Records.Select(r => r.Step));
        Assert.DoesNotContain("Rename", faulty.Names);
        Assert.DoesNotContain("Delete", faulty.Names);
        Assert.Equal(["dir\\", @"dir\two.txt", "one.txt"], Tree(rig.Made));
        var sibling = rig.Made.Children.Single(n => n.Name == "one.txt");
        Assert.Equal("content of one.txt", rig.Disk.Text(sibling));
        if (scenario == "unmarked") Assert.Empty(sibling.Streams);
        else Assert.Equal(Encoding.ASCII.GetBytes(ExtractRig.Mark), sibling.Streams[Stream]);
        var left = rig.Made.Children.Single(n => n.IsFolder);
        Assert.Same(file.Parent, left);
        if (scenario == "folder stream") Assert.Equal((byte)8, Assert.Single(left.Streams[":notes:$DATA"]));
        Assert.Same(file, Assert.Single(left.Children));
        Assert.Equal("content of dir/two.txt", rig.Disk.Text(file));
        if (scenario == "folder streams unknown")
        {
            Assert.True(blockedFolder);
            Assert.False(blockedChild);
            Assert.Empty(left.Streams);
            Assert.Equal(Encoding.ASCII.GetBytes(ExtractRig.Mark), file.Streams[Stream]);
        }
        if (scenario == "changed") Assert.Equal((byte)'2', file.Streams[Stream][^3]);
        if (scenario == "mark case") Assert.Equal(Stream.ToUpperInvariant(), Assert.Single(file.Streams).Key);
        if (scenario == "empty mark read") Assert.Empty(file.Streams[Stream]);
        if (scenario == "short mark read") Assert.Equal("[Zone"u8.ToArray(), file.Streams[Stream]);
        if (scenario == "missing") Assert.Empty(file.Streams);
        if (scenario is "extra" or "unmarked") Assert.Equal((byte)7, Assert.Single(file.Streams[":notes:$DATA"]));
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadBackTheMarkWithWritersExcludedAndAllowCancellation(bool cancel)
    {
        var rig = new ExtractRig(Zip("one.txt"), mark: ExtractRig.Mark);
        using var stop = new CancellationTokenSource();
        var faulty = new Faulty(rig.Disk, rig.Journal);
        var checkedMark = false;
        var result = rig.Extract(rig.Engine(faulty, faulty), stop.Token, progress: new Listener(value =>
        {
            if (value is not { Phase: OperationPhase.Copying, Files: 1 }) return;
            var file = rig.Made!.Children.Single();
            faulty.Meanwhile = _ =>
            {
                if (faulty.Names[^1] != "Streams" || !file.Open.Any(h => h.Stream == Stream
                    && h.Alive && !h.Share.HasFlag(FakeFiles.Right.Write))) return;
                checkedMark = true;
                faulty.Meanwhile = null;
                if (cancel) stop.Cancel();
            };
        }));
        Assert.True(checkedMark);
        Assert.NotNull(result);
        Assert.Equal(cancel ? ExtractOutcome.Cancelled : ExtractOutcome.Complete, result.Outcome);
        Assert.DoesNotContain("Delete", faulty.Names);
        Assert.Equal(ExtractRig.Mark, Encoding.ASCII.GetString(rig.Made!.Children.Single().Streams[Stream]));
        if (cancel)
        {
            Assert.DoesNotContain("Rename", faulty.Names);
            Assert.Null(result.Location);
            Assert.Equal(rig.Made.Path, result.Left);
        }
        else Assert.Null(result.Left);
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Theory]
    [InlineData("short reads")]
    [InlineData("cancel")]
    [InlineData("cancelled by disk")]
    [InlineData("busy once")]
    [InlineData("short file")]
    [InlineData("long file")]
    [InlineData("wrong size")]
    public void ReadBackExtractedBytesThroughTheHeldFile(string scenario)
    {
        var zip = new ZipBytes();
        var text = new string('x', 150_000);
        zip.Add("one.txt", text, 8);
        var rig = new ExtractRig(zip);
        using var stop = new CancellationTokenSource();
        var calls = new Faulty(rig.Disk, rig.Journal);
        var opens = 0;
        var reads = 0;
        calls.OpeningContent = (held, stream) =>
        {
            if (held is not FakeFiles.Handle { Use: Use.Read, Node.Name: "one.txt" } file || stream.Length != 0) return;
            Assert.True(file.KeepsWritersOut);
            Assert.False(FakeFiles.Allows(file.Node, FakeFiles.Right.Write));
            opens++;
            rig.Disk.ReadsAtMost = 4096;
            if (scenario == "short file") file.Node.Data = file.Node.Data[..^1];
            if (scenario == "long file") file.Node.Data = [.. file.Node.Data, (byte)'y'];
            if (scenario == "wrong size") calls.HandleSizeDifference = 1;
            calls.Busy = name => scenario == "busy once" && opens == 1 && name == "Read" && file.Alive;
            calls.CancelCall = name => scenario == "cancelled by disk" && name == "Read" && file.Alive;
            calls.Meanwhile = _ =>
            {
                if (!file.Alive || calls.Names[^1] != "Read") return;
                if (++reads == 2 && scenario == "cancel") stop.Cancel();
            };
        };

        var result = rig.Extract(rig.Engine(calls, calls), stop.Token)!;
        Assert.Equal(scenario == "busy once" ? 2 : 1, opens);
        Assert.Equal(scenario == "busy once" ? 1 : 0, rig.Waits.Count);
        if (scenario is "short reads" or "busy once")
        {
            Assert.True(reads > 30);
            Assert.Equal(ExtractOutcome.Complete, result.Outcome);
            Assert.Equal(text, rig.Disk.Text(Assert.Single(rig.Made!.Children)));
            Assert.Equal(rig.Made.Path, result.Location);
            Assert.Null(result.Left);
        }
        else
        {
            Assert.DoesNotContain("Rename", calls.Names);
            Assert.Null(result.Location);
            Assert.Equal([JournalStep.Intended, JournalStep.Failed], rig.Journal.Records.Select(r => r.Step));
            if (scenario is "cancel" or "cancelled by disk")
            {
                Assert.Equal((ExtractOutcome.Cancelled, Reason.Cancelled), (result.Outcome, result.Reason));
                if (scenario == "cancel") Assert.Equal(2, reads);
                else Assert.Equal(1235, result.WindowsError);
                Assert.Empty(result.Failures);
                Assert.DoesNotContain("Delete", calls.Names);
                Assert.Equal(rig.Made!.Path, result.Left);
                Assert.Equal(text, rig.Disk.Text(Assert.Single(rig.Made.Children)));
            }
            else
            {
                Assert.Equal((ExtractOutcome.Failed, Reason.TargetChanged), (result.Outcome, result.Reason));
                Assert.True(Assert.Single(result.Failures).Verification);
                Assert.Equal(rig.Made!.Path, result.Left);
                var kept = scenario switch { "short file" => text[..^1], "long file" => text + "y", _ => text };
                Assert.Equal(kept, rig.Disk.Text(Assert.Single(rig.Made.Children)));
            }
        }
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Theory]
    [InlineData("extra file", false)]
    [InlineData("extra folder", false)]
    [InlineData("case", false)]
    [InlineData("alias", false)]
    [InlineData("unreadable", false)]
    [InlineData("extra file", true)]
    [InlineData("extra folder", true)]
    [InlineData("case", true)]
    [InlineData("alias", true)]
    [InlineData("unreadable", true)]
    public void UnconfirmedNamesStayOutOfTheResultAndAreNotCleanedUp(string change, bool cancel)
    {
        var rig = new ExtractRig(Zip("x.txt", "dir/y.txt"), mark: ExtractRig.Mark);
        var calls = new Faulty(rig.Disk, rig.Journal);
        using var stop = new CancellationTokenSource();
        FakeFiles.Node? changed = null;
        var result = rig.Extract(rig.Engine(calls, calls), stop.Token, progress: new Listener(value =>
        {
            if (value is not { Phase: OperationPhase.Copying, Files: 2 } || changed is not null) return;
            var root = rig.Made!;
            var nested = root.Children.Single(n => n.IsFolder);
            var file = nested.Children.Single();
            changed = file;
            switch (change)
            {
                case "extra file": changed = rig.Disk.AddFile(nested.Path, "added.txt", "other"); break;
                case "extra folder": changed = rig.Disk.AddFolder(root.Path, "another"); break;
                case "case": file.Name = "Y.txt"; break;
                case "alias": file.ShortName = file.Name; file.Name = "longer.txt"; break;
                case "unreadable": calls.Busy = call => call == "CheckNames"; break;
            }
            if (cancel) stop.Cancel();
        }));
        Assert.NotNull(changed);
        Assert.NotNull(result);
        Assert.Equal(cancel ? ExtractOutcome.Cancelled : ExtractOutcome.Failed, result.Outcome);
        Assert.Equal(cancel ? Reason.Cancelled : change == "unreadable" ? Reason.InUse : Reason.TargetChanged, result.Reason);
        Assert.Equal(!cancel && change == "unreadable" ? 5 : 0, rig.Waits.Count);
        Assert.Null(result.Location);
        Assert.DoesNotContain("Rename", calls.Names);
        Assert.NotNull(rig.Made);
        Assert.Equal(rig.Made.Path, result.Left);
        Assert.Same(changed, rig.Disk.Find(changed.Path));
        var inside = rig.Made.Children.Single(n => n.Name == "dir");
        var retained = inside.Children.Single(n => n.Name != "added.txt");
        Assert.Equal("content of dir/y.txt", rig.Disk.Text(retained));
        Assert.Equal(ExtractRig.Mark, Encoding.ASCII.GetString(retained.Streams[Stream]));
        if (change == "extra file") Assert.Equal("other", rig.Disk.Text(changed));
        Assert.DoesNotContain("Delete", calls.Names);
        var sibling = rig.Made.Children.Single(n => n.Name == "x.txt");
        Assert.Equal("content of x.txt", rig.Disk.Text(sibling));
        Assert.Equal(ExtractRig.Mark, Encoding.ASCII.GetString(sibling.Streams[Stream]));
        if (cancel) Assert.Empty(result.Failures);
        else
        {
            var failure = Assert.Single(result.Failures);
            Assert.Equal((change == "extra folder" ? "a" : "dir", true, true),
                (failure.Path, failure.IsFolder, failure.Verification));
        }
        Assert.Equal([JournalStep.Intended, JournalStep.Failed], rig.Journal.Records.Select(r => r.Step));
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Fact]
    public void CancellationAfterTheLastFileStillPrecedesPlacement()
    {
        var rig = new ExtractRig(Zip("last.txt"));
        var calls = new Faulty(rig.Disk, rig.Journal);
        calls.Meanwhile = _ =>
        {
            if (calls.Names[^1] == "Delete") rig.Made!.Children.Single().Streams.Add(":note:$DATA", [9]);
        };
        using var stop = new CancellationTokenSource();
        var result = rig.Extract(rig.Engine(calls, calls), stop.Token, progress: new Listener(value =>
        {
            if (value is { Phase: OperationPhase.Copying, Files: 1 }) stop.Cancel();
        }));
        Assert.True(stop.IsCancellationRequested);
        Assert.NotNull(result);
        Assert.Equal(ExtractOutcome.Cancelled, result.Outcome);
        Assert.Null(result.Location);
        Assert.DoesNotContain("Delete", calls.Names);
        Assert.DoesNotContain("Rename", calls.Names);
        Assert.Equal(rig.Made!.Path, result.Left);
        Assert.StartsWith("~ff-", rig.Made.Name);
        Assert.Equal("content of last.txt", Encoding.UTF8.GetString(Assert.Single(rig.Made.Children).Data));
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Fact]
    public void ProgressCountsBytesAndFiles()
    {
        var zip = new ZipBytes();
        zip.Add(Encoding.ASCII.GetBytes("big.bin"), new byte[300_000], method: 8);
        zip.Add("small.txt", "1234");
        var rig = new ExtractRig(zip);
        var reports = new List<OperationProgress>();
        var result = rig.Extract(rig.Engine(), progress: new Listener(reports.Add));
        Assert.Equal((ExtractOutcome.Complete, 300_004L, 2L), (result!.Outcome, result.Bytes, result.Files));
        var copied = reports.TakeWhile(p => p.Phase == OperationPhase.Copying).ToArray();
        var compared = reports.Skip(copied.Length).ToArray();
        Assert.NotEmpty(copied);
        Assert.NotEmpty(compared);
        Assert.All(compared, p => Assert.Equal(OperationPhase.Comparing, p.Phase));
        foreach (var phase in new[] { copied, compared })
        {
            Assert.Equal((300_004L, 2L), (phase[^1].Bytes, phase[^1].Files));
            Assert.InRange(phase.Length, 3, 300_004 / 65536 + 3);
            Assert.Equal(phase.Select(r => r.Bytes).Order(), phase.Select(r => r.Bytes));
        }
        Assert.Equal((0L, 0L), (compared[0].Bytes, compared[0].Files));
        Assert.Contains(compared, p => p.Bytes == 65536 && p.Files == 0);
        rig.Kept();
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void EveryReadBackStartsFromZeroEvenWithSmallOrEmptyFiles(bool empty, bool cancel)
    {
        const int count = 120;
        var zip = new ZipBytes();
        for (var index = 0; index < count; index++)
            zip.Add($"dir/{index}.txt", empty ? "" : "abc");
        var rig = new ExtractRig(zip);
        using var stop = new CancellationTokenSource();
        var renames = 0;
        var calls = new Faulty(rig.Disk, rig.Journal) { Busy = call => call == "Rename" && ++renames == 1 };
        var reports = new List<OperationProgress>();
        var result = rig.Extract(rig.Engine(calls), stop.Token, progress: new Listener(p =>
        {
            reports.Add(p);
            if (cancel && renames == 1 && p is { Phase: OperationPhase.Comparing, Files: count }) stop.Cancel();
        }));
        Assert.NotNull(result);
        Assert.Equal(cancel ? ExtractOutcome.Cancelled : ExtractOutcome.Complete, result.Outcome);
        Assert.Equal(cancel ? 1 : 2, renames);
        Assert.Single(rig.Waits);
        var bytes = empty ? 0L : 3L * count;
        Assert.Equal((bytes, (long)count), (result.Bytes, result.Files));
        var checks = reports.Where(p => p.Phase == OperationPhase.Comparing).ToArray();
        var pass = Enumerable.Range(0, count + 1).Select(i => (bytes * i / count, (long)i)).ToArray();
        Assert.Equal(pass.Concat(pass), checks.Select(p => (p.Bytes, p.Files)));
        Assert.Equal(cancel ? 1 : 0, reports.Count(p => p.Phase == OperationPhase.Cancelling));
        if (cancel)
        {
            Assert.Equal(OperationPhase.Cancelling, reports[^1].Phase);
            Assert.Equal(rig.Made!.Path, result.Left);
            Assert.Null(result.Location);
        }
        rig.Kept();
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Theory]
    [InlineData(259, false)]
    [InlineData(260, false)]
    [InlineData(259, true)]
    [InlineData(260, true)]
    public void TheWarningMeasuresTheDrivePathButExecutionUsesTheHeldFolder(int length, bool folder)
    {
        const string physical = @"\\?\Volume{00000000-0000-0000-0000-000000000001}\";
        const string shown = @"C:\to";
        var leaf = new string('x', length - (shown + @"\a\").Length);
        var rig = new ExtractRig(Zip(leaf + (folder ? "/" : ""), "b.txt"));
        var first = rig.Disk.AddVolume(physical, 2);
        var link = rig.Disk.AddFolder(@"C:\", "to");
        rig.Disk.MakeJunction(link, first);
        var engine = rig.Engine();
        using (var archive = rig.Open(engine).Archive!)
        {
            var contents = ExtractRig.Contents(archive);
            var plan = engine.PrepareExtract(archive, contents, null, shown, default);
            Assert.Equal(Reason.None, plan.Refused);
            Assert.Equal(physical, plan.TargetPath);
            Assert.Equal(length > 259 ? 1 : 0, plan.LongPaths);
            Assert.Equal(@"新資料夾　C:\to\a", ZipText.NewFolder(plan));
            var direct = engine.PrepareExtract(archive, contents, null, physical, default);
            Assert.Equal(1, direct.LongPaths);
            Assert.Equal("新資料夾　" + physical + "a", ZipText.NewFolder(direct));
            rig.Disk.MakeJunction(link, rig.Disk.Find(Out)!);
            var result = engine.RunExtract(plan, null, default);
            Assert.Equal(ExtractOutcome.Complete, result.Outcome);
            Assert.Equal(physical + "a", result.Location);
            Assert.Equal(folder, rig.Disk.Find(result.Location + "\\" + leaf)!.IsFolder);
            Assert.Null(rig.Disk.Find(Out + @"\a"));
        }
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Fact]
    public void CancellingReadBackOfALargeFileDoesNotCountTheSameBytesTwice()
    {
        var zip = new ZipBytes();
        zip.Add("large.bin"u8.ToArray(), new byte[300_000], method: 8);
        var rig = new ExtractRig(zip);
        using var stop = new CancellationTokenSource();
        var calls = new Faulty(rig.Disk, rig.Journal);
        var reports = new List<OperationProgress>();
        var result = rig.Extract(rig.Engine(calls), stop.Token, progress: new Listener(p =>
        {
            reports.Add(p);
            if (p is { Phase: OperationPhase.Comparing, Bytes: > 0 }) stop.Cancel();
        }));
        Assert.NotNull(result);
        Assert.Equal((ExtractOutcome.Cancelled, Reason.Cancelled, 300_000L, 1L),
            (result.Outcome, result.Reason, result.Bytes, result.Files));
        Assert.DoesNotContain("Rename", calls.Names);
        Assert.Null(result.Location);
        Assert.Equal([(OperationPhase.Comparing, 0L), (OperationPhase.Comparing, 65536L), (OperationPhase.Cancelling, 65536L)],
            reports.SkipWhile(p => p.Phase == OperationPhase.Copying).Select(p => (p.Phase, p.Bytes)));
        rig.Kept();
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Theory]
    [InlineData(259)]
    [InlineData(260)]
    public void ASingleEmptyDirectoryIsItselfAnOutputPath(int length)
    {
        var name = new string('d', length - Out.Length - 1);
        var rig = new ExtractRig(Zip(name + "/"));
        var engine = rig.Engine();
        using var archive = rig.Open(engine).Archive!;
        var plan = Plan(rig, engine, archive);
        Assert.Equal(Reason.None, plan.Refused);
        Assert.Equal(name, plan.Name);
        Assert.Equal(length > 259 ? 1 : 0, plan.LongPaths);
    }

    [Fact]
    public void LongPathsAndALotOfExpansionAreCounted()
    {
        var zip = Zip(new string('f', 200) + "/" + new string('g', 60) + ".txt", "short.txt");
        var rig = new ExtractRig(zip);
        var engine = rig.Engine();
        using (var archive = rig.Open(engine).Archive!)
        {
            var plan = Plan(rig, engine, archive);
            Assert.Equal((1, false, 2L, 1L), (plan.LongPaths, plan.ExpandsALot, plan.Files, plan.Folders));
        }
        var bomb = Zip("x.bin", "y.bin");
        (bomb.Items[0].Method, bomb.Items[0].Size) = (8, 2_000_000_000);
        var other = new ExtractRig(bomb);
        using var held = other.Open(engine = other.Engine()).Archive!;
        Assert.True(Plan(other, engine, held).ExpandsALot);
    }

    [Fact]
    public void SizesThatDoNotAddUpAreDiskFull()
    {
        var zip = Zip("x.bin", "y.bin");
        foreach (var item in zip.Items) (item.Method, item.Size, item.Zip64Size) = (8, long.MaxValue - 1, true);
        var rig = new ExtractRig(zip);
        var engine = rig.Engine();
        using var archive = rig.Open(engine).Archive!;
        var plan = Plan(rig, engine, archive);
        Assert.Equal((Reason.DiskFull, long.MaxValue), (plan.Refused, plan.Bytes));
    }

    [Fact]
    public void AFileIsDatedAsItsEntry()
    {
        var zip = Zip("x.txt");
        (zip.Items[0].DosDate, zip.Items[0].DosTime) = (0x5821, 0x6000);
        var rig = new ExtractRig(zip, mark: ExtractRig.Mark);
        DateTime expected;
        using (var archive = rig.Open(rig.Engine()).Archive!)
            expected = new DateTime(archive.Reader.Entries[0].ModifiedUtc);
        Assert.NotEqual(0, expected.Ticks);
        Assert.Equal(ExtractOutcome.Complete, rig.Extract().Outcome);
        var file = ExtractRig.Below(rig.Made!).Values.Single();
        Assert.Equal(expected.Ticks, file.Modified);
        Assert.Equal(FileAttributes.Archive, file.Attributes);
    }

    // Names that Windows finds by their short form.

    [Theory]
    [InlineData(false), InlineData(true)]
    public void AShortNameOfSomethingJustMadeIsNotUsed(bool folder)
    {
        var rig = new ExtractRig(folder
            ? Zip("longfoldername/first.txt", "zzz~1/second.txt", "z.txt")
            : Zip("longfilename.txt", "LONGFI~1.TXT"));
        rig.Disk.Added = node => node.ShortName = node.Name switch
        {
            "longfilename.txt" => "LONGFI~1.TXT",
            "longfoldername" => "ZZZ~1",
            _ => node.ShortName,
        };
        var result = rig.Extract();
        Assert.Equal(ExtractOutcome.Partial, result.Outcome);
        Assert.All(result.Failures, f => Assert.Equal(Reason.NameTaken, f.Reason));
        var below = ExtractRig.Below(rig.Made!);
        if (folder)
        {
            // Folders go by name, so the long one is made first and the other is not used.
            Assert.Equal(["zzz~1", @"zzz~1\second.txt"], result.Failures.Select(f => f.Path));
            Assert.Equal([@"longfoldername\first.txt", "z.txt"], below.Keys.Order(StringComparer.Ordinal));
        }
        else
        {
            Assert.Equal("LONGFI~1.TXT", Assert.Single(result.Failures).Path);
            Assert.Equal("content of longfilename.txt", rig.Disk.Text(below["longfilename.txt"]));
        }
    }

    [Fact]
    public void AFolderThatCannotBeMadeTakesAllBelowIt()
    {
        var rig = new ExtractRig(Zip("d/x.txt", "d/e/y.txt", "z.txt"));
        rig.Disk.Find(Out)!.Volume.Refused = ["d"];
        var result = rig.Extract();
        Assert.Equal(ExtractOutcome.Partial, result.Outcome);
        Assert.Equal(["d", @"d\e", @"d\e\y.txt", @"d\x.txt"], result.Failures.Select(f => f.Path).Order(StringComparer.Ordinal));
        Assert.Equal(["z.txt"], Tree(rig.Made!));
    }

    // The last step.

    [Fact]
    public void LostRenameWithAnIncompleteIdentityIsStillPending()
    {
        var measure = new ExtractRig(Zip("file.txt"));
        var calls = new Faulty(measure.Disk, measure.Journal);
        Assert.Equal(ExtractOutcome.Complete, measure.Extract(measure.Engine(calls))!.Outcome);
        var rename = calls.Names.IndexOf("Rename") + 1;
        Assert.True(rename > 0);
        var rig = new ExtractRig(Zip("file.txt"));
        var faulty = new Faulty(rig.Disk, rig.Journal, rename, Fault.LostAfter);
        faulty.Meanwhile = n =>
        {
            if (n == rename + 1) rig.Disk.Find(Out)!.Volume.GivesIds = false;
        };
        var result = rig.Extract(rig.Engine(faulty));
        Assert.NotNull(result);
        Assert.Equal((ExtractOutcome.Unknown, Reason.ConnectionLost, 59), (result.Outcome, result.Reason, result.WindowsError));
        Assert.Null(result.Location);
        var pending = Assert.Single(rig.Journal.Records);
        Assert.Equal(JournalStep.Intended, pending.Step);
        Assert.Equal(Out + "\\" + pending.TempName, result.Left);
        Assert.Equal(Out + @"\a", rig.Made!.Path);
        Assert.Equal("content of file.txt", rig.Disk.Text(rig.Disk.Find(Out + @"\a\file.txt")!));
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    private static (ExtractRig, ExtractResult) Renaming(Func<int, bool> busy, Action<ExtractRig>? meanwhile = null)
    {
        var rig = new ExtractRig(Zip("x.txt", "y.txt"));
        var tries = 0;
        var faulty = new Faulty(rig.Disk, rig.Journal) { Busy = name => name == "Rename" && busy(++tries) };
        var engine = rig.Engine(faulty, faulty);
        if (meanwhile is not null)
            faulty.Meanwhile = _ =>
            {
                if (faulty.Names[^1] == "Rename") meanwhile(rig);
            };
        return (rig, rig.Extract(engine)!);
    }

    [Fact]
    public void ARenameThatIsInTheWayIsTriedAgainForAWhile()
    {
        var (rig, result) = Renaming(n => n <= 3);
        Assert.Equal((ExtractOutcome.Complete, Out + @"\a"), (result.Outcome, result.Location));
        Assert.Equal([100, 200, 400], rig.Waits.Select(w => (int)w.TotalMilliseconds));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ReopeningAnOutputSharesTheFiveWaitsWithRenaming(bool afterRename, bool staysBusy)
    {
        var rig = new ExtractRig(Zip("a.txt", "b.txt"), mark: ExtractRig.Mark);
        var renames = 0;
        var blocked = 0;
        var calls = new Faulty(rig.Disk, rig.Journal);
        calls.Busy = call =>
        {
            if (call == "Rename") return ++renames == 1 && afterRename;
            if (call != "Open Read" || !calls.Names.Contains("CreateFile") || afterRename && renames == 0) return false;
            return ++blocked == 1 || staysBusy;
        };
        var result = rig.Extract(rig.Engine(calls, calls));
        Assert.NotNull(result);
        Assert.Equal(staysBusy ? 5 : afterRename ? 2 : 1, rig.Waits.Count);
        Assert.Equal((afterRename ? 1 : 0) + (staysBusy ? 0 : 1), renames);
        if (staysBusy)
        {
            Assert.Equal((ExtractOutcome.Failed, Reason.InUse, 32), (result.Outcome, result.Reason, result.WindowsError));
            var problem = Assert.Single(result.Failures);
            Assert.True(problem.Verification);
            Assert.Equal(("a.txt", Reason.InUse), (problem.Path, problem.Reason));
            Assert.Null(result.Location);
        }
        else
        {
            Assert.Empty(result.Failures);
            Assert.Equal((ExtractOutcome.Complete, Out + @"\a"), (result.Outcome, result.Location));
            Assert.Null(result.Left);
        }
        Assert.DoesNotContain("Delete", calls.Names);
        Assert.DoesNotContain("Open ReadForMove", calls.Names);
        var folder = rig.Made;
        Assert.NotNull(folder);
        if (staysBusy)
        {
            Assert.Equal(folder.Path, result.Left);
            Assert.Equal(Assert.Single(rig.Journal.Records, r => r.Step == JournalStep.Intended).TempName, folder.Name);
        }
        Assert.Equal(["a.txt", "b.txt"], Tree(folder));
        foreach (var file in folder.Children)
        {
            Assert.Equal("content of " + file.Name, rig.Disk.Text(file));
            var mark = Assert.Single(file.Streams);
            Assert.Equal(Stream, mark.Key);
            Assert.Equal(Encoding.ASCII.GetBytes(ExtractRig.Mark), mark.Value);
        }
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWaitToReadAChildChecksEvenTheEarlierFilesAgain(bool cancel)
    {
        var rig = new ExtractRig(Zip("a.txt", "b.txt"));
        using var stop = new CancellationTokenSource();
        var calls = new Faulty(rig.Disk, rig.Journal);
        var reads = 0;
        calls.Busy = name => name == "Open Read" && calls.Names.Contains("CreateFile") && ++reads == 2;
        var engine = new FileOperations(calls, calls)
        {
            Pause = delay =>
            {
                rig.Waits.Add(delay);
                if (cancel) stop.Cancel();
                else rig.Made!.Children.Single(n => n.Name == "a.txt").Id++;
            },
        };
        var result = rig.Extract(engine, stop.Token);
        Assert.NotNull(result);
        Assert.Single(rig.Waits);
        Assert.DoesNotContain("Rename", calls.Names);
        Assert.Null(result.Location);
        Assert.DoesNotContain("Delete", calls.Names);
        Assert.Equal(rig.Made!.Path, result.Left);
        Assert.Equal(["a.txt", "b.txt"], Tree(rig.Made));
        Assert.All(rig.Made.Children, file => Assert.Equal("content of " + file.Name, rig.Disk.Text(file)));
        if (cancel)
        {
            Assert.Equal((ExtractOutcome.Cancelled, Reason.Cancelled), (result.Outcome, result.Reason));
            Assert.Empty(result.Failures);
        }
        else
        {
            Assert.Equal((ExtractOutcome.Failed, Reason.TargetChanged), (result.Outcome, result.Reason));
            Assert.Equal("a.txt", Assert.Single(result.Failures).Path);
        }
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Theory]
    [InlineData("source", 1, Reason.SourceChanged)]
    [InlineData("stream", 2, Reason.CannotKeepStreams)]
    [InlineData("identity", 3, Reason.TargetChanged)]
    [InlineData("contents", 2, Reason.TargetChanged)]
    [InlineData("unreadable", 4, Reason.InUse)]
    [InlineData("cancel", 5, Reason.Cancelled)]
    public void CheckAgainAfterWaitingAndLeaveEveryFileIfStopped(string change, int at, Reason reason)
    {
        var rig = new ExtractRig(Zip("x.txt", "dir/y.txt"));
        var original = rig.Zip.Data.ToArray();
        var source = () => (rig.Zip.Path, rig.Zip.Id, rig.Zip.Attributes, rig.Zip.Tag, rig.Zip.Links,
            rig.Zip.Created, rig.Zip.Modified, rig.Zip.Changed);
        var about = source();
        using var stop = new CancellationTokenSource();
        var tries = 0;
        var faulty = new Faulty(rig.Disk, rig.Journal) { Busy = call => call == "Rename" && ++tries <= at };
        var engine = new FileOperations(faulty, faulty)
        {
            Pause = delay =>
            {
                rig.Waits.Add(delay);
                if (rig.Waits.Count != at) return;
                var file = ExtractRig.Below(rig.Made!)[@"dir\y.txt"];
                switch (change)
                {
                    case "source":
                        rig.Kept();
                        rig.Zip.Streams.Add(Stream, Encoding.ASCII.GetBytes(ExtractRig.Mark));
                        break;
                    case "stream": file.Streams.Add(":note:$DATA", [7]); break;
                    case "identity": file.Id++; break;
                    case "contents": file.Data[^1] = (byte)'!'; break;
                    case "unreadable": faulty.Busy = call => call == "Streams" && file.Open.Count != 0; break;
                    case "cancel": stop.Cancel(); break;
                }
            },
        };
        var result = rig.Extract(engine, stop.Token)!;
        Assert.Equal(change == "cancel" ? ExtractOutcome.Cancelled : ExtractOutcome.Failed, result.Outcome);
        Assert.Equal(reason, result.Reason);
        Assert.Equal(change == "unreadable" ? 5 : at, rig.Waits.Count);
        Assert.Equal(at, faulty.Names.Count(name => name == "Rename"));
        Assert.Null(result.Location);
        Assert.NotNull(result.Left);
        Assert.StartsWith(Out + @"\~ff-", result.Left);
        var made = rig.Disk.Find(result.Left)!;
        Assert.Equal(["dir\\", @"dir\y.txt", "x.txt"], Tree(made));
        var kept = ExtractRig.Below(made);
        Assert.Equal("content of x.txt", rig.Disk.Text(kept["x.txt"]));
        Assert.Equal(change == "contents" ? "content of dir/y.tx!" : "content of dir/y.txt",
            rig.Disk.Text(kept[@"dir\y.txt"]));
        if (change == "stream") Assert.Equal((byte)7, Assert.Single(kept[@"dir\y.txt"].Streams[":note:$DATA"]));
        if (change is "source" or "cancel") Assert.Empty(result.Failures);
        else
        {
            var failure = Assert.Single(result.Failures);
            Assert.Equal((@"dir\y.txt", true, reason), (failure.Path, failure.Verification, failure.Reason));
        }
        Assert.Equal([JournalStep.Intended, JournalStep.Failed], rig.Journal.Records.Select(r => r.Step));
        Assert.Equal(0, rig.Disk.OpenHandles);
        if (change != "source") rig.Kept();
        else
        {
            rig.KeptDestination();
            Assert.Same(rig.Zip, rig.Disk.Find(ExtractRig.In + @"\a.zip"));
            Assert.Equal(about, source());
            Assert.Equal(original, rig.Zip.Data);
            Assert.Equal(Stream, Assert.Single(rig.Zip.Streams).Key);
            Assert.Equal(ExtractRig.Mark, Encoding.ASCII.GetString(rig.Zip.Streams[Stream]));
        }
    }

    [Fact]
    public void AFolderThatCannotBeRenamedIsKeptWhole()
    {
        var (rig, result) = Renaming(_ => true);
        Assert.Equal((ExtractOutcome.NotRenamed, Reason.InUse), (result.Outcome, result.Reason));
        Assert.Equal([100, 200, 400, 800, 1500], rig.Waits.Select(w => (int)w.TotalMilliseconds));
        Assert.Equal(rig.Made!.Path, result.Left);
        Assert.Null(result.Location);
        Assert.Equal(["x.txt", "y.txt"], Tree(rig.Made));
        Assert.Equal(JournalStep.Failed, rig.Journal.Records[^1].Step);
        rig.Kept();
    }

    [Fact]
    public void ANameTakenAtTheLastMomentGetsTheNextNumber()
    {
        FakeFiles.Node? theirs = null;
        var (rig, result) = Renaming(_ => false, r => theirs ??= r.Disk.AddFile(Out, "a", "theirs"));
        Assert.Equal((ExtractOutcome.Complete, Out + @"\a (2)"), (result.Outcome, result.Location));
        Assert.Equal("theirs", rig.Disk.Text(theirs!));
        Assert.Equal("a (2)", rig.Journal.Records[^1].TargetName);
        rig.Kept(taken: theirs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PlacementStopsAtCancellationOrTheLastNumber(bool cancel)
    {
        var rig = new ExtractRig(Zip("x.txt"));
        var faulty = new Faulty(rig.Disk, rig.Journal);
        var engine = rig.Engine(faulty, faulty);
        using var stop = new CancellationTokenSource();
        var final = cancel ? "a" : $"a ({int.MaxValue})";
        FakeFiles.Node? theirs = null;
        using (var archive = rig.Open(engine).Archive!)
        {
            var plan = Plan(rig, engine, archive) with { Number = cancel ? 1 : int.MaxValue, Name = final };
            faulty.Meanwhile = n =>
            {
                if (faulty.Names[n - 1] != "Rename") return;
                theirs = rig.Disk.AddFile(Out, final, "theirs");
                if (cancel) stop.Cancel();
            };
            var result = engine.RunExtract(plan, null, stop.Token);
            Assert.Equal(cancel ? ExtractOutcome.Cancelled : ExtractOutcome.NotRenamed, result.Outcome);
            Assert.Null(result.Location);
            Assert.NotNull(result.Left);
            Assert.Equal("theirs", rig.Disk.Text(rig.Disk.Find(Out + '\\' + final)!));
            Assert.True(rig.Disk.Find(result.Left)!.IsFolder);
            Assert.Single(faulty.Names, n => n == "Rename");
        }
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept(taken: theirs);
    }

    // Names from anywhere.

    [Fact]
    public void NothingIsEverMadeOutsideTheNewFolder()
    {
        // Guarantee an actual 8.3 collision, independently of the random sample.
        Assert.True(Check(Zip("LONGNAME HERE/first.txt", "LONGNA~1/second.txt"), alias: true));
        string[] parts =
        [
            "a", "A", "b", "c.txt", "..", ".", "", " ", "x ", "x.", "con", "NUL.txt", "com1", "C:", "d:e", "a:b",
            "LONGNA~1", "longname here", "..\\..", "\\", "/", "?", "*", "a\u202Eb", "é", "~ff-1.tmp", "kept",
        ];
        var random = new Random(20261227);
        var made = 0;
        for (var round = 0; round < 2000; round++)
        {
            var zip = new ZipBytes();
            for (var i = random.Next(1, 6); i > 0; i--)
            {
                var name = string.Join(random.Next(4) == 0 ? "\\" : "/",
                    Enumerable.Range(0, random.Next(1, 4)).Select(_ => parts[random.Next(parts.Length)]));
                if (random.Next(5) == 0) name = (random.Next(2) == 0 ? "/" : "C:\\") + name;
                if (random.Next(5) == 0) name += "/";
                if (name.Length > 0) zip.Add(name, name.EndsWith('/') || name.EndsWith('\\') ? "" : $"entry {zip.Items.Count}");
            }
            if (Check(zip)) made++;
        }
        Assert.True(made > 200, made.ToString());

        static bool Check(ZipBytes zip, bool alias = false)
        {
            var rig = new ExtractRig(zip);
            var added = new List<FakeFiles.Node>();
            rig.Disk.Added = node =>
            {
                added.Add(node);
                if (alias && node.Name == "LONGNAME HERE") node.ShortName = "LONGNA~1";
            };
            var engine = rig.Engine();
            ExtractPlan plan;
            ExtractResult? result;
            using (var archive = rig.Open(engine).Archive!)
            {
                plan = Plan(rig, engine, archive);
                result = plan.Refused == Reason.None ? engine.RunExtract(plan, null, default) : null;
            }
            rig.Kept();
            Assert.Equal(0, rig.Disk.OpenHandles);
            var omitted = (result?.LeftOut ?? plan.LeftOut).ToDictionary(left => left.Entry.Index);
            foreach (var (index, left) in omitted)
            {
                Assert.Equal(Encoding.UTF8.GetString(zip.Items[index].Name), left.Name);
                Assert.NotEqual(ZipRefusal.None, left.Why);
            }
            if (result is null)
            {
                Assert.Equal(Reason.NothingSelected, plan.Refused);
                Assert.Equal(zip.Items.Count, omitted.Count);
                Assert.Empty(added);
                return false;
            }
            var top = added[0];
            Assert.Same(rig.Disk.Find(Out), top.Parent);
            var files = ExtractRig.Below(top);
            var directories = Tree(top).Where(name => name.EndsWith('\\')).ToHashSet(StringComparer.Ordinal);
            var prefix = plan.Contents.Root.Children is [{ IsFolder: true, CanExtract: true } only] ? only.Name + "\\" : "";
            for (var index = 0; index < zip.Items.Count; index++)
            {
                if (omitted.ContainsKey(index)) continue;
                var source = zip.Items[index];
                var name = Encoding.UTF8.GetString(source.Name).Replace('/', '\\');
                Assert.StartsWith(prefix, name, StringComparison.Ordinal);
                var relative = name[prefix.Length..];
                // The sole top-level directory becomes the new folder. A rejected short alias
                // has a separate failure below and cannot stand for its long-named sibling.
                if (name.EndsWith('\\'))
                {
                    if (relative.Length > 0) Assert.Contains(relative, directories);
                }
                else if (!alias || relative != @"LONGNA~1\second.txt")
                {
                    Assert.True(files.Remove(relative, out var output), relative);
                    Assert.Equal(source.Content, output.Data);
                }
            }
            Assert.Empty(files);
            foreach (var node in added)
            {
                var name = node.Name;
                // Check Windows path components independently of the predicate used by the extractor.
                Assert.False(name is "" or "." or "..", name);
                Assert.False(name.EndsWith('.') || name.EndsWith(' '), name);
                Assert.DoesNotContain(name, c => char.IsControl(c) || "\\/:*?\"<>|".Contains(c) || c == '\u202E');
                var stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
                Assert.DoesNotMatch(@"\A(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³])\z", stem);
                Assert.True(SafeNames.IsNewName(name), name);
            }
            foreach (var node in added.Skip(1))
            {
                var at = node.Parent;
                while (at is not null && at != top) at = at.Parent;
                Assert.Same(top, at);
            }
            if (alias)
            {
                Assert.Empty(omitted);
                Assert.Equal(ExtractOutcome.Partial, result.Outcome);
                Assert.Equal(["LONGNA~1", @"LONGNA~1\second.txt"], result.Failures.Select(f => f.Path));
                Assert.All(result.Failures, f => Assert.Equal(Reason.NameTaken, f.Reason));
                Assert.Equal([@"LONGNAME HERE\", @"LONGNAME HERE\first.txt"], Tree(top));
            }
            Assert.Equal(alias ? ExtractOutcome.Partial : ExtractOutcome.Complete, result.Outcome);
            Assert.True(top.IsFolder);
            Assert.Same(top, rig.Made);
            Assert.Equal(top.Path, result.Location);
            return true;
        }
    }
}

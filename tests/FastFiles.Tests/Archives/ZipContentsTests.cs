using System.Diagnostics;
using FastFiles.Core.Archives;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests.Archives;

[Collection(nameof(ZipViewSpeed))]
public sealed class ZipContentsTests
{
    private const uint RegularFile = 0x81A40000, Folder = 0x41ED0000;

    private static ZipContents Build(ZipBytes zip)
    {
        var reader = ZipBytes.Open(zip.Build());
        return ZipContents.Build(reader, ZipNames.For(reader.Entries, ZipNameCoding.Automatic, 437), default);
    }

    private static ZipContents Build(params string[] names)
    {
        var zip = new ZipBytes();
        foreach (var name in names) zip.Add(name, name.EndsWith('/') ? "" : "x");
        return Build(zip);
    }

    private static IEnumerable<ZipNode> All(ZipNode node) => node.Children.SelectMany(c => All(c).Prepend(c));

    private static string PathOf(ZipNode node) => node.Parent!.Parent is null ? node.Name : $"{PathOf(node.Parent)}/{node.Name}";

    private static string[] Listed(ZipContents contents) =>
        [.. All(contents.Root).Select(n => $"{PathOf(n)}{(n.IsFolder ? "/" : "")} {n.Refusal}{(n.CanExtract ? " +" : "")}").Order(StringComparer.Ordinal)];

    private static string[] LeftOut(ZipContents contents) => [.. contents.LeftOut.Select(l => $"{l.Name} {l.Why}")];

    [Fact]
    public void ATreeWithFoldersThatHaveNoEntry()
    {
        var zip = new ZipBytes();
        zip.Add("oak/fir/a", "1234");
        zip.Add("oak/b", "12");
        zip.Add("oak/empty/", "");
        zip.Add("c", "1");
        var contents = Build(zip);
        Assert.Equal(("", true, 7L), (contents.Root.Name, contents.Root.IsFolder, contents.Root.Size));
        Assert.Null(contents.Root.Parent);
        Assert.True(contents.Root.CanExtract);
        Assert.Equal(["c None +", "oak/ None +", "oak/b None +", "oak/empty/ None +", "oak/fir/ None +", "oak/fir/a None +"], Listed(contents));
        var oak = contents.Root.Children.Single(n => n.Name == "oak");
        Assert.Equal((6L, null), (oak.Size, oak.Entry));
        Assert.Empty(contents.LeftOut);
    }

    [Fact]
    public void DifferentSpellingsSpoilBothWithAllBelow()
    {
        var contents = Build("A/x", "a/y/z", "b/Q", "b/q", "c");
        Assert.Equal(["A/ SameName", "A/x SameName", "a/ SameName", "a/y/ SameName", "a/y/z SameName", "b/ None +", "b/Q SameName", "b/q SameName", "c None +"],
            Listed(contents));
        Assert.Equal(["A/x SameName", "a/y/z SameName", "b/Q SameName", "b/q SameName"], LeftOut(contents));
        Assert.Equal(1, contents.Root.Size);
    }

    [Fact]
    public void CaseConflictsAlsoApplyToNonAsciiFilesAndFolders()
    {
        var contents = Build("É/x", "é/y", "Ö.txt", "ö.txt", "e");
        Assert.Equal(["e None +", "É/ SameName", "É/x SameName", "Ö.txt SameName", "é/ SameName", "é/y SameName", "ö.txt SameName"],
            Listed(contents));
        Assert.Equal(["É/x SameName", "é/y SameName", "Ö.txt SameName", "ö.txt SameName"], LeftOut(contents));
        Assert.Equal(1, contents.Root.Size);
    }

    [Fact]
    public void AFileAndAFolderThatDifferInSpellingAreTheSameName() =>
        Assert.Equal(["A/ SameName", "A/b SameName", "a SameName"], Listed(Build("a", "A/b")));

    [Fact]
    public void TheSameFileTwiceSpoilsEveryOne()
    {
        var contents = Build("oak/a", "oak/a", "oak/a", "oak/b");
        Assert.Equal(["oak/ None +", "oak/a SameName", "oak/a SameName", "oak/a SameName", "oak/b None +"], Listed(contents));
        Assert.Equal(3, contents.LeftOut.Count);
    }

    [Fact]
    public void TwoEntriesOfOneFolderDoNotSpoilWhatIsInIt()
    {
        var contents = Build("oak/", "oak/", "oak/a");
        Assert.Equal(["oak/ SameName +", "oak/a None +"], Listed(contents));
        Assert.Equal(["oak/ SameName", "oak/ SameName"], LeftOut(contents));
    }

    [Theory]
    [InlineData("a", "a/b")]
    [InlineData("a/b", "a")]
    [InlineData("a", "a/")]
    public void AFileThatIsAlsoAFolder(string first, string second)
    {
        var contents = Build(first, second, "c");
        Assert.All(All(contents.Root).Where(n => n.Name != "c"), n => Assert.Equal((ZipRefusal.FileAndFolder, false), (n.Refusal, n.CanExtract)));
        Assert.Equal(2, contents.LeftOut.Count);
        Assert.Equal(1, contents.Root.Size);
    }

    [Fact]
    public void ARefusedEntryStillTakesItsName()
    {
        var zip = new ZipBytes();
        zip.Add("Oak", "x").Flags = 1;
        zip.Add("oak", "x");
        var contents = Build(zip);
        Assert.Equal(["Oak Encrypted", "oak SameName"], Listed(contents));
        Assert.Equal(["Oak Encrypted", "oak SameName"], LeftOut(contents));
    }

    [Theory]
    [InlineData("oak/", "", RegularFile, ZipRefusal.Inconsistent)]
    [InlineData("oak/", "x", Folder, ZipRefusal.Inconsistent)]
    [InlineData("oak/", "", Folder, ZipRefusal.None)]
    [InlineData("oak/", "", 0u, ZipRefusal.None)]
    [InlineData("oak", "", Folder, ZipRefusal.Inconsistent)]
    [InlineData("oak", "", 0x10u, ZipRefusal.Inconsistent)]
    [InlineData("oak", "", RegularFile, ZipRefusal.None)]
    [InlineData("oak", "", 0u, ZipRefusal.None)]
    public void AttributesAndContentMustFitTheName(string name, string content, uint attributes, object refusalValue)
    {
        var refusal = (ZipRefusal)refusalValue;
        var zip = new ZipBytes();
        zip.Add(name, content).Attributes = attributes;
        var node = Assert.Single(Build(zip).Root.Children);
        Assert.Equal(refusal, node.Refusal);
        Assert.Equal(refusal == ZipRefusal.None, node.CanExtract);
    }

    [Fact]
    public void ARefusedFolderEntryCannotCreateAnEmptyFolder()
    {
        var zip = new ZipBytes();
        zip.Add("dir/", "").Flags = 1;
        zip.Add("link/", "").Attributes = 0xA1FF0000;
        zip.Add("twice/", "");
        zip.Add("twice/", "");
        zip.Add("parent/", "").Flags = 1;
        zip.Add("parent/ok", "x");
        var contents = Build(zip);
        Assert.Equal(["dir/ Encrypted", "link/ Special", "parent/ Encrypted +", "parent/ok None +", "twice/ SameName"],
            Listed(contents));
        Assert.Equal(5, contents.LeftOut.Count);
    }

    [Theory]
    [InlineData(1u, 0u)]
    [InlineData(0u, 1u)]
    public void AFolderHasNoSizeAndNoCrc(uint size, uint crc)
    {
        var zip = new ZipBytes();
        var item = zip.Add("oak/", "", 8);
        (item.Size, item.Crc) = (size, crc);
        zip.Add("oak/a", "x");
        var contents = Build(zip);
        Assert.Equal(["oak/ Inconsistent +", "oak/a None +"], Listed(contents));
        Assert.Equal(["oak/ Inconsistent"], LeftOut(contents));
    }

    [Fact]
    public void TheHeaderComesBeforeTheContradictionAndThatBeforeTheName()
    {
        var zip = new ZipBytes();
        var first = zip.Add("a", "x");
        (first.Flags, first.Attributes) = (1, Folder);
        zip.Add("a", "x").Attributes = Folder;
        zip.Add("a", "x");
        Assert.Equal(["a Encrypted", "a Inconsistent", "a SameName"], LeftOut(Build(zip)));
    }

    [Fact]
    public void NamesThatCannotBeUsedAreOnlyListed()
    {
        var zip = new ZipBytes();
        zip.Add("../a", "x");
        zip.Add([(byte)'b', 0xFF, 0xFE], []).Flags = 0x800;
        zip.Add("c:d", "x").Flags = 1;
        var contents = Build(zip);
        Assert.Empty(contents.Root.Children);
        Assert.Equal(["../a Name", "b?? Undecodable", "c:d Encrypted"], LeftOut(contents));
    }

    [Fact]
    public void TheTimeOfAFolderIsThatOfItsOwnGoodEntry()
    {
        var zip = new ZipBytes();
        var own = zip.Add("oak/", "");
        (own.DosDate, own.DosTime) = (44 << 9 | 5 << 5 | 6, 0);
        var file = zip.Add("fir/a", "x");
        (file.DosDate, file.DosTime) = (44 << 9 | 5 << 5 | 6, 0);
        var root = Build(zip).Root;
        var ticks = new DateTime(2024, 5, 6).Ticks;
        Assert.Equal([ticks, 0L], root.Children.Select(n => n.ModifiedUtc));
        Assert.Equal(ticks, root.Children[1].Children[0].ModifiedUtc);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RefusedFolderRecordsNeverGiveTheirTimeToAPlainParent(bool encrypted)
    {
        var zip = new ZipBytes();
        var own = zip.Add("parent/");
        own.DosDate = 44 << 9 | 5 << 5 | 6;
        if (encrypted) own.Flags = 1;
        else zip.Add("parent/").DosDate = own.DosDate;
        zip.Add("parent/ok", "ok");
        var contents = Build(zip);
        var parent = Assert.Single(contents.Root.Children);
        Assert.True(parent.Entry!.ModifiedUtc > 0);
        Assert.Equal(0, parent.ModifiedUtc);
        Assert.True(parent.CanExtract);
        Assert.True(Assert.Single(parent.Children).CanExtract);
        Assert.Equal(encrypted ? 1 : 2, contents.LeftOut.Count);
        Assert.All(contents.LeftOut, e => Assert.Equal(encrypted ? ZipRefusal.Encrypted : ZipRefusal.SameName, e.Why));
    }

    [Fact]
    public void SizesStopAtTheLargestNumber()
    {
        var zip = new ZipBytes();
        foreach (var name in new[] { "a", "b" })
        {
            var item = zip.Add(name, "x", 8);
            (item.Size, item.Zip64Size) = (long.MaxValue, true);
        }
        Assert.Equal(long.MaxValue, Build(zip).Root.Size);
    }

    private static string Deep(int parts) => string.Join('/', Enumerable.Repeat("a", parts));

    [Fact]
    public void Depth()
    {
        Assert.Equal(ZipContents.MostDepth, All(Build(Deep(64)).Root).Count());
        Assert.Equal(ZipContents.MostDepth, All(Build(Deep(64) + "/").Root).Count());
        Assert.Equal(ZipProblem.TooDeep, Assert.Throws<ZipException>(() => Build(Deep(65))).Problem);
        Assert.Equal(ZipProblem.TooDeep, Assert.Throws<ZipException>(() => Build(Deep(30_000))).Problem);
    }

    [Fact]
    public void Nodes()
    {
        // 133,333 entries of three nodes each and one more node make the limit.
        var names = Enumerable.Range(0, 133_333).Select(i => $"d{i}/e/f").Append("g").ToArray();
        Assert.Equal(ZipContents.MostNodes, All(Build(names).Root).Count());
        Assert.Equal(ZipProblem.TooMany, Assert.Throws<ZipException>(() => Build([.. names, "h"])).Problem);
    }

    [Theory]
    [InlineData("f{0}")]
    [InlineData("oak/f{0}")]
    [InlineData("oak/d{0}/")]
    [InlineData("same")]
    public void TwoHundredThousandEntriesAreBuiltQuickly(string pattern)
    {
        var zip = new ZipBytes();
        for (var i = 0; i < ZipReader.MostEntries; i++) zip.Add(string.Format(pattern, i), "");
        var reader = ZipBytes.Open(zip.Build());
        var watch = Stopwatch.StartNew();
        ZipContents.Build(reader, ZipNames.For(reader.Entries, ZipNameCoding.Automatic, 437), default);
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void EvenAnEmptyArchiveCannotReturnAViewAfterCancellation()
    {
        var reader = ZipBytes.Open(new ZipBytes().Build());
        var names = ZipNames.For(reader.Entries, ZipNameCoding.Automatic, 437);
        var cancelled = new CancellationToken(true);
        var error = Assert.Throws<OperationCanceledException>(() => ZipContents.Build(reader, names, cancelled));
        Assert.Equal(cancelled, error.CancellationToken);
    }

    [Fact]
    public void CancellationStopsTheBuilding()
    {
        var zip = new ZipBytes();
        zip.Add("a", "");
        var reader = ZipBytes.Open(zip.Build());
        var names = ZipNames.For(reader.Entries, ZipNameCoding.Automatic, 437);
        Assert.Throws<OperationCanceledException>(() => ZipContents.Build(reader, names, new CancellationToken(true)));
    }

    [Fact]
    public void CancellationDuringTheFirstPassStopsBeforeReadingAnotherEntry()
    {
        var zip = new ZipBytes();
        zip.Add("a");
        zip.Add("b");
        var reader = ZipBytes.Open(zip.Build());
        var names = ZipNames.For(reader.Entries, ZipNameCoding.Automatic, 437);
        using var stop = new CancellationTokenSource();
        var entries = new CancelOnReadList<ZipEntry>(reader.Entries, stop);
        var error = Assert.Throws<OperationCanceledException>(() => ZipContents.Build(entries, names, stop.Token));
        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.Equal(1, entries.Reads);
    }
}

using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests;

public sealed class OperationTests
{
    private static readonly SortOrder ByName = new(SortColumn.Name, false);

    private static Listing List(bool complete, params string[] names) => Read(@"C:\a", complete, names);

    private static Listing Read(string? folder, bool complete, params string[] names) =>
        Listing.Create([.. names.Select(n => new FileEntry(n, 3, 7, FileAttributes.Normal))], ByName, complete, folder: folder);

    [Fact]
    public void NothingIsSelectedFromContentThatIsIncompleteOrOld()
    {
        Assert.Null(Selection.From(List(false, "x"), [0], out var why));
        Assert.Equal(Reason.IncompleteListing, why);
        Assert.Null(Selection.From(List(true, "x").AsEarlier(), [0], out why));
        Assert.Equal(Reason.IncompleteListing, why);
        var memory = new FolderMemory();
        memory.Keep(@"C:\a", List(true, "x"));
        Assert.Null(Selection.From(memory.Find(@"C:\a")!, [0], out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative")]
    [InlineData(@"C:\a.")]
    [InlineData(@"C:\a \b")]
    [InlineData(@"C:\a\..\b")]
    [InlineData(@"C:\NUL\b")]
    [InlineData(@"\\server\share\a.\b")]
    [InlineData(@"\\server\DavWWWRoot")]
    [InlineData(@"\\?\GLOBALROOT\Device")]
    [InlineData("//?/C:/x/a.")]
    [InlineData("//?/C:/x")]
    [InlineData(@"\/?\C:\x\a.")]
    public void AFolderThatCannotBeNamedExactlyGivesNothing(string? folder)
    {
        Assert.Null(Selection.From(Read(folder, true, "x"), [0], out var why));
        Assert.Equal(Reason.InvalidPath, why);
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"C:\a\")]
    [InlineData(@"\\server\share")]
    [InlineData(@"\\?\C:\a.")]
    public void TheSelectionIsInTheFolderThatWasRead(string folder)
    {
        var listing = Read(folder, true, "x").SortBy(ByName with { Descending = true });
        Assert.Equal(folder, Selection.From(listing, [0], out _)!.Folder);
        Assert.Equal(folder, listing.AsEarlier().Folder);
    }

    [Fact]
    public void ContentFromNoFolderIsNeverComplete()
    {
        var listing = Listing.Create([new FileEntry("x", 0, 0, FileAttributes.Normal)], ByName);
        Assert.False(listing.Complete);
        Assert.Null(listing.Folder);
        Assert.Null(Selection.From(Listing.Empty, [0], out var why));
        Assert.Equal(Reason.InvalidPath, why);
    }

    [Fact]
    public void HiddenCharactersAreShownAsBoxes() =>
        Assert.Equal("a\u25A1b\u25A1c\u25A1\u200D", SafeNames.Shown("a\u200Bb\u2060c\uFEFF\u200D"));

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void NothingIsSelectedByAPlaceThatIsNotThere(int place)
    {
        Assert.Null(Selection.From(List(true, "x"), [place], out var why));
        Assert.Equal(Reason.NothingSelected, why);
    }

    [Fact]
    public void AnEmptySelectionAndAWebServerGiveNothing()
    {
        Assert.Null(Selection.From(List(true, "x"), [], out var why));
        Assert.Equal(Reason.NothingSelected, why);
        Assert.Null(Selection.From(Read(@"\\server@80\share", true, "x"), [0], out why));
        Assert.Equal(Reason.InvalidPath, why);
    }

    [Fact]
    public void OddNamesThatExistCanBeSelectedAsTheyAre()
    {
        string[] names = ["a.txt.", "a.txt ", "NUL", "con.txt", "a*b?", " x"];
        var listing = Read(@"\\server\share\f", true, names);
        var selection = Selection.From(listing, Enumerable.Range(0, listing.Count), out var why)!;
        Assert.Equal(Reason.None, why);
        Assert.Equal(names.Order(StringComparer.Ordinal), selection.Items.Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.All(selection.Items, i => Assert.False(i.HasCaseTwin));
        Assert.Throws<NotSupportedException>(() => ((IList<SelectedItem>)selection.Items)[0] = selection.Items[1]);
    }

    [Theory]
    [InlineData("a\nb")]
    [InlineData("a\0b")]
    [InlineData(@"..\b")]
    [InlineData("a/b")]
    [InlineData("a:stream")]
    [InlineData("..")]
    public void ANameThatIsNotOneItemRefusesTheWholeSelection(string name)
    {
        var listing = List(true, "ok", name);
        Assert.Null(Selection.From(listing, [0, 1], out var why));
        Assert.Equal(Reason.InvalidName, why);
    }

    [Fact]
    public void NamesThatDifferOnlyInCaseAreMarkedAlsoWhenOnlyOneIsChosen()
    {
        var listing = List(true, "Read.me", "read.ME", "other");
        var selection = Selection.From(listing, Enumerable.Range(0, 3), out _)!;
        Assert.Equal(2, selection.Items.Count(i => i.HasCaseTwin));
        var one = Array.FindIndex(listing.Entries.ToArray(), e => e.Name == "Read.me");
        Assert.True(Assert.Single(Selection.From(listing, [one, one], out _)!.Items).HasCaseTwin);
    }

    [Theory]
    [InlineData("報告.docx")]
    [InlineData("新資料夾 (2)")]
    [InlineData(".gitignore")]
    [InlineData("COM10")]
    [InlineData("console.log")]
    [InlineData("𠮷野家")]
    [InlineData("👨\u200D👩")]
    public void OrdinaryNewNamesAreTaken(string name) => Assert.True(SafeNames.IsNewName(name));

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a.")]
    [InlineData("a ")]
    [InlineData(@"a\b")]
    [InlineData("a/b")]
    [InlineData("a:b")]
    [InlineData("a*")]
    [InlineData("a?")]
    [InlineData("a\"b")]
    [InlineData("<a")]
    [InlineData("a>")]
    [InlineData("a|b")]
    [InlineData("a\tb")]
    [InlineData("a\0")]
    [InlineData("a\u007F")]
    [InlineData("a\u0085")]
    [InlineData("nul")]
    [InlineData("Con.txt")]
    [InlineData("AUX.tar.gz")]
    [InlineData("prn .txt")]
    [InlineData("com1")]
    [InlineData("LPT9.log")]
    [InlineData("COM\u00B9")]
    [InlineData("lpt\u00B3.txt")]
    [InlineData("CONIN$")]
    [InlineData("a\u202Etxt.exe")]
    [InlineData("a\u2028")]
    [InlineData("a\u2066b")]
    [InlineData("\u200Ea")]
    [InlineData("a\u200F")]
    [InlineData("a\u061C")]
    [InlineData("a\u200Bb")]
    [InlineData("a\u2060b")]
    [InlineData("\uFEFFa")]
    public void NamesThatWindowsRefusesOrChangesAreNotGiven(string name) => Assert.False(SafeNames.IsNewName(name));

    [Fact]
    public void TooLongAndHalfCharactersAreNotGiven()
    {
        Assert.True(SafeNames.IsNewName(new string('長', 255)));
        Assert.False(SafeNames.IsNewName(new string('長', 256)));
        Assert.False(SafeNames.IsNewName("a\uD842"));
        Assert.False(SafeNames.IsNewName("\uDFB7a"));
    }

    [Fact]
    public void NoAnswerNeverOverwritesAndNoConfirmationRefuses()
    {
        var answers = new Answers(new Dictionary<int, ConflictChoice> { [1] = ConflictChoice.Overwrite });
        Assert.Equal(ConflictChoice.Unanswered, answers.For(2));
        Assert.Equal(default, answers.For(2));
        Assert.False(answers.Confirms(Confirmed.PermanentDelete));
        Assert.True((answers with { Confirmed = Confirmed.PermanentDelete }).Confirms(Confirmed.PermanentDelete));
        Assert.False((answers with { Confirmed = Confirmed.PermanentDelete }).Confirms(Confirmed.PermanentDelete | Confirmed.LosesStreams));
        Assert.Equal(Outcome.Unknown, default(Outcome));
        Assert.False(new Conflict(new ItemStamp(default, 0, 0, 0, 0, 0, 1), default).MayOverwrite);
    }

    [Fact]
    public void UnknownFilesAreNeverTheSameButMayBe()
    {
        var known = new FileIdentity(1, 2);
        Assert.False(default(FileIdentity).IsKnown);
        Assert.False(new FileIdentity(1, UInt128.MaxValue).IsKnown);
        Assert.False(default(FileIdentity).IsSameAs(default));
        Assert.True(default(FileIdentity).MayBeSameAs(known));
        Assert.True(known.IsSameAs(new FileIdentity(1, 2)));
        Assert.False(known.MayBeSameAs(new FileIdentity(2, 2)));

        var served = new FileIdentity(2, 2) { OnServer = true };
        Assert.True(known.MayBeSameAs(served));
        Assert.True(served.MayBeSameAs(known));
        Assert.False(known.IsSameAs(served));
        Assert.False(served.MayBeSameAs(new FileIdentity(2, 3) { OnServer = true }));
        Assert.True(known.IsSameAs(new FileIdentity(1, 2) { OnServer = true }));
    }

    [Fact]
    public void HowAFileWasReachedDoesNotMakeItAnother()
    {
        var here = new FileIdentity(1, 2);
        var served = here with { OnServer = true };
        Assert.Equal(here, served);
        Assert.Equal(here.GetHashCode(), served.GetHashCode());
        Assert.Equal(new ItemStamp(here, 1, 2, 3, 0, 0, 1), new ItemStamp(served, 1, 2, 3, 0, 0, 1));
        Assert.Equal(new FolderRef(@"C:\a", here), new FolderRef(@"C:\a", served));
        // Equality says nothing about unknown files; these two do.
        Assert.Equal(default(FileIdentity), default);
        Assert.False(default(FileIdentity).IsSameAs(default));
        Assert.True(default(FileIdentity).MayBeSameAs(default));
    }

    // Volume and file of each side, whether a server is involved, whether they are surely the same and may be.
    [Theory]
    [InlineData(1, 2, 1, 2, false, true, true)]
    [InlineData(1, 0, 1, 0, false, false, true)] // No file number.
    [InlineData(1, 0, 1, 2, false, false, true)]
    [InlineData(0, 2, 1, 2, false, false, true)] // No volume number on one side.
    [InlineData(1, 2, 0, 2, false, false, true)]
    [InlineData(0, 2, 0, 2, false, false, true)] // On both.
    [InlineData(0, 2, 0, 3, false, false, false)] // Different file numbers prove it.
    [InlineData(0, 0, 0, 0, false, false, true)]
    [InlineData(1, 2, 2, 2, false, false, false)] // Two volumes.
    [InlineData(1, 2, 2, 2, true, false, true)] // A server can number one disk twice.
    [InlineData(1, 2, 2, 3, true, false, false)]
    [InlineData(0, 2, 0, 2, true, false, true)]
    [InlineData(1, 2, 1, 2, true, true, true)]
    public void SameOnlyWithBothNumbersAndDifferentOnlyWithProof(int volume, int file, int otherVolume, int otherFile,
        bool server, bool same, bool may)
    {
        var a = new FileIdentity((ulong)volume, (uint)file);
        var b = new FileIdentity((ulong)otherVolume, (uint)otherFile) { OnServer = server };
        Assert.Equal((same, same), (a.IsSameAs(b), b.IsSameAs(a)));
        Assert.Equal((may, may), (a.MayBeSameAs(b), b.MayBeSameAs(a)));
    }

    [Theory]
    [InlineData(0xA0000003u, true)]
    [InlineData(0xA000000Cu, true)]
    [InlineData(0x80000013u, false)] // Deduplicated.
    [InlineData(0x9000001Au, false)] // Cloud.
    public void OnlyNameLinksCountAsLinks(uint tag, bool link) =>
        Assert.Equal(link, new ItemStamp(default, 0, 0, 0, FileAttributes.ReparsePoint, tag, 1).IsLink);

    [Theory]
    [InlineData(0u, true)]
    [InlineData(0x80000013u, true)] // Deduplicated.
    [InlineData(0x80000017u, true)] // Compressed by the system.
    [InlineData(0x9000001Au, true)] // Cloud, and its other forms.
    [InlineData(0x9000101Au, true)]
    [InlineData(0x9000F01Au, true)]
    [InlineData(0xA0000003u, false)] // Junction.
    [InlineData(0xA000000Cu, false)] // Symbolic link.
    [InlineData(0x8000000Au, false)] // DFS.
    [InlineData(0x8000001Bu, false)] // App link.
    [InlineData(0x9001001Au, false)]
    [InlineData(0x12345678u, false)]
    public void OnlyKnownReparsePointsAreOrdinary(uint tag, bool ordinary) =>
        Assert.Equal(ordinary, new ItemStamp(default, 0, 0, 0, FileAttributes.ReparsePoint, tag, 1).IsOrdinary);
}

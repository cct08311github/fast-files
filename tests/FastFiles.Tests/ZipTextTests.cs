using FastFiles.App;
using FastFiles.Core;
using FastFiles.Core.Archives;
using FastFiles.Core.Operations;
using FastFiles.Tests.Archives;
using Xunit;

namespace FastFiles.Tests;

public sealed class ZipTextTests
{
    private const string Hostile = "報告\u202Efdp\u0007\n\u2066.exe";

    private static string Size(long bytes) => $"{bytes} B";

    [Fact]
    public void TheVisibleChoiceDecidesWhatMayBeOpenedOrPacked()
    {
        FileEntry file = new("data.bin", 3, 5, FileAttributes.Normal);
        FileEntry folder = new("folder.zip", 0, 5, FileAttributes.Directory);
        const string one = "請先選取一個 ZIP 檔案。";
        Assert.Equal(one, ZipText.ChoiceProblem(new([], 0), opening: true));
        Assert.Equal(one, ZipText.ChoiceProblem(new([folder], 0), opening: true));
        Assert.Equal(one, ZipText.ChoiceProblem(new([file, folder], 1), opening: true));
        Assert.Null(ZipText.ChoiceProblem(new([file], 1), opening: true));
        Assert.Null(ZipText.ChoiceProblem(new([file, folder], 1), opening: false));
        Assert.Equal("請先選取項目。", ZipText.ChoiceProblem(new([], 0), opening: false));
        var hidden = new Choice([], 2);
        Assert.Equal(hidden.SaysLeftOut, ZipText.ChoiceProblem(hidden, opening: true));
        Assert.Equal(hidden.SaysLeftOut, ZipText.ChoiceProblem(hidden, opening: false));
    }

    [Theory]
    [InlineData(0, "已找到 0 個項目")]
    [InlineData(200000, "已找到 200,000 個項目")]
    public void TheScanReportsItemsWithoutAPath(int found, string text) => Assert.Equal(text, ZipText.Found(found));

    [Fact]
    public void TheCountSaysWhenAnUnseenChoiceWillAlsoBeUnpacked()
    {
        var zip = new ZipBytes();
        zip.Add("ash.txt", "green");
        zip.Add("oak.txt", "red");
        var view = new ZipView(ZipViewTests.Contents(zip));
        Assert.Empty(ZipText.Checked(view, Size));
        Assert.Equal(ZipChecking.Done, view.CheckAllShown());
        Assert.Equal("已勾選 2 個檔案，8 B", ZipText.Checked(view, Size));
        view.Filter = "ash";
        Assert.Equal("已勾選 2 個檔案，8 B，也會解壓縮目前未顯示的勾選項目。", ZipText.Checked(view, Size));
        view.Filter = "TXT";
        Assert.Equal("已勾選 2 個檔案，8 B", ZipText.Checked(view, Size));
        view.ClearChecks();
        Assert.Empty(ZipText.Checked(view, Size));
    }

    [Fact]
    public void ChecksOfFoldersWithoutUsableFilesCountOnlyTheChecks()
    {
        var zip = new ZipBytes();
        zip.Add("tree/branch/");
        zip.Add("locked/secret.txt", "x").Flags |= 1;
        zip.Add("blank.txt");
        var view = new ZipView(ZipViewTests.Contents(zip));
        Assert.Equal(ZipChecking.Done, view.Toggle(view.Rows.Single(node => node.Name == "tree")));
        Assert.Equal("已勾選 1 個資料夾，沒有可解出的檔案", ZipText.Checked(view, Size));
        Assert.Equal(ZipChecking.Done, view.Toggle(view.Rows.Single(node => node.Name == "locked")));
        view.Filter = "tree";
        Assert.Equal("已勾選 2 個資料夾，沒有可解出的檔案，也會解壓縮目前未顯示的勾選項目。", ZipText.Checked(view, Size));
        view.ClearChecks();
        view.Filter = "txt";
        Assert.Equal(ZipChecking.Done, view.CheckAllShown());
        Assert.Equal("已勾選 1 個檔案，0 B", ZipText.Checked(view, Size));
    }

    [Fact]
    public void ARefusedFileAloneDoesNotSuggestThatFoldersCanBeUnpacked()
    {
        var zip = new ZipBytes();
        zip.Add("locked.txt", "x").Flags |= 1;
        var view = new ZipView(ZipViewTests.Contents(zip));
        Assert.False(view.CanUnpack);
        Assert.Equal("0 個檔案，展開後 0 B，1 個項目不處理", ZipText.Summary(view, Size));
        Assert.Equal(ZipChecking.NotAllowed, view.CheckAllShown());
        Assert.Empty(ZipText.Checked(view, Size));
    }

    [Fact]
    public void ARefusalOrAnUncertainResultDoesNotPromiseANewFolder()
    {
        var plan = Plan(Reason.NothingSelected) with { Files = 0, Folders = 0, Bytes = 0 };
        Assert.DoesNotContain("只建立新資料夾", ZipText.Amount(plan, Size));
        plan = plan with { Refused = Reason.None };
        Assert.Equal("只建立新資料夾，0 個檔案，展開後 0 B\n1 個項目不處理。", ZipText.Amount(plan, Size));
        var done = Result(ExtractOutcome.Complete) with { Location = "new" };
        Assert.Equal("已建立資料夾，沒有解出檔案。\n位置　「new」", ZipText.Summary(plan, done, Size));
        foreach (var outcome in Enum.GetValues<ExtractOutcome>())
            Assert.DoesNotContain("已建立資料夾", ZipText.Summary(plan, Result(outcome), Size));
        var incomplete = Result(ExtractOutcome.Complete, failed: true) with { Location = done.Location };
        Assert.DoesNotContain("已建立資料夾", ZipText.Summary(plan, incomplete, Size));
    }

    private static void EveryValue<T>(Func<T, string> words) where T : struct, Enum
    {
        var all = Enum.GetValues<T>();
        var said = all.Select(words).ToArray();
        Assert.All(said, text => Assert.False(string.IsNullOrWhiteSpace(text)));
        Assert.Equal(said.Length, said.Distinct().Count());
        Assert.Throws<ArgumentOutOfRangeException>(() => words((T)Enum.ToObject(typeof(T), 999)));
    }

    // What no control may be given.
    private static void Harmless(string text, int lines = 1)
    {
        var parts = text.Split('\n');
        Assert.Equal(lines, parts.Length);
        Assert.All(parts, line => Assert.DoesNotContain(line, c => char.IsControl(c) || FastFiles.Core.SafeNames.TurnsText(c)));
    }

    [Fact]
    public void EveryProblemRefusalFaultCodingAndOrderHasItsOwnWords()
    {
        EveryValue<ZipProblem>(ZipText.Problem);
        EveryValue<ZipRefusal>(ZipText.Refusal);
        EveryValue<ZipFault>(ZipText.Fault);
        EveryValue<ZipNameCoding>(ZipText.Coding);
        EveryValue<ZipSort>(ZipText.Sort);
        foreach (var mark in Enum.GetValues<ZipMark>()) Assert.NotNull(ZipText.Mark(mark));
        Assert.Throws<ArgumentOutOfRangeException>(() => ZipText.Mark((ZipMark)999));
        Assert.Equal("有密碼，目前不支援，請用已安裝的壓縮軟體。", ZipText.Refusal(ZipRefusal.Encrypted));
        Assert.Equal("壓縮方法不支援。", ZipText.Refusal(ZipRefusal.Method));
        Assert.Equal("自動（系統預設（OEM））", ZipText.Choice(ZipNameCoding.Automatic, ZipNameCoding.Automatic, ZipNameCoding.Oem));
        Assert.Equal("自動", ZipText.Choice(ZipNameCoding.Automatic, ZipNameCoding.Big5, ZipNameCoding.Big5));
        Assert.Equal(ZipText.Problem(ZipProblem.Split), ZipText.OpenFailed(new(null, Reason.None, 0, ZipProblem.Split)));
        Assert.Equal("無法開啟 ZIP。項目正在使用。（代碼 0x00000020）", ZipText.OpenFailed(new(null, Reason.InUse, 32, ZipProblem.None)));
    }

    private static ExtractResult Result(ExtractOutcome outcome, bool failed = false, bool leftOut = false) =>
        new(outcome, Reason.None, 0)
        {
            Failures = failed ? [new("a.txt", false, ZipFault.Crc, Reason.None, 0)] : [],
            LeftOut = leftOut ? [new(null!, "b", ZipRefusal.Encrypted)] : [],
        };

    [Fact]
    public void AnIncompleteUnpackingIsNeverCalledComplete()
    {
        foreach (var outcome in Enum.GetValues<ExtractOutcome>())
        {
            Assert.NotEmpty(ZipText.Title(Result(outcome)));
            Assert.DoesNotContain("成功", ZipText.Title(Result(outcome)));
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => ZipText.Title(Result((ExtractOutcome)999)));
        Assert.Equal("解壓縮完成", ZipText.Title(Result(ExtractOutcome.Complete)));
        Assert.False(ZipText.Warns(Result(ExtractOutcome.Complete)));
        Assert.True(ZipText.Warns(Result(ExtractOutcome.Complete, failed: true)));
        Assert.True(ZipText.Warns(Result(ExtractOutcome.Complete) with { NotRecorded = true }));
        Assert.True(ZipText.Warns(Result(ExtractOutcome.Complete) with { Left = "temp" }));
        Assert.Equal("解壓縮完成，有項目未處理", ZipText.Title(Result(ExtractOutcome.Complete, leftOut: true)));
        Assert.True(ZipText.Warns(Result(ExtractOutcome.Complete, leftOut: true)));
        Assert.Equal("解壓縮未完成", ZipText.Title(Result(ExtractOutcome.Complete, failed: true)));
        Assert.Equal("解壓縮未完成", ZipText.Title(Result(ExtractOutcome.Partial, failed: true)));
        Assert.Equal("已解壓縮，但無法改名", ZipText.Title(Result(ExtractOutcome.NotRenamed)));
        Assert.Equal("解壓縮未完成，也無法改名", ZipText.Title(Result(ExtractOutcome.NotRenamed, failed: true)));
        Assert.Equal("已取消解壓縮", ZipText.Title(Result(ExtractOutcome.Cancelled)));
        Assert.Equal("未解壓縮", ZipText.Title(Result(ExtractOutcome.Refused)));
        Assert.Equal("未解壓縮", ZipText.Title(Result(ExtractOutcome.Failed)));
        Assert.Equal("結果無法確認", ZipText.Title(Result(ExtractOutcome.Unknown)));
    }

    private static HeldArchive Archive(ZoneState zone = ZoneState.None)
    {
        var zip = new ZipBytes();
        zip.Add("a.txt", "x");
        var reader = ZipReader.Open(new MemoryStream(zip.Build()), TimeZoneInfo.Utc, default);
        return new(new(@"C:\in", default), Hostile, new(default, 0, 0, 0, FileAttributes.Archive, 0, 1), reader, zone, 0,
            null!, new MemoryStream());
    }

    private static ExtractPlan Plan(Reason refused = Reason.None) => new()
    {
        Archive = Archive(), Contents = null!, Root = new ExtractFolder("", null), TargetPath = @"C:\out", Name = "new",
        Files = 1234, Folders = 2, Bytes = 5000, Free = 10, Refused = refused,
        LeftOut = [new(null!, Hostile, ZipRefusal.Name)],
    };

    [Fact]
    public void TheUnpackingTextsSayWhereAndHowMuch()
    {
        var plan = Plan();
        Assert.StartsWith(@"來源　C:\in\", ZipText.Source(plan));
        Assert.Equal(@"新資料夾　C:\out\new", ZipText.NewFolder(plan));
        Assert.Equal("1,234 個檔案、2 個資料夾，展開後 5000 B\n1 個項目不處理。", ZipText.Amount(plan, Size));
        Assert.Contains("需要 5000 B，可用 10 B", ZipText.Refused(Plan(Reason.DiskFull), Size));
        Assert.Contains("NTFS", ZipText.Refused(Plan(Reason.NotSupported), Size));
        Assert.Contains("沒有可處理的項目", ZipText.Refused(Plan(Reason.NothingSelected), Size));
        foreach (var reason in Enum.GetValues<Reason>().Where(r => r != Reason.None))
            Assert.True(ZipText.Refused(Plan(reason), Size).Length > "無法解壓縮。".Length, reason.ToString());

        var done = Result(ExtractOutcome.Complete) with { Location = @"C:\out\new", Files = 3, Bytes = 12, NotRecorded = true };
        var text = ZipText.Summary(plan, done, Size);
        Assert.StartsWith("已解出 3 個檔案，12 B\n", text);
        Assert.Contains(@"位置　「C:\out\new」", text);
        Assert.Contains("操作紀錄寫入失敗", text);
        var left = ZipText.Summary(plan, Result(ExtractOutcome.Cancelled) with { Left = @"C:\out\~ff-1.tmp" }, Size);
        Assert.Equal(@"暫存資料夾可能留在「C:\out\~ff-1.tmp」", left);
        Assert.DoesNotContain("已解出", left);
        Assert.Contains("沒有留下新資料夾", ZipText.Summary(plan, Result(ExtractOutcome.Failed) with { Reason = Reason.DiskFull }, Size));
        var unknown = ZipText.Summary(plan, Result(ExtractOutcome.Unknown), Size);
        Assert.Contains(@"「C:\out」", unknown);
        Assert.Contains("勿直接重做", unknown);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void VerificationFailureDoesNotSayThatNothingWasWritten(bool kept, bool directory)
    {
        var item = new ExtractFailure(@"dir\name", directory, ZipFault.None, Reason.CannotKeepStreams, 5)
            { Verification = true };
        var failed = Result(ExtractOutcome.Failed) with
        {
            Reason = item.Reason, Failures = [item], Left = kept ? @"C:\out\~ff-1.tmp" : null,
        };
        var text = ZipText.Summary(Plan(), failed, Size);
        Assert.Contains("1 個項目無法核對。", text);
        Assert.DoesNotContain("沒有解出", text);
        Assert.Contains(kept ? @"暫存資料夾可能留在「C:\out\~ff-1.tmp」" : "沒有留下新資料夾", text);
        var detail = ZipText.Failure(item);
        Assert.StartsWith(directory ? "無法核對資料夾" : "無法核對檔案", detail);
        Assert.Contains(@"「dir\name」", detail);
        Assert.Contains(OperationText.ReasonText(item.Reason), detail);
        var mixed = failed with { Failures = [item, new("other", false, ZipFault.Data, Reason.None, 0)] };
        var summary = ZipText.Summary(Plan(), mixed, Size);
        Assert.Contains("1 個項目沒有解出。", summary);
        Assert.Contains("1 個項目無法核對。", summary);
    }

    [Theory]
    [InlineData(true, "已取消解壓縮")]
    [InlineData(false, "解壓縮未完成")]
    public void UnpackingThatLeavesFilesCallsAttentionToTheirLocation(bool cancelled, string heading)
    {
        const string folder = @"C:\out\~ff-1.tmp";
        var result = Result(cancelled ? ExtractOutcome.Cancelled : ExtractOutcome.Failed) with { Left = folder };
        Assert.Equal(heading + "，請核對暫存資料夾", ZipText.Title(result));
        Assert.True(ZipText.Warns(result));
        var text = ZipText.Summary(Plan(), result, Size);
        Assert.Contains($"暫存資料夾可能留在「{folder}」", text);
        Assert.DoesNotContain("沒有留下", text);
    }

    [Theory]
    [InlineData(true, "已取消建立 ZIP")]
    [InlineData(false, "建立 ZIP 失敗")]
    public void PackingThatLeavesAFileDoesNotPromiseItsRemoval(bool cancelled, string heading)
    {
        const string file = @"C:\out\~ff-2.tmp";
        var plan = Pack();
        var result = new PackResult(cancelled ? PackOutcome.Cancelled : PackOutcome.Failed,
            cancelled ? Reason.Cancelled : Reason.DiskFull, 0)
        {
            Left = file,
        };
        Assert.Equal(heading + "，請核對暫存檔", ZipText.Title(plan, result));
        Assert.True(ZipText.Warns(plan, result));
        Assert.Contains($"暫存檔可能留在「{file}」", ZipText.Summary(plan, result, Size));
    }

    [Fact]
    public void ADefiniteRenameRefusalReportsTheTemporaryName()
    {
        const string path = @"C:\out\~ff-1.tmp";
        var packed = new PackResult(PackOutcome.NotRenamed, Reason.InUse, 32) { Left = path };
        var extracted = new ExtractResult(ExtractOutcome.NotRenamed, Reason.InUse, 32) { Left = path };
        Assert.EndsWith($"完整的 ZIP 目前名稱是「{path}」", ZipText.Summary(Pack(), packed, Size));
        Assert.EndsWith($"暫存資料夾留在「{path}」", ZipText.Summary(Plan(), extracted, Size));
    }

    [Theory]
    [InlineData(Reason.SystemError, unchecked((int)NtStatus.AccessDenied))]
    [InlineData(Reason.SystemError, 5)]
    [InlineData(Reason.InUse, unchecked((int)NtStatus.SharingViolation))]
    [InlineData(Reason.InUse, 32)]
    public void OnlyABlockedRenameExplainsHowToFreeTheVerifiedOutput(Reason reason, int code)
    {
        const string temp = @"C:\out\~ff-1.tmp";
        var packed = new PackResult(PackOutcome.NotRenamed, reason, code) { Left = temp };
        var extracted = new ExtractResult(ExtractOutcome.NotRenamed, reason, code) { Left = temp };
        foreach (var summary in new[] { ZipText.Summary(Pack(), packed, Size), ZipText.Summary(Plan(), extracted, Size) })
        {
            Assert.Contains("關閉", summary);
            Assert.Contains("權限", summary);
            Assert.Contains($"0x{code:X8}", summary);
            Assert.Contains(temp, summary);
        }
        var failed = extracted with { Outcome = ExtractOutcome.Failed };
        Assert.DoesNotContain("關閉", ZipText.Summary(Plan(), failed, Size));
        Assert.DoesNotContain("關閉", ZipText.Summary(Pack(), packed with { Outcome = PackOutcome.Unknown }, Size));
    }

    private static Selection Chosen(string folder = @"C:\in")
    {
        var listing = Listing.Create([new("a", 0, 0, FileAttributes.Archive)], default, true, folder: folder);
        var items = Selection.From(listing, [0], out var why);
        Assert.Equal(Reason.None, why);
        Assert.NotNull(items);
        return items;
    }

    private static SelectedItem Item(string name, bool folder = false) =>
        new(name, 0, 0, folder ? FileAttributes.Directory : FileAttributes.Archive, false);

    private static PackPlan Pack(params PackLeftOut[] leftOut) => new()
    {
        Items = Chosen(), TargetPath = @"C:\out", Name = "a.zip", Files = 1, Bytes = 10, LeftOut = leftOut,
    };

    [Fact]
    public void AStoredNameThatCannotBeExtractedIsADifferentWarningFromAnOmission()
    {
        var plan = Pack() with { Unextractable = 1 };
        var made = new PackResult(PackOutcome.Complete, Reason.None, 0) { Location = @"C:\out\a.zip" };
        const string warning = "有 1 個項目的名稱或上層資料夾名稱不適用，FastFiles 無法解出這些項目。請保留來源。";
        Assert.Equal(warning, ZipText.Unextractable(1));
        Assert.True(ZipText.Warns(plan, made));
        Assert.Contains(warning, ZipText.Summary(plan, made, Size));
        Assert.DoesNotContain("未放入", ZipText.Title(plan, made));
        Assert.Contains(warning, ZipText.Summary(plan, made with { Outcome = PackOutcome.NotRenamed }, Size));
        Assert.DoesNotContain(warning, ZipText.Summary(plan, made with { Outcome = PackOutcome.Cancelled }, Size));
        Assert.DoesNotContain(warning, ZipText.Summary(Pack(), made, Size));
    }

    [Fact]
    public void AnArchiveWithItemsLeftOutIsNotCalledWhole()
    {
        foreach (var outcome in Enum.GetValues<PackOutcome>()) Assert.NotEmpty(ZipText.Title(Pack(), new(outcome, Reason.None, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => ZipText.Title(Pack(), new((PackOutcome)999, Reason.None, 0)));
        var complete = new PackResult(PackOutcome.Complete, Reason.None, 0) { Location = @"C:\out\a.zip" };
        Assert.Equal("已建立 ZIP", ZipText.Title(Pack(), complete));
        Assert.Equal("已建立 ZIP，有項目未放入", ZipText.Title(Pack(new PackLeftOut("x", Reason.UnsupportedLink)), complete));
        Assert.True(ZipText.Warns(Pack(new PackLeftOut("x", Reason.UnsupportedLink)), complete));
        Assert.False(ZipText.Warns(Pack(), complete));
        Assert.True(ZipText.Warns(Pack(), complete with { NotRecorded = true }));
        Assert.True(ZipText.Warns(Pack(), complete with { Left = "temp" }));
        Assert.Equal("已建立，但無法改名", ZipText.Title(Pack(), new(PackOutcome.NotRenamed, Reason.InUse, 0)));
        Assert.Equal("已取消，沒有建立 ZIP", ZipText.Title(Pack(), new(PackOutcome.Cancelled, Reason.Cancelled, 0)));
        Assert.Equal("未建立 ZIP", ZipText.Title(Pack(), new(PackOutcome.Refused, Reason.NameTaken, 0)));
        var refused = new PackResult(PackOutcome.Refused, Reason.SourceChanged, 0) { Left = @"C:\out\~ff-2.tmp" };
        Assert.Equal("建立 ZIP 失敗，請核對暫存檔", ZipText.Title(Pack(), refused));
        Assert.Contains(@"暫存檔可能留在「C:\out\~ff-2.tmp」", ZipText.Summary(Pack(), refused, Size));
        Assert.Equal("未建立 ZIP", ZipText.Title(Pack(), new(PackOutcome.Failed, Reason.SourceChanged, 0)));
        Assert.Equal("結果無法確認", ZipText.Title(Pack(), new(PackOutcome.Unknown, Reason.None, 0)));

        var failed = ZipText.Summary(Pack(), new(PackOutcome.Failed, Reason.SourceChanged, 0)
        {
            Item = @"a\b.txt", Left = @"C:\out\~ff-2.tmp",
        }, Size);
        Assert.Contains(@"出問題的項目　「a\b.txt」", failed);
        Assert.Contains(@"暫存檔可能留在「C:\out\~ff-2.tmp」", failed);
        Assert.Contains("EFS", ZipText.NotPackedItem(new("a.txt", Reason.NotSupported)));
        Assert.Contains("上限", ZipText.Refused(Pack() with { Refused = Reason.NotSupported, Problem = @"deep\x" }));
        Assert.Contains("NTFS", ZipText.Refused(Pack() with { Refused = Reason.NotSupported }));
        Assert.Contains("換一個名稱", ZipText.Refused(Pack() with { Refused = Reason.NameTaken }));
        Assert.Equal("有 2 個項目不會放進 ZIP", ZipText.NotPacked(2));
        Assert.Equal("列完清單後新增的項目不會放進 ZIP。", ZipText.PackScope);
    }

    [Fact]
    public void EveryPackRefusalExplainsWhyTheArchiveCannotBeCreated()
    {
        var plan = Pack();
        foreach (var reason in Enum.GetValues<Reason>().Where(r => r != Reason.None))
        {
            var text = ZipText.Refused(plan with { Refused = reason });
            Assert.StartsWith("無法建立 ZIP。", text);
            Assert.True(text.Length > "無法建立 ZIP。".Length, reason.ToString());
            Assert.DoesNotContain("原因不明", text);
            Harmless(text);
        }
        Assert.Equal("無法建立 ZIP。沒有可放進 ZIP 的項目。", ZipText.Refused(plan with { Refused = Reason.NothingSelected }));
        Assert.Equal("無法建立 ZIP。系統發生錯誤。（代碼 0x00000005）",
            ZipText.Refused(plan with { Refused = Reason.SystemError, WindowsError = 5 }));
    }

    [Fact]
    public void AnOmittedFolderIsNotLabelledAsAProgramAndExplainsAnIncompleteRead()
    {
        const string name = "說明.pdf.exe";
        var folder = new PackLeftOut(name, Reason.IncompleteListing) { IsFolder = true };
        Assert.Equal("資料夾無法完整讀取，請核對權限或稍後再試。\n「說明.pdf.exe」", ZipText.NotPackedItem(folder));
        Assert.Contains(FastFiles.Core.SafeNames.DisguisedNote, ZipText.NotPackedItem(new(name, Reason.UnsupportedLink)));
        Assert.DoesNotContain(FastFiles.Core.SafeNames.DisguisedNote,
            ZipText.NotPackedItem(folder with { Why = Reason.SourceChanged }));
        foreach (var ending in new[] { "/", "\\" })
            Assert.DoesNotContain(FastFiles.Core.SafeNames.DisguisedNote,
                ZipText.LeftOutItem(new(null!, name + ending, ZipRefusal.Name)));
    }

    [Fact]
    public void SuccessfulResultsAndTheirDestinationsReplaceInvisibleCharacters()
    {
        const string folder = @"C:\out\" + Hostile;
        var pack = Pack() with { TargetPath = folder, Items = Chosen("C:\\in\\a\u200Bb") };
        var unpack = Plan() with { TargetPath = folder };
        var location = folder + @"\a.zip";
        var made = new PackResult(PackOutcome.Complete, Reason.None, 0) { Location = location, Files = 1 };
        var extracted = Result(ExtractOutcome.Complete) with { Location = folder + @"\new", Files = 1 };
        var archive = ZipText.Summary(pack, made, Size);
        var files = ZipText.Summary(unpack, extracted, Size);
        foreach (var text in new[] { ZipText.Sources(pack), ZipText.Target(pack), ZipText.Source(unpack), ZipText.NewFolder(unpack),
            ZipText.CurrentPath(Hostile), ZipText.Destination(true, false, folder) })
        {
            Harmless(text);
            Assert.DoesNotContain('\u200B', text);
            Assert.EndsWith("　" + ZipText.Replaced, text);
        }
        Harmless(archive, 2);
        Harmless(files, 2);
        Assert.EndsWith("位置　「" + FastFiles.Core.SafeNames.Shown(location) + "」　" + ZipText.Replaced, archive);
        Assert.EndsWith("位置　「" + FastFiles.Core.SafeNames.Shown(extracted.Location!) + "」　" + ZipText.Replaced, files);
        Assert.Equal(@"來源資料夾　C:\in", ZipText.Sources(Pack()));
        Assert.Equal(@"ZIP　C:\out\a.zip", ZipText.Target(Pack()));
    }

    [Fact]
    public void EachChangedPathInARefusalOrAnUncertainResultCarriesItsOwnWarning()
    {
        var pack = Pack() with { TargetPath = Hostile };
        var refusal = ZipText.Refused(pack with { Refused = Reason.NotSupported, Problem = Hostile });
        Assert.EndsWith("」　" + ZipText.Replaced, refusal);
        var packing = new PackResult(PackOutcome.Unknown, Reason.SystemError, 5) { Item = Hostile, Left = Hostile };
        var unpacking = Result(ExtractOutcome.Unknown) with { Left = Hostile };
        var path = "「" + FastFiles.Core.SafeNames.Shown(Hostile) + "」　" + ZipText.Replaced;
        var packed = ZipText.Summary(pack, packing, Size);
        var unpacked = ZipText.Summary(Plan() with { TargetPath = Hostile }, unpacking, Size);
        Assert.Contains("出問題的項目　" + path, packed);
        Assert.Contains("目的地資料夾　" + path, packed);
        Assert.Contains("暫存檔可能留在" + path, packed);
        Assert.Contains("目的地資料夾　" + path, unpacked);
        Assert.Contains("暫存資料夾可能留在" + path, unpacked);
        Assert.DoesNotContain(ZipText.Replaced, ZipText.Summary(Pack(), packing with { Item = "leaf", Left = "safe" }, Size));
    }

    [Fact]
    public void NoTextCarriesAHostileCharacterAndADisguisedProgramIsMarked()
    {
        var zip = new ZipBytes();
        // The name is refused for its hidden characters and is told among the items left out.
        zip.Add(Hostile, "x");
        zip.Add("說明.pdf.exe", "x");
        var contents = ZipViewTests.Contents(zip);
        var program = contents.Root.Children.Single();
        Assert.Contains(FastFiles.Core.SafeNames.DisguisedNote, ZipText.Row(program, ZipMark.None, Size));
        Assert.Contains(FastFiles.Core.SafeNames.DisguisedNote, ZipText.Detail(program));
        var failure = new ExtractFailure(Hostile, false, ZipFault.Data, Reason.None, 0);
        foreach (var text in (string[])
        [
            ZipText.Name(Hostile), ZipText.Name("first\nsecond"), ZipText.Name("first\r\nsecond"),
            ZipText.Source(Plan()), ZipText.CurrentPath(Hostile), ZipText.Destination(true, false, Hostile),
            ZipText.Refused(Pack() with { Refused = Reason.NotSupported, Problem = Hostile }),
        ]) Harmless(text);
        // The refusal, the quoted name and the replacement notice each own one line.
        Harmless(ZipText.LeftOutItem(contents.LeftOut.Single()), 3);
        Harmless(ZipText.Failure(failure), 3);
        Harmless(ZipText.NotPackedItem(new(Hostile, Reason.InvalidName)), 3);
        string UnpackSummary(string path) => ZipText.Summary(Plan(), Result(ExtractOutcome.Failed) with { Left = path }, Size);
        string PackSummary(string path) => ZipText.Summary(Pack(), new(PackOutcome.Failed, Reason.SystemError, 5) { Item = path }, Size);
        Harmless(UnpackSummary(Hostile), UnpackSummary("ordinary").Split('\n').Length);
        Harmless(PackSummary(Hostile), PackSummary("ordinary").Split('\n').Length);
        Assert.Contains(ZipText.Replaced, ZipText.Failure(failure));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProcessedFilesAreNotShownAsRetainedAfterCleanup(bool cancelled)
    {
        var result = Result(cancelled ? ExtractOutcome.Cancelled : ExtractOutcome.Failed) with { Files = 1, Bytes = 12 };
        var text = ZipText.Summary(Plan(), result, Size);
        Assert.DoesNotContain("已解出", text);
        Assert.Equal("目的地資料夾　「C:\\out」\n沒有留下新資料夾。", text);
    }

    [Fact]
    public void AVeryLongNameKeepsItsEnding()
    {
        var name = new string('長', 5000) + "\U00020000.pdf.exe";
        var shown = ZipText.Name(name);
        Assert.True(shown.Length <= 600);
        Assert.EndsWith(".pdf.exe", shown);
        Assert.DoesNotContain(ZipText.Replaced, ZipText.CurrentPath(name));
        Assert.True(FastFiles.Core.SafeNames.IsWellFormedUtf16(shown));
    }

    [Fact]
    public void TheOfferedNameIsOfTheItemOrTheFolder()
    {
        Assert.Equal("月結.zip", ZipText.DefaultName(@"C:\work", [Item("月結.docx")]));
        Assert.Equal("v1.2.zip", ZipText.DefaultName(@"C:\work", [Item("v1.2", folder: true)]));
        Assert.Equal(".gitignore.zip", ZipText.DefaultName(@"C:\work", [Item(".gitignore")]));
        Assert.Equal("work.zip", ZipText.DefaultName(@"C:\data\work\", [Item("a"), Item("b")]));
        Assert.Equal("壓縮檔.zip", ZipText.DefaultName(@"C:\", [Item("a"), Item("b")]));
        Assert.Equal("壓縮檔.zip", ZipText.DefaultName(@"C:\work", [Item(Hostile)]));
    }

    [Theory]
    [InlineData("a", "a.zip")]
    [InlineData("a.ZIP", "a.ZIP")]
    [InlineData("a b.ZiP", "a b.ZiP")]
    [InlineData("月 結", "月 結.zip")]
    [InlineData(".gitignore", ".gitignore.zip")]
    [InlineData("v1.2", "v1.2.zip")]
    public void TheEndingIsAddedWhereItIsMissing(string typed, string name)
    {
        Assert.Equal(name, ZipText.ArchiveName(typed));
        Assert.Null(ZipText.NameProblem(typed));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("　")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a.")]
    [InlineData("a ")]
    [InlineData("a\u00a0")]
    [InlineData(".zip")]
    [InlineData(".ZIP")]
    [InlineData("  .zip")]
    [InlineData("　.ZIP")]
    [InlineData("..zip")]
    [InlineData("...zip")]
    [InlineData("a..zip")]
    [InlineData("a .ZiP")]
    [InlineData("a　.zip")]
    [InlineData("foo.zip ")]
    [InlineData("foo.zip.")]
    [InlineData("a:b")]
    [InlineData(@"a\b")]
    [InlineData("a/b")]
    [InlineData("CON")]
    [InlineData("a\u202Eb")]
    [InlineData("a\tb")]
    public void ABadNameIsExplained(string typed) => Assert.False(string.IsNullOrEmpty(ZipText.NameProblem(typed)));

    [Fact]
    public void TheLengthLimitCountsTheExtensionExactlyOnce()
    {
        var stem = new string('a', 251);
        Assert.Null(ZipText.NameProblem(stem));
        Assert.Equal(255, ZipText.ArchiveName(stem).Length);
        Assert.Null(ZipText.NameProblem(stem + ".ZIP"));
        Assert.Equal("名稱太長。", ZipText.NameProblem(stem + "a"));
        Assert.Equal("名稱太長。", ZipText.NameProblem(stem + "a.zip"));
    }
}

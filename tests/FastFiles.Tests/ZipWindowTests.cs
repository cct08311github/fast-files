using System.Text.RegularExpressions;
using FastFiles.App;
using FastFiles.Core;
using FastFiles.Core.Archives;
using FastFiles.Core.Operations;
using FastFiles.Tests.Archives;
using Xunit;

namespace FastFiles.Tests;

// Exercise the decisions in memory. Source checks supplement the packaged desktop's keyboard and file tests.
public sealed partial class ZipWindowTests
{
    private static readonly string[] Files =
    [
        "ZipWindow.cs", "ExtractConfirmWindow.cs", "PackOptionsWindow.cs", "PackConfirmWindow.cs", "ZipResultWindow.cs", "PackResultWindow.cs",
    ];

    private static string Read(string file) => File.ReadAllText(Path.Combine(Source.App, file)).ReplaceLineEndings("\n");

    [GeneratedRegex("""\b(?:(?:Label|Press)\(\s*|SetAutomationId\(\w+,\s*)([^,)\r\n]+)""")]
    private static partial Regex Ids();

    [Fact]
    public void ContrastProbeKeepsItsPipeProtocolAndSeparatesRedactedDiagnostics()
    {
        Assert.Equal("FileNotFoundException", DiagnosticLog.Category(new FileNotFoundException("detail", @"C:\Grove\leaf.zip")));
        Assert.Equal("other", DiagnosticLog.Category(new UnlistedError("detail")));
        var source = Read("ZipContrastProbeWindow.cs");
        var check = Source.Method(source, "private async Task Check()");
        Assert.Contains("""output.Write(passed ? "CHECKED"u8 : "FAILED"u8);""", check);
        Assert.Contains("DiagnosticLog.Category(", check);
        Assert.Contains("""Console.Error.WriteLine($"ZIP {stage} {category}");""", check);
        Assert.DoesNotContain(".Message", check);
        Assert.DoesNotContain(".GetType(", check);
        Assert.Contains("ZipProbeStage.Read", source);
        Assert.Contains("ZipProbeStage.Contrast", source);
        Assert.Contains("ZipProbeStage.Button", source);
    }

    private sealed class UnlistedError(string message) : Exception(message);

    [Fact]
    public void ArchiveWindowSourcesDeclareExpectedIdsAndAvoidDirectReportAndFileOperationReferences()
    {
        var found = new HashSet<string>();
        foreach (var file in Files)
        {
            var text = Read(file);
            var here = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match match in Ids().Matches(text))
            {
                var expression = match.Groups[1].Value.Trim();
                if (expression == "\"ZipSort\" + order")
                    foreach (var order in Enum.GetValues<ZipSort>()) Check("ZipSort" + order);
                else
                {
                    Assert.Matches("^\"(Zip|Pack)[A-Za-z0-9]+\"$", expression);
                    Check(expression[1..^1]);
                }
            }
            void Check(string id)
            {
                Assert.True(here.Add(id), $"Duplicate control in {file}: {id}");
                found.Add(id);
            }
            // File work and reporting belong to the caller.
            Assert.DoesNotContain("Reports", text);
            Assert.DoesNotContain("FileOperations", text);
        }
        foreach (var id in (string[])
        [
            "ZipWindow", "ZipRows", "ZipFilter", "ZipCoding", "ZipCodingError", "ZipTarget", "ZipUp", "ZipToggle", "ZipCheckShown", "ZipClear",
            "ZipSortName", "ZipSortSize", "ZipSortTime",
            "ZipUnpackAll", "ZipUnpackChecked", "ZipClose", "ZipConfirmWindow", "ZipConfirmProceed", "ZipConfirmCancel",
            "ZipExpandsWindow", "ZipExpandsProceed", "ZipExpandsCancel", "PackOptionsWindow", "PackName", "PackTarget",
            "PackHidden", "PackContinue", "PackCancel", "PackConfirmWindow", "PackConfirmHidden", "PackScope", "PackProceed",
            "PackConfirmCancel", "ZipResultWindow",
            "ZipResultClose", "PackResultWindow", "PackResultClose",
        ]) Assert.Contains(id, found);
    }

    [Theory]
    [InlineData("ExtractConfirmWindow.cs", 2)]
    [InlineData("PackConfirmWindow.cs", 1)]
    public void ConfirmationSourcesSetCancelAsDefaultAndGuardEnterAndEscape(string file, int questions)
    {
        var text = Read(file);
        Assert.Equal(questions, Count(text, "cancel.IsDefault = true;"));
        Assert.Equal(questions, Count(text, "cancel.IsCancel = true;"));
        Assert.Equal(questions, Count(text, "Actions(cancel, proceed);"));
        Assert.Equal(questions, Count(text, "else if (e.Key == Key.Enter && proceed.IsKeyboardFocusWithin) e.Handled = true;"));
        Assert.Equal(questions, Count(text, "if (e.Key == Key.Escape) { e.Handled = true; Close(false); }"));

        static int Count(string text, string part) => text.Split(part).Length - 1;
    }

    [Fact]
    public async Task AFailedSecondQuestionCancelsAndRethrowsWhenReadingTheResult()
    {
        var text = Read("ExtractConfirmWindow.cs");
        Assert.Contains("internal async Task<bool> Confirm(Window owner) => _confirmation.Result(await ShowDialog<bool>(owner));",
            Regex.Replace(text, @"\s+", " "));
        InOrder(Source.Method(text, "internal ExtractConfirmWindow("), "_confirmation.Proceed(refused, plan.ExpandsALot ? AskAgain : null,",
            "if (IsVisible) Close(answer);", "new ExtractExpandsWindow(");
        InOrder(Source.Method(Read("MainWindow.Zip.cs"), "private async Task OpenZip("),
            "await new ExtractConfirmWindow(plan).Confirm(this)", "if (!confirmed", "await RunZip(");
        var question = new ExtractConfirmation();
        var error = new InvalidOperationException();
        var answers = new List<bool>();
        await question.Proceed(false, () => Task.FromException<bool>(error), answers.Add);
        await question.Proceed(false, null, answers.Add);
        Assert.Equal([false], answers);
        Assert.Same(error, Assert.Throws<InvalidOperationException>(() => question.Result(false)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailedCancellationAfterAnErrorCannotEscapeTheClickOrAuthorizeExtraction(bool failedWhileAsking)
    {
        var question = new ExtractConfirmation();
        var original = new InvalidOperationException();
        var closing = new IOException();
        var answers = new List<bool>();
        await question.Proceed(false, () => failedWhileAsking ? Task.FromException<bool>(original) : Task.FromResult(true),
            answer =>
            {
                answers.Add(answer);
                if (answer) throw original;
                throw closing;
            });
        await question.Proceed(false, null, answers.Add);
        Assert.Equal(failedWhileAsking ? new[] { false } : new[] { true, false }, answers);
        foreach (var confirmed in new[] { false, true })
        {
            var error = Assert.Throws<AggregateException>(() => question.Result(confirmed));
            Assert.Collection(error.InnerExceptions, first => Assert.Same(original, first), second => Assert.Same(closing, second));
        }
    }

    [Fact]
    public async Task TheSecondQuestionCannotBeBypassedByARepeatedClick()
    {
        var question = new ExtractConfirmation();
        var answers = new List<bool>();
        await question.Proceed(true, null, answers.Add);
        Assert.Empty(answers);
        Assert.False(question.Result(true));
        var asking = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var open = question.Proceed(false, () => asking.Task, answers.Add);
        await question.Proceed(false, null, answers.Add);
        Assert.Empty(answers);
        asking.SetResult(false);
        await open;
        Assert.Empty(answers);
        await question.Proceed(false, () => Task.FromResult(true), answers.Add);
        await question.Proceed(false, null, answers.Add);
        Assert.Equal([true], answers);
        Assert.True(question.Result(true));
        Assert.False(question.Result(false));
    }

    [Fact]
    public void TheDestinationAndCodingSelectorsAreWiredToTheWheelGuard()
    {
        Assert.Contains("GuardWheel(target);", Read("PackOptionsWindow.cs"));
        Assert.Contains("GuardWheel(target);", Read("ZipWindow.cs"));
        Assert.Contains("GuardWheel(coding);", Read("ZipWindow.cs"));
        InOrder(Read("OperationWindow.cs"), "GuardWheel(ComboBox choice)", "choice.AddHandler(PointerWheelChangedEvent",
            "if (choice.IsDropDownOpen) return;", "e.Handled = true;", "e.Delta.Y", "_scroll.Offset =",
            "RoutingStrategies.Tunnel");
    }

    [Fact]
    public void TheProgressWindowSourceDescribesCleanupAndVerification()
    {
        var text = Read("OperationProgressWindow.cs");
        Assert.Contains("取消時會保留已建立的暫存資料夾，結果會列出位置。", text);
        Assert.Contains("取消時會保留已建立的暫存 ZIP，結果會列出位置。", text);
        Assert.DoesNotContain("取消後會移除已解出的項目。", text);
        Assert.DoesNotContain("取消後會移除未完成的 ZIP。", text);
        Assert.Contains("2 * bytes", text);
        Assert.Contains("壓縮與核對合計", text);
    }

    [Fact]
    public void OpenZipSourceAwaitsArchiveReleaseBeforeShowingTheResult()
    {
        var text = Read("MainWindow.Zip.cs");
        InOrder(Source.Method(text, "private async Task OpenZip("), "HeldArchive? archive", "try\n", "await ReadZip<", "archive = opened.Archive;",
            "ZipView.Read(archive.Reader", "await new ZipWindow(", "view.ChangeCoding(held.Reader",
            "checking.PrepareExtract(held, view.Contents, request.Selected", "await new ExtractConfirmWindow(",
            "await RunZip(", "engine.RunExtract(", "finally", "archive.Dispose", "CancellationToken.None",
            "await pane.WaitForClose(closing", "pane.Visit == visit", "catch (Exception closeError)", "Program.Reports",
            "new ZipResultWindow(");
        Assert.Equal(1, text.Split("archive.Dispose").Length - 1);
        InOrder(Source.Method(Read("MainWindow.Files.cs"), "private async Task FileWork("),
            "_fileStop = stop;", "await work(", "finally", "_fileStop = null;");
        InOrder(Source.Method(Read("MainWindow.Background.cs"), "public void ToBackground()"),
            "if (_fileStop is not null) return;", "_hidden = true;");
    }

    [Fact]
    public async Task ASlowCloseWaitsForReleaseAndDoesNotOverwriteASecondNotice()
    {
        var shown = new List<string?>();
        PaneNotes? pane = null;
        pane = new PaneNotes(() => shown.Add(pane!.Text));
        const string waiting = "正在關閉 ZIP";
        await pane.WaitForClose(Task.CompletedTask, Task.CompletedTask, () => true, waiting);
        Assert.Empty(shown);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var close = pane.WaitForClose(release.Task, Task.CompletedTask, () => true, waiting);
        Assert.Equal(waiting, pane.Text);
        Assert.False(close.IsCompleted);
        release.SetResult();
        await close;
        Assert.Equal([waiting, null], shown);

        release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        close = pane.WaitForClose(release.Task, Task.CompletedTask, () => true, waiting);
        var failure = new IOException();
        release.SetException(failure);
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => close));
        Assert.Null(pane.Text);

        release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        close = pane.WaitForClose(release.Task, Task.CompletedTask, () => true, waiting);
        pane.Set(waiting); // The same words, from another operation.
        release.SetResult();
        await close;
        Assert.Equal(waiting, pane.Text);
        foreach (var current in new[] { false, true })
        {
            pane.Set(current ? "留意結果" : null);
            shown.Clear();
            release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            close = pane.WaitForClose(release.Task, Task.CompletedTask, () => current, waiting);
            Assert.False(close.IsCompleted);
            release.SetResult();
            await close;
            Assert.Empty(shown);
        }
    }

    [Fact]
    public void TheArchiveCommandsAreWiredToRetireUndoAndCreateAJournalAfterConfirmation()
    {
        var text = Read("MainWindow.Zip.cs");
        Assert.Equal(2, text.Split("await RunZip(").Length - 1);
        Assert.Equal(2, text.Split("new ReadOnlyJournal()").Length - 1);
        Assert.Equal(1, text.Split("_history.Retire()").Length - 1);
        Assert.Equal(1, text.Split("submitted();").Length - 1);
        Assert.Equal(1, text.Split("new FileJournal()").Length - 1);
        InOrder(Source.Method(text, "private async Task OpenZip("), "new ReadOnlyJournal()", "await new ExtractConfirmWindow(",
            "if (!confirmed", "await RunZip(", "engine.RunExtract(");
        InOrder(Source.Method(text, "private async Task CreateZip("), "new ReadOnlyJournal()", "checking.PreparePack(",
            "await new PackConfirmWindow(plan)", "if (!confirmed", "await RunZip(", "engine.RunPack(plan,");
        InOrder(Source.Method(Read("PackConfirmWindow.cs"), "internal PackConfirmWindow("), "if (!refused)",
            "Label(\"PackAmount\", ZipText.Amount(plan,", "Label(\"PackScope\", ZipText.PackScope,", "Press(\"PackProceed\",");
        InOrder(Source.Method(text, "private async Task<T?> RunZip<T>("), "progress.ShowDialog(this)",
            "if (!current())", "_history.Retire();", "submitted();",
            "new FileJournal()", "TaskCreationOptions.LongRunning", "RefreshAfterOperation(_left)", "RefreshAfterOperation(_right)");
    }

    private static void InOrder(string text, params string[] fragments)
    {
        var next = 0;
        foreach (var fragment in fragments)
        {
            var index = text.IndexOf(fragment, next, StringComparison.Ordinal);
            Assert.True(index >= 0, $"Missing or out of order: {fragment}");
            next = index + fragment.Length;
        }
    }

    [Fact]
    public void OpeningTheVisibleArchiveKeepsThePaneWarningAcrossNameCodings()
    {
        static string Size(long bytes) => $"{bytes} B";
        var zip = new ZipBytes();
        zip.Add([0xA4, 0xA4, .. ".txt"u8], [1]).Flags = 0;
        zip.Add("locked.txt", "x").Flags |= 1;
        var rig = new ExtractRig(zip, "visible.bin");
        rig.Disk.AddFile(ExtractRig.In, "hidden.zip", "hidden");
        rig.Disk.AddFile(ExtractRig.In, "another.zip", "hidden");
        rig.Remember();
        var listing = rig.Disk.List(ExtractRig.In);
        var visible = listing.Entries.ToArray().Single(entry => entry.Name == "visible.bin");
        var items = Selection.FromChoice(listing, new([visible], 2), out var why);
        Assert.Equal(Reason.None, why);
        Assert.NotNull(items);
        Assert.Equal("visible.bin", Assert.Single(items.Items).Name);
        using (var archive = rig.Engine().OpenArchive(items, default).Archive)
        {
            Assert.NotNull(archive);
            foreach (var coding in new[] { ZipNameCoding.Gbk, ZipNameCoding.Big5 })
            {
                var (view, problem) = ZipView.Read(archive.Reader, coding, true, default);
                Assert.Null(problem);
                Assert.NotNull(view);
                const string summary = "1 個檔案，展開後 1 B，1 個項目不處理";
                Assert.Equal(summary, ZipText.Summary(view, Size));
                Assert.Equal(summary + "。來源窗格另有 2 個已選取但沒有顯示，這次沒有包含。", ZipText.Summary(view, Size, items.SaysLeftOut));
                Assert.Empty(ZipText.Checked(view, Size));
            }
        }
        Assert.Empty(rig.Journal.Records);
        Assert.Null(rig.Made);
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
        InOrder(Source.Method(Read("MainWindow.Zip.cs"), "private async Task OpenZip("),
            "while (true)", "new ZipWindow(held.Name, view, here, there, stacked, items.SaysLeftOut, problem)",
            "view.ChangeCoding(held.Reader, coding", "continue;");
        Assert.Contains("Label(\"ZipCodingError\", codingWarning,", Read("ZipWindow.cs"));
        Assert.Contains("Label(\"ZipSummary\", ZipText.Summary(view, FileList.ShowSize, sourceLeftOut)", Read("ZipWindow.cs"));
    }

    [Fact]
    public void ExtractingOnTheSameSidePreservesOccupiedNamesAndLeavesEncryptedItemsOut()
    {
        var zip = new ZipBytes();
        zip.Add("ok.txt", "contents");
        zip.Add("locked.txt", "secret").Flags |= 1;
        zip.Add("locked/", "").Flags |= 1;
        var rig = new ExtractRig(zip);
        rig.Disk.AddFile(ExtractRig.In, "a", "keep");
        rig.Remember();
        var engine = rig.Engine();
        using (var archive = rig.Open(engine).Archive)
        {
            Assert.NotNull(archive);
            var (view, problem) = ZipView.Read(archive.Reader, ZipNameCoding.Automatic, false, default);
            Assert.Null(problem);
            Assert.NotNull(view);
            Assert.False(view.ToOther);
            var locked = view.Rows.Where(row => row.Refusal == ZipRefusal.Encrypted).ToArray();
            Assert.Equal(2, locked.Length);
            Assert.All(locked, row => Assert.Equal(ZipChecking.NotAllowed, view.Toggle(row)));
            var plan = engine.PrepareExtract(archive, view.Contents, null, view.ToOther ? ExtractRig.Out : ExtractRig.In, default);
            Assert.Equal((Reason.None, "a (2)"), (plan.Refused, plan.Name));
            Assert.Equal(2, plan.LeftOut.Count);
            Assert.Empty(rig.Journal.Records);
            var result = engine.RunExtract(plan, null, default);
            Assert.Equal((ExtractOutcome.Complete, ExtractRig.In + @"\a (2)"), (result.Outcome, result.Location));
            var file = Assert.Single(rig.Disk.Find(result.Location!)!.Children);
            Assert.Equal(("ok.txt", "contents"), (file.Name, rig.Disk.Text(file)));
        }
        Assert.Null(rig.Made);
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept(ExtractRig.In);
        InOrder(Source.Method(Read("MainWindow.Zip.cs"), "private async Task OpenZip("),
            "var target = request.ToOther ? there : here;", "checking.PrepareExtract(");
    }

    [Fact]
    public void ASecondEngineCanUnpackOnlyTheCheckedItemsFromTheReadOnlyPlan()
    {
        var zip = new ZipBytes();
        zip.Add("chosen", "one");
        zip.Add("other", "two");
        var rig = new ExtractRig(zip, "data.bin", ExtractRig.Mark);
        var reads = new MemoryJournal();
        var checking = rig.Engine(journal: reads);
        using (var archive = rig.Open(checking).Archive)
        {
            Assert.NotNull(archive);
            var (view, problem) = ZipView.Read(archive.Reader, ZipNameCoding.Automatic, true, default);
            Assert.Null(problem);
            Assert.NotNull(view);
            Assert.Equal(ZipChecking.Done, view.Toggle(view.Rows.Single(item => item.Name == "chosen")));
            var plan = checking.PrepareExtract(archive, view.Contents, view.Selected, ExtractRig.Out, default);
            Assert.Equal(Reason.None, plan.Refused);
            Assert.Null(rig.Made);
            Assert.Empty(rig.Journal.Records);
            var result = rig.Engine().RunExtract(plan, null, default);
            Assert.Equal(ExtractOutcome.Complete, result.Outcome);
            Assert.Equal("chosen", Assert.Single(ExtractRig.Below(rig.Made!)).Key);
        }
        Assert.Empty(reads.Records);
        Assert.NotEmpty(rig.Journal.Records);
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Fact]
    public void UnpackingUsesTheChecksEvenAfterShowingOnlyAnUncheckedFile()
    {
        static string Size(long bytes) => $"{bytes} B";
        var zip = new ZipBytes();
        zip.Add("garden/ash.txt", "green");
        zip.Add("garden/oak.txt", "red");
        zip.Add("garden/pine.bin", "skip");
        zip.Add("root.txt", "root");
        zip.Add("../out.txt", "deny");
        var rig = new ExtractRig(zip, "picked.zip", ExtractRig.Mark);
        var reads = new MemoryJournal();
        var checking = rig.Engine(journal: reads);
        using (var archive = rig.Open(checking).Archive)
        {
            Assert.NotNull(archive);
            var (view, problem) = ZipView.Read(archive.Reader, ZipNameCoding.Automatic, true, default);
            Assert.Null(problem);
            Assert.NotNull(view);
            Assert.Equal("4 個檔案，展開後 16 B，1 個項目不處理", ZipText.Summary(view, Size));
            Assert.True(view.Enter(view.Rows[0]));
            Assert.Equal("ZIP 裡的 garden", ZipText.CurrentPath(view.Path));
            view.Sort(ZipSort.Size, false);
            view.Filter = "txt";
            Assert.Equal(["oak.txt", "ash.txt"], view.Rows.Select(n => n.Name));
            Assert.Equal(ZipChecking.Done, view.CheckAllShown());
            Assert.Equal((2L, 8L), view.SelectedTotals);
            ExtractPlan Plan() => checking.PrepareExtract(archive, view.Contents, view.Selected, ExtractRig.Out, default);
            var first = Plan();
            Assert.Equal("2 個檔案、0 個資料夾，展開後 8 B", ZipText.Amount(first, Size));
            Assert.Null(rig.Made);
            Assert.Empty(rig.Journal.Records);

            view.Filter = "pine";
            Assert.Equal("pine.bin", Assert.Single(view.Rows).Name);
            var plan = Plan();
            Assert.Equal(Reason.None, plan.Refused);
            Assert.False(plan.Whole);
            Assert.Equal(ZipText.Amount(first, Size), ZipText.Amount(plan, Size));
            Assert.Empty(plan.LeftOut);
            Assert.Empty(reads.Records);
            var result = rig.Engine().RunExtract(plan, null, default);
            Assert.Equal("解壓縮完成", ZipText.Title(result));
            var files = ExtractRig.Below(rig.Made!);
            Assert.Equal(["ash.txt", "oak.txt"], files.Keys.Order(StringComparer.Ordinal));
            Assert.Equal("green"u8.ToArray(), files["ash.txt"].Data);
            Assert.Equal("red"u8.ToArray(), files["oak.txt"].Data);
            Assert.All(files.Values, file => Assert.Equal(ExtractRig.Mark,
                System.Text.Encoding.ASCII.GetString(file.Streams[ExtractRig.Stream])));
        }
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void AFolderWithNoUsableFilesCanStillBeUnpacked(bool whole, bool encryptedChild)
    {
        static string Size(long bytes) => $"{bytes} B";
        var zip = new ZipBytes();
        zip.Add("garden/");
        if (encryptedChild) zip.Add("garden/locked.txt", "x").Flags |= 1;
        var rig = new ExtractRig(zip, "boxes.zip");
        var checking = rig.Engine(journal: new MemoryJournal());
        using (var archive = rig.Open(checking).Archive)
        {
            Assert.NotNull(archive);
            var (view, problem) = ZipView.Read(archive.Reader, ZipNameCoding.Automatic, true, default);
            Assert.Null(problem);
            Assert.NotNull(view);
            Assert.True(view.CanUnpack);
            Assert.Equal("只有資料夾可以解壓縮" + (encryptedChild ? "，1 個項目不處理" : ""), ZipText.Summary(view, Size));
            Assert.Equal(ZipChecking.Done, view.CheckAllShown());
            var plan = checking.PrepareExtract(archive, view.Contents, whole ? null : view.Selected, ExtractRig.Out, default);
            Assert.Equal(Reason.None, plan.Refused);
            Assert.Equal(whole ? "garden" : "boxes", plan.Name);
            Assert.Equal((0L, whole ? 0L : 1L, 0L), (plan.Files, plan.Folders, plan.Bytes));
            Assert.Equal((whole ? "只建立新資料夾，0 個檔案，展開後 0 B" : "0 個檔案、1 個資料夾，展開後 0 B")
                + (encryptedChild ? "\n1 個項目不處理。" : ""), ZipText.Amount(plan, Size));
            Assert.Null(rig.Made);
            Assert.Empty(rig.Journal.Records);
            var result = rig.Engine().RunExtract(plan, null, default);
            Assert.Equal(ExtractOutcome.Complete, result.Outcome);
            Assert.StartsWith("已建立資料夾，沒有解出檔案。", ZipText.Summary(plan, result, Size));
            var made = rig.Made!;
            Assert.Equal(plan.Name, made.Name);
            var garden = whole ? made : Assert.Single(made.Children);
            Assert.True(garden.IsFolder);
            Assert.Equal("garden", garden.Name);
            Assert.Empty(garden.Children);
        }
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Theory]
    [InlineData("a.txt", false)]
    [InlineData("dir", true)]
    public void PackingOnlyTheVisibleCheckAlsoReportsTheHiddenOne(string shown, bool containsLink)
    {
        const string hidden = "另有 1 個已選取但沒有顯示，這次沒有包含。";
        var rig = PackRig.Tree();
        var listing = rig.Disk.List(PackRig.In);
        var item = listing.Entries.ToArray().Single(entry => entry.Name == shown);
        var items = Selection.FromChoice(listing, new([item], 1), out var why);
        Assert.Equal(Reason.None, why);
        Assert.NotNull(items);
        Assert.Equal(hidden, items.SaysLeftOut);
        var reads = new MemoryJournal();
        var plan = rig.Plan(rig.Engine(journal: reads), items);
        Assert.Equal(Reason.None, plan.Refused);
        Assert.Equal(hidden, plan.Items.SaysLeftOut);
        Assert.Equal(containsLink ? 1 : 0, plan.LeftOut.Count);
        Assert.Empty(rig.Made);
        Assert.Empty(rig.Journal.Records);

        var result = rig.Engine().RunPack(plan, null, default);
        Assert.Equal(PackOutcome.Complete, result.Outcome);
        var kept = PackRig.TreeEntries.Where(pair => pair.Key == shown || pair.Key.StartsWith(shown + "/", StringComparison.Ordinal));
        var packed = PackRig.Entries(Assert.Single(rig.Made));
        Assert.Equal(kept.OrderBy(p => p.Key, StringComparer.Ordinal), packed.OrderBy(p => p.Key, StringComparer.Ordinal));
        Assert.Equal("已建立 ZIP，有項目未放入", ZipText.Title(plan, result));
        Assert.True(ZipText.Warns(plan, result));
        var summary = ZipText.Summary(plan, result, n => $"{n} B");
        Assert.Equal(1, summary.Split('\n').Count(line => line == hidden));
        Assert.Equal(containsLink, summary.Contains("1 個項目沒有放進 ZIP。", StringComparison.Ordinal));
        Assert.DoesNotContain("0 個項目沒有放進 ZIP。", summary);
        Assert.DoesNotContain("2 個項目沒有放進 ZIP。", summary);
        Assert.Empty(reads.Records);
        Assert.NotEmpty(rig.Journal.Records);
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Fact]
    public void PlanningAndWritingTheNewArchiveUseDifferentJournals()
    {
        var rig = PackRig.Tree();
        var reads = new MemoryJournal();
        var plan = rig.Plan(rig.Engine(journal: reads));
        Assert.Equal(Reason.None, plan.Refused);
        Assert.Empty(rig.Made);
        Assert.Empty(rig.Journal.Records);
        var result = rig.Engine().RunPack(plan, null, default);
        Assert.Equal(PackOutcome.Complete, result.Outcome);
        Assert.Empty(reads.Records);
        Assert.NotEmpty(rig.Journal.Records);
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }
}

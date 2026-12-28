using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class ReplacementPlanTests
{
    private const string From = @"C:\left", To = @"C:\right", Across = @"D:\right", Name = "elm.bin";
    private const string Bud = ":bud:$DATA";
    private readonly FakeFiles _disk = new();
    private readonly MemoryJournal _journal = new();
    private readonly FakeFiles.Node _source, _old;

    public ReplacementPlanTests()
    {
        _disk.AddFolder(@"C:\", "left");
        _disk.AddFolder(@"C:\", "right");
        _disk.AddVolume(@"D:\", 2);
        _disk.AddFolder(@"D:\", "right");
        _source = _disk.AddFile(From, Name, "new");
        _source.Streams[Bud] = [13, 17];
        _old = _disk.AddFile(To, "Elm.bin", "prior");
        _old.Streams[":leaf:$DATA"] = [7];
    }

    [Theory]
    [InlineData(OperationKind.Copy)]
    [InlineData(OperationKind.Move)]
    public void CaseTwinsAreNeverAutomaticallyAppliedToOneDestination(OperationKind kind)
    {
        _disk.AddFile(From, "ELM.bin", "other");
        _disk.AddFile(From, "oak.bin", "green");
        _disk.AddFile(To, "oak.bin", "tan");
        var engine = Engine();
        var plan = engine.PrepareInteractive(new(kind, _disk.Choose(From, "oak.bin", Name, "ELM.bin"), To, null), default);
        Assert.Equal(3, plan.Items.Count);
        Assert.All(plan.Items.Skip(1), item => Assert.Equal(Reason.CaseTwin, item.Refused));
        var choices = engine.DecideConflicts(plan);
        Assert.Equal(0, choices.Remaining);
        Assert.Equal(Reason.None, choices.Choose(ConflictChoice.Overwrite, true));
        var answer = choices.Confirm();
        Assert.Equal(ConflictChoice.Overwrite, answer.For(0));
        Assert.Equal(ConflictChoice.Unanswered, answer.For(1));
        Assert.Equal(ConflictChoice.Unanswered, answer.For(2));
        Assert.Empty(_disk.TransferCalls);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OverwriteForTheRestLeavesTheOneThatMayNotBeOverwrittenUnanswered(bool locked)
    {
        _disk.AddFile(From, "oak.bin", "green");
        _disk.AddFile(From, "bay.bin", "leaf");
        var second = _disk.AddFile(To, "oak.bin", "tan");
        _disk.AddFile(To, "bay.bin", "red");
        if (locked) second.Attributes |= FileAttributes.ReadOnly;
        var engine = Engine();
        var plan = engine.PrepareInteractive(
            new(OperationKind.Copy, _disk.Choose(From, Name, "oak.bin", "bay.bin"), To, null), default);
        var mayNot = plan.Items.Where(i => !i.Conflict!.MayOverwrite).Select(i => i.Number).ToArray();
        Assert.Equal(locked ? 1 : 0, mayNot.Length);
        var choices = engine.DecideConflicts(plan);
        Assert.DoesNotContain(choices.Current!.Number, mayNot);
        Assert.Equal(Reason.None, choices.Choose(ConflictChoice.Overwrite, true));
        if (locked)
        {
            // It is still asked about, on its own, and takes only an answer that keeps the file.
            Assert.Equal(mayNot[0], choices.Current!.Number);
            Assert.Equal(Reason.ReadOnlyTarget, choices.Choose(ConflictChoice.Overwrite, false));
            Assert.Equal(Reason.None, choices.Choose(ConflictChoice.Skip, false));
        }
        Assert.Null(choices.Current);
        var answer = choices.Confirm();
        Assert.All(plan.Items, i => Assert.Equal(mayNot.Contains(i.Number) ? ConflictChoice.Skip : ConflictChoice.Overwrite,
            answer.For(i.Number)));
    }

    [Fact]
    public void AcrossVolumesAGroupCountsTheSecondComparisonOnlyForEligibleReplacements()
    {
        _disk.AddFile(Across, Name, "old");
        _disk.AddFile(From, "oak.bin", "abcd");
        _disk.AddFile(From, "bay.bin", "x").Streams[Bud] = [5, 7];
        _disk.AddFile(Across, "bay.bin", "leaf").Attributes |= FileAttributes.ReadOnly;
        var request = new OperationRequest(OperationKind.Move, _disk.Choose(From, Name, "oak.bin", "bay.bin"), Across, null);
        var plan = Engine().PrepareInteractive(request, default);
        Assert.True(plan.AcrossVolumes && plan.RemoveVerifiedSource);
        Assert.Equal(3, plan.Files);
        Assert.True(plan.Items[0].Conflict!.MayOverwrite);
        Assert.Null(plan.Items[1].Conflict);
        Assert.Equal(Reason.ReadOnlyTarget, plan.Items[2].Conflict!.WhyNot);
        Assert.False(plan.Items[2].Conflict!.MayOverwrite);
        Assert.Equal(3 * 5 + 2 * 4 + 2 * 3, plan.Bytes);
        Assert.Empty(_disk.TransferCalls);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FullProgressIncludesTheOtherItemsAndCannotWrap(bool moving)
    {
        var last = (long.MaxValue - 5) / (moving ? 3 : 1);
        Assert.Equal(5 + last * (moving ? 3 : 1), FileOperations.ReplacementBudget(12, 7, last, moving));
        Assert.Null(FileOperations.ReplacementBudget(12, 7, last + 1, moving));
        Assert.Null(FileOperations.ReplacementBudget(long.MaxValue, -1, 0, moving));
        Assert.Null(FileOperations.ReplacementBudget(0, 1, 0, moving));
        Assert.Null(FileOperations.ReplacementBudget(1, 1, -1, moving));
    }

    private OperationRequest Request(OperationKind kind, string target = To) =>
        new(kind, _disk.Choose(From, Name), target, null);

    private FileOperations Engine() => new(_disk, _journal);

    [Theory]
    [InlineData(OperationKind.Copy, false)]
    [InlineData(OperationKind.Copy, true)]
    [InlineData(OperationKind.Move, false)]
    [InlineData(OperationKind.Move, true)]
    public void OnlyTheInteractivePlanOffersTheVerifiedConflict(OperationKind kind, bool otherVolume)
    {
        var target = otherVolume ? Across : To;
        var old = otherVolume ? _disk.AddFile(target, _old.Name, "other") : _old;
        var request = Request(kind, target);
        var before = _disk.Snapshot();
        var log = new Faulty(_disk, _journal);
        var engine = new FileOperations(log, _journal);
        var basic = engine.Prepare(request, default);
        var transfer = otherVolume && kind == OperationKind.Move;
        if (transfer) Assert.Equal(Reason.OtherVolume, Assert.Single(basic.Items).Refused);
        else Assert.False(Assert.Single(basic.Items).Conflict!.MayOverwrite);
        var plan = engine.PrepareInteractive(request, default);
        Assert.True(plan.IsOriginal);
        Assert.Same(request, plan.Request);
        Assert.Equal(transfer, plan.AcrossVolumes);
        Assert.Equal(transfer, plan.RemoveVerifiedSource);
        var item = Assert.Single(plan.Items);
        Assert.Equal(Reason.None, item.Refused);
        var conflict = Assert.IsType<Conflict>(item.Conflict);
        Assert.True(conflict.MayOverwrite);
        Assert.Equal(Reason.None, conflict.WhyNot);
        Assert.Equal(old.Name, conflict.ExistingName);
        Assert.Equal((UInt128)old.Id, conflict.Target.Id.File);
        Assert.Equal((UInt128)_source.Id, item.Source.Id.File);
        Assert.Equal(1, plan.Files);
        Assert.Equal(new NamedStream(Bud, 2), Assert.Single(item.TransferStreams));
        Assert.Equal(5, item.TransferBytes);
        Assert.Equal(kind == OperationKind.Move ? 15 : 5, plan.Bytes);
        Assert.True(item.SourceAccess!.SameAs(_source.Access));
        Assert.True(item.ReplacedAccess!.SameAs(old.Access));
        Assert.False(item.ReplacedStreams.IsDefault);
        if (otherVolume) Assert.Empty(item.ReplacedStreams);
        else Assert.Equal(new NamedStream(":leaf:$DATA", 1), Assert.Single(item.ReplacedStreams));
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_journal.Records);
        Assert.Empty(_disk.TransferCalls);
        Assert.Equal(0, _disk.OpenHandles);
        Assert.DoesNotContain(log.Names, n => n is "Copy" or "Delete" or "Rename" or "MatchPermissions"
            or "CreateAnchor" or "SetBasic" or "CreateFolder" or "BeginTransfer");
        var dialog = engine.DecideConflicts(plan);
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.Overwrite, false));
        var answer = dialog.Confirm();
        Assert.False((plan with { }).Accept(answer));
        Assert.False(basic.Accept(answer));
        Assert.False(engine.PrepareInteractive(request, default).Accept(answer));
        Assert.True(plan.Accept(answer));
        Assert.False(plan.Accept(answer));
    }

    [Fact]
    public void NoConflictUsesTheOriginalMoveRoutes()
    {
        FakeFiles.Remove(_old);
        var engine = Engine();
        var same = engine.PrepareInteractive(Request(OperationKind.Move), default);
        Assert.False(same.AcrossVolumes || same.RemoveVerifiedSource);
        Assert.Null(Assert.Single(same.Items).Conflict);
        Assert.Equal(_source.Data.LongLength, same.Bytes);
        var request = Request(OperationKind.Move, Across);
        var verified = engine.PrepareInteractive(request, default);
        Assert.True(verified.AcrossVolumes && verified.RemoveVerifiedSource);
        Assert.Equal(10, verified.Bytes);
        Assert.Null(Assert.Single(verified.Items).Conflict);
        Assert.Equal(Reason.OtherVolume, Assert.Single(engine.Prepare(request, default).Items).Refused);
        Assert.Empty(_journal.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData("FAT32")]
    [InlineData("exFAT")]
    [InlineData("server")]
    [InlineData("unknown")]
    [InlineData("streams")]
    public void BothEndsMustQualifyBeforeOfferingAReplacementOrVerifiedMove(string gap)
    {
        _disk.AddFile(Across, Name);
        foreach (var parent in new[] { From, Across })
        {
            var volume = _disk.Find(parent)!.Volume;
            switch (gap)
            {
                case "server": volume.OnServer = true; break;
                case "unknown": volume.GivesIds = false; break;
                case "streams": volume.KeepsStreams = false; break;
                default: volume.FileSystem = gap; break;
            }
            var copy = Engine().PrepareInteractive(Request(OperationKind.Copy, Across), default);
            Assert.False(Assert.Single(copy.Items).Conflict!.MayOverwrite);
            if (gap == "streams" && parent == Across)
                Assert.Contains(new Warning(WarningKind.LosesStreams, 0), copy.Warnings);
            var move = Engine().PrepareInteractive(Request(OperationKind.Move, Across), default);
            Assert.False(move.AcrossVolumes || move.RemoveVerifiedSource);
            Assert.False(Assert.Single(move.Items).Conflict?.MayOverwrite == true);
            volume.OnServer = false;
            volume.GivesIds = volume.KeepsStreams = true;
            volume.FileSystem = "NTFS";
        }
        Assert.Empty(_journal.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("same")]
    [InlineData("links")]
    [InlineData("readonly")]
    [InlineData("encrypted")]
    [InlineData("folder")]
    [InlineData("offline")]
    [InlineData("recall open")]
    [InlineData("recall data")]
    [InlineData("reparse")]
    [InlineData("device")]
    [InlineData("created")]
    [InlineData("changed")]
    [InlineData("modified")]
    [InlineData("access")]
    [InlineData("folder access")]
    [InlineData("folder identity")]
    [InlineData("invalid stream")]
    public void DoubtOnEitherSideNeverEnablesReplacement(string gap)
    {
        foreach (var onSource in new[] { true, false })
        {
            var files = new FakeFiles();
            files.AddFolder(@"C:\", "left");
            files.AddFolder(@"C:\", "right");
            var a = files.AddFile(From, Name);
            var b = files.AddFile(To, Name);
            var side = onSource ? a : b;
            switch (gap)
            {
                case "identity": side.Id = 0; break;
                case "same": side.Id = (onSource ? b : a).Id; break;
                case "links": files.HardLink(side.Parent!.Path, "other", side); break;
                case "readonly": side.Attributes |= FileAttributes.ReadOnly; break;
                case "encrypted": side.Attributes |= FileAttributes.Encrypted; break;
                case "folder": side.Attributes |= FileAttributes.Directory; break;
                case "offline": side.Attributes |= FileAttributes.Offline; break;
                case "recall open": side.Attributes |= (FileAttributes)0x0004_0000; break;
                case "recall data": side.Attributes |= (FileAttributes)0x0040_0000; break;
                case "reparse": side.Attributes |= FileAttributes.ReparsePoint; side.Tag = 0x8000_0017; break;
                case "device": side.Attributes |= FileAttributes.Device; break;
                case "created": side.Created = 0; break;
                case "changed": side.Changed = 0; break;
                case "modified": side.Modified = 0; break;
                case "access": side.Access = null; break;
                case "folder access": side.Parent!.Access = null; break;
                case "folder identity": side.Parent!.Id = 0; break;
                case "invalid stream": side.Streams[":a/b:$DATA"] = [3]; break;
            }
            var before = files.Snapshot();
            var engine = new FileOperations(files, _journal);
            foreach (var kind in new[] { OperationKind.Move, OperationKind.Copy })
            {
                var plan = engine.PrepareInteractive(new(kind, files.Choose(From, Name), To, null), default);
                var item = Assert.Single(plan.Items);
                Assert.True(item.Refused != Reason.None || item.Conflict is { MayOverwrite: false, WhyNot: not Reason.None });
            }
            Assert.Equal(before, files.Snapshot());
            Assert.Empty(_journal.Records);
            Assert.Equal(0, files.OpenHandles);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void AWriterKeepsTheConflictAvailableForOtherChoices(bool source, bool named)
    {
        var side = source ? _source : _old;
        using var writer = new FakeFiles.Handle(side, FakeFiles.Right.Write, FakeFiles.Right.All)
        {
            Stream = named ? side.Streams.Keys.Single() : "",
        };
        var engine = Engine();
        var plan = engine.PrepareInteractive(Request(OperationKind.Copy), default);
        Assert.False(Assert.Single(plan.Items).Conflict!.MayOverwrite);
        if (source && !named) Assert.Contains(new Warning(WarningKind.OpenElsewhere, 0), plan.Warnings);
        var dialog = engine.DecideConflicts(plan);
        Assert.NotEqual(Reason.None, dialog.Choose(ConflictChoice.Overwrite, false));
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.KeepBoth, false));
        Assert.Equal(1, _disk.OpenHandles);
    }

    [Fact]
    public void ApplyToRemainingPreservesTheWarningAndLeavesAnUnavailableConflictOpen()
    {
        _disk.AddFile(From, "oak");
        _disk.AddFile(To, "oak").Attributes |= FileAttributes.ReadOnly;
        _disk.AddFile(From, "ash");
        _disk.AddFile(To, "ash");
        _disk.Find(To)!.Access = FakeFiles.Everyone(0);
        var engine = Engine();
        var request = new OperationRequest(OperationKind.Move, _disk.Choose(From, Name, "oak", "ash"), To, null);
        var plan = engine.PrepareInteractive(request, default);
        Assert.Equal(engine.Prepare(request, default).Warnings.ToArray(), plan.Warnings.ToArray());
        Assert.Contains(new Warning(WarningKind.KeepsOldPermissions, 0), plan.Warnings);
        var dialog = engine.DecideConflicts(plan);
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.Overwrite, true));
        Assert.Equal(1, dialog.Current!.Number);
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.KeepBoth, false));
        var answer = dialog.Confirm(Confirmed.KeepsOldPermissions);
        Assert.Equal(ConflictChoice.Overwrite, answer.For(0));
        Assert.Equal(ConflictChoice.KeepBoth, answer.For(1));
        Assert.Equal(ConflictChoice.Overwrite, answer.For(2));
        Assert.True(answer.ConfirmsFor(0, Confirmed.KeepsOldPermissions));
        var items = Assert.IsAssignableFrom<IList<PlannedItem>>(plan.Items);
        Assert.Throws<NotSupportedException>(() => items[1] = items[0]);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData("source")]
    [InlineData("target")]
    [InlineData("source name")]
    [InlineData("target name")]
    [InlineData("source parent")]
    [InlineData("target parent")]
    [InlineData("source time")]
    [InlineData("target time")]
    [InlineData("source server")]
    [InlineData("target server")]
    public void RecheckTheHeldPairAndTheirFoldersAfterOpeningBoth(string change)
    {
        var acted = false;
        var faults = new Faulty(_disk, _journal);
        faults.Meanwhile = _ =>
        {
            if (acted || !_old.Open.Any(h => h.Use == Use.ReadForMove)) return;
            acted = true;
            switch (change)
            {
                case "source": _source.Id++; break;
                case "target": _old.Id++; break;
                case "source name": _source.Name = Name.ToUpperInvariant(); break;
                case "target name": _old.Name = Name; break;
                case "source parent": _source.Parent!.Id++; break;
                case "target parent": _old.Parent!.Id++; break;
                case "source time": _source.Changed++; break;
                case "target time": _old.Changed++; break;
                case "source server": _disk.MakeServer(From); break;
                case "target server": _disk.MakeServer(To); break;
            }
        };
        var plan = new FileOperations(faults, _journal).PrepareInteractive(Request(OperationKind.Move), default);
        Assert.True(acted);
        Assert.False(Assert.Single(plan.Items).Conflict!.MayOverwrite);
        Assert.Empty(_journal.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Fact]
    public void ASecondFolderUnderTheSameNameCannotGainTheVerifiedTransfer()
    {
        var holds = 0;
        var faults = new Faulty(_disk, _journal);
        faults.Meanwhile = _ =>
        {
            if (faults.Names[^1] == "HoldFolder" && ++holds == 3) _disk.Find(Across)!.Id++;
        };
        var plan = new FileOperations(faults, _journal).PrepareInteractive(Request(OperationKind.Move, Across), default);
        Assert.True(holds >= 3);
        Assert.False(plan.RemoveVerifiedSource);
        Assert.NotEqual(Reason.None, Assert.Single(plan.Items).Refused);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void IfTheListChangesWhileCheckingTheOtherStreamBothFilesMustStay(bool source, bool access)
    {
        var acted = false;
        var faults = new Faulty(_disk, _journal);
        faults.Meanwhile = _ =>
        {
            if (acted || faults.Names[^1] != "CheckHandle" || !_old.Open.Any(h => h.Stream.Length > 0)) return;
            acted = true;
            var file = source ? _source : _old;
            if (access) file.Access = FakeFiles.Everyone(0, 1);
            else file.Streams[":late:$DATA"] = [43];
        };
        var plan = new FileOperations(faults, _journal).PrepareInteractive(Request(OperationKind.Copy), default);
        Assert.True(acted);
        var conflict = Assert.Single(plan.Items).Conflict!;
        Assert.False(conflict.MayOverwrite);
        Assert.Equal(access ? Reason.CannotKeepPermissions : Reason.CannotKeepStreams, conflict.WhyNot);
        Assert.Empty(_journal.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Fact]
    public void CancellationDuringTheFinalConflictReleasesEveryHandle()
    {
        using var stop = new CancellationTokenSource();
        var faults = new Faulty(_disk, _journal)
        {
            Meanwhile = _ =>
            {
                if (_old.Open.Any(h => h.Use == Use.ReadForMove)) stop.Cancel();
            },
        };
        var engine = new FileOperations(faults, _journal);
        var before = _disk.Snapshot();
        Assert.Throws<OperationCanceledException>(() => engine.PrepareInteractive(Request(OperationKind.Copy), stop.Token));
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_journal.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(OperationKind.Copy)]
    [InlineData(OperationKind.Move)]
    public void AFailedFilePathCheckDuringTheLastInspectionKeepsTheCause(OperationKind kind)
    {
        var request = new OperationRequest(kind, _disk.Choose(From, Name), To, null);
        var files = new Faulty(_disk, _journal);
        var good = new FileOperations(files, _journal).PrepareInteractive(request, default);
        Assert.True(Assert.Single(good.Items).Conflict!.MayOverwrite);
        // The final inspection verifies two files (handle and name), then the two held parents.
        var last = files.Names.Select((call, index) => (call, index))
            .Where(p => p.call == "FinalPath").Select(p => p.index).TakeLast(6).ToArray();
        Assert.Equal(6, last.Length);
        foreach (var (index, parent) in last.Select((index, place) => (index, place >= 4)))
        {
            var lost = new Faulty(_disk, _journal, index + 1, Fault.Lost);
            var plan = new FileOperations(lost, _journal).PrepareInteractive(request, default);
            Assert.Equal("FinalPath", lost.Names[index]);
            var conflict = Assert.Single(plan.Items).Conflict;
            Assert.NotNull(conflict);
            Assert.False(conflict.MayOverwrite);
            // A lost folder gives up on the question for the whole batch, which leaves the plain plan and its reason.
            Assert.Equal(parent ? Reason.NotSupported : Reason.ConnectionLost, conflict.WhyNot);
            Assert.Empty(_disk.TransferCalls);
            Assert.Empty(_journal.Records);
            Assert.Equal(0, _disk.OpenHandles);
        }
    }
}

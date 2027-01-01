using FastFiles.App;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

/// <summary>
/// Where an overwrite is not offered for lack of file ids on a server, and what has to be agreed to where the target
/// keeps no permissions.
/// </summary>
public sealed class ReplacementLimitTests
{
    private const string From = @"C:\left", To = @"C:\right", Across = @"D:\right", Name = "elm.bin";
    private readonly FakeFiles _disk = new();
    private readonly MemoryJournal _journal = new();
    private readonly FakeFiles.Node _source, _old;
    private readonly FileOperations _engine;

    public ReplacementLimitTests()
    {
        _disk.AddFolder(@"C:\", "left");
        _disk.AddFolder(@"C:\", "right");
        _disk.AddVolume(@"D:\", 2);
        _disk.AddFolder(@"D:\", "right");
        _source = _disk.AddFile(From, Name, "spring");
        // Permissions of its own, not only those of the folder.
        _source.Access = FakeFiles.Everyone(0);
        _old = _disk.AddFile(Across, Name, "winter");
        _engine = new(_disk, _journal);
    }

    private OperationPlan Plan(bool moving = true, string to = Across) => _engine.PrepareInteractive(new(
        moving ? OperationKind.Move : OperationKind.Copy, _disk.Choose(From, Name), to, null), default);

    private ItemResult Execute(OperationPlan plan, Answers answers)
    {
        var one = Assert.Single(_engine.Execute(plan, answers, null, default).Items);
        Assert.Equal(0, _disk.OpenHandles);
        return one;
    }

    private static Answers Overwrite(OperationPlan plan, Confirmed confirmed = Confirmed.KeepsOldPermissions) =>
        Answers.ForPlan(plan, new Dictionary<int, ConflictChoice> { [0] = ConflictChoice.Overwrite }, confirmed);

    private void Server(string folder, bool ids)
    {
        _disk.MakeServer(folder);
        _disk.Find(folder)!.Volume.GivesIds = ids;
    }

    [Theory]
    // Whether the source and the target folder are on a server, and whether each gives ids.
    [InlineData(true, false, false, true)]
    [InlineData(false, true, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, false, true)]
    public void NothingIsOverwrittenWhereAServerIsInvolvedAndAnIdIsMissing(bool sourceServer, bool targetServer,
        bool sourceIds, bool targetIds)
    {
        foreach (var moving in new[] { false, true })
        {
            var t = new ReplacementLimitTests();
            if (sourceServer) t._disk.MakeServer(From);
            if (targetServer) t._disk.MakeServer(Across);
            t._source.Volume.GivesIds = sourceIds;
            t._old.Volume.GivesIds = targetIds;
            var before = t._disk.Snapshot();
            var plan = t.Plan(moving);
            var item = Assert.Single(plan.Items);
            Assert.Equal(Reason.None, item.Refused);
            Assert.Equal((false, Reason.UnknownIdentity), (item.Conflict!.MayOverwrite, item.Conflict.WhyNot));
            var dialog = t._engine.DecideConflicts(plan);
            Assert.NotEqual(Reason.None, dialog.Choose(ConflictChoice.Overwrite, false));
            Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.Skip, false));
            var forced = t.Execute(plan, Overwrite(plan, Confirmed.KeepsOldPermissions | Confirmed.LosesPermissions));
            Assert.Equal((Outcome.Refused, Reason.UnknownIdentity), (forced.Outcome, forced.Reason));
            Assert.Equal(before, t._disk.Snapshot());
            Assert.Empty(t._journal.Records);
        }
    }

    [Theory]
    [InlineData(false, Across)]
    [InlineData(true, Across)]
    [InlineData(false, To)]
    [InlineData(true, To)]
    public void KeepingBothStaysPossibleOnAServerWithoutIds(bool moving, string to)
    {
        var old = to == To ? _disk.AddFile(To, Name, "winter") : _old;
        _disk.MakeServer();
        foreach (var node in new[] { _source, old }) node.Volume.GivesIds = false;
        var plan = Plan(moving, to);
        Assert.Equal(Reason.UnknownIdentity, Assert.Single(plan.Items).Conflict!.WhyNot);
        var dialog = _engine.DecideConflicts(plan);
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.KeepBoth, false));
        var result = Execute(plan, dialog.Confirm(Confirmed.KeepsOldPermissions | Confirmed.LosesPermissions));
        if (moving && to == Across)
        {
            Assert.Equal((Outcome.CopiedSourceKept, Reason.UnknownIdentity), (result.Outcome, result.Reason));
            Assert.Equal("spring", _disk.Text(_disk.Find(From + @"\" + Name)!));
            Assert.Equal("spring", _disk.Text(_disk.Find(to + @"\" + _journal.Records[^1].TargetName)!));
            Assert.Equal((JournalStep.SourceKept, false), (_journal.Records[^1].Step, _journal.Records[^1].ContentsVerified));
            Assert.DoesNotContain(_journal.Records, r => r.Step == JournalStep.SourceRemoved);
            Assert.Null(result.Undo);
        }
        else Assert.Equal((Outcome.Done, Reason.None), (result.Outcome, result.Reason));
        Assert.Equal("winter", _disk.Text(old));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AServerThatGivesIdsIsOverwrittenAsBefore(bool moving)
    {
        _disk.MakeServer();
        var plan = Plan(moving);
        Assert.True(Assert.Single(plan.Items).Conflict!.MayOverwrite);
        Assert.Equal(Outcome.Done, Execute(plan, Overwrite(plan)).Outcome);
        Assert.Equal("spring", _disk.Text(_disk.Find(Across + @"\" + Name)!));
        Assert.Equal(moving, _disk.Find(From + @"\" + Name) is null);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void AStalePlanIsRefusedOnceTheServerStopsGivingIds(bool moving, bool source)
    {
        _disk.MakeServer(From);
        _disk.MakeServer(Across);
        var plan = Plan(moving);
        Assert.True(Assert.Single(plan.Items).Conflict!.MayOverwrite);
        (source ? _source : _old).Volume.GivesIds = false;
        var before = _disk.Snapshot();
        var result = Execute(plan, Overwrite(plan));
        // The folder of the volume lost its id too, which is seen first.
        Assert.Equal((Outcome.Refused, source ? Reason.SourceChanged : Reason.TargetChanged), (result.Outcome, result.Reason));
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_journal.Records);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStalePlanIsRefusedOnceTheOldFileHasNoIdOnTheServer(bool moving)
    {
        _disk.MakeServer(Across);
        var plan = Plan(moving);
        Assert.True(Assert.Single(plan.Items).Conflict!.MayOverwrite);
        var volume = _old.Volume;
        _old.Body.Volume = new FakeFiles.Volume(volume.Root, volume.Serial) { OnServer = true, GivesIds = false };
        var before = _disk.Snapshot();
        var result = Execute(plan, Overwrite(plan));
        Assert.Equal((Outcome.Refused, Reason.UnknownIdentity), (result.Outcome, result.Reason));
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_journal.Records);
    }

    [Theory]
    [InlineData(false, null, ConflictChoice.Overwrite, false)]
    [InlineData(true, null, ConflictChoice.Overwrite, false)]
    [InlineData(true, From, ConflictChoice.Overwrite, true)]
    [InlineData(false, From, ConflictChoice.Overwrite, true)]
    [InlineData(false, Across, ConflictChoice.Overwrite, true)]
    [InlineData(false, Across, ConflictChoice.KeepBoth, false)]
    [InlineData(true, Across, ConflictChoice.KeepBoth, true)]
    [InlineData(true, Across, ConflictChoice.Skip, false)]
    public void TheServerWarningDependsOnTheFinalChoice(bool moving, string? server, ConflictChoice choice, bool expected)
    {
        if (server is not null) _disk.MakeServer(server);
        var plan = Plan(moving);
        if (server is not null) Assert.True(OperationText.ChooseBeforeConfirming(plan));
        var dialog = _engine.DecideConflicts(plan);
        Assert.Equal(Reason.None, dialog.Choose(choice, false));
        Assert.Equal(expected, OperationText.WarnAboutServer(plan, dialog));
        Assert.Empty(_journal.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(ConflictChoice.KeepBoth, "ash.bin")]
    [InlineData(ConflictChoice.Overwrite, null)]
    public void ApplyingToTheRestOnlyAsksForTheItemsThatLosePermissions(ConflictChoice choice, string? name)
    {
        Stick();
        const string second = "oak.bin", third = "fir.bin", last = "birch.bin";
        foreach (var other in new[] { second, third, last })
        {
            _disk.AddFile(From, other, "mine").Access = FakeFiles.Everyone(other == third ? AccessList.Inherited : (byte)0);
            _disk.AddFile(Across, other, "old");
        }
        var selection = _disk.Choose(From, Name, second, third, last);
        var plan = _engine.PrepareInteractive(new(OperationKind.Move, selection, Across, null), default);
        Assert.True(OperationText.ChooseBeforeConfirming(plan));
        var dialog = _engine.DecideConflicts(plan);
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.Skip, false));
        Assert.Equal(Reason.None, dialog.Choose(choice, true, name));
        Assert.Null(dialog.Current);
        Assert.Equal(name, dialog.NewNameFor(1));
        var shown = dialog.WarningsForConfirmation();
        Assert.Equal([1, 3], shown.Select(w => w.Number));
        Assert.All(shown, w => Assert.True(w is { Kind: WarningKind.LosesPermissions, TargetKeepsNone: true }));
        var answers = dialog.Confirm(Confirmed.LosesPermissions);
        for (var i = 0; i < 4; i++)
            Assert.Equal(i is 1 or 3, answers.ConfirmsFor(i, Confirmed.LosesPermissions));
        Assert.Empty(_journal.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    /// <summary>D: becomes a stick: no permissions and no named streams.</summary>
    private void Stick()
    {
        var volume = _old.Volume;
        (volume.FileSystem, volume.KeepsPermissions, volume.KeepsStreams) = ("exFAT", false, false);
    }

    [Theory]
    [InlineData(Confirmed.None)]
    [InlineData(Confirmed.KeepsOldPermissions | Confirmed.LosesStreams)]
    public void AReplacingMoveThatLosesPermissionsNeedsTheAgreement(Confirmed given)
    {
        Stick();
        var plan = Plan();
        Assert.True(Assert.Single(plan.Items).Conflict!.MayOverwrite);
        var before = _disk.Snapshot();
        var result = Execute(plan, Overwrite(plan, given));
        Assert.Equal((Outcome.Refused, Reason.NotConfirmed), (result.Outcome, result.Reason));
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_journal.Records);
    }

    [Fact]
    public void TheAgreementIsAskedForAndAllowsTheReplacingMove()
    {
        Stick();
        var plan = Plan();
        var dialog = _engine.DecideConflicts(plan);
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.Overwrite, false));
        var shown = dialog.WarningsForConfirmation();
        Assert.Equal(WarningKind.LosesPermissions, Assert.Single(shown).Kind);
        var text = OperationText.Warnings(shown);
        Assert.Contains("目的地無法保留權限", text);
        Assert.DoesNotContain("目的資料夾的權限", text);
        var detail = OperationText.Planned(plan, plan.Items[0], null, dialog);
        Assert.Contains("目的地無法保留權限", detail);
        Assert.DoesNotContain("保留目的檔原有的權限", detail);
        var answers = dialog.Confirm(Confirmed.LosesPermissions);
        Assert.True(answers.ConfirmsFor(0, Confirmed.LosesPermissions));
        Assert.Equal(Outcome.Done, Execute(plan, answers).Outcome);
        Assert.Null(_disk.Find(From + @"\" + Name));
        Assert.Equal("spring", _disk.Text(_disk.Find(Across + @"\" + Name)!));
    }

    [Fact]
    public void SkippingNeedsNoAgreement()
    {
        Stick();
        var dialog = _engine.DecideConflicts(Plan());
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.Skip, false));
        Assert.Empty(dialog.WarningsForConfirmation());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void NothingIsAskedWhereNoPermissionsOfTheFileAreLost(bool moving, bool inherited)
    {
        Stick();
        if (inherited) _source.Access = FakeFiles.Everyone(AccessList.Inherited);
        var plan = Plan(moving);
        var dialog = _engine.DecideConflicts(plan);
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.Overwrite, false));
        Assert.Empty(dialog.WarningsForConfirmation());
        var detail = OperationText.Planned(plan, plan.Items[0], null, dialog);
        Assert.Contains("覆寫目的檔。目的地無法保留權限。", detail);
        Assert.DoesNotContain("保留目的檔原有的權限", detail);
        Assert.Equal(Outcome.Done, Execute(plan, dialog.Confirm()).Outcome);
    }

    [Fact]
    public void AMoveWithoutAConflictSaysThatTheTargetCannotKeepPermissions()
    {
        Stick();
        FakeFiles.Remove(_old);
        var plan = Plan();
        var text = OperationText.Warnings(plan.Warnings);
        Assert.Contains("1 個檔案有自己設定的權限，目的地無法保留權限，移過去後這些權限會遺失。", text);
        var result = Execute(plan, Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>()));
        Assert.Equal((Outcome.Refused, Reason.NotConfirmed), (result.Outcome, result.Reason));
    }

    [Fact]
    public void WhereTheTargetKeepsPermissionsTheTextsStayAsTheyWere()
    {
        var plan = Plan();
        var dialog = _engine.DecideConflicts(plan);
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.Overwrite, false));
        Assert.Empty(dialog.WarningsForConfirmation());
        Assert.Contains("覆寫目的檔，保留目的檔原有的權限。", OperationText.Planned(plan, plan.Items[0], null, dialog));
        Assert.Contains("移到別的磁碟後會改用目的資料夾的權限。", OperationText.Warnings(plan.Warnings));
    }
}

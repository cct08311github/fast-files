using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class ConflictDecisionsTests
{
    private const string From = @"C:\plants", To = @"C:\trees";
    private static readonly string[] Names = ["oak.txt", "elm.txt", "fir.txt", "birch.txt"];
    private readonly FakeFiles _disk = new();
    private readonly MemoryJournal _journal = new();
    private readonly FileOperations _engine;

    public ConflictDecisionsTests()
    {
        _disk.AddFolder(@"C:\", "plants");
        _disk.AddFolder(@"C:\", "trees");
        foreach (var name in Names) _disk.AddFile(From, name, "mine");
        foreach (var name in Names.Take(3)) _disk.AddFile(To, name, "prior");
        _engine = new(_disk, _journal);
    }

    private OperationPlan Plan(OperationKind kind = OperationKind.Copy) =>
        _engine.Prepare(new(kind, _disk.Choose(From, Names), To, null), default);

    [Theory]
    [InlineData(OperationKind.Copy)]
    [InlineData(OperationKind.Move)]
    public void ApplyToRemainingUsesEachFilesOwnNameAndOnlyThisBatch(OperationKind kind)
    {
        _disk.AddFile(To, "fir (2).txt", "prior");
        var plan = Plan(kind);
        var dialog = _engine.DecideConflicts(plan);
        Assert.Equal((0, 2), (dialog.Current!.Number, dialog.Remaining));
        Assert.Equal("oak (2).txt", dialog.SuggestName(default));
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.KeepBoth, true, "maple.txt"));
        Assert.Null(dialog.Current);
        Assert.Equal(0, dialog.Remaining);
        var answer = dialog.Confirm(Confirmed.KeepsOldPermissions);
        Assert.Equal(ConflictChoice.Unanswered, answer.For(3));
        Assert.Equal(3, answer.Conflicts.Count);
        var result = _engine.Execute(plan, answer, null, default);
        Assert.All(result.Items, item => Assert.Equal(Outcome.Done, item.Outcome));
        string?[] expected = ["maple.txt", "elm (2).txt", "fir (3).txt", null];
        Assert.Equal(expected, result.Items.Select(i => i.AlternateName));
        for (var i = 0; i < Names.Length; i++)
        {
            var original = Names[i];
            Assert.Equal("mine"u8.ToArray(), _disk.Find(To + "\\" + (expected[i] ?? original))!.Data);
            if (i < 3) Assert.Equal("prior"u8.ToArray(), _disk.Find(To + "\\" + original)!.Data);
            Assert.Equal(kind == OperationKind.Copy, _disk.Find(From + "\\" + original) is not null);
        }

        var before = _disk.Snapshot();
        var retry = _engine.Execute(plan, answer, null, default);
        Assert.All(retry.Items, item => Assert.Equal(Reason.NotConfirmed, item.Reason));
        Assert.Equal(before, _disk.Snapshot());
        if (kind == OperationKind.Move) foreach (var name in Names) _disk.AddFile(From, name, "again");
        var fresh = Plan(kind);
        var next = _engine.DecideConflicts(fresh);
        Assert.Equal((0, 3), (next.Current!.Number, next.Remaining));
        Assert.Throws<InvalidOperationException>(() => next.Confirm());
        Assert.All(_engine.Execute(fresh, answer, null, default).Items, i => Assert.Equal(Reason.NotConfirmed, i.Reason));
    }

    [Theory]
    [InlineData(ConflictChoice.KeepBoth)]
    [InlineData(ConflictChoice.Skip)]
    public void ApplyDoesNotReplaceAnEarlierAnswerOrAffectItemsWithoutAConflict(ConflictChoice rest)
    {
        var plan = Plan();
        var dialog = _engine.DecideConflicts(plan);
        var first = rest == ConflictChoice.Skip ? ConflictChoice.KeepBoth : ConflictChoice.Skip;
        Assert.Equal(Reason.None, dialog.Choose(first, false));
        Assert.Equal((1, 1), (dialog.Current!.Number, dialog.Remaining));
        Assert.Equal(Reason.None, dialog.Choose(rest, true));
        var answer = dialog.Confirm();
        Assert.Equal(first, answer.For(0));
        Assert.Equal(rest, answer.For(1));
        Assert.Equal(rest, answer.For(2));
        Assert.Equal(ConflictChoice.Unanswered, answer.For(3));
        var results = _engine.Execute(plan, answer, null, default).Items;
        Assert.Equal(Outcome.Done, results[3].Outcome);
        for (var i = 0; i < 3; i++)
        {
            var choice = i == 0 ? first : rest;
            Assert.Equal(choice == ConflictChoice.Skip ? Outcome.Skipped : Outcome.Done, results[i].Outcome);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("OAK.TXT")]
    [InlineData("NUL.txt")]
    [InlineData("moss.exe")]
    [InlineData("x\u200d.txt")]
    [InlineData("leaf\u202e.txt")]
    [InlineData("a/leaf.txt")]
    [InlineData("leaf.txt:part")]
    [InlineData("leaf.txt ")]
    public void RefuseAnInvalidEditWithoutAdvancing(string badName)
    {
        var dialog = _engine.DecideConflicts(Plan());
        var before = _disk.Snapshot();
        Assert.Equal(Reason.InvalidName, dialog.Choose(ConflictChoice.KeepBoth, true, badName));
        Assert.Equal((0, 2), (dialog.Current!.Number, dialog.Remaining));
        Assert.Throws<InvalidOperationException>(() => dialog.Confirm());
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_journal.Records);
    }

    [Fact]
    public void DeclineInvalidChoicesReservedNamesAndUnpermittedOverwrite()
    {
        var dialog = _engine.DecideConflicts(Plan());
        Assert.Equal(Reason.NoAnswer, dialog.Choose((ConflictChoice)200, true));
        Assert.Equal(Reason.NoAnswer, dialog.Choose(ConflictChoice.Unanswered, true));
        Assert.Equal(Reason.NotSupported, dialog.Choose(ConflictChoice.Overwrite, true));
        Assert.True(dialog.Reserved("BiRch.txt"));
        Assert.False(dialog.Reserved("elm (2).txt"));
        Assert.Equal(Reason.NameTaken, dialog.Choose(ConflictChoice.KeepBoth, false, "BiRch.txt"));
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.KeepBoth, false, "elm (2).txt"));
        Assert.Equal("elm (3).txt", dialog.SuggestName(default));
        Assert.True(dialog.Reserved("Elm (2).TXT"));
        Assert.Equal(Reason.NameTaken, dialog.Choose(ConflictChoice.KeepBoth, false, "Elm (2).TXT"));
        Assert.Equal(1, dialog.Current!.Number);
        Assert.Empty(_journal.Records);
    }

    [Fact]
    public void AManuallyChosenNameIsNotSilentlyChangedIfTakenLater()
    {
        var plan = Plan();
        var dialog = _engine.DecideConflicts(plan);
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.KeepBoth, false, dialog.SuggestName(default)));
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.Skip, true));
        var later = _disk.AddFile(To, "oak (2).txt", "other");
        var result = _engine.Execute(plan, dialog.Confirm(), null, default).Items[0];
        Assert.Equal((Outcome.Refused, Reason.NameTaken), (result.Outcome, result.Reason));
        Assert.Same(later, _disk.Find(To + @"\oak (2).txt"));
        Assert.Null(_disk.Find(To + @"\oak (3).txt"));
        Assert.NotNull(_disk.Find(From + @"\oak.txt"));
        Assert.DoesNotContain(_journal.Records, record => record.Number == 0);
    }

    [Fact]
    public void CancelledOrCopiedPlansCannotPrepareOrExecuteChoices()
    {
        var plan = Plan();
        var dialog = _engine.DecideConflicts(plan);
        Assert.Throws<ArgumentException>(() => _engine.DecideConflicts(plan with { }));
        Assert.Throws<OperationCanceledException>(() => dialog.SuggestName(new CancellationToken(true)));
        Assert.Null(_disk.Find(To + @"\oak (2).txt"));
        Assert.Empty(_journal.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(OperationKind.Copy, "oak (2).txt")]
    [InlineData(OperationKind.Copy, "OAK (2).TXT")]
    [InlineData(OperationKind.Move, "oak (2).txt")]
    [InlineData(OperationKind.Move, "OAK (2).TXT")]
    public void AutomaticNamesReserveALaterTypedName(OperationKind kind, string entered)
    {
        var plan = Plan(kind);
        var dialog = _engine.DecideConflicts(plan);
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.KeepBoth, false));
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.KeepBoth, false, entered));
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.Skip, false));
        var result = _engine.Execute(plan, dialog.Confirm(Confirmed.KeepsOldPermissions), null, default);
        Assert.Equal((Outcome.Done, "oak (3).txt"), (result.Items[0].Outcome, result.Items[0].AlternateName));
        Assert.Equal((Outcome.Done, entered), (result.Items[1].Outcome, result.Items[1].AlternateName));
        Assert.Equal(entered, _disk.Find(To + "\\" + entered)!.Name);
        Assert.Equal(Outcome.Skipped, result.Items[2].Outcome);
        Assert.Equal(Outcome.Done, result.Items[3].Outcome);
        Assert.Equal("prior"u8.ToArray(), _disk.Find(To + @"\oak.txt")!.Data);
        Assert.Equal("prior"u8.ToArray(), _disk.Find(To + @"\elm.txt")!.Data);
    }

    [Fact]
    public void ShowTheDestinationSpellingAndDistinguishARealZeroByteFile()
    {
        var first = _disk.Find(To + @"\oak.txt")!;
        first.Name = "OAK.Txt";
        first.Data = [];
        var conflict = Plan().Items[0].Conflict!;
        Assert.Equal("OAK.Txt", conflict.ExistingName);
        Assert.False(conflict.DetailsUnavailable);
        Assert.Equal(0, conflict.Target.Size);
    }

    [Fact]
    public void DoNotReportAnUnavailableSizeAsZero()
    {
        var fault = new Faulty(_disk, _journal);
        var engine = new FileOperations(fault, _journal);
        var request = new OperationRequest(OperationKind.Copy, _disk.Choose(From, Names), To, null);
        engine.Prepare(request, default);
        var opening = fault.Names.IndexOf("Open Look") + 1;
        Assert.True(opening > 0);
        var busy = new Faulty(_disk, _journal, opening, Fault.InUse);
        var conflict = new FileOperations(busy, _journal).Prepare(request, default).Items[0].Conflict!;
        Assert.True(conflict.DetailsUnavailable);
        Assert.Null(conflict.ExistingName);
        Assert.False(conflict.MayOverwrite);
    }
}

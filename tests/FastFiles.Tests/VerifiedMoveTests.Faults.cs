using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

// The normal trace marks the boundaries of a transfer. Faulty numbers its calls from one.
internal sealed class TransferFaultChecks(List<string> calls)
{
    private readonly int _intended = calls.IndexOf("Journal Intended");
    private readonly int _copy = calls.IndexOf("Copy");
    private readonly int _prepared = calls.IndexOf("Journal TempComplete");
    private readonly int _publish = calls.FindIndex(c => c is "Rename" or "Replace");
    private readonly int _committed = calls.IndexOf("Journal Committed");
    private readonly int _delete = calls.IndexOf("Delete");
    private readonly bool _kept = calls.Contains("Journal SourceKept");

    public void Check(int number, Fault fault, Faulty files, MemoryJournal journal, ItemResult? item,
        FakeFiles.Node source, FakeFiles.Node target, string name, bool published, bool removed)
    {
        var index = number - 1;
        var call = calls[index];
        var where = $"{fault} at {number} {call}";
        var crash = fault is Fault.CrashBefore or Fault.CrashAfter;
        var disconnected = crash || fault == Fault.LostFrom;
        var applied = fault is Fault.CrashAfter or Fault.LostAfter or Fault.OtherAfter;
        Assert.Equal(call, files.DescribeCall(number));
        Assert.Equal(crash, files.Crashed);
        Assert.Equal(calls.Take(number), files.Names.Take(number));
        Assert.True(0 <= _intended && _intended < _copy && _copy < _prepared && _prepared < _publish && _publish < _committed);

        // Unknown permission support requires reading the lists. A busy finish can be retried.
        // A lost rename reply is settled by looking at the names and checking the placed file.
        var recovered = !disconnected && (call == "KeepsPermissions"
            || call == "Open Finish" && fault == Fault.InUse || index == _publish && applied);
        if (recovered)
        {
            var later = files.Names.Skip(number);
            if (call == "KeepsPermissions") Assert.Contains("ReadAccess", later);
            if (call == "Open Finish") Assert.Contains("Open Finish", later);
            if (index == _publish) Assert.Contains("Open Look", later);
            Assert.Contains("Journal Committed", later);
            if (_delete >= 0) Assert.Contains("Read", later.TakeWhile(n => n != "Delete"));
            Assert.Equal(_kept ? JournalStep.SourceKept : JournalStep.Finished, journal.Records[^1].Step);
        }
        Assert.True(published == (index > _publish || recovered || index == _publish && applied), where);
        var requested = _delete >= 0 && (index >= _delete || recovered);
        Assert.True(files.Names.Count(n => n == "Delete") == (requested ? 1 : 0), where);
        Assert.True(removed == (requested && !_kept && (index != _delete || applied)), where);
        if (requested)
        {
            Assert.Contains(journal.Records, r => r.Step == JournalStep.Committed);
            Assert.Contains("CheckHandle", files.Names.TakeWhile(n => n != "Delete"));
        }
        if (!removed)
            Assert.DoesNotContain(journal.Records, r => r.Step == JournalStep.SourceRemoved);

        var left = CheckTemporary(index, fault, source, target, name, journal, published);
        if (item is null)
        {
            Assert.True(crash, where);
            return;
        }
        var possible = disconnected && index == _copy || fault == Fault.CrashAfter && index == _publish;
        var expectedName = left || possible ? journal.Records[^1].TempName : null;
        Assert.Equal((where, expectedName), (where, item.TempLeft));
        if (left || possible)
        {
            Assert.NotNull(expectedName);
            var prepared = index > _prepared || index == _prepared && applied;
            Assert.Equal(prepared ? JournalStep.TempComplete : JournalStep.Intended, journal.Records[^1].Step);
        }
        var logging = call.StartsWith("Journal ", StringComparison.Ordinal);
        Assert.Equal(logging || disconnected && index > _intended && index < _copy, item.NotRecorded);
        var canUndo = removed && recovered && calls[_publish] == "Rename";
        Assert.Equal(canUndo, item.Undo is not null);
        if (canUndo) Assert.Equal(journal.Records[^1].Result, item.Undo!.Result);
        if (recovered)
        {
            Assert.Equal(_kept ? (Outcome.CopiedSourceKept, Reason.SourceRemovalUnavailable, 5)
                : (Outcome.Done, Reason.None, 0), (item.Outcome, item.Reason, item.WindowsError));
            return;
        }
        if (logging)
        {
            var written = calls.Take(index + (applied ? 1 : 0)).Where(n => n.StartsWith("Journal ", StringComparison.Ordinal));
            Assert.Equal(written, journal.Records.Select(r => "Journal " + r.Step));
            if (index < _publish) Assert.Equal((Outcome.Failed, Reason.JournalFailed), (item.Outcome, item.Reason));
            else if (index == _committed && _delete >= 0)
                Assert.Equal((Outcome.Unknown, Reason.JournalFailed), (item.Outcome, item.Reason));
            else if (_kept) Assert.Equal((Outcome.CopiedSourceKept, Reason.SourceRemovalUnavailable), (item.Outcome, item.Reason));
            else if (index == _committed && disconnected)
                Assert.Equal(crash ? (Outcome.Unknown, Reason.SystemError, new Crash().HResult)
                    : (Outcome.Unknown, Reason.ConnectionLost, 59), (item.Outcome, item.Reason, item.WindowsError));
            else
                Assert.Equal((Outcome.Done, Reason.None), (item.Outcome, item.Reason));
            return;
        }
        if (index == _publish)
        {
            var error = fault switch
            {
                Fault.Refused when call == "Rename" => (Outcome.Failed, Reason.SystemError, 5),
                Fault.Refused => (Outcome.Refused, Reason.InUse, 5),
                Fault.InUse => (Outcome.Refused, Reason.InUse, 32),
                Fault.Lost when call == "Replace" => (Outcome.Failed, Reason.ConnectionLost, 59),
                Fault.CrashBefore or Fault.CrashAfter => (Outcome.Unknown, Reason.SystemError, new Crash().HResult),
                _ => (Outcome.Unknown, Reason.ConnectionLost, 59),
            };
            Assert.Equal(error, (item.Outcome, item.Reason, item.WindowsError));
            Assert.Equal(JournalStep.TempComplete, journal.Records[^1].Step);
            return;
        }
        if (index < _publish)
        {
            Assert.Equal((where, BeforePublication(index, fault)), (where, (item.Outcome, item.Reason, item.WindowsError)));
            if (index < _intended) Assert.Empty(journal.Records);
            if (index > _intended && !left && !possible)
                Assert.Equal(disconnected ? JournalStep.Intended : JournalStep.Failed, journal.Records[^1].Step);
            return;
        }
        if (index == _delete && fault is Fault.Refused or Fault.InUse)
        {
            Assert.Equal((Outcome.CopiedSourceKept, Reason.SourceRemovalUnavailable, fault == Fault.Refused ? 5 : 32),
                (item.Outcome, item.Reason, item.WindowsError));
            Assert.Equal(JournalStep.SourceKept, journal.Records[^1].Step);
            Assert.True(journal.Records[^1].ContentsVerified);
            return;
        }
        // Copy only: the result reader is retried. If the last source lookup fails
        // with a sharing violation, the verified replacement still stands with a warning.
        if (_delete < 0 && fault == Fault.InUse && (call == "Open Read" || index == calls.LastIndexOf("Open Look")))
        {
            if (call == "Open Read") Assert.Equal("Open Read", files.Names[number]);
            Assert.Equal(call == "Open Look", item.SourceChangedAfterCopy);
            Assert.Equal((Outcome.Done, Reason.None, 0), (item.Outcome, item.Reason, item.WindowsError));
            Assert.Equal(JournalStep.Finished, journal.Records[^1].Step);
            return;
        }
        CheckUncertain(index, fault, journal, item);
    }

    private static (Reason Reason, int Code) SystemFailure(Fault fault) => fault switch
    {
        Fault.Refused => (Reason.SystemError, 5),
        Fault.InUse => (Reason.InUse, 32),
        Fault.OtherAfter => (Reason.SystemError, 1167),
        Fault.CrashBefore or Fault.CrashAfter => (Reason.SystemError, new Crash().HResult),
        Fault.Lost or Fault.LostAfter or Fault.LostFrom => (Reason.ConnectionLost, 59),
        _ => throw new ArgumentOutOfRangeException(nameof(fault)),
    };

    private (Outcome, Reason, int) BeforePublication(int index, Fault fault)
    {
        var call = calls[index];
        var replacing = calls[_publish] == "Replace";
        var (reason, code) = SystemFailure(fault);
        if (replacing && index > _prepared)
        {
            var compare = ComparisonFailure(_prepared, index, reason);
            if (compare is { } why) return (Outcome.Refused, why, 0);
        }
        if (fault is Fault.CrashAfter or Fault.CrashBefore) return (Outcome.Failed, reason, code);
        return call switch
        {
            "FileSystem" => (Outcome.Refused, Reason.NotSupported, 0),
            // A new-name move still has to list the source streams before deciding whether any would be lost.
            "KeepsStreams" when !replacing && fault == Fault.LostFrom => (Outcome.Failed, Reason.ConnectionLost, 59),
            "KeepsStreams" => (Outcome.Refused, Reason.CannotKeepStreams, 0),
            // The volume query was conservative and the connection stayed down for the next check.
            "KeepsPermissions" => (Outcome.Refused, replacing ? Reason.CannotKeepStreams : Reason.NotConfirmed, 0),
            "ReadAccess" => (Outcome.Refused, replacing ? Reason.CannotKeepPermissions : Reason.NotConfirmed, 0),
            "ReadExactAccess" or "MatchPermissions" => (Outcome.Refused, Reason.CannotKeepPermissions, code),
            "MakePrivate" when reason != Reason.ConnectionLost => (Outcome.Refused, Reason.CannotKeepPermissions, code),
            "CreateAnchor" when fault == Fault.Refused => (Outcome.Refused, Reason.TargetTakesNoFiles, 0),
            "Open Look" when fault == Fault.InUse => BusyName(index),
            _ => (fault == Fault.InUse ? Outcome.Refused : Outcome.Failed, reason, code),
        };
    }

    private (Outcome, Reason, int) BusyName(int index)
    {
        // The original copy check is a failed read. At the other points the name
        // being verified determines whether it is the source or destination that changed.
        if (index == calls.IndexOf("Open Look", _copy)) return (Outcome.Failed, Reason.SourceChanged, 0);
        var source = index == calls.IndexOf("Open Look") || index == calls.LastIndexOf("Open Look", _prepared)
            || index > calls.IndexOf("Open Look", _prepared) && index < calls.LastIndexOf("Open Look", _publish);
        return (Outcome.Refused, source ? Reason.SourceChanged : Reason.TargetChanged, 0);
    }

    // A refused native copy can leave no file. A stopped callback leaves the bytes delivered so far.
    private bool CheckTemporary(int index, Fault fault, FakeFiles.Node source, FakeFiles.Node target,
        string name, MemoryJournal journal, bool published)
    {
        var call = calls[index];
        var temporary = Assert.Single(target.Children.Where(n => n.Name != name).DefaultIfEmpty());
        var left = !published && (call switch
        {
            "Copy" => fault is Fault.LostAfter or Fault.OtherAfter or Fault.CrashAfter,
            "Copy started" or "Copy stream" or "Copy progress" =>
                fault is Fault.CrashBefore or Fault.CrashAfter or Fault.Lost or Fault.LostAfter or Fault.LostFrom,
            "MakePrivate" => true,
            _ => index > calls.LastIndexOf("Copy progress") && index <= _publish,
        });
        Assert.True(left == (temporary is not null), $"{fault} at {index + 1} {call}");
        if (temporary is null) return false;
        Assert.Equal(journal.Records[^1].TempName, temporary.Name);
        var size = call switch
        {
            "Copy started" or "MakePrivate" or "Copy stream" => 0,
            "Copy progress" when index == calls.IndexOf("Copy progress") => source.Data.Length / 2,
            _ => source.Data.Length,
        };
        Assert.Equal(source.Data[..size], temporary.Data);
        if (size != source.Data.Length) Assert.Empty(temporary.Streams);
        else
        {
            Assert.Equal(source.Streams.Count, temporary.Streams.Count);
            foreach (var (stream, data) in source.Streams) Assert.Equal(data, temporary.Streams[stream]);
        }
        return true;
    }

    public void CheckUncertain(int index, Fault fault, MemoryJournal journal, ItemResult item)
    {
        var call = calls[index];
        var where = $"{fault} at {index + 1} {call}";
        var crash = fault is Fault.CrashBefore or Fault.CrashAfter;
        Assert.Null(item.Undo);
        Assert.Null(item.TempLeft);
        Assert.False(item.NotRecorded);
        Assert.Equal(index < _committed ? JournalStep.TempComplete : JournalStep.Committed, journal.Records[^1].Step);
        Assert.Equal(Outcome.Unknown, item.Outcome);
        var (reason, code) = SystemFailure(fault);
        if (fault == Fault.InUse && call == "Open Look")
        {
            // Before deletion CheckNames looks at the target, then the source.
            // A replacing move also checks the source after reading its permissions.
            var source = index < _delete && (calls[index - 2] == "Open Look" || calls[index - 1] == "ReadAccess");
            (reason, code) = (source ? Reason.SourceChanged : Reason.TargetChanged, 0);
        }
        else if (!crash && call is "ReadAccess" or "ReadExactAccess")
            (reason, code) = (Reason.CannotKeepPermissions, call == "ReadAccess" ? 0 : code);
        else if (index > _committed && index < _delete && ComparisonFailure(_committed, index, reason) is { } why)
            (reason, code) = (why, 0);
        Assert.Equal((where, reason, code), (where, item.Reason, item.WindowsError));
    }

    // The comparison reads the copy stamp and both stream lists, then ends by
    // checking both lists again. Its result has a reason but no system error.
    // The final CheckHandle group checks the proof just before replacement or removal.
    private Reason? ComparisonFailure(int start, int index, Reason reason)
    {
        var begin = calls.IndexOf("Streams", start) - 1;
        var firstCheck = calls.IndexOf("CheckHandle", begin);
        var end = calls.IndexOf("Streams", calls.IndexOf("Streams", firstCheck) + 1);
        var proof = calls.IndexOf("CheckHandle", end);
        if (start == _prepared)
        {
            // The replacement fixture first rechecks the old main stream and :previous, then the
            // old stamp. These are file queries, so a failure still carries the original system code.
            Assert.Equal(["CheckHandle", "CheckHandle", "Stamp"], calls.GetRange(proof, 3));
            proof = calls.IndexOf("CheckHandle", proof + 3);
        }
        var action = start == _prepared ? _publish : _delete;
        Assert.True(start < begin && begin < firstCheck && firstCheck < end && end < proof && proof < action);
        if (index >= proof) return Reason.VerificationLost;
        return index >= begin && index <= end ? reason : null;
    }
}

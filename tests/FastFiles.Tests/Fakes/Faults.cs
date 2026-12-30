using FastFiles.Core.Operations;

namespace FastFiles.Tests.Fakes;

/// <summary>The program ends here: every later call fails the same way, so that nothing can be tidied up.</summary>
internal sealed class Crash : Exception;

internal enum Fault
{
    CrashBefore, CrashAfter,
    /// <summary>The call is refused and does nothing.</summary>
    Refused, InUse, DiskFull, Lost,
    /// <summary>The call is done, and the answer is lost with the connection.</summary>
    LostAfter,
    /// <summary>From this call on the connection is gone: nothing is done any more, nothing can be asked.</summary>
    LostFrom,
    /// <summary>The same for the files only: the journal is on this computer and still takes records.</summary>
    FilesLostFrom,
    /// <summary>On a server: the call is done, and the answer is an error that says nothing about it.</summary>
    OtherAfter,
    /// <summary>On a server: the call is done, sent again, and then finds the name taken.</summary>
    TakenAfter,
}

/// <summary>Counts every call to the files and the journal, and breaks one of them.</summary>
internal sealed partial class Faulty(IFileSystem files, IOperationJournal journal, int at = 0, Fault fault = default)
    : IFileSystem, IOperationJournal
{
    // A folder-scoped filesystem is a different object. Keep the same fault sequence across that boundary.
    private Faulty? CountWith { get; init; }
    private bool _crashed;

    /// <summary>The program ended, also if somebody caught that on the way out.</summary>
    public bool Crashed => _crashed;

    public int Calls { get; private set; }
    public List<string> Names { get; } = [];
    public string DescribeCall(int number) =>
        number >= 1 && number <= Names.Count ? Names[number - 1] : $"not reached ({Names.Count} calls)";
    /// <summary>Runs before the call of that number, as another program would at that moment.</summary>
    public Action<int>? Meanwhile;
    /// <summary>Calls, by name, that are answered as in use and not made, for a fault that lasts more than one call.</summary>
    public Func<string, bool>? Busy;
    /// <summary>Cancellation reported by the file system itself, before the call takes effect.</summary>
    public Func<string, bool>? CancelCall;
    public Action<IHeld, string>? OpeningContent;
    /// <summary>Change only the length reported by the stream handle. The stamp and stream listing stay as they were.</summary>
    public long HandleSizeDifference;
    /// <summary>Inject one wrong bit in the read buffer without altering either file.</summary>
    public Func<IHeld, string, bool>? WrongFirstBit;
    /// <summary>Alter only the last byte of the selected read buffer, without writing to the file.</summary>
    public Func<IHeld, string, long, int, bool>? WrongAtEnd;

    /// <summary>Exercise the separate recovery path after the creation itself succeeded.</summary>
    public bool RefuseCreatedCheck;
    public bool RefusedCreatedCheck { get; private set; }

    private bool Cut => at > 0 && Calls >= at && fault is Fault.LostFrom or Fault.FilesLostFrom;

    private FsError Do(string name, Func<FsError> call)
    {
        if (CountWith is not null) return CountWith.Do(name, call);
        var (make, instead, crash) = Enter(name);
        var done = make ? call() : default;
        return Leave(done, instead, crash);
    }

    // Counts the call and lets another program act, before anything is done. Says whether the call is still made,
    // what is answered in place of its own answer, and whether the program ends right after it.
    private (bool Make, FsError? Instead, bool Crash) Enter(string name)
    {
        if (_crashed) throw new Crash();
        Names.Add(name);
        Calls++; // Not inside the call below: without a listener that argument is not even counted.
        Meanwhile?.Invoke(Calls);
        if (CancelCall?.Invoke(name) == true) return (false, new(FsKind.Cancelled, 1235), false);
        if (Busy?.Invoke(name) == true) return (false, new(FsKind.InUse, 32), false);
        if (RefuseCreatedCheck && name == "Stamp" && Calls > 1 && Names[^2] == "CreateFolder")
        {
            RefusedCreatedCheck = true;
            return (false, new(FsKind.AccessDenied, 5), false);
        }
        var lost = new FsError(FsKind.ConnectionLost, 59);
        var journalled = name.StartsWith("Journal ", StringComparison.Ordinal);
        if (at > 0 && Calls >= at && (fault == Fault.LostFrom || fault == Fault.FilesLostFrom && !journalled))
            return (false, lost, false);
        if (Calls != at || fault == Fault.FilesLostFrom) return (true, null, false);
        switch (fault)
        {
            case Fault.CrashBefore: _crashed = true; throw new Crash();
            case Fault.CrashAfter: return (true, null, true);
            case Fault.LostAfter: return (true, lost, false);
            case Fault.OtherAfter: return (true, new FsError(FsKind.Other, 1167), false);
            case Fault.TakenAfter: return (true, new FsError(FsKind.NameTaken, 183), false);
            case Fault.Refused: return (false, new FsError(FsKind.AccessDenied, 5), false);
            case Fault.InUse: return (false, new FsError(FsKind.InUse, 32), false);
            case Fault.DiskFull: return (false, new FsError(FsKind.DiskFull, 112), false);
            default: return (false, lost, false);
        }
    }

    private FsError Leave(FsError done, FsError? instead, bool crash)
    {
        if (!crash) return instead ?? done;
        _crashed = true;
        throw new Crash();
    }

    // A handle that the caller never gets must not stay open.
    private FsError Do(string name, Func<(FsError, IHeld?)> call, out IHeld? held)
    {
        IHeld? got = null;
        var error = default(FsError);
        try
        {
            error = Do(name, () =>
            {
                var (failed, item) = call();
                got = item;
                return failed;
            });
        }
        catch
        {
            got?.Dispose();
            throw;
        }
        if (!error.Ok) got?.Dispose();
        held = error.Ok ? got : null;
        return error;
    }

    public FsError HoldFolder(string path, out IHeld? folder) =>
        Do(nameof(HoldFolder), () => (files.HoldFolder(path, out var h), h), out folder);

    public FsError Open(IHeld folder, string name, Use use, out IHeld? item) =>
        Do($"Open {use}", () => (files.Open(folder, name, use, out var h), h), out item);

    public FsError Reopen(IHeld original, Use use, out IHeld? item) =>
        Do($"Reopen {use}", () => (files.Reopen(original, use, out var h), h), out item);

    public FsError CreateFolder(IHeld folder, string name, out IHeld? made) =>
        Do(nameof(CreateFolder), () => (files.CreateFolder(folder, name, out var h), h), out made);

    public FsError Stamp(IHeld item, out ItemStamp? stamp)
    {
        ItemStamp? got = null;
        var error = Do(nameof(Stamp), () => files.Stamp(item, out got));
        stamp = error.Ok ? got : null;
        return error;
    }

    public FsError FinalPath(IHeld item, out string path)
    {
        var got = "";
        var error = Do(nameof(FinalPath), () => files.FinalPath(item, out got));
        path = error.Ok ? got : "";
        return error;
    }

    public FsError NormalizedPath(IHeld item, out string path)
    {
        var got = "";
        var error = Do(nameof(NormalizedPath), () => files.NormalizedPath(item, out got));
        path = error.Ok ? got : "";
        return error;
    }

    public FsError Rename(IHeld item, IHeld? targetFolder, string name) =>
        Do(nameof(Rename), () => files.Rename(item, targetFolder, name));

    public FsError Replace(IHeld copy, string name, bool open) =>
        Do(nameof(Replace), () => files.Replace(copy, name, open));

    public FsError Delete(IHeld item) => Do(nameof(Delete), () => files.Delete(item));

    public NamePresence Presence(IHeld folder, string name, out FsError error)
    {
        var there = NamePresence.Unknown;
        var found = default(FsError);
        error = Do(nameof(Presence), () =>
        {
            there = files.Presence(folder, name, out found);
            return found;
        });
        return error.Ok || error == found ? there : NamePresence.Unknown;
    }

    public FsError KeepsPermissions(IHeld folder, out bool keeps)
    {
        var got = false;
        var error = Do(nameof(KeepsPermissions), () => files.KeepsPermissions(folder, out got));
        keeps = error.Ok && got;
        return error;
    }

    public FsError CheckEmpty(IHeld folder) => Do(nameof(CheckEmpty), () => files.CheckEmpty(folder));

    public FsError CheckNames(IHeld folder, HashSet<string> remaining, CancellationToken stop) =>
        Do(nameof(CheckNames), () => files.CheckNames(folder, remaining, stop));

    public FsError MatchPermissions(IHeld original, IHeld copy, bool apply) =>
        Do(nameof(MatchPermissions), () => files.MatchPermissions(original, copy, apply));

    public FsError MakePrivate(IHeld copy) => Do(nameof(MakePrivate), () => files.MakePrivate(copy));

    public FsError ReadExactAccess(IHeld item, out FileDacl? list)
    {
        FileDacl? got = null;
        var error = Do(nameof(ReadExactAccess), () => files.ReadExactAccess(item, out got));
        list = error.Ok ? got : null;
        return error;
    }

    public FsError LookAt(string path, out ItemStamp? stamp)
    {
        ItemStamp? got = null;
        var error = Do(nameof(LookAt), () => files.LookAt(path, out got));
        stamp = error.Ok ? got : null;
        return error;
    }

    public AccessList? ReadAccess(IHeld item)
    {
        AccessList? got = null;
        var error = Do(nameof(ReadAccess), () =>
        {
            got = files.ReadAccess(item);
            return default;
        });
        return error.Ok ? got : null;
    }

    public Account? CurrentUser()
    {
        Account? got = null;
        var error = Do(nameof(CurrentUser), () =>
        {
            got = files.CurrentUser();
            return default;
        });
        return error.Ok ? got : null;
    }

    public FsError CreateAnchor(IHeld folder, string name, out IHeld? anchor) =>
        Do(nameof(CreateAnchor), () => (files.CreateAnchor(folder, name, out var h), h), out anchor);

    // Every report of a running copy counts as a call too, so that the program can end in the middle of one.
    private sealed class Watched(Faulty owner, ICopyWatch watch) : ICopyWatch, IBrokenCopy
    {
        // A fault at a report is a fault of the copy itself, and not the watch asking to stop.
        public FsError? Broken { get; private set; }
        public bool Cancelling => watch.Cancelling;
        public bool Started(ItemStamp source, ItemStamp copy, string copyPath, string folderPath, IHeld borrowedCopy) =>
            Ask("Copy started", () => watch.Started(source, copy, copyPath, folderPath, borrowedCopy));
        public bool StreamStarted(ItemStamp? source) => Ask("Copy stream", () => watch.StreamStarted(source));
        public bool Progress(long bytes) => Ask("Copy progress", () => watch.Progress(bytes));

        private bool Ask(string name, Func<bool> ask)
        {
            var answer = false;
            var error = owner.Do(name, () =>
            {
                answer = ask();
                return default;
            });
            if (error.Ok)
            {
                // The connection can also go in a call that the watch makes; then nobody removes the copy either.
                if (!answer && owner.Cut) Broken = new(FsKind.ConnectionLost, 59);
                return answer;
            }
            Broken = error;
            return false;
        }
    }

    public FsError Copy(IHeld sourceFolder, string sourceName, IHeld targetFolder, string targetName, ICopyWatch watch) =>
        Do(nameof(Copy), () => files.Copy(sourceFolder, sourceName, targetFolder, targetName, new Watched(this, watch)));

    // Every read counts as a call too.
    private sealed class Reading(Faulty owner, IContent content, IHeld file, string stream) : IContent
    {
        public FsError CheckHandle(out long size)
        {
            var actual = 0L;
            var error = owner.Do(nameof(CheckHandle), () => content.CheckHandle(out actual));
            size = actual + owner.HandleSizeDifference;
            return error;
        }

        public FsError Read(long at, Span<byte> into, out int read)
        {
            // As Do, but the buffer of the caller is read into, so that its place in memory is what the files see.
            var (make, instead, crash) = owner.Enter("Read");
            var got = 0;
            var done = make ? content.Read(at, into, out got) : default;
            var answer = owner.Leave(done, instead, crash);
            read = answer.Ok ? got : 0;
            if (at == 0 && read > 0 && owner.WrongFirstBit?.Invoke(file, stream) == true) into[0] ^= 1;
            if (read > 0 && owner.WrongAtEnd?.Invoke(file, stream, at, read) == true) into[read - 1] ^= 1;
            return answer;
        }

        public void Dispose() => content.Dispose();
    }

    public FsError OpenContent(IHeld file, string stream, bool pastCache, bool noWriters, out IContent? content)
    {
        (CountWith ?? this).OpeningContent?.Invoke(file, stream);
        IContent? got = null;
        content = null;
        try
        {
            var error = Do(pastCache ? "OpenContent past cache" : "OpenContent",
                () => files.OpenContent(file, stream, pastCache, noWriters, out got));
            if (error.Ok && got is not null) content = new Reading(CountWith ?? this, got, file, stream);
            return error;
        }
        finally
        {
            // A simulated crash after opening must release the handle the caller never received.
            if (content is null) got?.Dispose();
        }
    }

    public FsError FileSystem(IHeld item, out string name)
    {
        var got = "";
        var error = Do(nameof(FileSystem), () => files.FileSystem(item, out got));
        name = error.Ok ? got : "";
        return error;
    }

    public FsError Streams(IHeld item, out IReadOnlyList<NamedStream> streams)
    {
        IReadOnlyList<NamedStream> got = [];
        var error = Do(nameof(Streams), () => files.Streams(item, out got));
        streams = error.Ok ? got : [];
        return error;
    }

    public FsError KeepsStreams(IHeld folder, out bool keeps)
    {
        var got = false;
        var error = Do(nameof(KeepsStreams), () => files.KeepsStreams(folder, out got));
        keeps = error.Ok && got;
        return error;
    }

    public FsError SetBasic(IHeld item, FileAttributes attributes, long modified, long created = 0) =>
        Do(nameof(SetBasic), () => files.SetBasic(item, attributes, modified, created));

    public FsError Flush(IHeld item) => Do(nameof(Flush), () => files.Flush(item));

    public void Write(JournalRecord record)
    {
        var error = Do($"Journal {record.Step}", () =>
        {
            journal.Write(record);
            return default;
        });
        if (!error.Ok) throw new IOException("The journal could not be written.");
    }
}

using System.Runtime.ExceptionServices;
using System.Security.Principal;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class RecycleContextFacts
{
    [Fact]
    public void F149_CancelOneSampleAndRecycleAnotherOnTheIsolatedDisk() =>
        OnTestVolume(nameof(F149_CancelOneSampleAndRecycleAnotherOnTheIsolatedDisk), RunPair, ReadPair,
            "empty-bin", "cancel-held", "cancel-queued", "cancel-pre", "cancel-query", "cancel-unchanged",
            "move-held", "move-queued", "move-pre", "move-post", "move-object", "move-query", "move-result", "move-bin");

    private static void RunPair(string sample, Guid volume, Action<string> mark) => InApartment(() =>
    {
        var initial = Query(sample[..3]);
        Assert.True(initial is { Items: 0, Bytes: 0 });
        mark("empty-bin");
        var cancelled = RunOne(sample, volume, "cancel", mark);
        Assert.True(cancelled.Decision == RecycleDecision.Cancelled && cancelled.Outcome == RecycleOutcome.Cancelled);
        CheckSample(Path.Combine(sample, "cancel", Leaf), 513);
        Assert.True(Query(sample[..3]) is { Items: 0, Bytes: 0 });
        mark("cancel-unchanged");

        var moved = RunOne(sample, volume, "move", mark);
        Assert.Equal(RecycleOutcome.Recycled, moved.Outcome);
        mark("move-result");
        Assert.True(Query(sample[..3]) is { Items: 1, Bytes: >= 513 });
        mark("move-bin");
    });

    private static void ReadPair(string sample, SecurityIdentifier expected)
    {
        CheckSample(Path.Combine(sample, "cancel", Leaf), 513);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(sample, "move")));
        // The parent selected this SID before launch. The child never supplies a path to verify.
        var bin = Path.Combine(Path.GetDirectoryName(sample)!, "$Recycle.Bin", expected.Value);
        var item = Assert.Single(Directory.EnumerateFiles(bin, "$R*"));
        CheckSample(item, 513);
    }

    private static void InApartment(Action test)
    {
        ExceptionDispatchInfo? error = null;
        var sta = new Thread(() =>
        {
            try
            {
                Assert.True(OleInitialize(0) >= 0);
                try
                {
                    const sbyte expose = 2;
                    var previous = Native.RtlSetThreadPlaceholderCompatibilityMode(expose);
                    Assert.InRange((int)previous, 0, 2);
                    try { test(); }
                    finally { Assert.True(Native.RtlSetThreadPlaceholderCompatibilityMode(previous) == expose); }
                }
                finally { OleUninitialize(); }
            }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
        }) { IsBackground = true };
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        Assert.True(sta.Join(TimeSpan.FromSeconds(75)));
        error?.Throw();
    }

    private static RecycleReport RunOne(string sample, Guid volume, string kind, Action<string> mark)
    {
        Assert.True(kind is "cancel" or "move" or "large");
        var trace = new TrialTrace(kind, mark);
        return trace.Check(() => CheckOne(sample, volume, kind, mark, trace));
    }

    private static RecycleReport CheckOne(string sample, Guid volume, string kind, Action<string> mark, TrialTrace trace)
    {
        var large = kind == "large";
        var stop = TestContext.Current.CancellationToken;
        var folder = Path.Combine(sample, kind);
        trace.Step = TrialStep.Folder;
        Assert.NotEqual(0, CreateDirectoryW(folder, 0));
        trace.Step = TrialStep.OpenFolder;
        using var created = FixedDirectory.Open(folder, stop);
        if (created is null) ObserveRejectedFolder(folder, volume, trace, stop);
        Assert.True(created is not null && created.Volume == volume);
        var path = Path.Combine(folder, Leaf);
        var made = large ? CreateSample(path, stream => LargeBlocks(stream, writing: true), trace)
            : WriteSample(path, 513, trace);
        trace.Step = TrialStep.Listing;
        var listing = FolderReader.Read(folder, default, null, stop);
        Assert.True(listing.Complete && listing.Problem is null && listing.Count == 1 && listing[0].Name == Leaf);
        trace.Step = TrialStep.Inspect;
        var candidate = RecycleInspection.Inspect(listing, [0], out var seen, stop);
        if (candidate is null) trace.RejectedCandidate(seen?.NoRecycleFiles, seen?.Elevated);
        Assert.NotNull(candidate);
        Assert.NotNull(seen);
        trace.Step = TrialStep.Identity;
        Assert.True(seen.FilePath == path && seen.VolumeId == volume && seen.File.Size == (large ? LargeSize : 513));
        Assert.True(seen.File.Id.IsSameAs(made) && seen.Folder.Id.IsSameAs(created.Original.Id));
        var packet = Decode(candidate);
        trace.Step = TrialStep.Question;
        var question = RecycleConfirmation.Prepare(listing, [0], seen, stop);
        Assert.NotNull(question);
        question.Answer(question.Candidate, listing, [0]);
        trace.Step = TrialStep.Parent;
        using var parent = FixedDirectory.Open(folder, stop);
        Assert.True(parent is not null && parent.Volume == volume && parent.Original == seen.Folder);
        trace.Step = TrialStep.Lock;
        using var locked = parent.OpenFile(listing[0], stop, out var stamp);
        Assert.True(locked is not null && stamp == seen.File);
        // The second handle tracks the same file through a rename but cannot write or delete.
        trace.Step = TrialStep.Track;
        using var track = Child(parent.Handle, Leaf, Native.FileReadAttributes);
        var file = new TrialFile(parent, locked, track, seen, stop);
        Assert.True(file.Current());
        trace.Step = TrialStep.ReadBack;
        if (large) CheckLarge(path);
        else CheckSample(path, 513);
        trace.Step = TrialStep.Compare;
        var accepted = question.MatchesOnce(packet, listing, [0], () =>
        {
            var next = RecycleInspection.Inspect(listing, [0], out var fresh, stop);
            return next is not null && file.Current() ? fresh : null;
        });
        Assert.True(accepted);
        mark(kind + "-held");

        trace.Step = TrialStep.Operation;
        using var owner = new TrialOwner(trace);
        var progress = new TrialProgress(item =>
        {
            trace.Record(TrialField.Before, 1);
            if (ItemPath(item) != path || !file.Current()) return RecycleDecision.Refused;
            mark(kind + "-pre");
            if (kind == "cancel" || stop.IsCancellationRequested || file.WarningSeen) return RecycleDecision.Cancelled;
            if (!file.Current()) return RecycleDecision.Refused;
            locked.Dispose(); // Until here the strict read handle excludes even rename.
            return file.CheckAccess(trace) ? RecycleDecision.Allowed : RecycleDecision.Refused;
        }, (source, target) =>
        {
            mark(kind + "-post");
            if (large || ItemPath(source) != path || !file.InBin(ItemPath(target))) return false;
            mark(kind + "-object");
            return true;
        });
        TrialCompletion Submit()
        {
            owner.Hide(trace);
            return Perform(file, progress, () => mark(kind + "-queued"), trace, owner.Window);
        }
        RecycleReport report;
        try
        {
            report = progress.Observe(() => large ? WatchWarning(file, Submit, mark, trace, owner.Window) : Submit(),
                file.InspectSource, () => mark(PossibleDeletion));
        }
        finally
        {
            var seenCallbacks = progress.Retire();
            trace.Record(TrialField.PreFlags, unchecked((int?)progress.PreFlags));
            trace.Record(TrialField.PostFlags, unchecked((int?)progress.PostFlags));
            trace.Record(TrialField.CallbackFailure, progress.CallbackFailure);
            if (progress.FirstRejection is { } rejected)
            {
                trace.Record(TrialField.Rejected, (int)rejected.Kind);
                trace.Record(TrialField.RejectedResult, rejected.Result);
            }
            trace.Record(TrialField.Decision, (int)seenCallbacks.Decision);
            trace.Record(TrialField.Item, seenCallbacks.Item);
            trace.Record(TrialField.Target, (int)seenCallbacks.Target);
            trace.Record(TrialField.Finish, seenCallbacks.Finish);
            trace.Record(TrialField.Ordered, seenCallbacks.CallbacksInOrder ? 1 : 0);
        }
        trace.Record(TrialField.Source, (int)report.Source);
        trace.Record(TrialField.Outcome, (int)report.Outcome);
        Assert.NotNull(report.Aborted);
        mark(kind + "-query");
        trace.Record(TrialField.Bin, checked((int)Query(sample[..3]).Items));
        return report;
    }

    private sealed class TrialFile(FixedDirectory parent, WindowsFileSystem.Held locked, SafeFileHandle track,
        RecycleObservation seen, CancellationToken stop)
    {
        internal string Path => seen.FilePath;
        internal volatile bool WarningSeen;

        internal string NameFromHandle()
        {
            Assert.Equal(0, WindowsFiles.FinalPath(locked.Handle, Native.VolumeNameDos, out var path));
            Assert.True(path == @"\\?\" + Path);
            return path[4..];
        }

        internal bool Current() => !stop.IsCancellationRequested && parent.Current() && parent.Volume == seen.VolumeId
            && parent.Original == seen.Folder && parent.Matches(locked, Leaf, seen.File)
            && Stamp(track) == seen.File && FinalPath(track) == FinalPath(locked.Handle);

        // Probe only the newly written file relative to its held parent. No disposition or name change.
        internal bool CheckAccess(TrialTrace trace)
        {
            var status = WindowsFiles.Open(parent.Handle, Leaf, Native.Delete | Native.FileReadAttributes,
                Native.ShareRead | Native.ShareWrite | Native.ShareDelete, out var probe,
                options: Native.NonDirectoryFile | Native.OpenNoRecall, refuseReparse: true);
            using (probe)
            {
                trace.Record(TrialField.Access, unchecked((int)status));
                return NtStatus.Ok(status) && parent.Current() && Stamp(probe) == seen.File
                    && Stamp(track) == seen.File && FinalPath(probe) == FinalPath(track)
                    && !WarningSeen && !stop.IsCancellationRequested;
            }
        }

        internal RecycleSource InspectSource()
        {
            using var reopened = FixedDirectory.Open(parent.Folder, stop);
            if (reopened is null || !parent.SameDrive() || reopened.Volume != seen.VolumeId
                || !reopened.Original.Id.IsSameAs(seen.Folder.Id) || !Stamp(parent.Handle).Id.IsSameAs(seen.Folder.Id))
                return RecycleSource.Unknown;
            var status = WindowsFiles.Open(parent.Handle, Leaf, Native.FileReadAttributes,
                Native.ShareRead | Native.ShareWrite | Native.ShareDelete, out var child, refuseReparse: true);
            using (child)
            {
                if (status == NtStatus.ObjectNameNotFound) return RecycleSource.Missing;
                if (!NtStatus.Ok(status)) return RecycleSource.Unknown;
                return Stamp(child) == seen.File && Stamp(track) == seen.File && FinalPath(child) == FinalPath(track)
                    ? RecycleSource.Unchanged : RecycleSource.Changed;
            }
        }

        internal bool InBin(string? returned)
        {
            using var current = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            if (current.User is null || returned is null || !parent.SameDrive()) return false;
            var drive = Path[..3];
            var bin = drive + @"$Recycle.Bin\" + current.User.Value + @"\";
            if (!returned.StartsWith(bin, StringComparison.OrdinalIgnoreCase)) return false;
            var name = returned[bin.Length..];
            if (!name.StartsWith("$R", StringComparison.OrdinalIgnoreCase) || !Launching.CanSendName(name)) return false;
            var root = $@"\\?\Volume{{{seen.VolumeId:D}}}\";
            if (!FinalPath(track).Equals(root + returned[3..], StringComparison.OrdinalIgnoreCase)
                || !Stamp(track).Id.IsSameAs(seen.File.Id)) return false;

            // Only traverse known components on the isolated volume. Never follow a returned arbitrary path.
            var status = WindowsFiles.HoldFolder(drive, out var disk);
            using (disk)
            {
                if (!NtStatus.Ok(status) || FinalPath(disk) != root) return false;
                status = WindowsFiles.HoldChild(disk, "$Recycle.Bin", out var recycle);
                using (recycle)
                {
                    if (!NtStatus.Ok(status)) return false;
                    status = WindowsFiles.HoldChild(recycle, current.User.Value, out var user);
                    using (user)
                    {
                        if (!NtStatus.Ok(status)) return false;
                        using var actual = Child(user, name, Native.FileReadAttributes | Native.FileReadData, Native.ShareRead);
                        var now = Stamp(actual);
                        if (!now.Id.IsSameAs(seen.File.Id) || now.Links != 1 || now.ReparseTag != 0 || now.IsFolder
                            || now.Size != seen.File.Size || FinalPath(actual) != FinalPath(track)) return false;
                        CheckSample(bin + name, 513);
                        return true;
                    }
                }
            }
        }
    }
}

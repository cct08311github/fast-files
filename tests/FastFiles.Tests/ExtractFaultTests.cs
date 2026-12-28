using System.Text;
using FastFiles.Core.Operations;
using FastFiles.Tests.Archives;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

/// <summary>Unpacking with every call failing, being cancelled or met by another program.</summary>
public sealed class ExtractFaultTests
{
    private static readonly Dictionary<string, string> Expected = new()
    {
        ["a.txt"] = "first content",
        [@"dir\b.txt"] = "second content, longer",
        [@"dir\deep\c.txt"] = "third",
    };

    private static ExtractRig Rig()
    {
        var zip = new ZipBytes();
        var first = zip.Add("a.txt", "first content");
        (first.DosDate, first.DosTime) = (0x5821, 0x6000);
        zip.Add("dir/");
        zip.Add("dir/b.txt", "second content, longer", method: 8).Descriptor = true;
        zip.Add("dir/deep/c.txt", "third");
        return new ExtractRig(zip, mark: ExtractRig.Mark);
    }

    private static readonly Fault[] Faults =
        [.. Enum.GetValues<Fault>().Where(f => f is not (Fault.OtherAfter or Fault.TakenAfter))];

    private static void Whole(FakeFiles disk, FakeFiles.Node file, string path)
    {
        Assert.True(Expected.TryGetValue(path, out var content), "not of the archive: " + path);
        Assert.Equal(content, disk.Text(file));
        Assert.Equal(ExtractRig.Mark, Encoding.UTF8.GetString(file.Streams[ExtractRig.Stream]));
    }

    // Holds at every moment, also when the program ended or the connection was lost.
    private static void NoContentWithoutMark(ExtractRig rig, IReadOnlyList<FakeFiles.Node>? theirs = null)
    {
        foreach (var made in rig.Disk.Find(ExtractRig.Out)!.Children.Where(c => c.IsFolder && c.Name != "kept"))
            foreach (var file in ExtractRig.Below(made).Values)
                if (file.Data.Length > 0 && theirs?.Contains(file) != true)
                    Assert.True(file.Streams.ContainsKey(ExtractRig.Stream), "content without the mark: " + file.Path);
    }

    private static void Check(ExtractRig rig, ExtractResult? result, bool interrupted)
    {
        rig.Kept();
        // Single() in Made fails when there is more than one new item.
        var made = rig.Made;
        if (!rig.Journal.Records.Any(r => r.Step == JournalStep.Intended)) Assert.Null(made);
        if (result is null)
        {
            if (!interrupted) Assert.Null(made);
            return;
        }
        if (made is not null) Assert.Contains(made.Path, new[] { result.Left, result.Location });
        var below = made is null ? [] : ExtractRig.Below(made);
        switch (result.Outcome)
        {
            case ExtractOutcome.Complete:
                Assert.Equal(result.Location, made!.Path);
                Assert.Equal(Expected.Keys.Order(), below.Keys.Order());
                foreach (var (path, file) in below) Whole(rig.Disk, file, path);
                break;
            case ExtractOutcome.Partial:
                Assert.Equal(result.Location, made!.Path);
                Assert.EndsWith("（解壓縮未完成）", made.Name);
                foreach (var (path, file) in below) Whole(rig.Disk, file, path);
                Assert.Equal(Expected.Keys.Order(),
                    below.Keys.Concat(result.Failures.Where(f => !f.IsFolder).Select(f => f.Path)).Order());
                break;
            case ExtractOutcome.NotRenamed:
                Assert.Equal(result.Left, made!.Path);
                foreach (var (path, file) in below) Whole(rig.Disk, file, path);
                break;
            default:
                Assert.Null(result.Location);
                break;
        }
    }

    private static int Count()
    {
        var rig = Rig();
        var counting = new Faulty(rig.Disk, rig.Journal);
        var result = rig.Extract(rig.Engine(counting, counting));
        Assert.Equal(ExtractOutcome.Complete, result!.Outcome);
        Check(rig, result, false);
        return counting.Calls;
    }

    [Fact]
    public void EveryCallThatFailsInEveryWayLeavesOnlyWhatIsTold()
    {
        var calls = Count();
        var outcomes = new HashSet<ExtractOutcome>();
        foreach (var fault in Faults)
            for (var at = 1; at <= calls; at++)
            {
                var rig = Rig();
                var faulty = new Faulty(rig.Disk, rig.Journal, at, fault);
                var unmarked = new List<string>();
                faulty.Meanwhile = n =>
                {
                    try { NoContentWithoutMark(rig); }
                    catch (Exception e) { unmarked.Add($"before call {n}: {e.Message}"); }
                };
                ExtractResult? result = null;
                try { result = rig.Extract(rig.Engine(faulty, faulty)); }
                catch (Crash) { }
                if (faulty.Crashed) result = null;
                try
                {
                    Assert.Empty(unmarked);
                    NoContentWithoutMark(rig);
                    if (!faulty.Crashed) Assert.Equal(0, rig.Disk.OpenHandles);
                    Check(rig, result, faulty.Crashed);
                    // One failed call, with the connection still there, never leaves an unmarked or half file.
                    if (!faulty.Crashed && fault is not (Fault.LostFrom or Fault.FilesLostFrom) && rig.Made is { } made)
                        foreach (var (path, file) in ExtractRig.Below(made))
                        {
                            // A file made by a call whose answer was lost has no handle: it stays, empty, and is told.
                            if (fault == Fault.LostAfter && faulty.Names[at - 1] == "CreateFile" && file.Data.Length == 0)
                                Assert.Equal(made.Path, result!.Left);
                            else Whole(rig.Disk, file, path);
                        }
                }
                catch (Exception e)
                {
                    throw new Xunit.Sdk.XunitException($"{fault} at {at} ({faulty.Names[at - 1]}), {result?.Outcome}: {e.Message}", e);
                }
                if (result is not null) outcomes.Add(result.Outcome);
            }
        Assert.Superset(new HashSet<ExtractOutcome> { ExtractOutcome.Complete, ExtractOutcome.Partial, ExtractOutcome.Failed }, outcomes);
    }

    [Fact]
    public void CancellingAtEveryCallRemovesEverythingOrFinishes()
    {
        var calls = Count();
        var cancelled = 0;
        for (var at = 1; at <= calls; at++)
        {
            var rig = Rig();
            using var stop = new CancellationTokenSource();
            var faulty = new Faulty(rig.Disk, rig.Journal)
            {
                Meanwhile = n =>
                {
                    NoContentWithoutMark(rig);
                    if (n == at) stop.Cancel();
                },
            };
            ExtractResult? result = null;
            try { result = rig.Extract(rig.Engine(faulty, faulty), stop.Token); }
            catch (OperationCanceledException) { }
            try
            {
                Assert.Equal(0, rig.Disk.OpenHandles);
                NoContentWithoutMark(rig);
                Check(rig, result, false);
                if (result is { Outcome: ExtractOutcome.Cancelled })
                {
                    cancelled++;
                    Assert.Null(result.Left);
                    Assert.Null(rig.Made);
                }
                else if (result is not null) Assert.Equal(ExtractOutcome.Complete, result.Outcome);
            }
            catch (Exception e)
            {
                throw new Xunit.Sdk.XunitException($"cancel at {at} ({faulty.Names[at - 1]}), {result?.Outcome}: {e.Message}", e);
            }
        }
        Assert.True(cancelled > 10);
    }

    public enum Meddling { AddFile, Change, ChangeSameSize, HoldOpen, TakeName }

    [Theory]
    [InlineData(Meddling.AddFile, false), InlineData(Meddling.AddFile, true)]
    [InlineData(Meddling.Change, false), InlineData(Meddling.Change, true)]
    [InlineData(Meddling.ChangeSameSize, false), InlineData(Meddling.ChangeSameSize, true)]
    [InlineData(Meddling.HoldOpen, false), InlineData(Meddling.HoldOpen, true)]
    [InlineData(Meddling.TakeName, false), InlineData(Meddling.TakeName, true)]
    public void WhatAnotherProgramDidAtAnyCallStays(Meddling what, bool thenCancel)
    {
        var calls = Count();
        var met = 0;
        // With cancelling, every later call at which the run can be stopped, so that the clean-up meets it.
        for (var at = 1; at <= calls; at++)
            for (var cancelAt = at; cancelAt <= (thenCancel ? calls : at); cancelAt++)
            {
                var rig = Rig();
                using var stop = new CancellationTokenSource();
                var theirs = new List<(FakeFiles.Node Node, string Content)>();
                FakeFiles.Handle? open = null;
                var faulty = new Faulty(rig.Disk, rig.Journal);
                faulty.Meanwhile = n =>
                {
                    if (n == at) Meddle();
                    if (thenCancel && n == cancelAt) stop.Cancel();
                };
                ExtractResult? result = null;
                try { result = rig.Extract(rig.Engine(faulty, faulty), stop.Token); }
                catch (OperationCanceledException) { }
                open?.Dispose();
                try
                {
                    Assert.Equal(0, rig.Disk.OpenHandles);
                    NoContentWithoutMark(rig, [.. theirs.Select(t => t.Node)]);
                    rig.Kept();
                    foreach (var (node, content) in theirs)
                    {
                        Assert.Contains(node, node.Parent!.Children);
                        Assert.Same(node, rig.Disk.Find(node.Path));
                        Assert.Equal(content, rig.Disk.Text(node));
                    }
                }
                catch (Exception e)
                {
                    throw new Xunit.Sdk.XunitException(
                        $"{what} at {at} ({faulty.Names[at - 1]}), cancel at {cancelAt}, {result?.Outcome}: {e.Message}", e);
                }

                void Meddle()
                {
                    var made = rig.Made;
                    if (what == Meddling.TakeName)
                    {
                        if (rig.Disk.Find(ExtractRig.Out + @"\a") is null)
                            theirs.Add((rig.Disk.AddFile(ExtractRig.Out, "a", "theirs"), "theirs"));
                    }
                    else if (made is null) return;
                    else if (what == Meddling.AddFile)
                        theirs.Add((rig.Disk.AddFile(made.Path, "theirs.txt", "theirs"), "theirs"));
                    else if (ExtractRig.Below(made).Values.FirstOrDefault(f => FakeFiles.Allows(f, FakeFiles.Right.Write)
                        && f.Data.Length > 0) is { } file)
                    {
                        if (what == Meddling.HoldOpen)
                        {
                            open = new FakeFiles.Handle(file, FakeFiles.Right.Read, FakeFiles.Right.Read);
                            // Only a cancelled run has any reason to remove it.
                            if (thenCancel) theirs.Add((file, rig.Disk.Text(file)));
                        }
                        else
                        {
                            var content = what == Meddling.Change ? "changed by somebody" : new string('x', file.Data.Length);
                            file.Data = Encoding.UTF8.GetBytes(content);
                            file.Modified = file.Changed = rig.Disk.Now();
                            theirs.Add((file, content));
                        }
                    }
                    else return;
                    met++;
                }
            }
        Assert.True(met > 0);
    }
}

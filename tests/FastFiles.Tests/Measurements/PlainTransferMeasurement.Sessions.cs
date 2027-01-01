using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Measurements;

public sealed partial class PlainTransferMeasurement
{
    private HashSet<string>? _thisMachine;

    private static string Client(string name) => name.TrimStart('\\').Trim('[', ']').Split('%')[0];

    /// <summary>Closes the sessions of this computer with its own file server, and says how many.</summary>
    /// <param name="first">What runs once the sessions are listed, so that listing them takes no time later.</param>
    private unsafe int CloseSessions(Action? first = null)
    {
        _thisMachine ??= new(["::1", "127.0.0.1", "localhost", Environment.MachineName,
            .. Dns.GetHostAddresses(Dns.GetHostName()).Select(a => Client(a.ToString()))], StringComparer.OrdinalIgnoreCase);
        SessionInfo* sessions = null;
        uint read, total;
        var error = NetSessionEnum(null, null, null, 10, &sessions, uint.MaxValue, &read, &total, null);
        try
        {
            if (error != 0) throw new InvalidOperationException($"No list of sessions: error {error}");
            first?.Invoke();
            var closed = 0;
            for (var i = 0; i < read; i++)
            {
                var client = new string(sessions[i].Client);
                if (!_thisMachine.Contains(Client(client))) continue;
                // A session can be gone by now.
                if (NetSessionDel(null, @"\\" + client.TrimStart('\\'), new string(sessions[i].User)) == 0) closed++;
            }
            return closed;
        }
        finally
        {
            if (sessions is not null) NetApiBufferFree(sessions);
        }
    }

    /// <summary>SESSION_INFO_10.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct SessionInfo
    {
        public char* Client, User;
        public uint Time, IdleTime;
    }

    [LibraryImport("netapi32", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int NetSessionEnum(string? server, string? client, string? user, uint level, SessionInfo** buffer,
        uint longest, uint* read, uint* total, uint* resume);
    [LibraryImport("netapi32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NetSessionDel(string? server, string client, string user);
    [LibraryImport("netapi32")]
    private static unsafe partial int NetApiBufferFree(void* buffer);

    [Fact]
    public void SessionsClosed()
    {
        if (!Place.IsSmb)
        {
            Line("-", "I3 sessions closed", "not run: needs a share", "-", "-", "-", "");
            Assert.Skip("Needs a share.");
        }
        // It closes sessions of the file server, which only a machine that is thrown away may have done to it.
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true"
            || Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
        {
            const string reason = "Closes server sessions, so it runs only on a GitHub-hosted runner.";
            Line("-", "I3 sessions closed", "not run", "-", "-", "-", reason);
            Assert.Skip(reason);
        }
        foreach (var mode in Modes()) StormOverShare(mode);
        MovesOverShare(Working());
    }

    private sealed class ShareStorm
    {
        public volatile bool Stop;
        public readonly ShareClosures Closures = new();
        public int Renamed, Failed, Happened, OpenFailures, FlushFailures, Unknown;
        public string Target = "";
        public int First, Confirmed;
        public Exception? Broken;
    }

    private void RunShareStorm(ShareStorm counts, string local, string seen, Mode mode)
    {
        IHeld? folder = null;
        try
        {
            Storm StartBatch()
            {
                var prepared = PrepareStorm(local);
                counts.Target = Path.Combine(local, "target.bin");
                counts.First = counts.Confirmed = prepared.First;
                return prepared;
            }

            var batch = StartBatch();
            int? next = batch.First + 1;
            var opened = 0;
            var watch = Stopwatch.StartNew();
            while (!counts.Stop && watch.Elapsed < TimeSpan.FromMinutes(5))
            {
                if (next is null || next > batch.First + Temps)
                {
                    folder?.Dispose();
                    folder = null;
                    if (next.HasValue)
                    {
                        var final = Classify(counts.Target);
                        if (final.Generation != counts.Confirmed)
                        {
                            var target = final.Target(counts.Confirmed, counts.First);
                            Line(Name(mode), "I3 batch", "last rename not verified", target, "-", "-",
                                $"confirmed {counts.Confirmed}" + Damage(counts.Target, target, counts.Confirmed, counts.First),
                                unknown: true);
                            counts.Unknown++;
                            next = null;
                        }
                    }
                    if (next is null)
                    {
                        // Leave both names alone when we could not determine what happened.
                        if (counts.Unknown > 5) return;
                        (local, seen) = Place.Folder($"i3-{mode}-restart-{counts.Unknown}");
                    }
                    batch = StartBatch();
                    next = batch.First + 1;
                }
                if (folder is null)
                {
                    opened = counts.Closures.Finished;
                    if (!_files.HoldFolder(seen, out folder).Ok)
                    {
                        counts.OpenFailures++;
                        Thread.Sleep(5);
                        continue;
                    }
                }
                var generation = next.Value;
                if (RenameOnce(folder!, generation, mode, true, batch, counts.Closures) is not { } failure)
                {
                    counts.Renamed++;
                    counts.Confirmed = generation;
                    next = generation + 1;
                    continue;
                }
                // Close everything before looking; the next round opens anew.
                folder!.Dispose();
                folder = null;
                var tempPath = Path.Combine(local, StormName(generation));
                if (failure.Stage is not ("rename" or "flush"))
                {
                    counts.OpenFailures++;
                    // No rename was sent. A missing temp cannot become the next attempt.
                    if (failure.Stage == "open guard" || Classify(tempPath).Generation == generation)
                    {
                        Thread.Sleep(5);
                        continue;
                    }
                }
                else if (failure.Stage == "flush") counts.FlushFailures++;
                else counts.Failed++;

                var confirmed = counts.Confirmed;
                var result = ReadBack.Check(() => new(Classify(counts.Target), Classify(tempPath)), generation, confirmed);
                var (renamed, following) = result.Resolve(generation, confirmed, failure.Stage);
                next = following;
                var column = result.Target.Target(generation, confirmed);
                var disposition = renamed switch
                {
                    true when failure.Stage == "flush" => "renamed before the flush failed",
                    true => "the answer was an error but the rename had happened",
                    false => "not renamed",
                    null => "unknown, end of batch",
                };
                Line(Name(mode), "I3 session closed during renames", failure.ToString(), column, result.Temp.Temp(generation), "-",
                    $"{disposition}, attempted {generation}, confirmed {confirmed}" + Damage(counts.Target, column, generation, confirmed),
                    TransferEvidence.Unsafe(column, "-", true, false), unknown: !renamed.HasValue);
                if (renamed is null) counts.Unknown++;
                else
                {
                    counts.Closures.Observe(failure, opened);
                    if (renamed.Value)
                    {
                        if (failure.Stage == "rename") counts.Happened++;
                        counts.Confirmed = generation;
                    }
                }
                Thread.Sleep(5);
            }
        }
        catch (Exception e) { counts.Broken = e; }
        finally { folder?.Dispose(); }
    }

    private void StormOverShare(Mode mode)
    {
        var (local, seen) = Place.Folder($"i3-{mode}");
        var counts = new ShareStorm();
        var worker = new Thread(() => RunShareStorm(counts, local, seen, mode)) { IsBackground = true };
        worker.Start();
        var random = new Random(11);
        var events = counts.Closures;
        try
        {
            for (var watch = Stopwatch.StartNew(); events.Closed < 40 && watch.Elapsed < TimeSpan.FromMinutes(3) && worker.IsAlive;)
            {
                Thread.Sleep(random.Next(5, 61));
                var closed = CloseSessions(events.Begin);
                events.End(closed > 0);
            }
        }
        finally
        {
            counts.Stop = true;
            Assert.True(worker.Join(60_000), "The renames over the share did not end.");
        }
        Assert.True(counts.Broken is null, $"The renames broke: {counts.Broken?.GetType().Name}");
        var (closings, affected) = (events.Closed, events.Affected);
        var final = Classify(counts.Target);
        var target = final.Target(counts.Confirmed == counts.First ? 0 : counts.Confirmed, counts.First);
        var verified = counts.Unknown == 0 && final.Generation == counts.Confirmed;
        Line(Name(mode), "I3 renames rounds", $"{closings} closings", target, "-", "-",
            $"renamed {counts.Renamed}, failed renames {counts.Failed}, of which had happened {counts.Happened}, "
            + $"failed opens {counts.OpenFailures}, failed flushes {counts.FlushFailures}, affected {affected}, "
            + $"unknown {counts.Unknown}" + Damage(counts.Target, target, counts.Confirmed, counts.First), !verified);
        Assert.True(verified, "A share rename could not be verified.");
        Assert.True(TransferEvidence.ShareMeasured(closings, counts.Renamed, affected),
            $"Need 40 closings, successful and interrupted operations. Saw {closings}, {counts.Renamed}, {affected}.");
    }

    private void MovesOverShare(Mode mode)
    {
        var random = new Random(13);
        foreach (var during in new[] { false, true })
        {
            var closedAtAll = 0;
            foreach (var toShare in new[] { false, true })
                for (var round = 1; round <= 10; round++)
                {
                    var pair = Move($"i3m-{during}-{toShare}-{round}", toShare, existing: true);
                    var closed = 0;
                    Exception? broken = null;
                    Thread? closer = null;
                    var delay = TimeSpan.FromMilliseconds(random.NextDouble() * 3);
                    var done = Attempt(pair, mode, new()
                    {
                        Move = true,
                        BeforeRemove = () =>
                        {
                            if (!during)
                            {
                                closed = CloseSessions();
                                return;
                            }
                            var listed = new ManualResetEventSlim();
                            closer = new Thread(() =>
                            {
                                try
                                {
                                    closed = CloseSessions(() =>
                                    {
                                        listed.Set();
                                        for (var watch = Stopwatch.StartNew(); watch.Elapsed < delay;) Thread.SpinWait(100);
                                    });
                                }
                                catch (Exception e) { broken = e; }
                                finally { listed.Set(); }
                            }) { IsBackground = true };
                            closer.Start();
                            Assert.True(listed.Wait(30_000), "The sessions were not listed.");
                        },
                    });
                    if (closer is not null) Assert.True(closer.Join(30_000), "Closing did not end.");
                    Assert.True(broken is null, $"Closing broke: {broken}");
                    closedAtAll += closed;
                    Report(pair, mode, "I3 move, session closed " + (during ? "during the delete" : "between compare and delete")
                        + (toShare ? ", onto the share" : ", off the share"), done,
                        $"round {round}, sessions closed {closed}, after delete and close: {done.Lookup}", move: true);
                }
            Assert.True(closedAtAll > 0, "No session was closed.");
        }
    }
}

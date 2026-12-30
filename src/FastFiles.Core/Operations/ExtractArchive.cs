using System.Security.Cryptography;
using FastFiles.Core.Archives;

namespace FastFiles.Core.Operations;

/// <summary>A folder to be made and what goes into it.</summary>
internal sealed class ExtractFolder(string name, ZipEntry? own)
{
    public string Name => name;
    /// <summary>Its own entry, where there is one that is to be checked.</summary>
    public ZipEntry? Own => own;
    public List<(string Name, ZipEntry Entry)> Files { get; } = [];
    public List<ExtractFolder> Folders { get; } = [];
}

internal sealed record ExtractPlan
{
    public required HeldArchive Archive { get; init; }
    public required ZipContents Contents { get; init; }
    public required string TargetPath { get; init; }
    public FolderRef? Target { get; init; }
    /// <summary>The name of the new folder that was free when the plan was made.</summary>
    public string Name { get; init; } = "";
    public bool Whole { get; init; }
    public long Files { get; init; }
    public long Folders { get; init; }
    public long Bytes { get; init; }
    public long Compressed { get; init; }
    public long Free { get; init; }
    public IReadOnlyList<ZipLeftOut> LeftOut { get; init; } = [];
    public int LongPaths { get; init; }
    public bool ExpandsALot { get; init; }
    public Reason Refused { get; init; }
    public int WindowsError { get; init; }

    internal required ExtractFolder Root { get; init; }
    internal string BaseName { get; init; } = "";
    internal int Number { get; init; } = 1;
    // Shared by copies of the record.
    internal Ticket Once { get; } = new();

    internal sealed class Ticket
    {
        private int _taken;
        public bool Take() => Interlocked.Exchange(ref _taken, 1) == 0;
    }
}

internal enum ExtractOutcome { Unknown = 0, Complete, Partial, NotRenamed, Refused, Failed, Cancelled }

internal sealed record ExtractFailure(string Path, bool IsFolder, ZipFault Fault, Reason Reason, int WindowsError)
{
    public bool Verification { get; init; }
}

internal sealed record ExtractResult(ExtractOutcome Outcome, Reason Reason, int WindowsError)
{
    /// <summary>The path of the finished folder, only when it is known to be there.</summary>
    public string? Location { get; init; }
    /// <summary>Where to check for the temporary folder. Creation, cleanup or rename may be unconfirmed.</summary>
    public string? Left { get; init; }
    public IReadOnlyList<ExtractFailure> Failures { get; init; } = [];
    public IReadOnlyList<ZipLeftOut> LeftOut { get; init; } = [];
    /// <summary>Files processed before cleanup. This count does not say what remains.</summary>
    public long Files { get; init; }
    /// <summary>Uncompressed sizes of the processed files.</summary>
    public long Bytes { get; init; }
    public bool NotRecorded { get; init; }
}

// Unpacking. Everything is made new, by a held folder and one name; nothing that was there is used or changed.
public sealed partial class FileOperations
{
    private const string Unfinished = "（解壓縮未完成）", SpareExtractName = "解壓縮";

    internal ExtractPlan PrepareExtract(HeldArchive archive, ZipContents contents, IReadOnlyList<ZipNode>? selected,
        string targetFolder, CancellationToken stop)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(contents);
        ArgumentNullException.ThrowIfNull(targetFolder);
        ObjectDisposedException.ThrowIf(archive.Disposed, archive);
        stop.ThrowIfCancellationRequested();

        var root = contents.Root;
        var chosen = selected is null ? null : Checks(selected);
        var whole = chosen is null;

        // One folder alone at the top becomes the new folder itself.
        var stripped = whole && root.Children is [{ IsFolder: true, CanExtract: true } only] ? only : null;
        IEnumerable<ZipNode> candidates = chosen is null ? (stripped ?? root).Children : chosen;
        var taken = new List<ZipNode>();
        foreach (var node in candidates)
        {
            stop.ThrowIfCancellationRequested();
            if (node.CanExtract) taken.Add(node);
        }

        var top = stripped ?? CommonParent(root, taken, stop);
        var seen = new HashSet<int>();
        var made = new Dictionary<ZipNode, ExtractFolder>();
        var layout = Layout(top, stripped is not null);
        made.Add(top, layout);
        foreach (var node in taken)
        {
            stop.ThrowIfCancellationRequested();
            var into = Into(node.Parent!);
            if (node.IsFolder) Fill(node, Into(node));
            else into.Files.Add((Checked(node), Own(node.Entry!)));
        }

        long files = 0, folders = 0, bytes = 0, compressed = 0;
        var tooMuch = false;
        Sum(layout);

        IReadOnlyList<ZipLeftOut> leftOut = contents.LeftOut;
        if (chosen is not null && leftOut.Count > 0)
        {
            foreach (var node in chosen) Range(node);
            var skipped = new List<ZipLeftOut>();
            foreach (var left in leftOut)
            {
                stop.ThrowIfCancellationRequested();
                if (seen.Contains(left.Entry.Index)) skipped.Add(left);
            }
            leftOut = skipped;
        }

        var name = stripped?.Name ?? archive.Name[..^SafeNames.EndingOf(archive.Name).Length];
        if (!SafeNames.IsNewName(name) || SafeNames.Shown(name) != name) name = SpareExtractName;

        var plan = new ExtractPlan
        {
            Archive = archive, Contents = contents, TargetPath = targetFolder, Root = layout, Whole = whole,
            Name = name, BaseName = name, Files = files, Folders = folders, Bytes = bytes, Compressed = compressed,
            LeftOut = leftOut,
            ExpandsALot = bytes > 1L << 30 && compressed <= (bytes - 1) / 100,
        };

        try
        {
            stop.ThrowIfCancellationRequested();
            using var target = Hold(targetFolder);
            stop.ThrowIfCancellationRequested();
            RequireLocalNtfs(target);
            stop.ThrowIfCancellationRequested();
            var number = 1;
            var free = name;
            while (Taken(target, free) is not null)
            {
                stop.ThrowIfCancellationRequested();
                if (number == int.MaxValue) throw Refuse(Reason.NameTaken);
                free = Candidate(name, "", ++number) ?? throw Refuse(Reason.InvalidName);
            }
            stop.ThrowIfCancellationRequested();
            var error = _files.FreeSpace(target.Held, out var room);
            stop.ThrowIfCancellationRequested();
            if (!error.Ok) throw Fail(error, "", target.OnServer, Reason.TargetChanged);
            var path = target.Ref.FinalPath.TrimEnd('\\') + '\\' + free;
            plan = plan with
            {
                TargetPath = target.Ref.FinalPath, Target = target.Ref, Name = free, Number = number, Free = room,
                LongPaths = LongPaths(layout, path.Length, stop),
                Refused = taken.Count == 0 && stripped is null ? Reason.NothingSelected
                    : tooMuch || room < bytes ? Reason.DiskFull : Reason.None,
            };
        }
        catch (Halt halt) { plan = plan with { Refused = halt.Reason, WindowsError = halt.Code }; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            _reports?.Report(DiagnosticStage.Planning, e);
            plan = plan with { Refused = Reason.SystemError, WindowsError = e.HResult };
        }
        stop.ThrowIfCancellationRequested();
        return plan;

        // A check on the root is the same as unpacking everything.
        HashSet<ZipNode>? Checks(IReadOnlyList<ZipNode> nodes)
        {
            var unique = new HashSet<ZipNode>();
            foreach (var node in nodes)
            {
                stop.ThrowIfCancellationRequested();
                if (node == root) return null;
                unique.Add(node);
            }
            unique.RemoveWhere(node =>
            {
                stop.ThrowIfCancellationRequested();
                var covered = false;
                var at = node;
                while (at.Parent is { } parent)
                {
                    covered |= unique.Contains(parent);
                    at = parent;
                }
                if (at != root) throw new ArgumentException("Not of these contents.", nameof(selected));
                return covered;
            });
            return unique;
        }

        ZipEntry Own(ZipEntry entry)
        {
            // An entry of another reading would be unpacked from the wrong places.
            if ((uint)entry.Index >= (uint)archive.Reader.Entries.Count || archive.Reader.Entries[entry.Index] != entry)
                throw new ArgumentException("Not of this archive.", nameof(contents));
            seen.Add(entry.Index);
            return entry;
        }

        ExtractFolder Layout(ZipNode node, bool isMade)
        {
            // The common parent is not made, unless it stands for the new folder, so its own entry is not checked.
            var folder = node == root ? "" : Checked(node);
            if (!isMade || node.Entry is not { } entry) return new ExtractFolder(folder, null);
            seen.Add(entry.Index);
            return new ExtractFolder(folder, node.Refusal == ZipRefusal.None ? Own(entry) : null);
        }

        ExtractFolder Into(ZipNode node)
        {
            if (made.TryGetValue(node, out var folder)) return folder;
            var parent = Into(node.Parent!);
            folder = Layout(node, true);
            parent.Folders.Add(folder);
            made.Add(node, folder);
            return folder;
        }

        // At most ZipContents.MostDepth deep.
        void Fill(ZipNode node, ExtractFolder folder)
        {
            stop.ThrowIfCancellationRequested();
            foreach (var child in node.Children)
            {
                stop.ThrowIfCancellationRequested();
                if (!child.CanExtract) continue;
                if (child.IsFolder) Fill(child, Into(child));
                else folder.Files.Add((Checked(child), Own(child.Entry!)));
            }
        }

        void Sum(ExtractFolder folder)
        {
            stop.ThrowIfCancellationRequested();
            folder.Files.Sort(static (a, b) => a.Entry.Offset.CompareTo(b.Entry.Offset));
            stop.ThrowIfCancellationRequested();
            folder.Folders.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
            foreach (var (_, entry) in folder.Files)
            {
                stop.ThrowIfCancellationRequested();
                files++;
                tooMuch |= entry.Size > long.MaxValue - bytes;
                bytes += Math.Min(entry.Size, long.MaxValue - bytes);
                compressed += Math.Min(entry.CompressedSize, long.MaxValue - compressed);
            }
            foreach (var child in folder.Folders)
            {
                folders++;
                Sum(child);
            }
        }

        void Range(ZipNode node)
        {
            stop.ThrowIfCancellationRequested();
            if (node.Entry is { } entry) seen.Add(entry.Index);
            foreach (var child in node.Children) Range(child);
        }
    }

    // Names come from the contents, which take only names that may be given; nothing else is ever made.
    private static string Checked(ZipNode node) =>
        SafeNames.IsNewName(node.Name) ? node.Name : throw new InvalidOperationException("A name that must not be made.");

    private static ZipNode CommonParent(ZipNode root, List<ZipNode> nodes, CancellationToken stop)
    {
        List<ZipNode>? common = null;
        var chain = new List<ZipNode>();
        foreach (var node in nodes)
        {
            stop.ThrowIfCancellationRequested();
            if (common is { Count: 1 }) return root;
            chain.Clear();
            for (var at = node.Parent; at is not null; at = at.Parent) chain.Add(at);
            chain.Reverse();
            if (common is null)
            {
                common = [.. chain];
                continue;
            }
            var same = 0;
            while (same < common.Count && same < chain.Count && common[same] == chain[same]) same++;
            common.RemoveRange(same, common.Count - same);
        }
        return common is null ? root : common[^1];
    }

    private static int LongPaths(ExtractFolder folder, int length, CancellationToken stop)
    {
        var found = 0;
        foreach (var (name, _) in folder.Files)
        {
            stop.ThrowIfCancellationRequested();
            if (length + 1 + name.Length > 259) found++;
        }
        foreach (var child in folder.Folders)
        {
            stop.ThrowIfCancellationRequested();
            var longer = length + 1 + child.Name.Length;
            if (longer > 259) found++;
            found += LongPaths(child, longer, stop);
        }
        return found;
    }

    // The mark of an unfinished folder is kept whole; the name before it gives way.
    private static string? Candidate(string name, string mark, int number) =>
        number > 1 ? SpareNames.Numbered(name + mark, mark, number)
        : mark.Length == 0 ? name
        : name[..SafeNames.TextBoundary(name, Math.Min(name.Length, 255 - mark.Length))] + mark;

    internal ExtractResult RunExtract(ExtractPlan plan, IProgress<OperationProgress>? progress, CancellationToken stop)
    {
        ArgumentNullException.ThrowIfNull(plan);
        plan.Archive.Enter();
        try
        {
            if (!plan.Once.Take()) throw new InvalidOperationException("The plan was run.");
            if (plan.Refused != Reason.None)
                return new(ExtractOutcome.Refused, plan.Refused, plan.WindowsError) { LeftOut = plan.LeftOut };
            using var extraction = new Extraction(this, plan, progress, stop);
            return extraction.Run();
        }
        finally { plan.Archive.Leave(); }
    }

    /// <summary>What we made. Every completed file needs a record for verification and possible cleanup.</summary>
    private sealed class Made(string name, ItemStamp stamp)
    {
        public string Name => name;
        public ItemStamp Stamp => stamp;
        public List<(string Name, ItemStamp Stamp, byte[] Digest)> Files { get; } = [];
        public List<Made> Folders { get; } = [];
        // Created but not yet verified. Its name belongs to the listing, never to cleanup or traversal.
        public string? UnverifiedChild { get; set; }
    }

    private sealed class WriteFailed(FsError error) : Exception
    {
        public FsError Error => error;
    }

    private sealed class Extraction(FileOperations engine, ExtractPlan plan, IProgress<OperationProgress>? progress,
        CancellationToken stop) : IDisposable
    {
        private readonly IFileSystem _files = engine._files;
        private readonly OperationReports _reports = new(progress, engine._clock, stop);
        private readonly Step _step = new();
        private readonly List<ExtractFailure> _failures = [];
        private readonly PlacementRetries _retries = new(engine);
        // Verification stops at the first problem. A transient conflict is not a skipped item.
        private ExtractFailure? _verification;
        private readonly byte[]? _mark = plan.Archive.Zone == ZoneState.Marked ? ZipMark(plan.Archive.ZoneId) : null;
        private byte[]? _checkBuffer;
        private long _written, _reported, _bytes, _count;
        private string _finalName = plan.Name;
        private ItemStamp? _finalStamp;

        public void Dispose() => _reports.Dispose();

        public ExtractResult Run()
        {
            ExtractResult result;
            try
            {
                Cancelled();
                using var target = engine.Hold(plan.TargetPath, plan.Target);
                engine.RequireLocalNtfs(target);
                var error = _files.FreeSpace(target.Held, out var free);
                if (!error.Ok) throw Fail(error, "", target.OnServer, Reason.TargetChanged);
                if (free < plan.Bytes) throw new Halt(Outcome.Refused, Reason.DiskFull);
                Cancelled();

                var archive = plan.Archive;
                using var sourceZone = engine.CheckSourceZone(archive);
                Cancelled();
                var temp = $"~ff-{Guid.NewGuid():N}.tmp";
                var record = new JournalRecord(Guid.NewGuid(), 0, JournalStep.Intended, default, archive.Folder, target.Ref,
                    archive.Name, plan.Name, temp, archive.Stamp, null, null, false,
                    archive.Folder.Id.Volume != 0 && archive.Folder.Id.Volume == target.Ref.Id.Volume);
                if (!engine.TryLog(_step, record, JournalStep.Intended))
                    result = new(ExtractOutcome.Failed, Reason.JournalFailed, 0);
                else
                {
                    Cancelled();
                    result = Unpack(target, temp);
                    if (result.Outcome != ExtractOutcome.Unknown)
                        engine.TryLog(_step, record with { TargetName = _finalName, Result = _finalStamp },
                            result.Outcome == ExtractOutcome.Complete ? JournalStep.Finished : JournalStep.Failed);
                }
            }
            catch (Halt halt)
            {
                result = new(halt.Outcome switch
                {
                    Outcome.Cancelled => ExtractOutcome.Cancelled,
                    Outcome.Refused => ExtractOutcome.Refused,
                    _ => ExtractOutcome.Failed,
                }, halt.Reason, halt.Code);
            }
            catch (Exception e)
            {
                _step.Fault = e;
                result = new(ExtractOutcome.Failed, Reason.SystemError, e.HResult);
            }
            if (_step.Unfinished is { } open && result.Outcome != ExtractOutcome.Unknown)
                engine.TryLog(_step, open, JournalStep.Failed);
            if (result.Outcome is ExtractOutcome.Failed or ExtractOutcome.Unknown or ExtractOutcome.NotRenamed
                && result.Reason is not (Reason.JournalFailed or Reason.Cancelled))
                engine._reports?.Report(DiagnosticStage.Copying, _step.Fault,
                    result.WindowsError != 0 ? result.WindowsError : null);
            if (_verification is not null) _failures.Add(_verification);
            return result with
            {
                Failures = _failures, LeftOut = plan.LeftOut, Files = _count, Bytes = _bytes, NotRecorded = _step.NotRecorded,
            };
        }

        private void Cancelled()
        {
            if (stop.IsCancellationRequested) throw new Halt(Outcome.Cancelled, Reason.Cancelled);
        }

        // Only these say something about one item and nothing about the rest.
        private static bool OnlyThisItem(FsKind kind) =>
            kind is FsKind.NameTaken or FsKind.AccessDenied or FsKind.NameInvalid or FsKind.InUse or FsKind.Other;

        private static Halt Ends(FsError error) => error.Kind == FsKind.Cancelled
            ? new(Outcome.Cancelled, Reason.Cancelled, error.Code)
            : new(Outcome.Failed, Why(error, "", false, Reason.TargetChanged), error.Code);

        private ExtractResult Unpack(Folder target, string temp)
        {
            var path = ChildPath(target, temp);
            var error = _files.CreateFolder(target.Held, temp, out var made);
            if (!error.Ok)
            {
                // Lost on the way: it may have been made, and it is told unless it is surely not there.
                var there = false;
                if (MayHaveHappened(error, target.OnServer))
                    try { there = engine.Taken(target, temp) is not null; }
                    catch (Halt) { there = true; }
                return new(error.Kind == FsKind.Cancelled ? ExtractOutcome.Cancelled : ExtractOutcome.Failed,
                    Why(error, temp, false, Reason.TargetChanged), error.Code)
                {
                    Left = there ? path : null,
                };
            }
            using (made)
            {
                ExtractResult stopped;
                Made? tree = null;
                try
                {
                    var stamp = NewFolder(made!, target.Ref.Id.Volume);
                    tree = new Made(temp, stamp);
                    Verify(plan.Root, plan.Root.Name);
                    Fill(made!, plan.Root, tree, "");
                    CheckReady();
                    return Place(target, made!, stamp, path, CheckReady);

                    void CheckReady()
                    {
                        while (true)
                        {
                            Cancelled();
                            try
                            {
                                CheckOutputs(target.Held, made!, tree, "");
                                break;
                            }
                            catch (Halt halt) when (halt.Reason == Reason.InUse)
                            {
                                // All reopened handles have unwound. Earlier siblings may change while we wait.
                                if (stop.IsCancellationRequested)
                                {
                                    _verification = null;
                                    Cancelled();
                                }
                                if (!_retries.Wait(stop)) throw;
                                _verification = null;
                            }
                        }
                        Cancelled();
                        // Run holds the original mark. A new one could appear where there was none.
                        using var sourceZone = engine.CheckSourceZone(plan.Archive);
                        Cancelled();
                    }
                }
                catch (Halt halt)
                {
                    stopped = new(halt.Outcome == Outcome.Cancelled ? ExtractOutcome.Cancelled : ExtractOutcome.Failed,
                        halt.Reason, halt.Code);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    stopped = new(ExtractOutcome.Cancelled, Reason.Cancelled, 0);
                }
                catch (ArchiveIoException e)
                {
                    stopped = new(e.Error.Kind == FsKind.Cancelled ? ExtractOutcome.Cancelled : ExtractOutcome.Failed,
                        Why(e.Error, "", plan.Archive.Folder.Id.OnServer), e.Error.Code);
                }
                catch (Exception e)
                {
                    _step.Fault = e;
                    stopped = new(ExtractOutcome.Failed, Reason.SystemError, e.HResult);
                }
                return stopped with { Left = tree is not null && Clean(target.Held, made!, tree) ? null : path };
            }
        }

        private ItemStamp NewFolder(IHeld made, ulong volume)
        {
            var error = _files.Stamp(made, out var stamp);
            if (error.Ok && stamp is { IsFolder: true, ReparseTag: 0, Id.OnServer: false, Id.IsKnown: true }
                && !stamp.Attributes.HasFlag(FileAttributes.ReparsePoint) && stamp.Id.Volume == volume) return stamp;
            // An unverified directory stays in the temporary tree. Never visit or remove it by name.
            throw error.Ok ? new Halt(Outcome.Failed, Reason.TargetChanged) : Ends(error);
        }

        private void Verify(ExtractFolder folder, string path)
        {
            if (folder.Own is not { Refusal: ZipRefusal.None } own) return;
            var content = false;
            var fault = plan.Archive.Reader.Extract(own, _ => content = true, stop);
            if (content) fault = ZipFault.Size;
            if (fault != ZipFault.None) _failures.Add(new(path, true, fault, Reason.None, 0));
        }

        private void Fill(IHeld folder, ExtractFolder what, Made made, string path)
        {
            foreach (var (name, entry) in what.Files)
            {
                Cancelled();
                File(folder, name, entry, made, path + name);
                Report();
            }
            foreach (var child in what.Folders)
            {
                Cancelled();
                var error = _files.CreateFolder(folder, child.Name, out var held);
                if (!error.Ok)
                {
                    if (!OnlyThisItem(error.Kind)) throw Ends(error);
                    Skip(child, path + child.Name, error);
                    continue;
                }
                using (held)
                {
                    made.UnverifiedChild = child.Name;
                    var stamp = NewFolder(held!, made.Stamp.Id.Volume);
                    var below = new Made(child.Name, stamp);
                    made.Folders.Add(below);
                    made.UnverifiedChild = null;
                    Verify(child, path + child.Name);
                    Fill(held!, child, below, path + child.Name + '\\');
                }
            }
        }

        // A folder that could not be made takes everything below it.
        private void Skip(ExtractFolder folder, string path, FsError error)
        {
            var why = Why(error, folder.Name, false, Reason.TargetChanged);
            _failures.Add(new(path, true, ZipFault.None, why, error.Code));
            foreach (var (name, _) in folder.Files) _failures.Add(new(path + '\\' + name, false, ZipFault.None, why, error.Code));
            foreach (var child in folder.Folders) Skip(child, path + '\\' + child.Name, error);
        }

        private void File(IHeld folder, string name, ZipEntry entry, Made made, string path)
        {
            var error = _files.CreateFile(folder, name, out var held);
            if (!error.Ok)
            {
                if (!OnlyThisItem(error.Kind)) throw Ends(error);
                _failures.Add(new(path, false, ZipFault.None, Why(error, name, false, Reason.TargetChanged), error.Code));
                return;
            }
            FileIdentity id;
            byte[] digest;
            long time = 0;
            // Until verified or removed, only its name is known. A failed stream write can leave
            // unexpected data here. Preserve that item without abandoning verified siblings.
            made.UnverifiedChild = name;
            using (held)
            {
                // Never claim a stream that was already there when we tried to mark this file.
                var settled = false;
                byte[]? writtenMark = null;
                try
                {
                    // Before any content, so that even a program that ends here leaves no content without the mark.
                    if (_mark is not null)
                    {
                        var marked = _files.WriteStream(held!, ZoneStream, _mark);
                        if (!marked.Ok)
                        {
                            var failure = ZipMarkFailure(marked);
                            if (failure.Outcome != Outcome.Cancelled)
                                _failures.Add(new(path, false, ZipFault.None, failure.Reason, failure.Code));
                            settled = true;
                            var lost = marked.Kind == FsKind.ConnectionLost;
                            var removed = engine.RemoveZipOutput(held!, lost ? _mark : null, markUncertain: lost);
                            if (removed.Ok) made.UnverifiedChild = null;
                            if (!removed.Ok || failure.Reason != Reason.CannotKeepStreams) throw failure;
                            return;
                        }
                        writtenMark = _mark;
                    }
                    long at = 0;
                    ZipFault fault;
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    try
                    {
                        fault = plan.Archive.Reader.Extract(entry, bytes =>
                        {
                            var written = _files.Write(held!, at, bytes);
                            if (!written.Ok) throw new WriteFailed(written);
                            hash.AppendData(bytes);
                            at += bytes.Length;
                            _written += bytes.Length;
                            if (_written - _reported >= 65536) Report();
                        }, stop);
                    }
                    catch (WriteFailed e) { throw Ends(e.Error); }
                    if (fault != ZipFault.None)
                    {
                        _failures.Add(new(path, false, fault, Reason.None, 0));
                        settled = true;
                        var removed = engine.RemoveZipOutput(held!, writtenMark);
                        if (!removed.Ok) throw removed.Kind == FsKind.ProofLost
                            ? new Halt(Outcome.Failed, Reason.TargetChanged) : Ends(removed);
                        made.UnverifiedChild = null;
                        return;
                    }
                    // A timestamp is best effort. Cancellation and loss of storage still stop the operation.
                    if (entry.ModifiedUtc != 0)
                    {
                        error = _files.SetBasic(held!, FileAttributes.Archive, entry.ModifiedUtc);
                        if (error.Kind is FsKind.Cancelled or FsKind.ConnectionLost or FsKind.DiskFull) throw Ends(error);
                        if (error.Ok) time = entry.ModifiedUtc;
                    }
                    // Surface delayed write failures before accepting even an empty file for placement.
                    error = _files.Flush(held!);
                    if (!error.Ok) throw Ends(error);
                    error = _files.Stamp(held!, out var open);
                    if (!error.Ok || open is not { Id.IsKnown: true, Id.OnServer: false }
                        || open.Id.Volume != made.Stamp.Id.Volume)
                        throw CheckFailed(path, false, error);
                    id = open.Id;
                    digest = hash.GetHashAndReset();
                    settled = true;
                }
                finally
                {
                    if (!settled && engine.RemoveZipOutput(held!, writtenMark).Ok) made.UnverifiedChild = null;
                }
            }
            // The times are final only once it is closed. Another time than the one set means somebody else wrote.
            using var seen = Reopen(folder, name, Use.Look, path);
            error = _files.Stamp(seen, out var stamp);
            if (!error.Ok || stamp is not { Id.OnServer: false, Links: 1, IsFolder: false, ReparseTag: 0 }
                || !stamp.Id.IsSameAs(id) || stamp.Size != entry.Size
                || !PreviewFile.Ordinary(stamp.Attributes) || time != 0 && stamp.Modified != time)
                throw CheckFailed(path, false, error);
            made.Files.Add((name, stamp, digest));
            made.UnverifiedChild = null;
            _count++;
            _bytes += entry.Size;
        }

        private Halt CheckFailed(string path, bool folder, Reason reason, int code)
        {
            _verification = new(path, folder, ZipFault.None, reason, code) { Verification = true };
            return new Halt(Outcome.Failed, reason, code);
        }

        private Halt CheckFailed(string path, bool folder, FsError error) =>
            error.Kind == FsKind.Cancelled ? Ends(error)
                : CheckFailed(path, folder, error.Kind == FsKind.InUse ? Reason.InUse : Reason.TargetChanged, error.Code);

        private IHeld Reopen(IHeld parent, string name, Use use, string path)
        {
            var error = _files.Open(parent, name, use, out var held);
            if (!error.Ok || held is null)
                throw CheckFailed(path, use == Use.ChangeFolder, error);
            return held;
        }

        // An earlier entry can change while later ones are being written. Follow our own records
        // relative to verified folders. Keep only this path open, not one handle per entry.
        private void CheckOutputs(IHeld parent, IHeld folder, Made made, string prefix)
        {
            var nameHere = prefix.Length == 0 ? plan.Name : prefix[..^1];
            Check(folder, made.Stamp, nameHere);
            foreach (var (name, stamp, digest) in made.Files)
            {
                Cancelled();
                var path = prefix + name;
                using var held = Reopen(folder, name, Use.Read, path);
                Check(held, stamp, path, digest);
            }
            foreach (var child in made.Folders)
            {
                Cancelled();
                var path = prefix + child.Name;
                using var held = Reopen(folder, child.Name, Use.ChangeFolder, path);
                CheckOutputs(folder, held, child, path + '\\');
            }
            var names = CheckNames(parent, made, stop);
            Cancelled();
            if (!names.Ok) throw CheckFailed(nameHere, true, names);

            void Check(IHeld held, ItemStamp was, string path, byte[]? digest = null)
            {
                var error = _files.Stamp(held, out var now);
                if (!error.Ok || now is null || now.Id.OnServer || (was.IsFolder ? !SameDirectory(now, was) : now != was))
                    throw CheckFailed(path, was.IsFolder, error);
                var mark = was.IsFolder ? null : _mark;
                try
                {
                    using var reader = engine.HoldZipMark(held, mark);
                    if (digest is not null) CheckContent(held, was.Size, digest);
                    engine.CheckZipStreams(held, mark);
                }
                catch (Halt halt) when (halt.Outcome != Outcome.Cancelled)
                {
                    throw CheckFailed(path, was.IsFolder, halt.Reason, halt.Code);
                }
            }
        }

        // The first stamp after close can already describe somebody else's bytes. Check the bytes
        // we wrote on each placement attempt, while the same file is held against writers.
        private void CheckContent(IHeld file, long size, byte[] digest)
        {
            Cancelled();
            if (!file.KeepsWritersOut) throw new Halt(Outcome.Failed, Reason.TargetChanged);
            var opened = _files.OpenContent(file, "", false, true, out var content);
            using (content)
            {
                if (!opened.Ok) throw Ends(opened);
                if (content is null) throw new Halt(Outcome.Failed, Reason.TargetChanged);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = _checkBuffer ??= new byte[64 * 1024];
                for (long at = 0; at < size;)
                {
                    Cancelled();
                    var want = (int)Math.Min(buffer.Length, size - at);
                    var error = content.Read(at, buffer.AsSpan(0, want), out var read);
                    if (!error.Ok) throw Ends(error);
                    if (read <= 0 || read > want) throw new Halt(Outcome.Failed, Reason.TargetChanged);
                    hash.AppendData(buffer, 0, read);
                    at += read;
                }
                Cancelled();
                var check = content.CheckHandle(out var actual);
                if (!check.Ok) throw Ends(check);
                if (actual != size || !hash.GetHashAndReset().AsSpan().SequenceEqual(digest))
                    throw new Halt(Outcome.Failed, Reason.TargetChanged);
                var end = content.Read(size, buffer.AsSpan(0, 1), out var tail);
                if (!end.Ok) throw Ends(end);
                if (tail != 0) throw new Halt(Outcome.Failed, Reason.TargetChanged);
            }
        }

        // The change handle stays open. Check the long names in the directory, since a successful
        // open alone can also mean a short name or a match with different case.
        private FsError CheckNames(IHeld parent, Made made, CancellationToken cancel)
        {
            var opened = _files.Open(parent, made.Name, Use.ListFolder, out var list);
            if (!opened.Ok) return opened;
            if (list is null) return new(FsKind.ProofLost);
            using (list)
            {
                var read = _files.Stamp(list, out var now);
                if (!read.Ok) return read;
                if (now is null || now.Id.OnServer || !SameDirectory(now, made.Stamp)) return new(FsKind.ProofLost);
                var remaining = new HashSet<string>(made.Files.Count + made.Folders.Count, StringComparer.Ordinal);
                foreach (var (name, _, _) in made.Files)
                    if (!remaining.Add(name)) return new(FsKind.ProofLost);
                foreach (var child in made.Folders)
                    if (!remaining.Add(child.Name)) return new(FsKind.ProofLost);
                if (made.UnverifiedChild is { } pending && !remaining.Add(pending)) return new(FsKind.ProofLost);
                return _files.CheckNames(list, remaining, cancel);
            }
        }

        private void Report()
        {
            _reported = _written;
            _reports.Report(new OperationProgress(_written, _count, 0) { Phase = OperationPhase.Copying });
        }

        // Inside out, and only what is exactly as it was left. Cancelling does not stop it, and no failure of it
        // replaces what stopped the run.
        private bool Clean(IHeld parent, IHeld folder, Made made)
        {
            try
            {
                if (!Ours() || !CheckNames(parent, made, CancellationToken.None).Ok) return false;
                CleanChildren(folder, made);
                if (made.UnverifiedChild is not null) return false;
                // An empty directory can still carry data. NTFS also refuses to remove one with children.
                return Ours() && _files.Streams(folder, out var streams).Ok && streams.Count == 0
                    && _files.Delete(folder).Ok;
            }
            catch (Exception) { return false; }

            bool Ours() => _files.Stamp(folder, out var now).Ok && now is not null && SameDirectory(now, made.Stamp);
        }

        private void CleanChildren(IHeld folder, Made made)
        {
            foreach (var (name, was, digest) in made.Files)
            {
                try
                {
                    if (!_files.Open(folder, name, Use.ReadForMove, out var held).Ok) continue;
                    using (held) engine.RemoveZipOutput(held!, _mark, (was, digest));
                }
                catch (Exception) { }
            }
            foreach (var child in made.Folders)
            {
                try
                {
                    if (!_files.Open(folder, child.Name, Use.ChangeFolder, out var held).Ok) continue;
                    using (held) Clean(folder, held!, child);
                }
                catch (Exception) { }
            }
        }

        private ExtractResult Place(Folder target, IHeld made, ItemStamp ours, string temp, Action checkAfterWait)
        {
            var mark = _failures.Count > 0 ? Unfinished : "";
            var placed = engine.PlaceNew(_step, target, made, ours, plan.Number,
                number => Candidate(plan.BaseName, mark, number), checkAfterWait, _retries, stop);
            // After a placement attempt keep the whole temporary tree, even on a later cancellation.
            if (placed.How == Placing.Stopped)
                return new(placed.Reason == Reason.Cancelled ? ExtractOutcome.Cancelled : ExtractOutcome.Failed,
                    placed.Reason, placed.Code) { Left = temp };
            if (placed.How != Placing.Done)
                return new(placed.How == Placing.NotRenamed ? ExtractOutcome.NotRenamed : ExtractOutcome.Unknown,
                    placed.Reason, placed.Code) { Left = temp };
            (_finalName, _finalStamp) = (placed.Name, placed.Stamp);
            return new(_failures.Count > 0 ? ExtractOutcome.Partial : ExtractOutcome.Complete, Reason.None, 0)
            {
                Location = ChildPath(target, placed.Name),
            };
        }
    }
}

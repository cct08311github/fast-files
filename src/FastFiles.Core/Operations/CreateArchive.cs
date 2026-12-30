using System.IO.Compression;
using System.Text;
using FastFiles.Core.Archives;

namespace FastFiles.Core.Operations;

/// <summary>An item that is not packed. The path is relative to the folder of the chosen items.</summary>
internal sealed record PackLeftOut(string Path, Reason Why)
{
    public bool IsFolder { get; init; }
}

/// <summary>
/// One folder of the frozen list. The prefix is what the names of its entries begin with: "" for the folder of the
/// chosen items, else ending in "/".
/// </summary>
internal sealed class PackFolder(PackFolder? parent, string path, FolderRef about, string prefix)
{
    public PackFolder? Parent => parent;
    public string Path => path;
    public FolderRef Ref => about;
    public string Prefix => prefix;
    // The folder of the selected items has no entry of its own.
    public string? EntryPath => prefix.Length == 0 ? null : prefix.TrimEnd('/').Replace('/', '\\');
    /// <summary>Includes all parents up to the root of the archive.</summary>
    public bool CanRestorePath { get; init; } = true;
    public List<SelectedItem> Files { get; } = [];
    /// <summary>Whether anything below it is packed; one without gets an entry of its own.</summary>
    public bool HasContent { get; set; }
    /// <summary>Whether its own entry is already counted against the limits.</summary>
    public bool Counted { get; set; }
}

internal sealed record PackPlan
{
    public required Selection Items { get; init; }
    public required string TargetPath { get; init; }
    public required string Name { get; init; }
    public FolderRef? Source { get; init; }
    public FolderRef? Target { get; init; }
    public long Files { get; init; }
    public long Folders { get; init; }
    public long Bytes { get; init; }
    public IReadOnlyList<PackLeftOut> LeftOut { get; init; } = [];
    /// <summary>ZIP entries that our reader will leave out because of any part of their name.</summary>
    public int Unextractable { get; init; }
    public Reason Refused { get; init; }
    public int WindowsError { get; init; }
    /// <summary>The item that caused the refusal.</summary>
    public string? Problem { get; init; }

    /// <summary>In the order in which they are packed.</summary>
    internal IReadOnlyList<PackFolder> Tree { get; init; } = [];
    internal ExtractPlan.Ticket Once { get; } = new();
}

internal enum PackOutcome { Unknown = 0, Complete, NotRenamed, Refused, Failed, Cancelled }

internal sealed record PackResult(PackOutcome Outcome, Reason Reason, int WindowsError)
{
    /// <summary>The path of the finished archive, only when it is known to be there.</summary>
    public string? Location { get; init; }
    /// <summary>Where to check for the temporary file. Creation, cleanup or rename may be unconfirmed.</summary>
    public string? Left { get; init; }
    /// <summary>The item at fault.</summary>
    public string? Item { get; init; }
    /// <summary>Files processed before cleanup. This count does not say what remains.</summary>
    public long Files { get; init; }
    /// <summary>Original sizes of the processed files.</summary>
    public long Bytes { get; init; }
    /// <summary>The size of the archive.</summary>
    public long Size { get; init; }
    public bool NotRecorded { get; init; }
}

// Packing. The sources are only read; one new file is made, and it gets its name only when it has been read back.
public sealed partial class FileOperations
{
    // Of the directory: the fixed part of an entry, and room for the Zip64 field that a large one gets.
    private const int CentralEntry = 46, CentralExtra = 32, LongestEntryName = ushort.MaxValue;

    internal PackPlan PreparePack(Selection items, string targetFolder, string name, IProgress<int>? found,
        CancellationToken stop) =>
        PreparePack(items, targetFolder, name, found, stop,
            (folder, cancel) => FolderReader.Read(folder, new SortOrder(SortColumn.Name, false), null, cancel, _reports));

    internal PackPlan PreparePack(Selection items, string targetFolder, string name, IProgress<int>? found,
        CancellationToken stop, Func<string, CancellationToken, Listing> list)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(targetFolder);
        ArgumentNullException.ThrowIfNull(name);
        stop.ThrowIfCancellationRequested();

        var plan = new PackPlan { Items = items, TargetPath = targetFolder, Name = name };
        try
        {
            if (!SafeNames.IsNewName(name) || SafeNames.Shown(name) != name) throw Refuse(Reason.InvalidName);
            if (!ReferenceEquals(_drop, items.Drop)) throw Refuse(Reason.NotSupported);
            if (items.Items.Count == 0) throw Refuse(Reason.NothingSelected);
            using var source = HoldSource(items.Folder);
            stop.ThrowIfCancellationRequested();
            RequireLocalNtfs(source);
            stop.ThrowIfCancellationRequested();
            using var target = Hold(targetFolder);
            stop.ThrowIfCancellationRequested();
            RequireLocalNtfs(target);
            stop.ThrowIfCancellationRequested();
            if (Taken(target, name) is not null) throw Refuse(Reason.NameTaken);
            stop.ThrowIfCancellationRequested();
            plan = plan with { TargetPath = target.Ref.FinalPath, Source = source.Ref, Target = target.Ref };
            plan = new PackScan(this, plan, found, list, stop).Run(source);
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
    }

    private sealed class PackScan(FileOperations engine, PackPlan plan, IProgress<int>? found,
        Func<string, CancellationToken, Listing> list, CancellationToken stop)
    {
        private sealed record Candidate(PackFolder Parent, SelectedItem Item);

        private readonly List<PackFolder> _tree = [];
        private readonly List<PackLeftOut> _leftOut = [];
        private readonly Stack<Candidate> _pending = new();
        private long _files, _folders, _bytes, _entries, _directory;
        private int _unextractable, _seen;

        private sealed class Over(string item) : Exception
        {
            public string Item => item;
        }

        public PackPlan Run(Folder source)
        {
            try
            {
                var root = new PackFolder(null, plan.Items.Folder, source.Ref, "");
                _tree.Add(root);
                Take(root, plan.Items.Items);
                while (_pending.TryPop(out var next))
                {
                    stop.ThrowIfCancellationRequested();
                    Read(next);
                }

                // Only now is it known which folders have nothing: one below them may have been left out.
                for (var i = _tree.Count - 1; i > 0; i--)
                {
                    stop.ThrowIfCancellationRequested();
                    var folder = _tree[i];
                    folder.Parent!.HasContent = true;
                    if (folder is { HasContent: false, Counted: false }) Count(folder.Prefix, folder.CanRestorePath);
                }
            }
            catch (Over over)
            {
                return plan with { Refused = Reason.NotSupported, Problem = over.Item, LeftOut = _leftOut };
            }
            return plan with
            {
                Files = _files, Folders = _folders, Bytes = _bytes, LeftOut = _leftOut, Unextractable = _unextractable,
                Tree = _tree, Refused = _files == 0 && _folders == 0 ? Reason.NothingSelected : Reason.None,
            };
        }

        private static string Shown(string prefix, string name) => prefix.Replace('/', '\\') + name;

        // One entry of the archive, against what our own reader takes.
        private void Count(string entry, bool canRestore)
        {
            if (!canRestore) _unextractable++;
            var length = Encoding.UTF8.GetByteCount(entry);
            _directory += CentralEntry + CentralExtra + length;
            if (++_entries > ZipReader.MostEntries || length > LongestEntryName || _directory > ZipReader.MostDirectory)
                throw new Over(entry.TrimEnd('/').Replace('/', '\\'));
        }

        /// <summary>Judges what one folder has, and keeps what is packed.</summary>
        private void Take(PackFolder folder, IReadOnlyList<SelectedItem> items)
        {
            var times = new Dictionary<string, int>(items.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                stop.ThrowIfCancellationRequested();
                times[item.Name] = times.GetValueOrDefault(item.Name) + 1;
            }
            var below = new List<Candidate>();
            var depth = folder.Prefix.AsSpan().Count('/') + 1;
            foreach (var item in items)
            {
                stop.ThrowIfCancellationRequested();
                var path = Shown(folder.Prefix, item.Name);
                var why =
                    (item.Attributes & FileAttributes.ReparsePoint) != 0 ? Reason.UnsupportedLink
                    : (item.Attributes & OnlineOnly) != 0 ? Reason.OnlineOnly
                    : !SafeNames.IsReachable(item.Name) || !SafeNames.IsWellFormedUtf16(item.Name) ? Reason.InvalidName
                    : item.HasCaseTwin || times[item.Name] > 1 ? Reason.CaseTwin
                    // An encrypted file would be in the archive as plain text.
                    : (item.Attributes & (FileAttributes.Encrypted | FileAttributes.Directory)) == FileAttributes.Encrypted
                        ? Reason.NotSupported
                    : Reason.None;
                if (why != Reason.None)
                {
                    _leftOut.Add(new(path, why) { IsFolder = (item.Attributes & FileAttributes.Directory) != 0 });
                    continue;
                }
                // Names can make many levels and nodes from few entries, which our own reader refuses too.
                if (depth > ZipContents.MostDepth
                    || _files + _folders + _pending.Count + below.Count >= ZipContents.MostNodes)
                    throw new Over(path);
                if ((item.Attributes & FileAttributes.Directory) != 0)
                {
                    below.Add(new(folder, item));
                    continue;
                }
                Count(folder.Prefix + item.Name, folder.CanRestorePath && ZipNames.CanRestorePart(item.Name));
                folder.Files.Add(item);
                folder.HasContent = true;
                _files++;
                _bytes += Math.Clamp(item.Size, 0, long.MaxValue / 4 - _bytes);
                Found();
            }
            // Surely empty, so it is counted now and not only when all is read.
            if (folder is { Parent: not null, HasContent: false } && below.Count == 0)
            {
                Count(folder.Prefix, folder.CanRestorePath);
                folder.Counted = true;
            }
            // Backwards, so that they are read in the order of the listing.
            for (var i = below.Count - 1; i >= 0; i--)
            {
                stop.ThrowIfCancellationRequested();
                _pending.Push(below[i]);
            }
        }

        private void Found()
        {
            stop.ThrowIfCancellationRequested();
            try { found?.Report(++_seen); }
            catch (Exception) { } // A window that cannot receive progress does not decide the outcome.
            stop.ThrowIfCancellationRequested();
        }

        // As the reading of a level for synchronisation: the folder has to be the one that the path below the parent
        // leads to, and its listing has to be whole.
        private void Read(Candidate next)
        {
            var (parent, item) = next;
            var path = PathBelow(parent.Path, item.Name);
            var relative = Shown(parent.Prefix, item.Name);
            var why = Reason.SourceChanged;
            try
            {
                using var held = engine.HoldSource(path);
                stop.ThrowIfCancellationRequested();
                var stamp = engine.Read(held.Held, "", false);
                stop.ThrowIfCancellationRequested();
                if (held.Ref.FinalPath.Equals(Below(parent.Ref, item.Name), StringComparison.Ordinal)
                    && held.Ref.Id.IsKnown && !held.Ref.Id.OnServer && held.Ref.Id.Volume == parent.Ref.Id.Volume
                    && stamp.ReparseTag == 0 && AsListed(stamp, item))
                {
                    var listing = list(path, stop);
                    stop.ThrowIfCancellationRequested();
                    if (listing is not { Complete: true, Problem: null }) why = Reason.IncompleteListing;
                    else
                    {
                        engine.StillThatFolder(held, Reason.SourceChanged);
                        stop.ThrowIfCancellationRequested();
                        // The listing was read by path, so the held folder must still be where that path led.
                        var error = engine._files.FinalPath(held.Held, out var now);
                        stop.ThrowIfCancellationRequested();
                        if (!error.Ok) throw Fail(error, "", false);
                        if (now.Equals(held.Ref.FinalPath, StringComparison.Ordinal))
                        {
                            var folder = new PackFolder(parent, path, held.Ref, parent.Prefix + item.Name + '/')
                            {
                                CanRestorePath = parent.CanRestorePath && ZipNames.CanRestorePart(item.Name),
                            };
                            _tree.Add(folder);
                            _folders++;
                            Found();
                            var items = new SelectedItem[listing.Count];
                            for (var i = 0; i < items.Length; i++)
                            {
                                stop.ThrowIfCancellationRequested();
                                var entry = listing[i];
                                items[i] = new(entry.Name, entry.Size, entry.Modified, entry.Attributes, false)
                                    { Created = entry.Created };
                            }
                            Take(folder, items);
                            return;
                        }
                    }
                }
            }
            catch (Halt halt) { why = halt.Reason; }
            catch (Exception e) when (FileComparison.Unreadable(e))
            {
                why = e is FileNotFoundException or DirectoryNotFoundException
                    ? Reason.SourceChanged : Reason.IncompleteListing;
            }
            stop.ThrowIfCancellationRequested();
            _leftOut.Add(new(relative, why) { IsFolder = true });
        }
    }

    internal PackResult RunPack(PackPlan plan, IProgress<OperationProgress>? progress, CancellationToken stop)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!plan.Once.Take()) throw new InvalidOperationException("The plan was run.");
        if (plan.Refused != Reason.None)
            return new(PackOutcome.Refused, plan.Refused, plan.WindowsError) { Item = plan.Problem };
        using var packing = new Packing(this, plan, progress, stop);
        return packing.Run();
    }

    /// <summary>What was read from a source and must be in the archive.</summary>
    private readonly record struct Packed(string Name, long Size, uint Crc);

    private sealed class Packing(FileOperations engine, PackPlan plan, IProgress<OperationProgress>? progress,
        CancellationToken stop) : IDisposable
    {
        private readonly IFileSystem _files = engine._files;
        private readonly OperationReports _reports = new(progress, engine._clock, stop);
        private readonly Step _step = new();
        private readonly List<Packed> _packed = [];
        private readonly byte[] _buffer = new byte[1 << 17];
        private long _done, _reported, _bytes, _count, _size;
        private OperationPhase _phase = OperationPhase.Copying;
        private string? _item;
        private byte[]? _mark;
        private int _zone;
        private string _finalName = plan.Name;
        private ItemStamp? _finalStamp;

        public void Dispose() => _reports.Dispose();

        public PackResult Run()
        {
            PackResult result;
            try
            {
                Cancelled();
                using var source = engine.HoldSource(plan.Items.Folder, plan.Source);
                engine.RequireLocalNtfs(source);
                using var target = engine.Hold(plan.TargetPath, plan.Target);
                engine.RequireLocalNtfs(target);
                var temp = $"~ff-{Guid.NewGuid():N}.tmp";
                var chosen = plan.Items.Items;
                var record = new JournalRecord(Guid.NewGuid(), 0, JournalStep.Intended, default, source.Ref, target.Ref,
                    chosen.Count == 1 ? chosen[0].Name : "", plan.Name, temp,
                    engine.Read(source.Held, "", false), null, null, false,
                    source.Ref.Id.Volume != 0 && source.Ref.Id.Volume == target.Ref.Id.Volume);
                Cancelled();
                if (!engine.TryLog(_step, record, JournalStep.Intended))
                    result = new(PackOutcome.Failed, Reason.JournalFailed, 0);
                else
                {
                    Cancelled();
                    result = Make(target, temp);
                    if (result.Outcome != PackOutcome.Unknown)
                        engine.TryLog(_step, record with { TargetName = _finalName, Result = _finalStamp },
                            result.Outcome == PackOutcome.Complete ? JournalStep.Finished : JournalStep.Failed);
                }
            }
            catch (Halt halt) { result = Stopped(halt); }
            catch (Exception e)
            {
                _step.Fault = e;
                result = new(PackOutcome.Failed, Reason.SystemError, e.HResult);
            }
            if (_step.Unfinished is { } open && result.Outcome != PackOutcome.Unknown)
                engine.TryLog(_step, open, JournalStep.Failed);
            if (result.Outcome is PackOutcome.Failed or PackOutcome.Unknown or PackOutcome.NotRenamed
                && result.Reason is not (Reason.JournalFailed or Reason.Cancelled))
                engine._reports?.Report(DiagnosticStage.Copying, _step.Fault,
                    result.WindowsError != 0 ? result.WindowsError : null);
            return result with { Files = _count, Bytes = _bytes, Size = _size, NotRecorded = _step.NotRecorded };
        }

        private static PackResult Stopped(Halt halt) => new(halt.Outcome switch
        {
            Outcome.Cancelled => PackOutcome.Cancelled,
            Outcome.Refused => PackOutcome.Refused,
            _ => PackOutcome.Failed,
        }, halt.Reason, halt.Code);

        private void Cancelled()
        {
            if (stop.IsCancellationRequested) throw new Halt(Outcome.Cancelled, Reason.Cancelled);
        }

        private static Halt Ends(FsError error) => error.Kind == FsKind.Cancelled
            ? new(Outcome.Cancelled, Reason.Cancelled, error.Code)
            : new(Outcome.Failed, Why(error, "", false, Reason.TargetChanged), error.Code);

        private PackResult Make(Folder target, string temp)
        {
            var path = ChildPath(target, temp);
            var error = _files.CreateFile(target.Held, temp, out var made);
            if (!error.Ok)
            {
                // Lost on the way: it may have been made, and it is told unless it is surely not there.
                var there = false;
                if (MayHaveHappened(error, target.OnServer))
                    try { there = engine.Taken(target, temp) is not null; }
                    catch (Halt) { there = true; }
                return Stopped(Ends(error)) with { Left = there ? path : null };
            }
            using (made)
            {
                PackResult stopped;
                // Before placement, only a verified temporary file can be removed.
                var whole = false;
                try
                {
                    var asked = _files.Stamp(made!, out var ours);
                    if (!asked.Ok) throw Ends(asked);
                    if (ours!.IsFolder || ours.ReparseTag != 0 || ours.Id.OnServer || !ours.Id.IsKnown
                        || ours.Id.Volume != target.Ref.Id.Volume) throw new Halt(Outcome.Failed, Reason.TargetChanged);
                    Write(made!);
                    Check(made!);
                    Cancelled();
                    using var mark = engine.HoldZipMark(made!, _mark);
                    CheckReady();
                    whole = true;
                    return Place(target, made!, ours, path, CheckReady);

                    void CheckReady()
                    {
                        Cancelled();
                        var error = _files.Stamp(made!, out var now);
                        if (error.Kind is FsKind.Cancelled or FsKind.InUse) throw Ends(error);
                        if (!error.Ok || now is not { Id.OnServer: false, Links: 1, IsFolder: false, ReparseTag: 0 }
                            || !now.Id.IsSameAs(ours.Id) || now.Size != _size
                            || !made!.KeepsWritersOut || !PreviewFile.Ordinary(now.Attributes))
                            throw new Halt(Outcome.Failed, Reason.TargetChanged, error.Code);
                        engine.CheckZipStreams(made, _mark);
                        Cancelled();
                    }
                }
                catch (Halt halt) { stopped = Stopped(halt); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    stopped = new(PackOutcome.Cancelled, Reason.Cancelled, 0);
                }
                catch (ArchiveIoException e)
                {
                    _item = null;
                    stopped = Stopped(Ends(e.Error));
                }
                catch (Exception e)
                {
                    _step.Fault = e;
                    stopped = new(PackOutcome.Failed, Reason.SystemError, e.HResult);
                }
                return stopped with
                {
                    Item = stopped.Outcome == PackOutcome.Cancelled ? null : _item,
                    Left = whole || !engine.RemoveZipOutput(made!, _mark).Ok ? path : null,
                };
            }
        }

        private void Write(IHeld made)
        {
            var output = new OutputStream(_files, made);
            var buffered = new BufferedStream(output, 65536);
            var zip = new ZipArchive(buffered, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8);
            var closed = false;
            try
            {
                foreach (var folder in plan.Tree)
                {
                    Cancelled();
                    // The folder of the chosen items has no entry of its own.
                    var isEmpty = folder.Prefix.Length > 0 && !folder.HasContent && folder.Files.Count == 0;
                    if (folder.Files.Count == 0 && !isEmpty) continue;
                    _item = folder.EntryPath;
                    using var held = engine.Hold(folder.Path, folder.Ref, Reason.SourceChanged);
                    if (isEmpty)
                    {
                        var entry = NewEntry(zip, folder.Prefix, engine.Read(held.Held, "", false).Modified);
                        entry.Open().Dispose();
                        _packed.Add(new(folder.Prefix, 0, 0));
                    }
                    foreach (var listed in folder.Files)
                    {
                        Cancelled();
                        _item = folder.Prefix.Replace('/', '\\') + listed.Name;
                        Add(zip, output, made, held, listed, folder.Prefix + listed.Name);
                    }
                }
                _item = null;
                Cancelled();
                closed = true;
                zip.Dispose();
                buffered.Flush();
                if (output.Failure is { } failed) throw new ArchiveIoException(failed);
                var error = _files.Flush(made);
                if (!error.Ok) throw Ends(error);
                _size = output.Length;
            }
            catch
            {
                output.Abandon();
                if (!closed)
                    try { zip.Dispose(); }
                    catch (Exception) { }
                throw;
            }
        }

        private static ZipArchiveEntry NewEntry(ZipArchive zip, string name, long modified)
        {
            var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            entry.LastWriteTime = ZipTime(modified);
            entry.ExternalAttributes = 0;
            return entry;
        }

        // The local time as a ZIP holds it, which has no years before 1980 or after 2107.
        private static DateTimeOffset ZipTime(long modified)
        {
            var time = new DateTime(1980, 1, 1);
            if (modified > 0 && modified <= DateTime.MaxValue.Ticks)
            {
                var local = TimeZoneInfo.ConvertTimeFromUtc(new DateTime(modified, DateTimeKind.Utc), TimeZoneInfo.Local);
                if (local.Year is >= 1980 and <= 2107) time = local;
            }
            return new(DateTime.SpecifyKind(time, DateTimeKind.Unspecified), TimeSpan.Zero);
        }

        private static void RequirePackFile(ItemStamp stamp)
        {
            if (stamp.IsLink) throw Refuse(Reason.UnsupportedLink);
            if (stamp.IsFolder) throw Refuse(Reason.SourceChanged);
            StillLocal(stamp);
            if ((stamp.Attributes & FileAttributes.Encrypted) != 0) throw Refuse(Reason.NotSupported);
        }

        private void Add(ZipArchive zip, OutputStream output, IHeld made, Folder folder, SelectedItem listed, string name)
        {
            var (item, stamp) = engine.Chosen(folder, listed, Use.Read, checkCreation: true);
            using (item)
            {
                RequirePackFile(stamp);
                using var sourceZone = engine.ReadZone(item, folder.OnServer);
                Mark(made, folder, item, sourceZone);
                var error = _files.OpenContent(item, "", pastCache: false, noWriters: true, out var content);
                if (!error.Ok) throw Fail(error, listed.Name, false);
                using (content)
                {
                    var entry = NewEntry(zip, name, stamp.Modified).Open();
                    var crc = new Crc32();
                    long total = 0;
                    try
                    {
                        while (true)
                        {
                            Cancelled();
                            error = content!.Read(total, _buffer, out var read);
                            if (!error.Ok) throw Fail(error, listed.Name, false);
                            if (read == 0) break;
                            if (read > stamp.Size - total) throw new Halt(Outcome.Failed, Reason.SourceChanged);
                            total += read;
                            crc.Append(_buffer.AsSpan(0, read));
                            entry.Write(_buffer, 0, read);
                            Count(read);
                        }
                        entry.Dispose();
                    }
                    catch
                    {
                        output.Abandon();
                        try { entry.Dispose(); }
                        catch (Exception) { }
                        throw;
                    }
                    // All that was looked at before, once more: a change on the way must not be packed as whole.
                    var after = engine.Read(item, listed.Name, false);
                    if (total != stamp.Size || after != stamp || after.Id.OnServer != stamp.Id.OnServer)
                        throw new Halt(Outcome.Failed, Reason.SourceChanged);
                    Cancelled();
                    using var latest = engine.ReadZone(item, folder.OnServer);
                    if (latest.State != sourceZone.State || latest.Id >= InternetZone && latest.Id > _zone)
                        throw new Halt(Outcome.Failed, Reason.SourceChanged);
                    _packed.Add(new(name, total, crc.Value));
                    _count++;
                    _bytes += total;
                    Report();
                }
            }
        }

        // The archive carries the internet mark of what goes into it, set before that content is written: else packing
        // and unpacking would take the warning away. A mark that cannot be read refuses, as for an archive.
        private void Mark(IHeld made, Folder folder, IHeld item, ZoneReading source)
        {
            var zone = source.Id;
            if (source.State != ZoneState.Marked || zone < InternetZone || zone <= _zone) return;
            // Never replace a stream. A stronger mark that appeared since the look ahead stops the run.
            if (_mark is not null) throw new Halt(Outcome.Failed, Reason.SourceChanged);
            if (zone == InternetZone && _count + 1 < plan.Files)
            {
                var here = _item;
                zone = IncludingLaterFiles();
                _item = here;
                // Recheck the name as well as holding the stream we started with.
                Cancelled();
                using var current = engine.ReadZone(item, folder.OnServer);
                if (current.State != source.State) throw new Halt(Outcome.Failed, Reason.SourceChanged);
                zone = Math.Max(zone, current.Id);
            }
            Cancelled();
            var mark = ZipMark(zone);
            var error = _files.WriteStream(made, ZoneStream, mark);
            if (!error.Ok) throw ZipMarkFailure(error);
            _mark = mark;
            _zone = zone;
        }

        // Called only on the first Internet mark. Check the remaining selected names in writing order,
        // without reading their main content. Each is still checked again when it is actually packed.
        private int IncludingLaterFiles()
        {
            var skip = _count + 1;
            foreach (var folder in plan.Tree)
            {
                Cancelled();
                if (skip >= folder.Files.Count)
                {
                    skip -= folder.Files.Count;
                    continue;
                }
                _item = folder.EntryPath;
                using var held = engine.Hold(folder.Path, folder.Ref, Reason.SourceChanged);
                for (var i = (int)skip; i < folder.Files.Count; i++)
                {
                    Cancelled();
                    var listed = folder.Files[i];
                    _item = folder.Prefix.Replace('/', '\\') + listed.Name;
                    var (item, stamp) = engine.Chosen(held, listed, Use.Read, checkCreation: true);
                    using (item)
                    {
                        RequirePackFile(stamp);
                        using var zone = engine.ReadZone(item, held.OnServer);
                        if (zone.State == ZoneState.Marked && zone.Id > InternetZone) return zone.Id;
                    }
                }
                skip = 0;
            }
            return InternetZone;
        }

        private void Count(int bytes)
        {
            _done += bytes;
            if (_done - _reported >= 65536) Report();
        }

        private void Report()
        {
            _reported = _done;
            _reports.Report(new OperationProgress(_done, _count, 0) { Phase = _phase });
        }

        // Our own reader, which takes one reading of a file only, must find exactly what was read from the sources.
        private void Check(IHeld made)
        {
            _phase = OperationPhase.Comparing;
            Cancelled();
            Report();
            var asked = _files.Stamp(made, out var stamp);
            if (!asked.Ok) throw Ends(asked);
            if (stamp!.Size != _size) throw Differs();
            var error = _files.OpenContent(made, "", pastCache: false, noWriters: false, out var content);
            if (!error.Ok) throw Ends(error);
            using var stream = new BufferedStream(new ContentStream(content!, _size), 65536);
            try
            {
                var reader = ZipReader.Open(stream, TimeZoneInfo.Local, stop);
                if (reader.Entries.Count != _packed.Count) throw Differs();
                for (var i = 0; i < _packed.Count; i++)
                {
                    Cancelled();
                    var (name, size, crc) = _packed[i];
                    var entry = reader.Entries[i];
                    _item = name.TrimEnd('/').Replace('/', '\\');
                    if (entry.Refusal != ZipRefusal.None || entry.Size != size || entry.Crc != crc
                        || !entry.RawName.Span.SequenceEqual(Encoding.UTF8.GetBytes(name))
                        || reader.Extract(entry, bytes => Count(bytes.Length), stop) != ZipFault.None) throw Differs();
                }
                _item = null;
                Report();
            }
            catch (ZipException) { throw Differs(); }
            catch (EndOfStreamException) { throw Differs(); }

            static Halt Differs() => new(Outcome.Failed, Reason.ContentsDiffer);
        }

        // Numbered before its ending, when another program has taken the name meanwhile.
        private PackResult Place(Folder target, IHeld made, ItemStamp ours, string temp, Action checkAfterWait)
        {
            var placed = engine.PlaceNew(_step, target, made, ours, 1, number => number == 1
                ? plan.Name : SpareNames.Numbered(plan.Name, SafeNames.EndingOf(plan.Name), number), checkAfterWait, new(engine), stop);
            if (placed.How == Placing.Stopped)
                return new(placed.Reason == Reason.Cancelled ? PackOutcome.Cancelled : PackOutcome.Failed,
                    placed.Reason, placed.Code) { Left = temp };
            if (placed.How != Placing.Done)
                return new(placed.How == Placing.NotRenamed ? PackOutcome.NotRenamed : PackOutcome.Unknown,
                    placed.Reason, placed.Code) { Left = temp };
            (_finalName, _finalStamp) = (placed.Name, placed.Stamp);
            return new(PackOutcome.Complete, Reason.None, 0) { Location = ChildPath(target, placed.Name) };
        }
    }
}

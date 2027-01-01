using System.Collections.Immutable;

namespace FastFiles.Core.Operations;

// Folder synchronisation, the part that only reads. It writes nothing, not even on the journal.
public sealed partial class FileOperations
{
    /// <summary>Lists what differs below two folders. Run it on a worker.</summary>
    public SyncScan ScanFolders(string left, string right, SyncOptions options, IProgress<SyncProgress>? progress,
        CancellationToken stop) =>
        ScanFolders(left, right, options, progress, stop, null,
            (folder, cancel) => FolderReader.Read(folder, new SortOrder(SortColumn.Name, false), null, cancel, _reports),
            null);

    internal SyncScan ScanFolders(string left, string right, SyncOptions options, IProgress<SyncProgress>? progress,
        CancellationToken stop, Func<string, bool>? plain, Func<string, CancellationToken, Listing> list,
        Func<string, string, FileComparison.IInput?>? open, SyncLimits? limits = null, Func<sbyte, sbyte>? mode = null,
        Func<sbyte, sbyte>? rootMode = null)
    {
        (left, right) = (TrimFolder(left), TrimFolder(right));
        var inputs = new FileComparison.ReadSession(open, mode);
        var rootRestoreFailed = false;
        var scanner = new Scanner(this, left, right, options, progress, list, inputs, limits ?? new(), stop);
        try
        {
            stop.ThrowIfCancellationRequested();
            if (options.Direction is not (SyncDirection.LeftToRight or SyncDirection.RightToLeft or SyncDirection.Both))
                return scanner.Unavailable(SyncRefusal.None);
            var refusal = CheckRoots(left, right, PlainFolder, out var from, out var to);
            if (rootRestoreFailed) return scanner.Unavailable(SyncRefusal.RestoreFailed);
            stop.ThrowIfCancellationRequested();
            return refusal != SyncRefusal.None ? scanner.Unavailable(refusal) : scanner.Run(from!, to!);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            if (rootRestoreFailed || inputs.RestoreFailed) return scanner.Unavailable(SyncRefusal.RestoreFailed);
            return new(SyncState.Cancelled, SyncRefusal.None, left, right, [], [], options.Direction);
        }
        catch (Exception error) when (FileComparison.Unreadable(error))
        {
            // Exception filters run before the finally that records a failed restore.
            if (!rootRestoreFailed && !inputs.RestoreFailed) throw;
            return scanner.Unavailable(SyncRefusal.RestoreFailed);
        }

        bool PlainFolder(string folder)
        {
            var change = rootMode;
            if (plain is null)
            {
                if (!OperatingSystem.IsWindows()) return false;
                change = Native.RtlSetThreadPlaceholderCompatibilityMode;
            }
            return change is null ? Read() : PreviewFile.InReadMode(change, Read, false, () => rootRestoreFailed = true);

            bool Read()
            {
                if (plain is not null) return plain(folder);
                if (!OperatingSystem.IsWindows()) return false;
                using var held = FixedDirectory.Open(folder, stop);
                return held is not null;
            }
        }
    }

    // The root of a disk keeps its separator.
    private static string TrimFolder(string folder)
    {
        var trimmed = folder.TrimEnd('\\');
        return trimmed.Length == 0 || trimmed[^1] == ':' ? trimmed + '\\' : trimmed;
    }

    private static string Below(FolderRef parent, string name) => parent.FinalPath.TrimEnd('\\') + '\\' + name;

    private static string PathBelow(string folder, string name) =>
        folder.EndsWith('\\') ? folder + name : folder + '\\' + name;

    private static string DiskPart(string path)
    {
        var end = path.IndexOf('\\', path.StartsWith(@"\\?\", StringComparison.Ordinal) ? 4 : 0);
        return end < 0 ? path : path[..(end + 1)];
    }

    // Stricter than what Hold asks of an expected folder: the number and the path, letter by letter.
    private static bool IsThatFolder(FolderRef? now, FolderRef was) =>
        now is { Id.OnServer: false } && now.Id.IsSameAs(was.Id) && now.FinalPath.Equals(was.FinalPath, StringComparison.Ordinal);

    private SyncRefusal CheckRoots(string left, string right, Func<string, bool> plain, out FolderRef? from,
        out FolderRef? to)
    {
        from = to = null;
        try
        {
            if (!plain(left) || !plain(right)) return SyncRefusal.NotLocalNtfs;
            using var a = Hold(left);
            using var b = Hold(right);
            RequireLocalNtfs(a, b);
            if (!a.Ref.Id.IsKnown || !b.Ref.Id.IsKnown) return SyncRefusal.NotLocalNtfs;
            (from, to) = (a.Ref, b.Ref);
        }
        catch (Halt halt)
        {
            return halt.Reason is Reason.NotSupported or Reason.CannotKeepStreams
                ? SyncRefusal.NotLocalNtfs : SyncRefusal.Unreadable;
        }
        catch (Exception e) when (FileComparison.Unreadable(e)) { return SyncRefusal.Unreadable; }

        var (one, two) = (from.FinalPath, to.FinalPath);
        if (one.Equals(two, StringComparison.OrdinalIgnoreCase)) return SyncRefusal.SameFolder;
        if (Below(one, two) || Below(two, one)) return SyncRefusal.Nested;
        if (from.Id.Volume == to.Id.Volume && !DiskPart(one).Equals(DiskPart(two), StringComparison.OrdinalIgnoreCase))
            return SyncRefusal.ClonedVolumes;
        return from.Id.IsSameAs(to.Id) ? SyncRefusal.SameFolder : SyncRefusal.None;
    }

    private sealed class Scanner(FileOperations engine, string leftRoot, string rightRoot, SyncOptions options,
        IProgress<SyncProgress>? progress, Func<string, CancellationToken, Listing> list,
        FileComparison.ReadSession inputs, SyncLimits limits, CancellationToken stop)
    {
        private readonly List<SyncFolder> _folders = [];
        private readonly List<SyncRow> _rows = [];
        private readonly Stack<int> _pending = new();
        // Folders with a folder in them that is too deep to be read, whether or not that one is listed.
        private readonly HashSet<int> _tooDeep = [];
        private int _same, _sameTime, _visited, _notListed, _runnable, _others, _read;
        private bool _limited, _full;
        private FolderRef _leftRef = null!, _rightRef = null!;

        public SyncScan Unavailable(SyncRefusal refusal) =>
            new(SyncState.Unavailable, refusal, leftRoot, rightRoot, [], [], options.Direction);

        public SyncScan Run(FolderRef left, FolderRef right)
        {
            (_leftRef, _rightRef) = (left, right);
            _folders.Add(new(-1, "", 0));
            _pending.Push(0);
            var last = 0;
            while (!_full && _pending.Count > 0)
            {
                stop.ThrowIfCancellationRequested();
                if (_read == limits.Folders) { _limited = true; break; }
                var number = _pending.Pop();
                _read++;
                last = number;
                if (!Pair(number) && number == 0) return Unavailable(SyncRefusal.Unreadable);
                if (inputs.RestoreFailed) return Unavailable(SyncRefusal.RestoreFailed);
                // A listener that fails decides nothing about the scan.
                try { progress?.Report(new(_read, _visited)); }
                catch (Exception) { }
            }
            stop.ThrowIfCancellationRequested();
            WithdrawUnread(_full ? last : null);
            return new(_limited ? SyncState.Limited : SyncState.Complete, SyncRefusal.None, leftRoot, rightRoot,
                [.. _rows], _folders, options.Direction)
            {
                Same = _same, SameTime = _sameTime, Visited = _visited, NotListed = _notListed,
            };
        }

        // What a limit left unread is not offered to be made: the folder would look complete and be empty. A folder
        // with something in it that can be run is still made; one that loses the last such thing goes too.
        private void WithdrawUnread(int? cutShort)
        {
            var runnable = new int[_folders.Count];
            foreach (var row in _rows)
                if (row.CanRun) runnable[row.Folder]++;
            IEnumerable<int> unread = [.. _pending, .. _tooDeep];
            if (cutShort is { } last) unread = unread.Append(last);
            foreach (var start in unread)
                for (var number = start; _folders[number].CreateRow is not null && runnable[number] == 0;)
                {
                    Withdraw(number, SyncKind.Unverified);
                    number = _folders[number].Parent;
                    runnable[number]--;
                }
        }

        /// <summary>One side of a pair while it is read and compared.</summary>
        private sealed class Side(string path, Folder held, Listing listing) : IDisposable
        {
            public string Path { get; } = path;
            public Folder Held { get; } = held;
            public Listing Listing { get; } = listing;
            public void Dispose() => Held.Dispose();
        }

        private sealed record Entry(SyncRow Row, int? Child = null);

        private string PathOf(string root, int number)
        {
            var parts = new Stack<string>();
            for (var at = number; at > 0; at = _folders[at].Parent) parts.Push(_folders[at].Name);
            return parts.Aggregate(root, PathBelow);
        }

        // Null when it is not the folder that the path below the parent has to lead to, or cannot be read whole.
        private Side? Read(int number, bool isLeft)
        {
            var folder = _folders[number];
            var root = isLeft ? _leftRef : _rightRef;
            var path = PathOf(isLeft ? leftRoot : rightRoot, number);
            Folder? held = null;
            try
            {
                held = engine.Hold(path);
                if (number == 0)
                {
                    if (!IsThatFolder(held.Ref, root)) return null;
                }
                else
                {
                    var parent = _folders[folder.Parent];
                    var above = isLeft ? parent.Left! : parent.Right!;
                    var stamp = engine.Read(held.Held, "", false);
                    if (!held.Ref.FinalPath.Equals(Below(above, folder.Name), StringComparison.Ordinal)
                        || !held.Ref.Id.IsKnown || held.Ref.Id.OnServer || held.Ref.Id.Volume != above.Id.Volume
                        || stamp.ReparseTag != 0) return null;
                }
                var listing = list(path, stop);
                stop.ThrowIfCancellationRequested();
                if (listing is not { Complete: true, Problem: null }) return null;
                engine.StillThatFolder(held);
                // The listing was read by path, so the held folder must still be where that path led.
                if (!engine._files.FinalPath(held.Held, out var now).Ok
                    || !now.Equals(held.Ref.FinalPath, StringComparison.Ordinal)) return null;
                var side = new Side(path, held, listing);
                held = null;
                return side;
            }
            catch (Halt) { return null; }
            catch (Exception e) when (FileComparison.Unreadable(e)) { return null; }
            finally { held?.Dispose(); }
        }

        private bool Pair(int number)
        {
            var folder = _folders[number];
            using var left = folder.LeftMissing ? null : Read(number, true);
            using var right = folder.RightMissing ? null : Read(number, false);
            var a = left is null ? null : FileComparison.Ambiguous(left.Listing, stop);
            var b = right is null ? null : FileComparison.Ambiguous(right.Listing, stop);
            if (!folder.LeftMissing && a is null || !folder.RightMissing && b is null)
            {
                if (number > 0) NotRead(number);
                return false;
            }
            (folder.Left, folder.Right) = (left?.Held.Ref, right?.Held.Ref);
            var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (a is not null) ambiguous.UnionWith(a);
            if (b is not null) ambiguous.UnionWith(b);
            Classify(number, left, right, ambiguous);
            return true;
        }

        // Nothing below a folder that cannot be read is done, so the row that would have made it cannot be run.
        private void NotRead(int number)
        {
            var folder = _folders[number];
            if (folder.CreateRow is not null)
            {
                Withdraw(number, SyncKind.Unreadable);
                return;
            }
            Add(new(folder.Parent, folder.Name, SyncKind.Unreadable, options.Direction != SyncDirection.RightToLeft));
        }

        // The row that would have made a folder is kept, as one that cannot be run.
        private void Withdraw(int number, SyncKind kind)
        {
            var made = _folders[number].CreateRow!.Value;
            _rows[made] = _rows[made] with { Kind = kind };
            _folders[number].CreateRow = null;
            _runnable--;
            _others++;
        }

        /// <summary>False when no more that can be run is taken.</summary>
        private bool Add(SyncRow row)
        {
            if (row.CanRun)
            {
                if (_runnable == limits.Runnable)
                {
                    _limited = _full = true;
                    return false;
                }
                _runnable++;
            }
            else if (_others == limits.Others)
            {
                _notListed++;
                return true;
            }
            else _others++;
            _rows.Add(row);
            return true;
        }

        private static bool IsTemporary(string name) =>
            name.StartsWith("~ff-", StringComparison.OrdinalIgnoreCase)
            && (name.Length == 40 && name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                || name.Length == 41 && name.EndsWith(".hold", StringComparison.OrdinalIgnoreCase))
            && !name.AsSpan(4, 32).ContainsAnyExcept("0123456789abcdefABCDEF");

        private static bool Supported(FileEntry entry) => entry.IsFolder
            ? SafeNames.IsReachable(entry.Name) && PreviewFile.Ordinary(entry.Attributes)
            : FileComparison.Refusal(entry) is null;

        private static bool IsDiskRoot(Side? side) =>
            side is not null && side.Held.Ref.FinalPath.TrimEnd('\\')
                .Equals(DiskPart(side.Held.Ref.FinalPath).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

        private void Classify(int number, Side? left, Side? right, HashSet<string> ambiguous)
        {
            var atRoot = IsDiskRoot(left) || IsDiskRoot(right);
            var others = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (right is not null)
                for (var i = 0; i < right.Listing.Count; i++)
                    if (!ambiguous.Contains(right.Listing[i].Name)) others[right.Listing[i].Name] = i;

            // Which entries of the two listings belong together, in the order in which they are listed.
            var names = new List<(int? Left, int? Right)>();
            var paired = new HashSet<int>();
            for (var i = 0; i < (left?.Listing.Count ?? 0); i++)
            {
                stop.ThrowIfCancellationRequested();
                var name = left!.Listing[i].Name;
                if (!ambiguous.Contains(name) && others.TryGetValue(name, out var j) && paired.Add(j)) names.Add((i, j));
                else names.Add((i, null));
            }
            for (var j = 0; j < (right?.Listing.Count ?? 0); j++)
                if (!paired.Contains(j)) names.Add((null, j));
            var room = limits.Visited - _visited;
            if (names.Count > room)
            {
                names.RemoveRange(room, names.Count - room);
                _limited = _full = true;
            }
            _visited += names.Count;

            var entries = new List<Entry?>(names.Count);
            var compare = new List<(int Place, int Left, int Right)>();
            foreach (var (i, j) in names)
            {
                stop.ThrowIfCancellationRequested();
                var a = i is { } x ? left!.Listing[x] : (FileEntry?)null;
                var b = j is { } y ? right!.Listing[y] : (FileEntry?)null;
                var one = a ?? b!.Value;
                var toRight = options.Direction switch
                {
                    SyncDirection.LeftToRight => true,
                    SyncDirection.RightToLeft => false,
                    _ => a is not null,
                };
                Entry Row(SyncKind kind, int? child = null) =>
                    new(new SyncRow(number, one.Name, kind, toRight), child);

                if (ambiguous.Contains(one.Name)) { entries.Add(Row(SyncKind.Ambiguous)); continue; }
                if (a is { IsFolder: false } && IsTemporary(a.Value.Name) || b is { IsFolder: false } && IsTemporary(b.Value.Name))
                {
                    entries.Add(Row(SyncKind.Temporary));
                    continue;
                }
                if (atRoot && (one.Name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase)
                    || one.Name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase)))
                {
                    entries.Add(Row(SyncKind.SystemFolder));
                    continue;
                }
                if (a is { } l && b is { } r)
                {
                    if (l.Name != r.Name) entries.Add(Row(SyncKind.CaseConflict));
                    else if (!Supported(l) || !Supported(r)) entries.Add(Row(SyncKind.Unsupported));
                    else if (l.IsFolder != r.IsFolder) entries.Add(Row(SyncKind.TypeConflict));
                    else if (l.IsFolder) entries.Add(Child(number, l.Name, null, toRight));
                    else if (l.Size == r.Size && l.Modified == r.Modified && !options.ReadAll) _sameTime++;
                    else
                    {
                        compare.Add((entries.Count, i!.Value, j!.Value));
                        entries.Add(null);
                    }
                    continue;
                }
                var isSource = options.Direction == SyncDirection.Both || (a is not null) == toRight;
                if (!Supported(one)) entries.Add(Row(SyncKind.Unsupported));
                else if (!isSource) entries.Add(Row(SyncKind.OnlyInTarget));
                else if (!one.IsFolder)
                    entries.Add(new(new SyncRow(number, one.Name, SyncKind.Add, toRight)
                    {
                        Size = one.Size, Modified = one.Modified, SourceIndex = i ?? j!.Value,
                    }));
                else if (!SafeNames.IsNewName(one.Name)) entries.Add(Row(SyncKind.NameNotCreatable));
                else entries.Add(Child(number, one.Name, toRight, toRight));
            }
            if (compare.Count > 0) Compare(number, left!, right!, compare, entries);
            if (inputs.RestoreFailed) return;
            Keep(number, left, right, entries);
        }

        /// <param name="missingTarget">Null when both sides have the folder, else the direction that it is made in.</param>
        private Entry Child(int number, string name, bool? missingTarget, bool toRight)
        {
            var depth = _folders[number].Depth + 1;
            if (depth > limits.Depth)
            {
                _limited = true;
                _tooDeep.Add(number);
                return new(new SyncRow(number, name, SyncKind.TooDeep, toRight));
            }
            var child = new SyncFolder(number, name, depth)
            {
                LeftMissing = missingTarget == false, RightMissing = missingTarget == true,
            };
            _folders.Add(child);
            // A folder that both sides have gets no row.
            return new(new SyncRow(number, name, missingTarget is null ? SyncKind.Unverified : SyncKind.CreateFolder, toRight),
                _folders.Count - 1);
        }

        private void Keep(int number, Side? left, Side? right, List<Entry?> entries)
        {
            var folder = _folders[number];
            var children = new List<int>();
            foreach (var entry in entries)
            {
                stop.ThrowIfCancellationRequested();
                if (entry is null) continue;
                var (row, child) = entry;
                if (child is { } below)
                {
                    if (row.Kind == SyncKind.CreateFolder)
                    {
                        if (!Add(row)) break;
                        _folders[below].CreateRow = _rows.Count - 1;
                    }
                    children.Add(below);
                    continue;
                }
                if (!Add(row)) break;
                if (row.Kind is not (SyncKind.Add or SyncKind.Replace)) continue;
                if (row.ToRight) folder.LeftList = left!.Listing;
                else folder.RightList = right!.Listing;
            }
            // Backwards, so that they are read in the order of the listing.
            for (var i = children.Count - 1; i >= 0; i--) _pending.Push(children[i]);
        }

        /// <summary>Keeps what one input answered, to tell a file that changed from one that could not be read.</summary>
        private sealed class Watched(FileComparison.IInput input, FileEntry listed) : FileComparison.IInput
        {
            private ItemStamp? _first;
            public bool Changed { get; private set; }
            public string? Device => input.Device;
            public ItemStamp? Inspect()
            {
                var stamp = input.Inspect();
                if (stamp is not null) Changed |= !PreviewFile.Matches(listed, stamp, _first);
                _first ??= stamp;
                return stamp;
            }
            public bool PathMatches() => input.PathMatches();
            public bool Read(long offset, Span<byte> into, out int read) => input.Read(offset, into, out read);
            // CompareListed borrows these inputs. The scanner holds both through the decision
            // and the old-file read, then disposes them even if comparison or reading fails.
            public void Dispose() { }
        }

        private void Compare(int number, Side left, Side right, List<(int Place, int Left, int Right)> compare,
            List<Entry?> entries)
        {
            var toRight = options.Direction != SyncDirection.RightToLeft;
            var (from, to) = toRight ? (left, right) : (right, left);
            var seen = new (FileComparison.Observation Pair, bool Changed, Reason Why, ImmutableArray<byte> Digest)[compare.Count];
            bool Inspect(Func<string, string, FileComparison.IInput?> acquire)
            {
                var remaining = limits.Runnable - _runnable;
                var prior = 0;
                for (var n = 0; n < compare.Count; n++)
                {
                    stop.ThrowIfCancellationRequested();
                    var a = left.Listing[compare[n].Left];
                    var b = right.Listing[compare[n].Right];
                    try
                    {
                        using var one = acquire(left.Listing.Folder!, a.Name);
                        if (one is null) continue;
                        stop.ThrowIfCancellationRequested();
                        using var two = acquire(right.Listing.Folder!, b.Name);
                        if (two is null) continue;
                        var first = new Watched(one, a);
                        var second = new Watched(two, b);
                        var pair = FileComparison.CompareListed(left.Listing, a, right.Listing, b, stop, null,
                            (folder, _) => folder == left.Listing.Folder ? first : second, sizesDecide: true);
                        var why = Reason.None;
                        ImmutableArray<byte> digest = default;
                        if (pair.Comparison.Kind == ComparisonKind.Different && options.Direction != SyncDirection.Both)
                        {
                            var source = toRight ? pair.Left! : pair.Right!;
                            var target = toRight ? pair.Right! : pair.Left!;
                            why = WhyNotReplaced(from.Held, source, to.Held, target);
                            // Keep takes the rows in listing order. Reserve space for any earlier
                            // additions and folders too, without reading old files past its limit.
                            while (remaining > 0 && prior < compare[n].Place)
                                if (entries[prior++]?.Row.CanRun == true) remaining--;
                            if (why == Reason.None && remaining > 0)
                            {
                                try { digest = TargetDigest(to.Held, a.Name, target); }
                                catch (Halt halt)
                                {
                                    stop.ThrowIfCancellationRequested();
                                    why = halt.Reason;
                                }
                            }
                        }
                        seen[n] = (pair, first.Changed || second.Changed, why, digest);
                    }
                    catch (Exception e) when (FileComparison.Unreadable(e)) { seen[n] = default; }
                    if (!seen[n].Digest.IsDefault) remaining--;
                }
                return true;
            }

            var ran = inputs.Inspect(Inspect);
            if (inputs.RestoreFailed) return;
            for (var n = 0; n < compare.Count; n++)
            {
                var (place, i, _) = compare[n];
                var name = left.Listing[i].Name;
                var row = new SyncRow(number, name, SyncKind.Unverified, toRight);
                var (pair, changed, why, digest) = ran ? seen[n] : default;
                switch (pair.Comparison.Kind)
                {
                    case ComparisonKind.SameFile: entries[place] = new(row with { Kind = SyncKind.SameFile }); break;
                    case ComparisonKind.Equal: _same++; break;
                    case ComparisonKind.Different:
                        var source = toRight ? pair.Left! : pair.Right!;
                        var target = toRight ? pair.Right! : pair.Left!;
                        row = row with
                        {
                            Size = source.Size, Modified = source.Modified, Source = source, Target = target,
                            TargetNewer = target.Modified > source.Modified,
                        };
                        if (options.Direction == SyncDirection.Both) row = row with { Kind = SyncKind.Different };
                        else
                        {
                            row = row with
                            {
                                Kind = why switch
                                {
                                    Reason.None => SyncKind.Replace,
                                    Reason.TargetChanged => SyncKind.ChangedWhileReading,
                                    _ => SyncKind.NotReplaceable,
                                },
                                TargetDigest = digest,
                                WhyNot = why, SourceIndex = toRight ? compare[n].Left : compare[n].Right,
                            };
                        }
                        entries[place] = new(row);
                        break;
                    default:
                        entries[place] = new(row with { Kind = changed ? SyncKind.ChangedWhileReading : SyncKind.Unverified });
                        break;
                }
            }
        }

        // The comparison still excludes writes and renames. Open for reading only, relative to the
        // held folder, and check the same object before and after reading all its streams.
        private ImmutableArray<byte> TargetDigest(Folder folder, string name, ItemStamp expected)
        {
            stop.ThrowIfCancellationRequested();
            var error = engine._files.Open(folder.Held, name, Use.Read, out var file);
            using var guard = file;
            if (!error.Ok) throw Fail(error, name, false, Reason.TargetChanged);
            if (guard is null) throw Refuse(Reason.TargetChanged);
            Verify();
            var streams = engine.StreamsOf(guard, name, false);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var stream in streams)
            {
                stop.ThrowIfCancellationRequested();
                CheckReplacementStreamName(stream.Name, names);
            }
            using var readers = new OldContents(engine._files, guard, name, expected, streams, stop);
            var digest = readers.Digest();
            if (!SameStreams(streams, engine.StreamsOf(guard, name, false))) throw Refuse(Reason.TargetChanged);
            Verify();
            return digest;

            void Verify()
            {
                if (!guard.KeepsWritersOut || !SameTransferStamp(expected, engine.Read(guard, name, false, Reason.TargetChanged))
                    || engine.ReplacementPath(guard, name, false, Reason.TargetChanged) != ChildPath(folder, name))
                    throw Refuse(Reason.TargetChanged);
            }
        }

        // The same as the engine asks before it replaces a file, so that nothing is offered that it would refuse.
        private static Reason WhyNotReplaced(Folder from, ItemStamp source, Folder to, ItemStamp target)
        {
            if ((target.Attributes & FileAttributes.ReadOnly) != 0) return Reason.ReadOnlyTarget;
            if (!source.Id.IsKnown || !target.Id.IsKnown
                || !PermissionPair.PlainFile(source) || !TransferFile(from, source)
                || !PermissionPair.PlainFile(target) || !TransferFile(to, target)) return Reason.NotSupported;
            var none = ItemStamp.Ticks(0);
            return source.Created <= none || source.Modified <= none || source.Changed <= none
                || target.Created <= none || target.Modified <= none || target.Changed <= none
                ? Reason.NoValidTime : Reason.None;
        }
    }
}

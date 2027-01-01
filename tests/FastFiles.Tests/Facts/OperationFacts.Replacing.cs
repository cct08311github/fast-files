using System.Security.AccessControl;
using System.Security.Principal;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests.Facts;

// Overwriting with the engine itself, on every kind of storage where it is offered and where it is not.
public sealed partial class OperationFacts
{
    [Theory]
    [InlineData("ntfs")]
    [InlineData("refs")]
    [InlineData("exfat")]
    [InlineData("fat32")]
    [InlineData("smb-ntfs")]
    [InlineData("smb-exfat")]
    public void F69_ACopyOverwritesWithTheComparedFile(string kind) => OverwriteFromThisDisk(kind, move: false);

    [Theory]
    [InlineData("ntfs")]
    [InlineData("refs")]
    [InlineData("exfat")]
    [InlineData("fat32")]
    [InlineData("smb-ntfs")]
    [InlineData("smb-exfat")]
    public void F70_AMoveFromAnotherVolumeOverwritesAndRemovesTheSource(string kind) =>
        OverwriteFromThisDisk(kind, move: true);

    [Theory]
    [InlineData("ntfs")]
    [InlineData("exfat")]
    [InlineData("fat32")]
    [InlineData("smb-ntfs")]
    [InlineData("smb-exfat")]
    public void F168_ACopyToAVhdxRequiresACheckableReplacement(string kind) =>
        OverwriteFromThisDisk(kind, move: false, vhdx: true);

    private void OverwriteFromThisDisk(string kind, bool move, bool vhdx = false)
    {
        var from = Box.Folder("from");
        var (local, seen) = Storage(kind, vhdx);
        var data = Payload(69);
        File.WriteAllBytes(Path.Combine(from, Alder), data);
        File.WriteAllBytes(Path.Combine(local, Alder), [3, 5, 7]);
        var (planned, item) = Transfer(move ? Moving(from, seen, Alder) : Copying(from, seen, Alder),
            ConflictChoice.Overwrite);
        // A share of exFAT gives files no id, and on a server nothing is overwritten without one. The answer to
        // overwrite was given all the same and must change nothing.
        if (kind == "smb-exfat")
        {
            Expect("overwrite", "not offered", $"{planned.Conflict?.MayOverwrite}, {planned.Conflict?.WhyNot}",
                planned.Conflict is { MayOverwrite: false, WhyNot: Reason.UnknownIdentity });
            ExpectResult(item, Outcome.Refused, Reason.UnknownIdentity);
            ExpectContent("old file", Path.Combine(local, Alder), [3, 5, 7]);
            ExpectContent("source", Path.Combine(from, Alder), data);
            ExpectNames("no temporary file", local, Alder);
            ExpectNames("source kept", from, Alder);
            Expect("journal", "nothing written", $"{_journal.Records.Count} records", _journal.Records.Count == 0);
            return;
        }
        Expect("overwrite offered", "yes", $"{planned.Conflict?.WhyNot}", planned.Conflict is { MayOverwrite: true });
        ExpectResult(item, Outcome.Done, Reason.None);
        ExpectContent("new file", Path.Combine(local, Alder), data);
        ExpectNames("no temporary file", local, Alder);
        if (move) ExpectNames("source removed", from);
        else ExpectContent("source kept", Path.Combine(from, Alder), data);
        Expect("journal", "a finished replacement", $"{_journal.Records.LastOrDefault()?.Step}",
            _journal.Records.LastOrDefault() is { Step: JournalStep.Finished, DidReplace: true });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F71_NothingIsOverwrittenOnAReFsShare(bool move)
    {
        var from = Box.Folder("from");
        var (local, seen) = Storage("smb-refs");
        var data = Payload(71);
        File.WriteAllBytes(Path.Combine(from, Alder), data);
        File.WriteAllBytes(Path.Combine(local, Alder), [3, 5, 7]);
        var (planned, item) = Transfer(move ? Moving(from, seen, Alder) : Copying(from, seen, Alder),
            ConflictChoice.Overwrite);
        Expect("overwrite", "not offered", $"{planned.Conflict?.MayOverwrite}, {planned.Conflict?.WhyNot}",
            planned.Conflict is { MayOverwrite: false, WhyNot: Reason.NotSupported });
        ExpectResult(item, Outcome.Refused, Reason.NotSupported);
        Assert.Null(item.TempLeft);
        Assert.Null(item.Undo);
        Assert.Empty(_journal.Records);
        ExpectContent("old file", Path.Combine(local, Alder), [3, 5, 7]);
        ExpectContent("source", Path.Combine(from, Alder), data);
        ExpectNames("names", local, Alder);
    }

    [Theory]
    [InlineData("ntfs", false)]
    [InlineData("ntfs", true)]
    [InlineData("refs", false)]
    [InlineData("refs", true)]
    [InlineData("exfat", false)]
    [InlineData("exfat", true)]
    [InlineData("fat32", false)]
    [InlineData("smb-ntfs", false)]
    [InlineData("smb-ntfs", true)]
    public void F73_ATargetThatIsOpenElsewhereStaysWhole(string kind, bool mapped)
    {
        var from = Box.Folder("from");
        var (local, seen) = Storage(kind);
        var data = Payload(73);
        byte[] old = [3, 5, 7];
        var target = Path.Combine(local, Alder);
        File.WriteAllBytes(Path.Combine(from, Alder), data);
        File.WriteAllBytes(target, old);
        FileStream? reader = null;
        Mapping? view = null;
        try
        {
            var (_, item) = Transfer(Copying(from, seen, Alder), ConflictChoice.Overwrite, between: () =>
            {
                if (mapped) view = new Mapping(target);
                else reader = new(target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            });
            // Only the posix rename of ReFS replaces a file that another program has open and shares delete. That program
            // keeps the old content. A writable view stops the opening of the old file, on ReFS too.
            if (kind == "refs" && !mapped)
            {
                ExpectResult(item, Outcome.Done, Reason.None);
                Assert.Null(item.TempLeft);
                Assert.Equal(JournalStep.Finished, _journal.Records[^1].Step);
                ExpectNames("only the replacement", local, Alder);
                ExpectContent("new file", target, data);
                var still = new byte[8];
                var read = reader!.ReadAtLeast(still, still.Length, false);
                Expect("what was open", "the old content", $"{read} bytes", still.AsSpan(0, read).SequenceEqual(old));
            }
            else
            {
                ExpectResult(item, Outcome.Refused, Reason.InUse);
                // The file cannot be read as a whole while a writable view of it is there.
                view?.Dispose();
                view = null;
                ExpectContent("old file", target, old);
                if (mapped)
                {
                    Assert.Null(item.TempLeft);
                    Assert.Empty(_journal.Records);
                    ExpectNames("stopped before copying", local, Alder);
                }
                else
                {
                    Assert.Equal([JournalStep.Intended, JournalStep.TempComplete], _journal.Records.Select(r => r.Step));
                    Assert.NotNull(item.TempLeft);
                    Assert.Equal(_journal.Records[^1].TempName, item.TempLeft);
                    ExpectNames("old file and prepared copy", local, Alder, item.TempLeft);
                    ExpectContent("prepared copy", Path.Combine(local, item.TempLeft), data);
                }
            }
            Assert.Null(item.Undo);
            Assert.False(item.NotRecorded);
            ExpectContent("source", Path.Combine(from, Alder), data);
        }
        finally
        {
            reader?.Dispose();
            view?.Dispose();
        }
    }

    [Theory]
    [InlineData("ntfs", false)]
    [InlineData("ntfs", true)]
    [InlineData("refs", false)]
    [InlineData("refs", true)]
    public void F162_AWriterAtTheReplacingRename(string kind, bool mapped)
    {
        var from = Box.Folder("from");
        var (local, seen) = Storage(kind);
        var source = Path.Combine(from, Alder);
        var target = Path.Combine(local, Alder);
        var data = Payload(162, 65537);
        byte[] edit = [11, 13, 17];
        File.WriteAllBytes(source, data);
        File.WriteAllBytes(target, [3, 5, 7]);
        var calls = new Faulty(Files, _journal);
        _operations = new FileOperations(calls, _journal);
        var guardedWrite = -1;
        var guardedDelete = -1;
        calls.OpeningContent = (_, _) =>
        {
            if (guardedWrite != -1 || _journal.Records.LastOrDefault()?.Step != JournalStep.TempComplete) return;
            guardedWrite = Other.TryOpen(target, Native.FileWriteData);
            guardedDelete = Other.TryOpen(target, Native.Delete);
        };
        var attempts = 0;
        var write = -1;
        Mapping? view = null;
        calls.Meanwhile = _ =>
        {
            if (calls.Names[^1] != "Replace" || ++attempts != 1) return;
            try
            {
                if (mapped)
                {
                    view = new Mapping(target);
                    view.Write(0, edit);
                }
                else
                {
                    using var writer = new FileStream(target, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    writer.Write(edit);
                    writer.Flush(true);
                }
                write = 0;
            }
            catch (IOException error) when (error.HResult == unchecked((int)0x80070020)) { write = 32; }
        };
        ItemResult item;
        try { (_, item) = Transfer(Copying(from, seen, Alder), ConflictChoice.Overwrite); }
        finally { view?.Dispose(); }
        ExpectError("writing while comparing", 32, guardedWrite);
        ExpectError("deleting while comparing", 32, guardedDelete);
        Expect("replacing rename", "one attempt", $"{attempts}", attempts == 1);
        ExpectError("writing immediately before the rename", kind == "refs" ? 32 : 0, write);
        Assert.False(item.NotRecorded);
        ExpectNames("only the source", from, Alder);
        ExpectContent("source kept", source, data);
        // The classic rename may meet a mapped file. Record what Windows did and check exactly
        // which complete contents, names and journal entries correspond to its answer.
        if (kind == "ntfs" && mapped && item.Outcome != Outcome.Done)
        {
            ExpectContent("the mapped file remained", target, edit);
            Assert.Equal([JournalStep.Intended, JournalStep.TempComplete], _journal.Records.Select(r => r.Step));
            Assert.NotNull(item.TempLeft);
            Assert.Equal(_journal.Records[^1].TempName, item.TempLeft);
            ExpectNames("reported temporary file kept", local, Alder, item.TempLeft);
            ExpectContent("complete temporary copy", Path.Combine(local, item.TempLeft), data);
        }
        else
        {
            ExpectResult(item, Outcome.Done, Reason.None);
            Assert.Null(item.TempLeft);
            ExpectNames("no temporary file", local, Alder);
            ExpectContent("the copy took the name", target, data);
            Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed, JournalStep.Finished],
                _journal.Records.Select(r => r.Step));
        }
        ExpectError("target released", 0, Other.TryOpen(target, Native.FileWriteData, 0));
        if (!mapped) return;
        var control = CheckMappedRenameWithoutGuard(local, kind == "refs", data, edit);
        // Only NTFS ran the same unguarded rename in the engine.
        if (kind != "ntfs") return;
        Assert.Equal(control.Code, item.WindowsError);
        if (control.Ok) ExpectResult(item, Outcome.Done, Reason.None);
        else if (control.Kind is FsKind.AccessDenied or FsKind.InUse) ExpectResult(item, Outcome.Refused, Reason.InUse);
        else
        {
            Assert.Equal(FsKind.Other, control.Kind);
            ExpectResult(item, Outcome.Failed, Reason.SystemError);
        }
    }

    // Control for F162: deliberately omit the extra reader on separate, disposable files.
    // Do not extrapolate what ReFS does with a mapping from the blocked open above.
    private FsError CheckMappedRenameWithoutGuard(string local, bool posix, byte[] data, byte[] edit)
    {
        const string old = "old.bin", incoming = "copy.bin";
        var control = Directory.CreateDirectory(Path.Combine(local, "control")).FullName;
        var target = Path.Combine(control, old);
        var copy = Path.Combine(control, incoming);
        File.WriteAllBytes(target, [3, 5, 7]);
        File.WriteAllBytes(copy, data);
        using var parent = HeldFolder(control);
        FsError result;
        using (var temp = Item(parent, incoming, Use.Finish))
        {
            Item(parent, old, Use.ReadForMove).Dispose();
            using var mapping = new Mapping(target);
            mapping.Write(0, edit);
            result = Files.Replace(temp, old, posix);
        }
        Note("rename after mapping without the extra reader", $"{result.Kind}, status 0x{result.Code:X8}");
        if (result.Ok)
        {
            ExpectNames("control published", control, old);
            ExpectContent("complete new file", target, data);
        }
        else
        {
            ExpectNames("control refused", control, old, incoming);
            ExpectContent("old file with the mapped edit", target, edit);
            ExpectContent("complete temporary file", copy, data);
        }
        return result;
    }

    [Theory]
    [InlineData("ntfs")]
    [InlineData("exfat")]
    [InlineData("smb-ntfs")]
    public void F74_AReadOnlyTargetIsNotOverwritten(string kind)
    {
        var from = Box.Folder("from");
        var (local, seen) = Storage(kind);
        var data = Payload(74);
        var target = Path.Combine(local, Alder);
        File.WriteAllBytes(Path.Combine(from, Alder), data);
        File.WriteAllBytes(target, [3, 5, 7]);
        File.SetAttributes(target, FileAttributes.ReadOnly);
        try
        {
            var (planned, item) = Transfer(Moving(from, seen, Alder), ConflictChoice.Overwrite);
            Expect("overwrite", "not offered", $"{planned.Conflict?.WhyNot}",
                planned.Conflict is { MayOverwrite: false, WhyNot: Reason.ReadOnlyTarget });
            ExpectResult(item, Outcome.Refused, Reason.ReadOnlyTarget);
            Assert.Null(item.Undo);
            Assert.Null(item.TempLeft);
            Assert.Empty(_journal.Records);
            ExpectNames("only the original file", local, Alder);
            ExpectContent("old file", target, [3, 5, 7]);
            ExpectContent("source", Path.Combine(from, Alder), data);
            Expect("attribute", "read-only", $"{File.GetAttributes(target)}",
                File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly));
        }
        finally { File.SetAttributes(target, FileAttributes.Normal); }
    }

    [Theory]
    [InlineData("ntfs")]
    [InlineData("refs")]
    [InlineData("smb-ntfs")]
    public void F76_AnOverwriteKeepsTheAccessListAndTheStreams(string kind)
    {
        var from = Box.Folder("from");
        var (local, seen) = Storage(kind);
        var (data, extra) = (Payload(76), Payload(77, 5001));
        var source = Path.Combine(from, Alder);
        var target = Path.Combine(local, Alder);
        NewStream(source, data);
        NewStream(source + ":bud", extra);
        NewStream(target, [3, 5, 7]);
        NewStream(target + ":leaf", [11, 13]);
        RestrictFixture(target, true);
        var wanted = Rules(target);
        // The list of the temporary file, each time it is seen while it is being written.
        var during = new List<string>();
        var progress = new Heard(p =>
        {
            if (p.Phase != OperationPhase.Copying) return;
            foreach (var temp in Directory.GetFiles(local, "~ff-*.tmp")) during.Add(Rules(temp));
        });
        var (planned, item) = Transfer(Moving(from, seen, Alder), ConflictChoice.Overwrite, progress: progress);
        var alone = $"True: S-1-3-4 Allow {(int)FileSystemRights.FullControl}";
        Expect("list of the temporary file while it is written", alone,
            during.Count == 0 ? "never seen" : string.Join(" | ", during.Distinct()),
            during.Count > 0 && during.All(list => list == alone));
        Expect("overwrite offered", "yes", $"{planned.Conflict?.WhyNot}", planned.Conflict is { MayOverwrite: true });
        ExpectResult(item, Outcome.Done, Reason.None);
        ExpectContent("main stream", target, data);
        ExpectContent("named stream of the source", target + ":bud", extra);
        Expect("named stream of the old file", "gone", File.Exists(target + ":leaf") ? "there" : "gone",
            !File.Exists(target + ":leaf"));
        Expect("access list", "that of the old file", Rules(target) == wanted ? "kept" : "different", Rules(target) == wanted);
        ExpectNames("source removed", from);

        static string Rules(string path)
        {
            var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
            var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                .Select(r => $"{r.IdentityReference} {r.AccessControlType} {(int)r.FileSystemRights}");
            return $"{security.AreAccessRulesProtected}: {string.Join("; ", rules)}";
        }
    }

    // The usual share of a company gives the right to change and not to set access lists.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void F159_AnOverwriteThroughAChangeOnlyShare(bool move, bool ownList)
    {
        var from = Box.Folder("from");
        var disk = Keep(new TestDisk(Box, "ntfs", 256));
        var local = Directory.CreateDirectory(Path.Combine(disk.Root, "there")).FullName;
        var seen = Share(disk.Root, true).Of(local);
        var data = Payload(159);
        var source = Path.Combine(from, Alder);
        var target = Path.Combine(local, Alder);
        NewStream(source, data);
        NewStream(target, [3, 5, 7]);
        if (ownList) RestrictFixture(target, true);
        var original = new FileInfo(target).GetAccessControl(AccessControlSections.Access);
        var request = move ? Moving(from, seen, Alder) : Copying(from, seen, Alder);
        var (planned, item) = Transfer(request, ConflictChoice.Overwrite);
        Expect("overwrite offered", "yes", $"{planned.Conflict?.WhyNot}", planned.Conflict is { MayOverwrite: true });
        if (ownList)
        {
            ExpectResult(item, Outcome.Refused, Reason.CannotKeepPermissions);
            ExpectContent("old file", target, [3, 5, 7]);
            ExpectContent("source", source, data);
            var pending = Assert.Single(_journal.Records);
            Assert.Equal(JournalStep.Intended, pending.Step);
            Assert.NotNull(item.TempLeft);
            Assert.Equal(pending.TempName, item.TempLeft);
            ExpectNames("old and unwritten file", local, Alder, item.TempLeft);
            // The system may have allocated space, but no source data may have been exposed.
            var unwritten = File.ReadAllBytes(Path.Combine(local, item.TempLeft));
            Assert.InRange(unwritten.Length, 0, data.Length);
            Assert.False(unwritten.AsSpan().ContainsAnyExcept((byte)0));
            Assert.Empty(NamedStreams(local, item.TempLeft));
        }
        else
        {
            ExpectResult(item, Outcome.Done, Reason.None);
            ExpectContent("new file", target, data);
            if (move) ExpectNames("source removed", from);
            else ExpectContent("source", source, data);
            Assert.Null(item.TempLeft);
            Assert.Equal(JournalStep.Finished, _journal.Records[^1].Step);
            ExpectNames("no temporary file", local, Alder);
        }
        var current = new FileInfo(target).GetAccessControl(AccessControlSections.Access);
        Assert.Equal(ownList, original.AreAccessRulesProtected);
        Assert.Equal(original.AreAccessRulesProtected, current.AreAccessRulesProtected);
        Assert.Equal(original.GetSecurityDescriptorSddlForm(AccessControlSections.Access),
            current.GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        Assert.Null(item.Undo);
        Assert.False(item.NotRecorded);
    }

    [Theory]
    [InlineData("ntfs", false)]
    [InlineData("ntfs", true)]
    [InlineData("refs", false)]
    [InlineData("refs", true)]
    [InlineData("exfat", false)]
    [InlineData("exfat", true)]
    [InlineData("fat32", false)]
    [InlineData("fat32", true)]
    [InlineData("smb-ntfs", false)]
    [InlineData("smb-ntfs", true)]
    public void F86_OverwritingWithinOneVolume(string kind, bool move)
    {
        var (local, seen) = Storage(kind);
        var from = Directory.CreateDirectory(Path.Combine(local, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Combine(local, "to")).FullName;
        var (there, here) = (Path.Combine(seen, "from"), Path.Combine(seen, "to"));
        var data = Payload(86);
        File.WriteAllBytes(Path.Combine(from, Alder), data);
        File.WriteAllBytes(Path.Combine(to, Alder), [3, 5, 7]);
        var (_, item) = Transfer(move ? Moving(there, here, Alder) : Copying(there, here, Alder), ConflictChoice.Overwrite);
        ExpectResult(item, Outcome.Done, Reason.None);
        ExpectContent("new file", Path.Combine(to, Alder), data);
        ExpectNames("no temporary file", to, Alder);
        if (move) ExpectNames("source removed", from);
        else ExpectContent("source kept", Path.Combine(from, Alder), data);
    }

    [Theory]
    [InlineData("ntfs", false)]
    [InlineData("ntfs", true)]
    [InlineData("exfat", false)]
    [InlineData("exfat", true)]
    public void F87_AFileReachedByTwoPathsIsNeverOverwrittenWithItself(string kind, bool move)
    {
        var (local, _) = Storage(kind);
        var seen = Share(local).Unc;
        var data = Payload(87);
        File.WriteAllBytes(Path.Combine(local, Alder), data);
        var (planned, item) = Transfer(move ? Moving(seen, local, Alder) : Copying(seen, local, Alder),
            ConflictChoice.Overwrite);
        if (kind == "ntfs")
        {
            Assert.Equal(Reason.SameFile, planned.Refused);
            Assert.Null(planned.Conflict);
            ExpectResult(item, Outcome.Refused, Reason.SameFile);
        }
        else
        {
            // A share of exFAT has no file id. Refuse before opening the same file for replacement.
            Assert.Equal(Reason.None, planned.Refused);
            Expect("source id on the share", "unknown", $"{planned.Source.Id.IsKnown}", !planned.Source.Id.IsKnown);
            Expect("overwrite", "not offered, UnknownIdentity",
                $"{planned.Conflict?.MayOverwrite}, {planned.Conflict?.WhyNot}",
                planned.Conflict is { MayOverwrite: false, WhyNot: Reason.UnknownIdentity });
            ExpectResult(item, Outcome.Refused, Reason.UnknownIdentity);
        }
        Assert.Null(item.Undo);
        Assert.Null(item.TempLeft);
        Assert.Empty(_journal.Records);
        ExpectContent("the file", Path.Combine(local, Alder), data);
        ExpectNames("names", local, Alder);
    }
}

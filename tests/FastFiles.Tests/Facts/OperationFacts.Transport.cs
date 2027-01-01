using FastFiles.Core.Operations;
using FastFiles.Tests.Measurements;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    [Theory]
    [InlineData("ntfs", false)]
    [InlineData("ntfs", true)]
    [InlineData("exfat", false)]
    [InlineData("exfat", true)]
    [InlineData("fat32", false)]
    [InlineData("fat32", true)]
    [InlineData("smb-ntfs", false)]
    [InlineData("smb-ntfs", true)]
    public void F166_AnInterruptedMoveKeepsBothOriginals(string kind, bool interrupt)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true"
            || Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
        {
            const string reason = "Storage interruptions run only on a GitHub-hosted runner.";
            Note("not run", reason);
            Assert.Skip(reason);
        }

        // Give the share a local path the server can identify. The other side of the move is
        // always on another volume. Only the three local destinations are detached.
        var smb = kind == "smb-ntfs";
        var disk = Keep(new TestDisk(Box, smb ? "ntfs" : kind, 256, vhdx: true));
        Assert.Equal(Box.Root, Path.GetDirectoryName(disk.Image));
        Assert.Equal(Box.Root, Path.GetDirectoryName(disk.Root));
        var media = new VirtualDisk(disk.Image, disk.Root);
        Assert.Equal("vhdx", media.Format);
        var share = smb ? Share(Box.Folder("share")) : null;
        var from = Directory.CreateDirectory(Path.Combine(smb ? disk.Root : Box.Root, "from")).FullName;
        var local = Directory.CreateDirectory(Path.Combine(share?.Local ?? disk.Root, "to")).FullName;
        var source = Path.Combine(from, Alder);
        var target = Path.Combine(local, Alder);
        var data = Payload(166, 64 << 20);
        var old = Payload(167);
        File.WriteAllBytes(source, data);
        File.WriteAllBytes(target, old);
        media.Flush();

        long copied = 0;
        var interrupted = false;
        string? error = null;
        var progress = new Heard(value =>
        {
            if (copied != 0 || value.Phase != OperationPhase.Copying || value.Bytes <= 0 || value.Bytes >= data.Length) return;
            copied = value.Bytes;
            if (!interrupt) return;
            // The engine intentionally ignores listener exceptions. Preserve a failure for the test.
            try
            {
                var record = _journal.Records.Single();
                if (record.Step != JournalStep.Intended || record.TargetFolder.Id.OnServer != smb
                    || record.TempName is not { } name || !TransportName(name, ".tmp"))
                    throw new InvalidOperationException("The current temporary name was not recorded.");
                if (smb)
                    interrupted = CloseTestWrite(Path.Combine(local, name));
                else
                {
                    // The prefix reported so far must be on this test disk before the interruption.
                    media.Flush();
                    media.Detach();
                    interrupted = media.Detached;
                }
            }
            catch (Exception e) { error = $"{e.GetType().Name} 0x{e.HResult:X8}"; }
        });

        ItemResult item;
        try
        {
            var result = Transfer(Moving(from, share?.Of(local) ?? local, Alder), ConflictChoice.Overwrite,
                progress: progress);
            Assert.True(result.Planned.Conflict is { MayOverwrite: true });
            item = result.Item;
        }
        finally
        {
            if (media.Detached) media.Attach();
        }

        Expect("copy in progress", "some but not all bytes", $"{copied} of {data.Length}", copied > 0 && copied < data.Length);
        Expect(smb ? "the SMB write handle was closed" : "the VHDX was detached and returned",
            interrupt.ToString(), error ?? interrupted.ToString(), error is null && interrupted == interrupt);
        Assert.False(item.NotRecorded);
        if (!interrupt)
        {
            ExpectResult(item, Outcome.Done, Reason.None);
            ExpectContent("complete replacement", target, data);
            ExpectNames("source removed", from);
            ExpectNames("no temporary file", local, Alder);
            Assert.Null(item.TempLeft);
            Assert.True(_journal.Records[^1] is { Step: JournalStep.Finished, DidReplace: true });
            return;
        }

        Expect("no success after interruption", "failed with a reason", $"{item.Outcome}, {item.Reason}",
            item.Outcome == Outcome.Failed && item.Reason != Reason.None);
        ExpectNames("source retained", from, Alder);
        ExpectContent("recoverable source", source, data);
        ExpectContent("old destination", target, old);
        Assert.Null(item.Undo);
        var intent = _journal.Records[0];
        Assert.Equal(JournalStep.Intended, intent.Step);
        Assert.NotNull(intent.TempName);
        Assert.True(TransportName(intent.TempName, ".tmp"));
        Assert.All(_journal.Records, record => Assert.True(record.Step is JournalStep.Intended or JournalStep.Failed));
        if (item.TempLeft is not null)
        {
            Assert.Equal(intent.TempName, item.TempLeft);
            Assert.Equal(JournalStep.Intended, _journal.Records[^1].Step);
        }
        CheckTransportRemainder(local, item, data, copied);
    }

    private static bool TransportName(string name, string suffix) =>
        name.Length == 36 + suffix.Length && name.StartsWith("~ff-", StringComparison.Ordinal)
        && name.EndsWith(suffix, StringComparison.Ordinal) && Guid.TryParseExact(name.AsSpan(4, 32), "N", out _);

    // Close only the single loopback write to this test's freshly generated temporary name.
    // Other files, sessions and shares remain open. F43 separately checks a session closure.
    private static bool CloseTestWrite(string path) => Run.PowerShellWithin(default, 30_000, """
        $owned = @(Get-SmbOpenFile | Where-Object {
            $_.ClientComputerName -in @('127.0.0.1','::1','[::1]') -and $_.Path -eq $env:FF_TEMP
        })
        if ($owned.Count -ne 1 -or !$owned[0].FileId) { 'no unique write'; exit }
        $id = $owned[0].FileId
        Close-SmbOpenFile -FileId $id -Force
        if (@(Get-SmbOpenFile | Where-Object { $_.FileId -eq $id }).Count -eq 0) { 'closed' }
        """, ("FF_TEMP", path)).Trim() == "closed";

    private void CheckTransportRemainder(string folder, ItemResult item, byte[] data, long copied)
    {
        var retained = false;
        foreach (var path in Directory.GetFileSystemEntries(folder))
        {
            var name = Path.GetFileName(path);
            if (name == Alder) continue;
            Assert.Equal((FileAttributes)0, File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint));
            // A sudden detach may leave the engine's empty delete-on-close anchor.
            if (TransportName(name, ".hold"))
            {
                Assert.Equal(0, new FileInfo(path).Length);
                continue;
            }
            Assert.Equal(item.TempLeft, name);
            using var file = File.OpenRead(path);
            Assert.InRange(file.Length, copied, data.LongLength);
            var prefix = new byte[copied];
            file.ReadExactly(prefix);
            Expect("reported temporary file", "copy prefix readable", $"{copied} bytes", data.AsSpan().StartsWith(prefix));
            retained = true;
        }
        Note("temporary data after interruption", retained ? "recorded and read back" : "no remaining copy");
    }
}

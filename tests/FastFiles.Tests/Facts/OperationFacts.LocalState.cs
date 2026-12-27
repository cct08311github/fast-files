using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void F68_PrivateReportsAndJournal(bool firstRun, bool extraGrant)
    {
        // Give only a new synthetic directory its own access list, never the machine's actual settings.
        var data = firstRun ? FileJournalTests.CreateSettings(Box.Root, extraGrant) : Box.Root;
        var folder = firstRun ? Path.Combine(data, "FastFiles") : FileJournalTests.CreateSettings(data, extraGrant);
        var first = Path.Combine(folder, "error-001.log");
        if (!firstRun && !extraGrant) File.WriteAllText(first, "keep");
        var log = new DiagnosticLog(data, new Version(1, 2, 3));
        var failure = new IOException(@"C:\sample\spruce.txt");
        var written = log.TryWrite(DiagnosticStage.Browsing, failure);
        Expect("private directory required", (!extraGrant).ToString(), written.ToString(), written != extraGrant);
        Assert.Equal(!extraGrant, written);
        if (extraGrant)
        {
            Assert.False(log.TryWrite(DiagnosticStage.Startup, failure, crash: true));
            Assert.Throws<IOException>(() => new FileJournal(data));
            Assert.Throws<IOException>(() => MeasurementReport.Save(data, "sample"));
            if (firstRun) Assert.False(Directory.Exists(folder));
            else Assert.Empty(Directory.GetFileSystemEntries(folder));
            return;
        }

        if (!firstRun) Assert.Equal("keep", File.ReadAllText(first));
        var report = firstRun ? first : Path.Combine(folder, "error-002.log");
        var error = File.ReadAllText(report);
        Assert.Contains("version=1.2.3 kind=error stage=Browsing", error);
        Assert.DoesNotContain("spruce", error);
        Assert.DoesNotContain("sample", error);
        Assert.True(log.TryWrite(DiagnosticStage.Startup, failure, crash: true));
        var crash = File.ReadAllText(Path.Combine(folder, "crash-001.log"));
        Assert.Contains("kind=crash stage=Startup", crash);
        Assert.DoesNotContain("spruce", crash);
        Assert.Equal(error, File.ReadAllText(report));
        using var file = new FileJournal(data);
        Assert.Equal(JournalProblem.None, FileJournal.Read(data, file.Id).Problem);
        Expect("files created, no replacement", firstRun ? "3" : "4", Directory.GetFiles(folder).Length.ToString(),
            Directory.GetFiles(folder).Length == (firstRun ? 3 : 4));

        var original = Path.Combine(folder, "測速結果.txt");
        var alias = Path.Combine(folder, "note.txt");
        File.WriteAllText(alias, "unchanged");
        Other.HardLink(original, alias);
        for (var i = 2; i <= 16; i++)
        {
            var expected = Path.Combine(folder, FormattableString.Invariant($"測速結果 ({i}).txt"));
            Assert.Equal(expected, MeasurementReport.Save(data, $"sample {i}"));
            Assert.Equal($"sample {i}", File.ReadAllText(expected));
        }
        Assert.Null(MeasurementReport.Save(data, "extra"));
        Assert.Equal("unchanged", File.ReadAllText(alias));
        Assert.Equal("unchanged", File.ReadAllText(original));
        var count = Directory.GetFiles(folder, "測速結果*.txt").Length;
        Expect("measurement slots full", "16", count.ToString(), count == 16);
    }
}

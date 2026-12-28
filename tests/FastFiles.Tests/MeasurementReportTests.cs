using System.Text;
using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public sealed class MeasurementReportTests
{
    [Fact]
    public void A_file_that_could_not_be_written_is_removed()
    {
        var made = new MemoryStream([], writable: false);
        var removed = new List<Stream>();
        Assert.Throws<NotSupportedException>(() =>
            MeasurementReport.Save(Folder, "result", _ => made, output => () => removed.Add(output)));
        Assert.Same(made, Assert.Single(removed));
    }

    // A real file stream keeps what is written in a buffer. Writing it out fails here each time it is tried: when it is
    // flushed, when the handle is asked for and when the stream is closed.
    [Fact]
    public void A_file_whose_buffer_cannot_be_written_out_is_still_removed()
    {
        var file = Path.Combine(Directory.CreateTempSubdirectory("fastfiles-test-").FullName, "held");
        File.WriteAllBytes(file, []);
        try
        {
            var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read);
            var removed = 0;
            var failure = Record.Exception(() => MeasurementReport.Save(Folder, "result",
                _ => new FileStream(handle, FileAccess.Write),
                output =>
                {
                    var held = ((FileStream)output).SafeFileHandle;
                    return () =>
                    {
                        Assert.False(held.IsClosed);
                        removed++;
                    };
                },
                _ => { }));
            Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString());
            Assert.Equal(1, removed);
            Assert.True(handle.IsClosed);
        }
        finally { Directory.Delete(Path.GetDirectoryName(file)!, true); }
    }

    [Fact]
    public void A_removal_that_fails_does_not_replace_the_failure_of_the_write() =>
        Assert.Throws<NotSupportedException>(() => MeasurementReport.Save(Folder, "result",
            _ => new MemoryStream([], writable: false), _ => () => throw new IOException()));

    private const string Folder = @"C:\Oak\Nest";

    [Theory]
    [InlineData(unchecked((int)0xC0000035))]
    [InlineData(unchecked((int)0x80070050))]
    [InlineData(unchecked((int)0x800700B7))]
    public void An_existing_file_is_never_opened_for_writing(int collision)
    {
        Dictionary<string, MemoryStream> files = [];
        Stream Create(string name)
        {
            if (files.ContainsKey(name)) throw new IOException("occupied", collision);
            return files[name] = new MemoryStream();
        }

        for (var i = 1; i <= 16; i++)
        {
            var name = i == 1 ? "測速結果.txt" : FormattableString.Invariant($"測速結果 ({i}).txt");
            var expected = Path.Combine(Folder, "FastFiles", name);
            Assert.Equal(expected, MeasurementReport.Save(Folder, $"測量 {i}", Create));
        }
        Assert.Null(MeasurementReport.Save(Folder, "extra", Create));
        Assert.Equal(16, files.Count);
        Assert.Equal("測量 1", Encoding.UTF8.GetString(files["測速結果.txt"].ToArray()));
        Assert.Equal("測量 16", Encoding.UTF8.GetString(files["測速結果 (16).txt"].ToArray()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative")]
    [InlineData(@"\\grove\leaf")]
    [InlineData(@"\\?\C:\Oak")]
    [InlineData(@"C:\Oak\..\twig")]
    public void No_fallback_to_an_untrusted_location(string? folder) =>
        Assert.Null(MeasurementReport.Save(folder, "sample", _ => throw new InvalidOperationException()));

    [Theory]
    [InlineData("", 0)]
    [InlineData("文", 22000)]
    [InlineData("a", 65537)]
    public void No_file_for_empty_or_oversized_output(string unit, int count) =>
        Assert.Null(MeasurementReport.Save(Folder, string.Concat(Enumerable.Repeat(unit, count)),
            _ => throw new InvalidOperationException()));

    [Fact]
    public void No_retry_after_an_error_other_than_a_name_collision()
    {
        var calls = 0;
        Assert.Throws<IOException>(() => MeasurementReport.Save(Folder, "result", _ =>
        {
            calls++;
            throw new IOException();
        }));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void A_write_failure_does_not_create_another_file()
    {
        var calls = 0;
        Assert.Throws<NotSupportedException>(() => MeasurementReport.Save(Folder, "result", _ =>
        {
            calls++;
            return new MemoryStream([], writable: false);
        }));
        Assert.Equal(1, calls);
    }
}

using System.Text;
using FastFiles.App;
using Xunit;

namespace FastFiles.Tests;

public sealed class MeasurementModeTests
{
    [Theory]
    [InlineData("--bench")]
    [InlineData("--time-start")]
    [InlineData("--time-start-bare")]
    [InlineData("--drawing")]
    [InlineData("--compare")]
    [InlineData("--check-drop")]
    [InlineData("--check-comparison")]
    [InlineData("--check-zip-contrast")]
    public void The_download_has_no_measurement_commands_even_with_a_pipe(string option)
    {
        foreach (var pipe in (bool[])[false, true])
        {
            Assert.Equal(MeasurementMode.Invalid, Measurement.Parse([option], pipe, "software"));
            Assert.Equal(MeasurementMode.Invalid, Measurement.Parse([option, "result.txt"], pipe, "software"));
            Assert.Equal(MeasurementMode.Invalid, Measurement.Parse([option, "result.txt", "folder"], pipe, "software"));
        }
    }

    [Theory]
    [InlineData("software")]
    [InlineData("graphics")]
    [InlineData("composition")]
    public void A_drawing_child_requires_a_pipe_and_accepts_no_folders_or_file(string drawing)
    {
        Assert.Equal(MeasurementMode.Frames, Measurement.Parse(["--sample-frames"], true, drawing));
        Assert.Equal(MeasurementMode.Invalid, Measurement.Parse(["--sample-frames"], false, drawing));
        Assert.Equal(MeasurementMode.Invalid, Measurement.Parse(["--sample-frames", "result.txt"], true, drawing));
        Assert.Equal(MeasurementMode.Invalid, Measurement.Parse(["--sample-frames", ""], true, drawing));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("software ")]
    public void Only_the_drawing_modes_of_the_parent_are_accepted(string? drawing) =>
        Assert.Equal(MeasurementMode.Invalid, Measurement.Parse(["--sample-frames"], true, drawing));

    [Fact]
    public void Normal_starts_keep_their_folders_even_when_output_is_redirected()
    {
        Assert.Equal(MeasurementMode.None, Measurement.Parse([], true, "software"));
        Assert.Equal(MeasurementMode.None, Measurement.Parse(["left"], false, null));
        Assert.Equal(MeasurementMode.None, Measurement.Parse(["left", "right"], true, "graphics"));
        Assert.Equal(MeasurementMode.None, Measurement.Parse([@".\--bench"], true, "graphics"));
        Assert.Equal(MeasurementMode.Invalid, Measurement.Parse(["--unknown"], true, "graphics"));
    }

    [Fact]
    public async Task Drawing_results_must_be_two_complete_sets_of_numbers()
    {
        using var input = new MemoryStream("0.0 1.0 2.0 3.0 4.0 5.0 6.0 7.0 8.0\n9.0 10.0 11.0"u8.ToArray());
        var numbers = await Measurement.ReadFrames(input, TestContext.Current.CancellationToken);
        Assert.Equal(Enumerable.Range(0, 12).Select(i => (double)i), numbers);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0 1 2 3 4 5 6 7\n8 9 10 11")]
    [InlineData("0 1 2 3 4 5 6 7 8\n9 10")]
    [InlineData("0 1 2 3 4 5 6 7 8\n9 10 11\n")]
    [InlineData("0 1 2 3 4 5 6 7 8\n9 10 NaN")]
    [InlineData("0 1 2 3 4 5 6 7 8\n9 10 Infinity")]
    [InlineData("0 1 2 3 4 5 6 7 8\n9 10 -1")]
    [InlineData("0 1 2 3 4 5 6 7 8\n9 10 1,2")]
    public async Task A_malformed_sample_cannot_enter_the_comparison(string reply)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(reply));
        Assert.Null(await Measurement.ReadFrames(input, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_parent_does_not_buffer_an_unbounded_reply()
    {
        using var input = new MemoryStream(Encoding.ASCII.GetBytes(new string('0', 4096) + " 1 2 3 4 5 6 7 8\n9 10 11"));
        Assert.Null(await Measurement.ReadFrames(input, TestContext.Current.CancellationToken));
        Assert.InRange(input.Position, 1, 513);
    }
}

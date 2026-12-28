using System.Globalization;
using System.Text;

namespace FastFiles.App;

internal enum MeasurementMode
{
    None, Invalid, Frames,
#if FASTFILES_MEASURE
    Bench, Startup, StartupBare, Compare, Drop, ComparisonCheck, ZipContrastCheck,
#endif
}

/// <summary>Measurements never take an output path. Only the drawing child is needed in the download.</summary>
internal static class Measurement
{
    public const string Sample = "--sample-frames";

    public static MeasurementMode Parse(string[] args, bool outputPipe, string? drawing)
    {
        if (args.Length == 0 || !args[0].StartsWith("--", StringComparison.Ordinal)) return MeasurementMode.None;
        if (!outputPipe) return MeasurementMode.Invalid;
        return args switch
        {
            [Sample] when drawing is "software" or "graphics" or "composition" => MeasurementMode.Frames,
#if FASTFILES_MEASURE
            ["--bench", _] or ["--bench", _, _] => MeasurementMode.Bench,
            ["--time-start", _] => MeasurementMode.Startup,
            ["--time-start-bare", _] => MeasurementMode.StartupBare,
            ["--drawing"] => MeasurementMode.Frames,
            ["--compare"] => MeasurementMode.Compare,
            ["--check-drop"] => MeasurementMode.Drop,
            ["--check-comparison"] => MeasurementMode.ComparisonCheck,
            ["--check-zip-contrast"] => MeasurementMode.ZipContrastCheck,
#endif
            _ => MeasurementMode.Invalid,
        };
    }

    /// <summary>Nine start and drawing times, then two more times and the memory size. Read at most one extra byte.</summary>
    public static async Task<double[]?> ReadFrames(Stream input, CancellationToken stop)
    {
        var bytes = new byte[513];
        var size = await input.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, stop);
        if (size == bytes.Length || Encoding.ASCII.GetString(bytes, 0, size).Split('\n') is not [var drawn, var back]
            || drawn.Split(' ') is not { Length: 9 } first || back.Split(' ') is not { Length: 3 } second) return null;
        var numbers = new double[12];
        var i = 0;
        foreach (var word in first.Concat(second))
        {
            if (!double.TryParse(word, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
                || !double.IsFinite(value)) return null;
            numbers[i++] = value;
        }
        return numbers;
    }
}

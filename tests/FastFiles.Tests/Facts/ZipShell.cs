using System.Globalization;
using System.Runtime.Versioning;
using Xunit;

namespace FastFiles.Tests.Facts;

internal static class ExplorerReply
{
    public static string Normalize(string output) => output.Trim().ReplaceLineEndings(" ");

    public static bool NeedsControl(string response) =>
        response is "nothing: no shell folder" or "nothing: no file appeared";

    public static string Status(string response) => response switch
    {
        "nothing: no shell folder" => "shell folder unavailable",
        "nothing: no file appeared" => "no files extracted",
        "partial:" or "partial: enumeration unavailable" => "partial extraction (enumeration unavailable)",
        _ when response.StartsWith("done ", StringComparison.Ordinal) => "done",
        _ when response.StartsWith("partial: ", StringComparison.Ordinal) => "partial extraction",
        _ when response.StartsWith("nothing: after the wait ", StringComparison.Ordinal) => "incomplete archive",
        _ => "unexpected Explorer response",
    };
}

public sealed class ZipShellTests
{
    [Theory]
    [InlineData("partial: \r\n", "partial extraction (enumeration unavailable)", false)]
    [InlineData("partial: enumeration unavailable", "partial extraction (enumeration unavailable)", false)]
    [InlineData("partial: 1 20 2", "partial extraction", false)]
    [InlineData("nothing: no file appeared", "no files extracted", true)]
    [InlineData("nothing: no shell folder", "shell folder unavailable", true)]
    [InlineData("nothing: other", "unexpected Explorer response", false)]
    [InlineData("nothing: no file appeared\r\nextra", "unexpected Explorer response", false)]
    [InlineData("nothing: after the wait the file has 22 bytes", "incomplete archive", false)]
    public void PartialExtractionCannotBeExcusedByTheControl(string output, string status, bool needsControl)
    {
        var response = ExplorerReply.Normalize(output);
        Assert.Equal(status, ExplorerReply.Status(response));
        Assert.Equal(needsControl, ExplorerReply.NeedsControl(response));
    }
}

/// <summary>
/// ZIP files as PowerShell and the Explorer make and unpack them. Paths reach the scripts through the environment only.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ZipShell
{
    // Diagnostic output from an external program may include paths or account names.
    internal static string Failure(Exception error) => error is ProcessOutputTimeoutException
        ? "process exited, output timed out" : $"{error.GetType().Name}, HRESULT 0x{error.HResult:X8}";

    // A test started from PowerShell 7 would hand its module folders to Windows PowerShell.
    private static (string, string) Modules =>
        ("PSModulePath", Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\Modules"));

    /// <summary>The script's time of the command itself in milliseconds, without the start of PowerShell.</summary>
    private static double Timed(int milliseconds, string command, params (string Name, string Value)[] environment) =>
        double.Parse(Run.PowerShellWithin(TestContext.Current.CancellationToken, milliseconds, "$ProgressPreference = 'SilentlyContinue'; " +
            "$watch = [Diagnostics.Stopwatch]::StartNew(); " + command + "; [int]$watch.Elapsed.TotalMilliseconds",
            [.. environment, Modules]).Trim().Split('\n')[^1], CultureInfo.InvariantCulture);

    public static double Compress(string from, string zip, int milliseconds) =>
        Timed(milliseconds, "Compress-Archive -LiteralPath $env:FF_FROM -DestinationPath $env:FF_ZIP",
            ("FF_FROM", from), ("FF_ZIP", zip));

    public static double Expand(string zip, string to, int milliseconds) =>
        Timed(milliseconds, "Expand-Archive -LiteralPath $env:FF_ZIP -DestinationPath $env:FF_TO",
            ("FF_ZIP", zip), ("FF_TO", to));

    // The Explorer copies on its own threads, so the script has to stay until the result is there and stays the same.
    private const string CreateScript = """
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.File]::WriteAllBytes($env:FF_ZIP, [byte[]](@(80, 75, 5, 6) + @(0) * 18))
        $folder = (New-Object -ComObject Shell.Application).NameSpace($env:FF_ZIP)
        if ($null -eq $folder) { 'nothing: no shell folder'; exit 0 }
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $folder.CopyHere($env:FF_ITEM, 1044)
        $length = 22; $since = 0
        while ($watch.ElapsedMilliseconds -lt [int]$env:FF_WAIT) {
            Start-Sleep -Milliseconds 200
            try { $now = ([IO.FileInfo]$env:FF_ZIP).Length } catch { continue }
            if ($now -ne $length) { $length = $now; $since = $watch.ElapsedMilliseconds; continue }
            if ($length -le 22 -or $watch.ElapsedMilliseconds - $since -lt 3000) { continue }
            try {
                $zip = [IO.Compression.ZipFile]::OpenRead($env:FF_ZIP)
                try { $count = @($zip.Entries | Where-Object { $_.FullName -notmatch '[\\/]$' }).Count }
                finally { $zip.Dispose() }
                if ($count -eq [int]$env:FF_COUNT) { "done $since"; exit 0 }
            } catch { }
        }
        "nothing: after the wait the file has $length bytes"
        """;

    private const string ExtractScript = """
        $shell = New-Object -ComObject Shell.Application
        $from = $shell.NameSpace($env:FF_ZIP); $to = $shell.NameSpace($env:FF_TO)
        if ($null -eq $from -or $null -eq $to) { 'nothing: no shell folder'; exit 0 }
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $to.CopyHere($from.Items(), 1044)
        $target = [IO.DirectoryInfo]$env:FF_TO
        $seen = ''; $since = 0
        while ($watch.ElapsedMilliseconds -lt [int]$env:FF_WAIT) {
            Start-Sleep -Milliseconds 200
            try {
                $files = @($target.GetFiles('*', 'AllDirectories'))
                $count = $files.Count
                $folders = $target.GetDirectories('*', 'AllDirectories').Length
                $bytes = [long]0; foreach ($file in $files) { $bytes += $file.Length }
            } catch { $seen = ''; continue }
            if ("$count $bytes $folders" -ne $seen) { $seen = "$count $bytes $folders"; $since = $watch.ElapsedMilliseconds; continue }
            if ($seen -eq "$env:FF_COUNT $env:FF_BYTES $env:FF_FOLDERS" -and $watch.ElapsedMilliseconds - $since -ge 1000) {
                "done $since"; exit 0
            }
        }
        if ($seen -eq '') { 'partial: enumeration unavailable' }
        elseif ($seen -eq '0 0 0') { 'nothing: no file appeared' }
        else { "partial: $seen" }
        """;

    /// <summary>"done milliseconds", or "nothing: why" when the Explorer gave no whole ZIP here.</summary>
    public static string ExplorerCreate(string item, string zip, int files, int wait) =>
        Explorer(CreateScript, wait, ("FF_ITEM", item), ("FF_ZIP", zip), ("FF_COUNT", $"{files}"));

    /// <summary>"done milliseconds", "partial: count bytes folders", "partial: enumeration unavailable", or "nothing: why".</summary>
    public static string ExplorerExtract(string zip, string to, int files, long bytes, int wait, int folders) =>
        Explorer(ExtractScript, wait, ("FF_ZIP", zip), ("FF_TO", to), ("FF_COUNT", $"{files}"), ("FF_BYTES", $"{bytes}"),
            ("FF_FOLDERS", $"{folders}"));

    private static string Explorer(string script, int wait, params (string Name, string Value)[] environment)
    {
        // A failed command or a timeout is not an observation from the Explorer. The callers
        // report the failure without forwarding the command's diagnostics.
        var output = Run.PowerShellWithin(TestContext.Current.CancellationToken, wait + ZipRunBudget.ExplorerOverheadSeconds * 1000, script,
            [.. environment, ("FF_WAIT", $"{wait}"), Modules]);
        return ExplorerReply.Normalize(output);
    }
}

# Two native pads in the separate test executable. No real file names, mouse buttons or clipboard writes.
param([Parameter(Mandatory)][string]$Measure)
$ErrorActionPreference = 'Stop'
if ($env:CI -ne 'true' -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Drop checks require an isolated hosted desktop.'
}
$expected = Join-Path (Split-Path $PSScriptRoot) 'artifacts/measure/FastFiles.Measure.exe'
if ((Resolve-Path -LiteralPath $Measure).Path -ne (Resolve-Path -LiteralPath $expected).Path) {
    throw 'Unexpected drop test executable.'
}
Add-Type -Path "$PSScriptRoot/DropDriver.cs"
$start = [Diagnostics.ProcessStartInfo]::new($Measure)
$start.UseShellExecute = $false
$start.RedirectStandardOutput = $true
$run = $null
$start.ArgumentList.Add('--check-drop')
try {
    $run = [Diagnostics.Process]::Start($start)
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 50
        $run.Refresh()
        if ($run.HasExited -or $clock.Elapsed.TotalSeconds -gt 15) { throw 'No drop test window.' }
    } until ($run.MainWindowHandle -ne [IntPtr]::Zero -and $run.MainWindowTitle -ceq 'FastFiles drop check')
    if (!$run.WaitForInputIdle(5000)) { throw 'Drop test window stayed busy.' }
    $run.Refresh()
    $log = [FastFilesCheck.DropDriver]::Exercise($run.MainWindowHandle, $run.Id)
    # Exactly eleven bytes fit in the pipe. Finish the producer before reading so error cleanup
    # never races a pending read. A twelfth byte, including a newline, is an error.
    if (!$run.WaitForExit(7000) -or $run.ExitCode -ne 0) { throw 'The drop window did not finish.' }
    $pipe = $run.StandardOutput.BaseStream
    $bytes = [byte[]]::new(12)
    $count = 0
    while ($count -lt $bytes.Length) {
        $n = $pipe.Read($bytes, $count, ($bytes.Length - $count))
        if ($n -eq 0) { break }
        $count += $n
    }
    if ($count -ne 11 -or [Text.Encoding]::ASCII.GetString($bytes, 0, 11) -cne 'R2L1R0L0R1!') {
        throw 'The drop visits, file lists, pad lifetime or pane notices failed verification.'
    }
    $log
    'Drop targets passed for move refusal, cancellation, both pads, lists, missing format, late reply, recovery, pad state, pane notices and failed refresh.'
}
finally {
    if ($null -ne $run) {
        try {
            if (!$run.HasExited) { $run.Kill($true); $null = $run.WaitForExit(5000) }
        }
        finally {
            try { $run.StandardOutput.Dispose() }
            finally { $run.Dispose() }
        }
    }
}

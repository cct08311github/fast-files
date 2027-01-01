# Runs the published program on Windows: start-up time, folders on the disk and on a server share of this computer,
# and the menu of Windows, also when its program is ended from outside.
param([Parameter(Mandatory)][string]$Program, [Parameter(Mandatory)][string]$Results, [int]$Starts = 20)
$ErrorActionPreference = 'Stop'
$Program = (Resolve-Path $Program).Path
$menuProgram = Join-Path (Split-Path $Program) 'FastFiles.Shell.exe'
New-Item -ItemType Directory -Force $Results | Out-Null
$Results = (Resolve-Path $Results).Path
$artifacts = Join-Path (Split-Path $PSScriptRoot) 'artifacts'
$work = Join-Path $artifacts ('windows-' + [Guid]::NewGuid().ToString('N'))
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
. "$PSScriptRoot/show-picture.ps1"

# A running one, from this folder or another, would answer plain starts and spoil the times.
if (Get-Process FastFiles -ErrorAction SilentlyContinue) { throw 'End FastFiles completely before this check.' }
# The CI-only state test can clear temporary sessions. They are not among the three files it can restore.
if ($env:GITHUB_ACTIONS -eq 'true' -and $env:CI -ne 'true') { throw 'Hosted checks require CI mode.' }
if ($env:CI -eq 'true') {
    $journalDesktop = $env:GITHUB_ACTIONS -eq 'true' -and $env:RUNNER_ENVIRONMENT -eq 'github-hosted'
    if (!$journalDesktop) { throw 'CI requires a fresh GitHub-hosted desktop for the journal check.' }
    $reports = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'FastFiles'
    if ((Join-Path $env:LOCALAPPDATA 'FastFiles') -ne $reports) { throw 'The test data folders differ.' }
    $resultFile = Join-Path $reports '測速結果.txt'
    if (Test-Path -LiteralPath $reports) {
        if ((Get-Item -LiteralPath $reports -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'The test profile is redirected.'
        }
        if (Get-ChildItem -LiteralPath $reports -Force) {
            throw 'The journal check requires a fresh CI profile without earlier FastFiles data.'
        }
    }
}
# The work folder is removed also when a check fails; the error still ends the script.
trap {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
    break
}

Add-Type -Namespace FastFilesCheck -Name Window -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr window);
[DllImport("user32.dll")] public static extern bool IsIconic(System.IntPtr window);
[DllImport("user32.dll")] public static extern bool IsZoomed(System.IntPtr window);
[DllImport("user32.dll")] public static extern bool ShowWindow(System.IntPtr window, int how);
[DllImport("ntdll.dll")] public static extern int NtSuspendProcess(System.IntPtr process);
[DllImport("ntdll.dll")] public static extern int NtResumeProcess(System.IntPtr process);
[DllImport("advapi32.dll")] public static extern bool GetTokenInformation(System.IntPtr token, int kind, out int value, int size, out int needed);
[DllImport("user32.dll")] public static extern System.IntPtr GetForegroundWindow();
[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr window, out uint process);
[DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern System.IntPtr FindWindowEx(
    System.IntPtr parent, System.IntPtr after, string className, string title);
[DllImport("dwmapi.dll")] public static extern int DwmFlush();
[StructLayout(LayoutKind.Sequential)]
private struct GuiThreadInfo {
    public uint Size, Flags;
    public System.IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
    public int Left, Top, Right, Bottom;
}
[DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
public static uint ForegroundPopupOwner() {
    const uint popupMenuMode = 0x10;
    var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf(typeof(GuiThreadInfo)) };
    if (!GetGUIThreadInfo(0, ref info) || (info.Flags & popupMenuMode) == 0 || info.MenuOwner == System.IntPtr.Zero) return 0;
    uint process;
    var thread = GetWindowThreadProcessId(info.MenuOwner, out process);
    if (thread == 0) return 0;
    // The owner is hidden. Look for the visible popup on its thread.
    var popup = System.IntPtr.Zero;
    while ((popup = FindWindowEx(System.IntPtr.Zero, popup, "#32768", null)) != System.IntPtr.Zero) {
        uint owner;
        if (IsWindowVisible(popup) && GetWindowThreadProcessId(popup, out owner) == thread && owner == process) return process;
    }
    return 0;
}
'@
function Wait-Until([scriptblock]$Done, [string]$Failure, [int]$Tries = 100) {
    for ($i = 0; $i -lt $Tries; $i++) {
        try { if (& $Done) { return } }
        catch {
            # A control can be rebuilt while it is read. Look again; the limit stays the same.
            if ($_.Exception.GetBaseException().GetType().FullName -ne 'System.Windows.Automation.ElementNotAvailableException') { throw }
        }
        Start-Sleep -Milliseconds 200
    }
    throw $Failure
}

# The process whose window is in front.
function Get-FrontProcess {
    [uint32]$owner = 0
    $null = [FastFilesCheck.Window]::GetWindowThreadProcessId([FastFilesCheck.Window]::GetForegroundWindow(), [ref]$owner)
    Get-Process -Id $owner -ErrorAction SilentlyContinue
}

function Save-Screen([string]$Name) {
    # Anywhere but on a disposable desktop the screen is private: an invisible border of a window or a notice over it
    # would be pictured too.
    if ($env:CI -ne 'true') {
        Write-Warning "No picture ${Name}: pictures are taken only where `$env:CI is true."
        return
    }
    $screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $picture = [System.Drawing.Bitmap]::new($screen.Width, $screen.Height)
    try {
        $graphics = [System.Drawing.Graphics]::FromImage($picture)
        try { $graphics.CopyFromScreen($screen.Location, [System.Drawing.Point]::Empty, $screen.Size) }
        finally { $graphics.Dispose() }
        $picture.Save("$Results/$Name.png")
        Show-Picture $Name.ToUpper() $picture
    }
    finally { $picture.Dispose() }
}

# Build only after packaging, outside both the download directory and the uploaded results.
$measureFolder = Join-Path $artifacts 'measure'
$measure = Join-Path $measureFolder 'FastFiles.Measure.exe'
dotnet publish "$PSScriptRoot/../src/FastFiles.App" -c Release -r win-x64 -p:FastFilesMeasure=true -p:RestoreLockedMode=true -o $measureFolder
if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $measure -PathType Leaf)) { throw 'The measurement build failed.' }
Copy-Item -LiteralPath $menuProgram -Destination $measureFolder -Force
'Timings use FastFiles.Measure.exe. The desktop checks use the download.' | Tee-Object "$Results/startup.txt" -Append

function Invoke-PipedMeasurement([string]$Exe, [string]$Mode, [string[]]$Folders, [int]$Seconds, [int]$Expected = 0) {
    $start = [System.Diagnostics.ProcessStartInfo]::new($Exe)
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.StandardOutputEncoding = [Text.UTF8Encoding]::new($false, $true)
    $start.ArgumentList.Add($Mode)
    foreach ($folder in $Folders) { $start.ArgumentList.Add($folder) }
    $run = [System.Diagnostics.Process]::Start($start)
    try {
        $output = $run.StandardOutput
        $buffer = [char[]]::new(65537)
        $read = $output.ReadBlockAsync($buffer, 0, $buffer.Length)
        if (!$run.WaitForExit($Seconds * 1000) -or !$read.Wait(5000)) { throw "$Mode did not finish." }
        if ($run.ExitCode -ne $Expected -or $read.Result -eq $buffer.Length) { throw "$Mode failed or exceeded the output limit." }
        if ($Expected -ne 0) {
            if ($read.Result -ne 0) { throw 'A refused command returned measurement data.' }
            return
        }
        $text = [string]::new($buffer, 0, $read.Result)
        if (!$text -or $text -match '^FAILED') { throw "$Mode did not return a measurement." }
        $text
    }
    finally {
        if (!$run.HasExited) { $run.Kill($true); $null = $run.WaitForExit(5000) }
        $run.StandardOutput.Dispose()
        $run.Dispose()
    }
}

function Invoke-Measurement([string]$Mode, [string]$File, [string[]]$Folders, [int]$Seconds) {
    $text = Invoke-PipedMeasurement $measure $Mode $Folders $Seconds
    if ($Mode -in '--time-start', '--time-start-bare' -and $text -notmatch '\A[0-9]+\z') { throw 'Missing start time.' }
    [IO.File]::WriteAllText($File, $text)
    $text
}

function Assert-DrawingComparison([string]$Text) {
    foreach ($name in '軟體，舊計時', '軟體', '顯示卡', '顯示卡，桌面合成') {
        if ($Text -notmatch "(?m)^  ${name}：啟動 [0-9]+（.+；從背景叫出 [0-9.]+，多數 [0-9.]+；在背景時專用記憶體 [0-9]+ MB") {
            throw 'Missing drawing or memory measurements.'
        }
    }
}

$demo = "$work/demo/專案文件"
foreach ($name in '合約', '會議紀錄', '簡報') { New-Item -ItemType Directory -Force "$demo/$name" | Out-Null }
foreach ($file in @(@('專案計畫書_v3.docx', 2400000), @('預算彙整表.xlsx', 684000), @('供應商報價單.pdf', 1100000), @('系統架構圖.png', 3200000), @('檔案10.txt', 900), @('檔案2.txt', 12))) {
    [IO.File]::WriteAllBytes("$demo/$($file[0])", [byte[]]::new($file[1]))
}
[IO.File]::WriteAllText("$demo/報價單.pdf$(' ' * 80).cmd", "@echo ran> `"$work\ran.txt`"")
New-Item -ItemType Directory -Force "$work/ten", "$work/hundred" | Out-Null
$endings = 'pdf', 'xlsx', 'txt'
foreach ($i in 0..9999) { [IO.File]::Create("$work/ten/會議紀錄_$i.docx").Dispose() }
foreach ($i in 0..99999) { [IO.File]::Create("$work/hundred/專案計畫$i.$($endings[$i % 3])").Dispose() }

# Use the same pipe and drawing mode as the real child. No old output switch works in the download.
$env:FASTFILES_DRAWING = 'software'
$unused = Join-Path $work 'not-a-result.txt'
foreach ($option in '--time-start', '--time-start-bare', '--bench', '--drawing', '--compare', '--check-drop', '--check-comparison', '--check-zip-contrast', '--sample-frames') {
    Invoke-PipedMeasurement $Program $option @($unused) 15 2
    if (Test-Path -LiteralPath $unused) { throw 'The download wrote a caller-specified result file.' }
    if ($option -ne '--sample-frames') { Invoke-PipedMeasurement $Program $option @() 15 2 }
}
foreach ($drawing in 'invalid', $null) {
    $env:FASTFILES_DRAWING = $drawing
    Invoke-PipedMeasurement $Program '--sample-frames' @() 15 2
}
$env:FASTFILES_DRAWING = 'software'
$comparisonCheck = Invoke-PipedMeasurement $measure '--check-comparison' @() 20
if ($comparisonCheck -cne 'CANCELLED') { throw 'The comparison dialog accepted a late result or lost cancellation.' }
'Comparison dialog passed for Esc during a pending read, changed selection, failed refresh and late completion.' |
    Tee-Object "$Results/startup.txt" -Append
$contrastCheck = Invoke-PipedMeasurement $measure '--check-zip-contrast' @() 20
if ($contrastCheck -cne 'CHECKED') { throw 'The ZIP high contrast list or row button check failed.' }
'ZIP list passed for system colours in high contrast code, selection, scrolling, warnings, unavailable entries and changing rows during a press.' |
    Tee-Object "$Results/startup.txt" -Append
$frames = Invoke-Measurement '--drawing' "$Results/drawing.txt" @() 60
if ($frames -notmatch '\A([0-9]+\.[0-9] ){8}[0-9]+\.[0-9]\n([0-9]+\.[0-9] ){2}[0-9]+\.[0-9]\z') {
    throw 'Missing drawing sample.'
}
'The download refused the measurement switches and the drawing child refused a file.' | Tee-Object "$Results/startup.txt" -Append

foreach ($drawing in 'software', 'graphics', 'composition') {
    $env:FASTFILES_DRAWING = $drawing
    $times = foreach ($n in 1..$Starts) { [int](Invoke-Measurement '--time-start' "$Results/start.txt" @("$work/ten") 30) }
    $sorted = @($times | Sort-Object)
    "$drawing drawing, start to first folder over $Starts starts: first $($times[0]) ms, median $($sorted[[int]($Starts / 2) - 1]), 95% $($sorted[[int][Math]::Ceiling($Starts * 0.95) - 1]), highest $($sorted[-1])" |
        Tee-Object "$Results/startup.txt" -Append
}
# What the two drag-and-drop overlays add: pairs on this machine, the order swapped in every other one. No limit.
$env:FASTFILES_DRAWING = 'software'
$pairs = foreach ($n in 0..39) {
    $modes = if ($n % 2) { '--time-start-bare', '--time-start' } else { '--time-start', '--time-start-bare' }
    $time = @{}
    foreach ($mode in $modes) { $time[$mode] = [int](Invoke-Measurement $mode "$Results/start.txt" @("$work/ten") 30) }
    [pscustomobject]@{ With = $time['--time-start']; Bare = $time['--time-start-bare'] }
}
[IO.File]::WriteAllLines("$Results/drop-start.txt", [string[]]@($pairs | ForEach-Object { "$($_.With) $($_.Bare)" }))
$with = @($pairs.With | Sort-Object)
$bare = @($pairs.Bare | Sort-Object)
$added = @($pairs | ForEach-Object { $_.With - $_.Bare } | Sort-Object)
$median = ($added[19] + $added[20]) / 2
$mean = ($added | Measure-Object -Average).Average
"software drawing, drag-and-drop overlays over 40 pairs of starts: with median $($with[19]) ms, 95% $($with[37]); without median $($bare[19]) ms, 95% $($bare[37]); paired difference median $($median.ToString('F1')) ms, mean $($mean.ToString('F1')) ms" |
    Tee-Object "$Results/startup.txt" -Append
$env:FASTFILES_DRAWING = ''
($bench = Invoke-Measurement '--bench' "$Results/bench.txt" @("$work/ten", "$work/hundred") 300)
if ([regex]::Matches($bench, '5 次正常結束').Count -ne 3) { throw 'The start comparison is missing or incomplete.' }
if ($bench -notmatch '從背景叫出視窗到畫好畫面（20 次）') { throw 'The background measurement is missing.' }
foreach ($count in 10000, 100000) {
    if ($bench -notmatch "版本分組，$count 項，[0-9]+ 疊，[0-9]+ 組建議，中間值 [0-9]+\.[0-9]，多數 [0-9]+\.[0-9]，最久 [0-9]+\.[0-9]，程序配置中位數 [1-9][0-9]* 位元組") {
        throw "Missing grouping measurements for $count names in the published program."
    }
}
# Compact rows: in the window of the measurement, everything around the list takes less than 170 units.
if ($bench -notmatch '清單可見列數：(\d+)，列高 17，視窗內部高度 (\d+)') { throw 'The row count is missing.' }
$rows = [int]$Matches[1]; $inside = [int]$Matches[2]
if ($rows -lt [Math]::Floor(($inside - 170) / 17)) { throw "Only $rows rows in a window $inside high." }
"Rows visible in a window $inside high: $rows." | Tee-Object "$Results/startup.txt" -Append
($comparison = Invoke-Measurement '--compare' "$Results/compare.txt" @() 500)
Assert-DrawingComparison $comparison

# Not a real network, but the same way through Windows as one.
$share = "fastfiles$PID"
# Making a share needs raised rights. The automatic checks have them and must not skip it.
$raised = [System.Security.Principal.WindowsPrincipal]::new([System.Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [System.Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $raised -and $env:CI -ne 'true') {
    'Left out, because the rights are not raised: the server share.' | Tee-Object "$Results/startup.txt" -Append
}
else {
    New-SmbShare -Name $share -Path $work -ReadAccess ([System.Security.Principal.WindowsIdentity]::GetCurrent().Name) | Out-Null
    try {
        'Server share on this computer:'
        Invoke-Measurement '--bench' "$Results/bench-share.txt" @("\\localhost\$share\ten") 200
    }
    finally { Remove-SmbShare -Name $share -Force }
}

# The helper rejects the entire request before asking Windows to open anything or show a menu.
function Assert-ShellInputRejected([string]$Mode, [byte[]]$Request, [int]$Expected = 2) {
    $start = [System.Diagnostics.ProcessStartInfo]::new($menuProgram, $Mode)
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $start.RedirectStandardOutput = $true
    $start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    $helper = [System.Diagnostics.Process]::Start($start)
    try {
        if ($Request.Length -gt 0) {
            $helper.StandardInput.BaseStream.Write($Request, 0, $Request.Length)
        }
        $helper.StandardInput.Close()
        if (-not $helper.WaitForExit(20000)) { throw 'The helper did not reject the request in time.' }
        if ($helper.ExitCode -ne $Expected -or $helper.StandardOutput.ReadToEnd().Length -ne 0) {
            throw 'The helper accepted invalid input or failed for another reason.'
        }
    }
    finally {
        if (-not $helper.HasExited) { $helper.Kill(); $helper.WaitForExit() }
        $helper.Dispose()
    }
}
$utf8 = [Text.UTF8Encoding]::new($false, $true)
$ordinary = $demo.Replace('/', '\')
Assert-ShellInputRejected 'open unexpected' ([byte[]]::new(0)) 1
Assert-ShellInputRejected 'menu 300 300' ($utf8.GetBytes("$ordinary`n檔案2.txt`nleaf.`n"))
Assert-ShellInputRejected 'menu 300 300' ($utf8.GetBytes("$ordinary\..`nleaf`n"))
Assert-ShellInputRejected 'menu 300 300' ($utf8.GetBytes("$ordinary`n" + ('a' * 256) + "`n"))
Assert-ShellInputRejected 'menu 300 300' ($utf8.GetBytes("$ordinary`n" + ("a`n" * 100001)))
Assert-ShellInputRejected 'open' ($utf8.GetBytes("$ordinary`nunfinished"))
Assert-ShellInputRejected 'open' ([byte[]]($utf8.GetBytes("$ordinary`nleaf") + @(0xEE, 10)))
'Shell input: malformed requests were refused before dispatch.'

# The menu program alone: how long until the menu can be seen.
$times = foreach ($n in 1..$Starts) {
    $start = [System.Diagnostics.ProcessStartInfo]::new($menuProgram, 'menu 300 300')
    $start.RedirectStandardInput = $start.RedirectStandardOutput = $true
    $start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    $menu = [System.Diagnostics.Process]::Start($start)
    $menu.StandardInput.Write("$ordinary`n檔案2.txt`n檔案10.txt`n")
    $menu.StandardInput.Close()
    $line = $menu.StandardOutput.ReadLineAsync()
    if (-not $line.Wait(20000) -or $line.Result -ne 'shown') { Save-Screen 'menu-failed'; if (-not $menu.HasExited) { $menu.Kill() }; $menu.WaitForExit(); throw "The menu did not open ($($menu.ExitCode))." }
    $watch.ElapsedMilliseconds
    $menu.Kill()
    $menu.WaitForExit()
}
$sorted = @($times | Sort-Object)
"Menu of Windows, start to visible over $Starts times: first $($times[0]) ms, median $($sorted[[int]($Starts / 2) - 1]), 95% $($sorted[[int][Math]::Ceiling($Starts * 0.95) - 1])" | Tee-Object "$Results/startup.txt" -Append

# The whole program with the keyboard. The files must be the same afterwards.
function Get-State { Get-ChildItem $demo -Recurse | ForEach-Object { "$($_.FullName) $($_.Length) $($_.LastWriteTimeUtc.Ticks)" } }
$before = Get-State
$app = Start-Process $Program -PassThru -ArgumentList "`"$demo`"", "`"$work/ten`""
# Keys go to whatever is in front: send them only to the window under test or to its menu program.
function Send-AppKeys([string]$Keys) {
    Wait-Until {
        $front = Get-FrontProcess
        $front -and $front.Id -eq $app.Id -and -not $app.HasExited
    } 'The program under test is not in front; no keys were sent.' 25
    [System.Windows.Forms.SendKeys]::SendWait($Keys)
}
function Open-AppMenu {
    Send-AppKeys '+{F10}'
    # Starting the helper is not enough. Until it shows the Windows menu an exit is a startup failure.
    Wait-Until {
        $front = Get-FrontProcess
        $front -and $front.ProcessName -eq 'FastFiles.Shell' -and $front.Path -eq $menuProgram -and
            [FastFilesCheck.Window]::ForegroundPopupOwner() -eq $front.Id
    } 'The Windows file menu did not come to the foreground.' 40
    $menus = @(Get-Process FastFiles.Shell -ErrorAction SilentlyContinue)
    if ($menus.Count -ne 1) { throw 'The menu program is not running alone.' }
    $child = $menus[0]
    $null = $child.Handle
    $parent = Get-CimInstance -ClassName Win32_Process -Property ParentProcessId -Filter "ProcessId = $($child.Id)"
    if ($child.HasExited -or $child.Path -ne $menuProgram -or $parent.ParentProcessId -ne $app.Id -or $app.HasExited) {
        throw 'The menu process does not belong to this test window.'
    }
    return $child
}
function Assert-AppMenu($Menu) {
    $front = Get-FrontProcess
    if ($app.HasExited -or $Menu.HasExited -or -not $front -or $front.Id -ne $Menu.Id -or
        [FastFilesCheck.Window]::ForegroundPopupOwner() -ne $Menu.Id) {
        throw 'The file menu lost the foreground.'
    }
}
try {
    $null = $app.Handle
    Start-Sleep -Seconds 3
    Send-AppKeys '{DOWN}{DOWN}{DOWN}'
    Save-Screen 'window'
    $child = Open-AppMenu
    Assert-AppMenu $child
    if ([FastFilesCheck.Window]::DwmFlush() -ne 0) { throw 'Could not wait for the Windows menu to be drawn.' }
    Assert-AppMenu $child
    Save-Screen 'menu'
    # Inspect only newly written reports on the isolated CI account, never send reports to the results folder.
    if ($env:CI -eq 'true') {
        $candidates = @(1..64 | ForEach-Object { Join-Path $reports ('error-{0:D3}.log' -f $_) } |
            Where-Object { -not (Test-Path -LiteralPath $_) })
        if (-not $candidates.Count) { throw 'The test profile has no free diagnostic slot.' }
    }
    Assert-AppMenu $child
    $child.Kill()
    if (-not $child.WaitForExit(5000)) { throw 'The menu program did not end.' }
    Start-Sleep -Seconds 1
    if ($app.HasExited -or -not $app.Responding) { throw 'The window did not survive the end of the menu program.' }
    Save-Screen 'menu-ended'
    if ($env:CI -eq 'true') {
        # The menu subprocess was terminated. The window must identify the stage without recording its input.
        $confirmed = $false
        for ($wait = 0; $wait -lt 50 -and -not $confirmed; $wait++) {
            foreach ($path in $candidates) {
                if (-not [IO.File]::Exists($path)) { continue }
                $report = [IO.FileInfo]::new($path)
                if (($report.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $report.Length -gt 1024) {
                    throw 'Unexpected diagnostic file type or size.'
                }
                if ($report.Length -eq 0) { continue }
                try {
                    $inputFile = [IO.File]::OpenRead($path)
                    try {
                        $buffer = [byte[]]::new(1025)
                        $size = 0
                        while ($size -lt $buffer.Length) {
                            $count = $inputFile.Read($buffer, $size, $buffer.Length - $size)
                            if ($count -eq 0) { break }
                            $size += $count
                        }
                        if ($size -gt 1024) { throw 'Diagnostic exceeds the file limit.' }
                        $text = [Text.Encoding]::ASCII.GetString($buffer, 0, $size)
                    }
                    finally { $inputFile.Dispose() }
                }
                catch [System.IO.IOException] { continue } # Still being written. The final timeout is a failure.
                if ($text -notmatch ' kind=error stage=MenuExit\n') { continue }
                if ($text -notmatch '\Autc=[0-9T:.\-]+Z version=\d+(\.\d+){3} kind=error stage=MenuExit\ncode=(none|0x[0-9A-F]{8}) exception=[A-Za-z0-9]+ hresult=(none|0x[0-9A-F]{8}) reportLine=[1-9][0-9]*\n(at=FastFiles\.[A-Za-z0-9_.+<>]+\n){0,4}\z') {
                    throw 'Unexpected diagnostic fields.'
                }
                $confirmed = $true
                break
            }
            if (-not $confirmed) { Start-Sleep -Milliseconds 100 }
        }
        if (-not $confirmed) { throw 'No diagnostic for the unexpected menu exit.' }
        'Diagnostics: the packaged program recorded the menu exit with bounded fields.' | Tee-Object "$Results/startup.txt" -Append
    }
    $second = Open-AppMenu
    # The first command can only be "open", which must not be carried out.
    Assert-AppMenu $second
    [System.Windows.Forms.SendKeys]::SendWait('{DOWN}{ENTER}')
    Start-Sleep -Seconds 1
    Save-Screen 'menu-chosen'
    # The window says what was chosen and that it was not carried out.
    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
    Wait-Until {
        $app.Refresh()
        # For a moment the program may have no main window.
        if ($app.MainWindowHandle -eq 0) { return $false }
        $view = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
        $match = [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'PaneNotice')
        foreach ($note in $view.FindAll([System.Windows.Automation.TreeScope]::Descendants, $match)) {
            if ($note.Current.Name.Contains('你選了「') -and $note.Current.Name.Contains('不會執行')) { return $true }
        }
        $false
    } 'The window did not say that the chosen menu command was not carried out.'
    Send-AppKeys '{ESC}1'
    Start-Sleep -Milliseconds 500
    Save-Screen 'filtered'
    # A program that is dressed up as a document says so first, and runs only when Enter is pressed again.
    Send-AppKeys '{ESC}cmd{ENTER}'
    Start-Sleep -Seconds 2
    Save-Screen 'program'
    if (Test-Path "$work/ran.txt") { throw 'A program ran without a question.' }
    Send-AppKeys '{ENTER}'
    for ($i = 0; $i -lt 20 -and -not (Test-Path "$work/ran.txt"); $i++) { Start-Sleep -Milliseconds 500 }
    if (-not (Test-Path "$work/ran.txt")) { Save-Screen 'program-failed'; throw 'Opening a file did not work.' }
    'Programs ask first, and opening works.' | Tee-Object "$Results/startup.txt" -Append
    $memory = [Math]::Round((Get-Process -Id $app.Id).PrivateMemorySize64 / 1MB)
    "Memory in use: $memory MB" | Tee-Object "$Results/startup.txt" -Append
    $app.CloseMainWindow() | Out-Null
    if (-not $app.WaitForExit(5000)) { throw 'The window did not close.' }
}
finally {
    if (-not $app.HasExited) { $app.Kill(); $null = $app.WaitForExit(5000) }
}
if (Compare-Object $before (Get-State)) { throw 'Files were changed.' }

# Staying in the background. Needs a computer without a running FastFiles, which a plain start would call instead.
function Get-Running { @(Get-Process FastFiles -ErrorAction SilentlyContinue | Where-Object Path -EQ $Program) }
$started = [System.Collections.Generic.List[System.Diagnostics.Process]]::new()
function Start-App([string[]]$Arguments) {
    $run = if ($Arguments) { Start-Process $Program -PassThru -ArgumentList $Arguments } else { Start-Process $Program -PassThru }
    $null = $run.Handle
    $started.Add($run)
    $run
}
function Get-Window($Run) {
    Wait-Until { $Run.Refresh(); $Run.MainWindowHandle -ne 0 } 'No window appeared.' 200
    $handle = $Run.MainWindowHandle
    # The hot key, the icon and the listening come after the first picture.
    Start-Sleep -Seconds 3
    $handle
}
function Close-Window($Run) {
    $Run.Refresh()
    if (-not $Run.CloseMainWindow()) { throw 'The window could not be asked to close.' }
}
# What follows changes the settings, the remembered screen and the clipboard of whoever runs it. Only a computer of the
# automatic checks may lose those, so anywhere else it is left out.
if ($env:CI -ne 'true') {
    'Left out, because $env:CI is not true: remembered tabs, the clipboard and staying in the background.' | Tee-Object "$Results/startup.txt" -Append
}
else {
    $settings = Join-Path $env:LOCALAPPDATA 'FastFiles/settings.txt'
    $state = Join-Path $env:LOCALAPPDATA 'FastFiles/state.txt'
    # Everything a plain start reads or writes is put back afterwards.
    $saved = @{}
    foreach ($file in $settings, $state, "$state.bak") { $saved[$file] = if (Test-Path $file) { , [IO.File]::ReadAllBytes($file) } else { $null } }
    try {
        New-Item -ItemType Directory -Force (Split-Path $settings) | Out-Null
        Remove-Item $settings -ErrorAction SilentlyContinue

        # A program with raised rights does not stay in the background, so these checks need a runner without them.
        # 18 = TokenElevationType; 1 = default, 2 = full (raised through UAC), 3 = limited.
        $identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
        $type = 0; $needed = 0
        if (-not [FastFilesCheck.Window]::GetTokenInformation($identity.Token, 18, [ref]$type, 4, [ref]$needed)) { throw 'Windows did not tell the elevation type of this runner.' }
        "Elevation type of this runner: $type (1 default, 2 full, 3 limited)." | Tee-Object "$Results/startup.txt" -Append
        if ($type -eq 2) { throw 'This check runs with rights raised through UAC (TokenElevationTypeFull), so staying in the background cannot be checked. Run it without "Run as administrator".' }

        # Tabs come back at a plain start, and a tab on a server that does not answer holds nothing up.
        # 192.0.2.1 is an address kept for examples, so nothing answers there.
        function Set-State([string[]]$Lines) { [IO.File]::WriteAllText($state, ((@('fastfiles-state=1') + $Lines) -join "`n") + "`n", [Text.UTF8Encoding]::new($false)) }
        function Wait-Title($Run, [string]$Part, [string]$Failure) { Wait-Until { $Run.Refresh(); $Run.MainWindowTitle.EndsWith($Part) } $Failure }
        Set-Content $settings "background=off`nhotkey=off`ntold=yes"
        $folder = $demo -replace '/', '\'
        Set-State @("left.tab=date,desc,locked,$folder\合約", "left.tab=date,desc,free,$folder", "left.tab=date,desc,free,$folder\簡報", 'left.active=1', "right.tab=name,asc,free,$folder\會議紀錄")
        $tabs = Start-App
        $null = Get-Window $tabs
        Wait-Title $tabs '專案文件' 'The current tab of the last run was not shown.'
        Save-Screen 'tabs'
        [System.Windows.Forms.SendKeys]::SendWait('^{TAB}')
        Wait-Title $tabs '簡報' 'The next tab was not there.'
        Close-Window $tabs
        if (-not $tabs.WaitForExit(5000)) { throw 'The window with tabs did not close.' }
        $kept = @(Get-Content $state -Encoding utf8)
        if (@($kept -like 'left.tab=*').Count -ne 3 -or $kept -notcontains 'left.active=2') { throw 'The tabs were not kept.' }

        # Measuring neither reads nor writes the tabs.
        $before = (Get-FileHash $state).Hash
        $null = Invoke-Measurement '--time-start' "$Results/start.txt" @("$work/ten") 30
        $env:FASTFILES_DRAWING = 'software'
        $sample = Invoke-PipedMeasurement $Program '--sample-frames' @() 60
        $env:FASTFILES_DRAWING = ''
        if ($sample -notmatch '\A([0-9]+\.[0-9] ){8}[0-9]+\.[0-9]\n([0-9]+\.[0-9] ){2}[0-9]+\.[0-9]\z') {
            throw 'The download drawing child did not return a complete sample.'
        }
        if ((Get-FileHash $state).Hash -ne $before) { throw 'A measurement changed the remembered tabs.' }

        $dead = '\\192.0.2.1\share'
        Set-State @("left.tab=date,desc,free,$folder", "left.tab=date,desc,free,$dead\a", 'left.active=0', "right.tab=date,desc,free,$dead\b")
        $watch = [System.Diagnostics.Stopwatch]::StartNew()
        $held = Start-App
        Wait-Title $held '專案文件' 'With a dead server remembered, the window did not appear.'
        $took = $watch.ElapsedMilliseconds
        Start-Sleep -Seconds 2
        Save-Screen 'dead-server'
        if (-not $held.Responding) { throw 'A dead server made the window stop responding.' }
        if ($took -gt 8000) { throw "A dead server held up the start: $took ms." }
        "Start with a remembered dead server: $took ms to the folder of the active tab." | Tee-Object "$Results/startup.txt" -Append
        Close-Window $held
        if (-not $held.WaitForExit(5000)) { $held.Kill(); $null = $held.WaitForExit(5000) }

        # Marks that a filter hides are not what a command is about: copying names shows what is chosen.
        Set-State @("left.tab=name,asc,free,$folder", "right.tab=name,asc,free,$folder")
        $marks = Start-App
        $null = Get-Window $marks
        [System.Windows.Forms.SendKeys]::SendWait('^a')
        [System.Windows.Forms.SendKeys]::SendWait('txt')
        Start-Sleep -Milliseconds 500
        [System.Windows.Forms.Clipboard]::Clear()
        [System.Windows.Forms.SendKeys]::SendWait('^+c')
        Start-Sleep -Seconds 1
        # Only counts are ever said: what is on a clipboard is nobody's business.
        $copied = @((Get-Clipboard) | Where-Object { $_ })
        $others = @($copied -notlike '*.txt').Count
        if ($copied.Count -ne 2 -or $others) { Save-Screen 'hidden-marks'; throw "Marks hidden by the filter were chosen: $($copied.Count) lines, $others of them not .txt." }
        [System.Windows.Forms.SendKeys]::SendWait('zzz')
        Set-Clipboard 'unchanged'
        [System.Windows.Forms.SendKeys]::SendWait('^+c')
        Start-Sleep -Seconds 1
        if ((Get-Clipboard) -ne 'unchanged') { Save-Screen 'hidden-marks'; throw 'With every mark hidden, something was still copied.' }
        'Marks hidden by a filter are not chosen.' | Tee-Object "$Results/startup.txt" -Append
        Close-Window $marks
        if (-not $marks.WaitForExit(5000)) { throw 'The window with marks did not close.' }

        & "$PSScriptRoot/check-command-box.ps1" -Work $work -Results $Results

        # Only the hosted disposable desktop, after the input helpers and the synthetic profile are ready.
        & "$PSScriptRoot/check-journal.ps1" -Work $work -Results $Results
        & "$PSScriptRoot/check-file-clipboard.ps1" -Work $work -Results $Results
        & "$PSScriptRoot/check-file-operations.ps1" -Work $work -Results $Results
        # Keep the OLE source in its own process even if a provider stops pumping messages.
        $probe = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'))
        $probe.UseShellExecute = $false
        foreach ($argument in '-NoLogo', '-NoProfile', '-NonInteractive', '-File', "$PSScriptRoot/check-drop.ps1", '-Measure', $measure) {
            $probe.ArgumentList.Add($argument)
        }
        $driver = [Diagnostics.Process]::Start($probe)
        try {
            if (!$driver.WaitForExit(90000)) {
                $driver.Kill($true)
                $null = $driver.WaitForExit(5000)
                throw 'The isolated drop check timed out.'
            }
            if ($driver.ExitCode -ne 0) { throw 'The isolated drop check failed.' }
        }
        finally { $driver.Dispose() }
        # The same for a drop onto the packaged program itself.
        $probe = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'))
        $probe.UseShellExecute = $false
        foreach ($argument in '-NoLogo', '-NoProfile', '-NonInteractive', '-File', "$PSScriptRoot/check-drop-copy.ps1",
            '-Program', $Program, '-Work', $work, '-Results', $Results) {
            $probe.ArgumentList.Add($argument)
        }
        $driver = [Diagnostics.Process]::Start($probe)
        try {
            if (!$driver.WaitForExit(90000)) {
                $driver.Kill($true)
                $null = $driver.WaitForExit(5000)
                throw 'The isolated drop copy check timed out.'
            }
            if ($driver.ExitCode -ne 0) { throw 'The isolated drop copy check failed.' }
        }
        finally { $driver.Dispose() }

        # Ctrl+K must use the download alone. Do not replace any earlier result or upload the contents.
        if (Test-Path -LiteralPath $resultFile) { throw 'The CI measurement needs a fresh result file.' }
        $ten = Join-Path $work 'ten'
        $timed = Start-App ('"{0}" "{0}"' -f $ten)
        $window = Get-Window $timed
        Wait-Title $timed $ten 'The measurement did not start in the synthetic folder.'
        Set-Clipboard '測量這個資料夾'
        foreach ($keys in '^k', '^v') {
            if (![FastFilesCheck.Input]::InFront($timed.Id)) { throw 'The measurement window lost focus.' }
            [System.Windows.Forms.SendKeys]::SendWait($keys)
            Start-Sleep -Milliseconds 400
        }
        Wait-Until { [FastFilesCheck.Input]::ShowsResult($window, $timed.Id) } 'The measurement command did not appear.'
        [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
        Wait-Until {
            if ($timed.HasExited) { throw 'The measurement window exited early.' }
            $front = [FastFilesCheck.Input]::Front($timed.Id)
            $front -ne [IntPtr]::Zero -and $front -ne $window -and [IO.File]::Exists($resultFile)
        } 'The measurement result window did not appear.' 1800
        $file = Get-Item -LiteralPath $resultFile -Force
        if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $file.Length -gt 65536) { throw 'Unexpected measurement result file.' }
        $summary = [IO.File]::ReadAllText($resultFile)
        if ($summary -notmatch '版本分組，10000 項' -or [regex]::Matches($summary, '5 次正常結束').Count -ne 3 -or
            $summary -match [regex]::Escape($work) -or $summary -match [regex]::Escape($work.Replace('\', '/')) -or
            $summary -match [regex]::Escape($env:USERPROFILE) -or $summary -match '會議紀錄_') {
            throw 'Unexpected Ctrl+K measurement results.'
        }
        Assert-DrawingComparison $summary
        $front = [FastFilesCheck.Input]::Front($timed.Id)
        if ($front -eq [IntPtr]::Zero -or $front -eq $window) { throw 'The report lost focus.' }
        [System.Windows.Forms.SendKeys]::SendWait('%{F4}')
        Wait-Until { [FastFilesCheck.Input]::Front($timed.Id) -eq $window } 'The report did not close.'
        Close-Window $timed
        if (!$timed.WaitForExit(5000)) { throw 'The measurement window did not close.' }
        Remove-Item -LiteralPath $resultFile
        'Ctrl+K measured synthetic files, drawing modes and starts with the download.' | Tee-Object "$Results/startup.txt" -Append

        # Turned off, a start removes what was kept, the backup too, and writes nothing new.
        Set-State @("left.tab=name,asc,free,$folder", "right.tab=name,asc,free,$folder")
        Copy-Item $state "$state.bak" -Force
        Set-Content $settings "background=off`nhotkey=off`ntold=yes`nremember=off"
        $forget = Start-App
        $null = Get-Window $forget
        if (Test-Path $state) { throw 'With remembering off, the state file was not removed.' }
        if (Test-Path "$state.bak") { throw 'With remembering off, the backup of the state file was not removed.' }
        Close-Window $forget
        if (-not $forget.WaitForExit(5000)) { throw 'The window did not close.' }
        if (Test-Path $state) { throw 'With remembering off, the state file was written.' }
        if (Test-Path "$state.bak") { throw 'With remembering off, the backup of the state file was written.' }
        Remove-Item $settings

        $first = Start-App
        $window = Get-Window $first
        Close-Window $first
        Wait-Until { -not [FastFilesCheck.Window]::IsWindowVisible($window) } 'Closing did not hide the window.'
        Start-Sleep -Seconds 2
        if ($first.HasExited) { throw 'Closing ended the program.' }
        Save-Screen 'background'
        if ((Get-Content $settings -Raw) -notmatch 'told=yes') { throw 'The first hiding was not remembered.' }
        $first.Refresh()
        $used = $first.TotalProcessorTime
        Start-Sleep -Seconds 5
        $first.Refresh()
        $busy = [Math]::Round(($first.TotalProcessorTime - $used).TotalMilliseconds)
        "In the background: $busy ms of processor time in 5 s, $([Math]::Round($first.PrivateMemorySize64 / 1MB)) MB" |
            Tee-Object "$Results/startup.txt" -Append
        # An idle program uses next to nothing; this is a tenth of one core.
        if ($busy -gt 500) { throw 'The hidden program keeps the processor busy.' }

        $watch = [System.Diagnostics.Stopwatch]::StartNew()
        $second = Start-App
        if (-not $second.WaitForExit(15000) -or $second.ExitCode -ne 0) { throw 'A second start did not hand over and exit with 0.' }
        "A second start ended after $($watch.ElapsedMilliseconds) ms." | Tee-Object "$Results/startup.txt" -Append
        Wait-Until { [FastFilesCheck.Window]::IsWindowVisible($window) } 'A second start did not show the window.'
        $running = @(Get-Running)
        if ($running.Count -ne 1 -or $running[0].Id -ne $first.Id) { throw 'There is not exactly one program.' }

        # A start with a folder has a program of its own, which ends when it is closed.
        $other = Start-App "`"$demo`""
        $null = Get-Window $other
        Close-Window $other
        if (-not $other.WaitForExit(5000)) { throw 'A window with a folder did not end.' }

        Close-Window $first
        Wait-Until { -not [FastFilesCheck.Window]::IsWindowVisible($window) } 'Closing again did not hide the window.'
        [System.Windows.Forms.SendKeys]::SendWait('^% ')
        Wait-Until { [FastFilesCheck.Window]::IsWindowVisible($window) } 'The hot key did not show the window.'
        Save-Screen 'back'

        # Maximized, then minimized, then closed: it comes back maximized. 3 = maximize, 6 = minimize.
        $null = [FastFilesCheck.Window]::ShowWindow($window, 3)
        Wait-Until { [FastFilesCheck.Window]::IsZoomed($window) } 'The window was not maximized.'
        Start-Sleep -Seconds 1
        $null = [FastFilesCheck.Window]::ShowWindow($window, 6)
        Wait-Until { [FastFilesCheck.Window]::IsIconic($window) } 'The window was not minimized.'
        Start-Sleep -Seconds 1
        Close-Window $first
        Wait-Until { -not [FastFilesCheck.Window]::IsWindowVisible($window) } 'Closing a minimized window did not hide it.'
        $second = Start-App
        if (-not $second.WaitForExit(15000) -or $second.ExitCode -ne 0) { throw 'A start after minimizing did not hand over.' }
        Wait-Until { [FastFilesCheck.Window]::IsWindowVisible($window) -and -not [FastFilesCheck.Window]::IsIconic($window) -and [FastFilesCheck.Window]::IsZoomed($window) } 'The window did not come back maximized.'

        # A first program that hangs must not make later starts end without a window.
        Close-Window $first
        Wait-Until { -not [FastFilesCheck.Window]::IsWindowVisible($window) } 'Closing before the hang did not hide the window.'
        if ([FastFilesCheck.Window]::NtSuspendProcess($first.Handle) -ne 0) { throw 'The program could not be suspended.' }
        try {
            $own = Start-App
            $null = Get-Window $own
            if ($own.HasExited) { throw 'A start beside a hung program ended.' }
            Close-Window $own
            if (-not $own.WaitForExit(5000)) { throw 'The window beside a hung program did not end.' }
        }
        finally { $null = [FastFilesCheck.Window]::NtResumeProcess($first.Handle) }
        Start-Sleep -Seconds 1
        $second = Start-App
        if (-not $second.WaitForExit(15000) -or $second.ExitCode -ne 0) { throw 'After the hang a start did not hand over.' }
        $first.Kill()
        $first.WaitForExit()

        Set-Content $settings "background=off`nhotkey=off`ntold=yes"
        $off = Start-App
        $null = Get-Window $off
        Close-Window $off
        if (-not $off.WaitForExit(5000)) { throw 'With the setting off, closing did not end the program.' }
        # Another kind of object with the name of the channel: the program runs on its own and ends when it is closed.
        $sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        Remove-Item $settings
        $taken = [System.Threading.Mutex]::new($false, "Local\FastFiles.Show.$sid")
        try {
            $alone = Start-App
            $null = Get-Window $alone
            Close-Window $alone
            if (-not $alone.WaitForExit(5000)) { throw 'With the name taken, closing did not end the program.' }
        }
        finally { $taken.Dispose() }
        'Staying in the background works.' | Tee-Object "$Results/startup.txt" -Append
    }
    finally {
        foreach ($run in $started) { if (-not $run.HasExited) { $run.Kill(); $null = $run.WaitForExit(5000) } }
        # One file that cannot be put back must not keep the others from it.
        foreach ($file in $saved.Keys) {
            try {
                if ($null -ne $saved[$file]) { [IO.File]::WriteAllBytes($file, $saved[$file]) }
                elseif (Test-Path $file) { Remove-Item $file }
            }
            catch { Write-Warning "Not put back: $file. $($_.Exception.Message)" }
        }
    }
}
Remove-Item $work -Recurse -Force

# Runs the published program on Windows: start-up time, folders on the disk and on a server share of this computer,
# and the menu of Windows, also when its program is ended from outside.
param([Parameter(Mandatory)][string]$Program, [Parameter(Mandatory)][string]$Results, [int]$Starts = 20)
$ErrorActionPreference = 'Stop'
$Program = (Resolve-Path $Program).Path
$menuProgram = Join-Path (Split-Path $Program) 'FastFiles.Shell.exe'
New-Item -ItemType Directory -Force $Results | Out-Null
$Results = (Resolve-Path $Results).Path
$work = Join-Path ([IO.Path]::GetTempPath()) "fastfiles-$PID"
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
. "$PSScriptRoot/show-picture.ps1"

function Save-Screen([string]$Name) {
    $screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $picture = [System.Drawing.Bitmap]::new($screen.Width, $screen.Height)
    [System.Drawing.Graphics]::FromImage($picture).CopyFromScreen($screen.Location, [System.Drawing.Point]::Empty, $screen.Size)
    $picture.Save("$Results/$Name.png")
    Show-Picture $Name.ToUpper() $picture
}

function Invoke-Program([string]$Mode, [string]$File, [string[]]$Folders, [int]$Seconds) {
    Remove-Item $File -ErrorAction SilentlyContinue
    $run = Start-Process $Program -PassThru -ArgumentList (@($Mode, "`"$File`"") + @($Folders | Where-Object { $_ } | ForEach-Object { "`"$_`"" }))
    if (-not $run.WaitForExit($Seconds * 1000)) { $run.Kill(); throw "$Mode did not finish." }
    $text = Get-Content $File -Raw -Encoding utf8
    if ($text -match '^FAILED') { throw $text }
    $text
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

foreach ($drawing in 'software', 'graphics', 'composition') {
    $env:FASTFILES_DRAWING = $drawing
    $times = foreach ($n in 1..$Starts) { [int](Invoke-Program '--time-start' "$Results/start.txt" @("$work/ten") 30) }
    $sorted = @($times | Sort-Object)
    "$drawing drawing, start to first folder over $Starts starts: first $($times[0]) ms, median $($sorted[[int]($Starts / 2) - 1]), 95% $($sorted[[int][Math]::Ceiling($Starts * 0.95) - 1]), highest $($sorted[-1])" |
        Tee-Object "$Results/startup.txt" -Append
}
$env:FASTFILES_DRAWING = ''
($bench = Invoke-Program '--bench' "$Results/bench.txt" @("$work/ten", "$work/hundred") 300)
if ([regex]::Matches($bench, '5 次正常結束').Count -ne 3) { throw 'The start comparison is missing or incomplete.' }
Invoke-Program '--compare' "$Results/compare.txt" @() 500

# Not a real network, but the same way through Windows as one.
$share = "fastfiles$PID"
New-SmbShare -Name $share -Path $work -ReadAccess ([System.Security.Principal.WindowsIdentity]::GetCurrent().Name) | Out-Null
try {
    'Server share on this computer:'
    Invoke-Program '--bench' "$Results/bench-share.txt" @("\\localhost\$share\ten") 200
}
finally { Remove-SmbShare -Name $share -Force }

# The menu program alone: how long until the menu can be seen.
$times = foreach ($n in 1..$Starts) {
    $start = [System.Diagnostics.ProcessStartInfo]::new($menuProgram, 'menu 300 300')
    $start.RedirectStandardInput = $start.RedirectStandardOutput = $true
    $start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    $menu = [System.Diagnostics.Process]::Start($start)
    $menu.StandardInput.Write("$($demo -replace '/', '\')`n檔案2.txt`n檔案10.txt`n")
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
Start-Sleep -Seconds 3
[System.Windows.Forms.SendKeys]::SendWait('{DOWN}{DOWN}{DOWN}')
Save-Screen 'window'
[System.Windows.Forms.SendKeys]::SendWait('+{F10}')
Start-Sleep -Seconds 3
Save-Screen 'menu'
$menus = @(Get-Process FastFiles.Shell -ErrorAction SilentlyContinue)
if ($menus.Count -ne 1) { $app.Kill(); throw 'The menu program is not running.' }
$menus[0].Kill()
Start-Sleep -Seconds 1
if ($app.HasExited -or -not $app.Responding) { throw 'The window did not survive the end of the menu program.' }
Save-Screen 'menu-ended'
[System.Windows.Forms.SendKeys]::SendWait('+{F10}')
Start-Sleep -Seconds 2
# The first command can only be "open", which must not be carried out.
[System.Windows.Forms.SendKeys]::SendWait('{DOWN}{ENTER}')
Start-Sleep -Seconds 1
Save-Screen 'menu-chosen'
[System.Windows.Forms.SendKeys]::SendWait('{ESC}1')
Start-Sleep -Milliseconds 500
Save-Screen 'filtered'
# A program that is dressed up as a document says so first, and runs only when Enter is pressed again.
[System.Windows.Forms.SendKeys]::SendWait('{ESC}cmd{ENTER}')
Start-Sleep -Seconds 2
Save-Screen 'program'
if (Test-Path "$work/ran.txt") { throw 'A program ran without a question.' }
[System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
for ($i = 0; $i -lt 20 -and -not (Test-Path "$work/ran.txt"); $i++) { Start-Sleep -Milliseconds 500 }
if (-not (Test-Path "$work/ran.txt")) { Save-Screen 'program-failed'; throw 'Opening a file did not work.' }
'Programs ask first, and opening works.' | Tee-Object "$Results/startup.txt" -Append
$memory = [Math]::Round((Get-Process -Id $app.Id).PrivateMemorySize64 / 1MB)
"Memory in use: $memory MB" | Tee-Object "$Results/startup.txt" -Append
$app.CloseMainWindow() | Out-Null
if (-not $app.WaitForExit(5000)) { $app.Kill(); throw 'The window did not close.' }
if (Compare-Object $before (Get-State)) { throw 'Files were changed.' }
Remove-Item $work -Recurse -Force

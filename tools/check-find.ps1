# Child of the hosted file operations check, after check-folder-comparison.ps1. Reuse its guarded input and dialog helpers.
using namespace System.Windows.Automation
param([Parameter(Mandatory)][string]$Work, [Parameter(Mandatory)][string]$Results)
$ErrorActionPreference = 'Stop'
$artifacts = Join-Path (Split-Path $PSScriptRoot) 'artifacts'
$package = Join-Path $artifacts 'FastFiles'
if (!$IsWindows -or !$journalDesktop -or $env:CI -ne 'true' -or $env:GITHUB_ACTIONS -ne 'true' -or
    $env:RUNNER_OS -ne 'Windows' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $env:GITHUB_WORKSPACE -ne (Split-Path $PSScriptRoot) -or
    $MyInvocation.ScriptName -ne (Join-Path $PSScriptRoot 'check-file-operations.ps1') -or
    (Split-Path $Work) -ne $artifacts -or (Split-Path $Work -Leaf) -cnotmatch '^windows-[0-9a-f]{32}$' -or
    $Results -ne (Join-Path $artifacts 'results') -or $Program -ne (Join-Path $package 'FastFiles.exe') -or
    !$app.HasExited -or $app.ExitCode -ne 0 -or (Get-Running)) {
    throw 'The find check requires the preceding file checks on a fresh hosted Windows desktop.'
}
$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($Work))
if ($drive.DriveType -ne [IO.DriveType]::Fixed -or $drive.DriveFormat -ne 'NTFS') { throw 'Expected local NTFS.' }
$log = Join-Path $Results 'startup.txt'
foreach ($path in $env:GITHUB_WORKSPACE, $artifacts, $Work, $Results, $log, $package, $Program) {
    Assert-PlainPath $path
}

function New-Bytes([string]$Path, [byte[]]$Bytes) {
    $output = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $output.Write($Bytes, 0, $Bytes.Length) }
    finally { $output.Dispose() }
}

function Assert-FindFiles {
    foreach ($path in $Work, $folder, $sub, $side) { Assert-PlainPath $path }
    if (@(Get-ChildItem -LiteralPath $side -Force).Count) { throw 'The other folder is not empty.' }
    if (@(Get-ChildItem -LiteralPath $folder -Force -Recurse).Count -ne $contents.Count + 1) {
        throw 'Unexpected number of files or leftover temporary item.'
    }
    foreach ($path in $contents.Keys) {
        Assert-PlainPath $path
        if ([Convert]::ToHexString([IO.File]::ReadAllBytes($path)) -cne $contents[$path]) { throw 'A searched file changed.' }
        if ((Get-FileFacts $path) -cne $facts[$path]) { throw 'The times, attributes or streams of a searched file changed.' }
    }
}

function Set-Box($Dialog, [string]$Id, [string]$Text) {
    $value = (Find-Control $Dialog $Id).GetCurrentPattern([ValuePattern]::Pattern)
    Assert-Front $Dialog.Handle
    $value.SetValue($Text)
    Wait-Until { $value.Current.Value -ceq $Text } "Could not fill $Id."
}

function Get-FoundRows($Dialog) {
    @((Find-Control $Dialog FindRows).FindAll([TreeScope]::Descendants, $rowType))
}

function Start-Find($Dialog, [string]$State, [int]$Count) {
    Assert-FindFiles
    Invoke-Choice $Dialog FindStart '開始搜尋'
    Wait-Label $Dialog FindState $State 'Unexpected search state.'
    Wait-Until { @(Get-FoundRows $Dialog).Count -eq $Count } 'Unexpected number of results.'
    Assert-FindFiles
}

function Open-Find([string]$Root) {
    Assert-Front $window
    [System.Windows.Forms.SendKeys]::SendWait('%{F7}')
    $dialog = Wait-Dialog '搜尋檔案名稱與內容' FindRows
    if ((Read-Label $dialog FindRoot) -cne ('起點　' + $Root)) { throw 'Unexpected start folder.' }
    return $dialog
}

$folder = (New-Item -ItemType Directory -Path (Join-Path $Work ('Find-' + [guid]::NewGuid().ToString('N')))).FullName
$sub = (New-Item -ItemType Directory -Path (Join-Path $folder 'Sub')).FullName
# The second pane starts away from the results, so that only going there can show them.
$side = (New-Item -ItemType Directory -Path (Join-Path $Work ('Find-side-' + [guid]::NewGuid().ToString('N')))).FullName
foreach ($path in $folder, $sub, $side) { Assert-PlainPath $path }
New-Bytes (Join-Path $folder 'readme.txt') ([Text.Encoding]::UTF8.GetBytes('nothing here'))
New-Bytes (Join-Path $sub 'other.txt') ([Text.Encoding]::UTF8.GetBytes('plain words'))
New-Bytes (Join-Path $sub 'utf8.txt') ([Text.Encoding]::UTF8.GetBytes("風箏 kite`r`n"))
# The same word on the second line in Big5.
New-Bytes (Join-Path $sub 'big5.txt') ([byte[]](178, 196, 164, 64, 166, 230, 13, 10, 175, 200, 173, 183, 186, 229, 32, 107, 105, 116, 101, 13, 10))
# The newest file is listed first, so that the file gone to is not under the cursor anyway.
foreach ($file in Get-ChildItem -LiteralPath $folder -Force -Recurse -File) {
    $year = if ($file.FullName -ceq (Join-Path $sub 'other.txt')) { 2021 } else { 2020 }
    $file.LastWriteTimeUtc = [datetime]::new($year, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)
}
$contents = @{}
$facts = @{}
foreach ($file in Get-ChildItem -LiteralPath $folder -Force -Recurse -File) {
    $contents[$file.FullName] = [Convert]::ToHexString([IO.File]::ReadAllBytes($file.FullName))
    $facts[$file.FullName] = Get-FileFacts $file.FullName
}
Assert-FindFiles
$app = Start-App ('"{0}" "{1}"' -f $folder, $side)
$window = Get-Window $app
$rowType = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ListItem)
$ready = [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, 'PaneTotals')
Wait-Until { $app.Refresh(); $app.MainWindowTitle.EndsWith('　' + $folder, [StringComparison]::Ordinal) } 'The folder was not shown.'

$dialog = Open-Find $folder
Set-Box $dialog FindText '風箏'
Start-Find $dialog '找到 2 項，看過 4 個檔案、2 個資料夾。全部看完。' 2
$row = @(Get-FoundRows $dialog | Where-Object { $_.Current.Name.StartsWith('big5.txt', [StringComparison]::Ordinal) })
if ($row.Count -ne 1 -or $row[0].Current.Name -cne 'big5.txt　Sub　第 2 行') { throw 'Unexpected Big5 result.' }
Assert-Front $dialog.Handle
$row[0].GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
Wait-Until {
    $detail = Read-Label $dialog FindDetail
    $detail.Contains('行號　第 2 行') -and $detail.Contains('編碼　Big5') -and $detail.Contains('前後文字　紙風箏 kite')
} 'Unexpected detail of the Big5 result.'
Invoke-Choice $dialog FindGo '前往所在位置'
Wait-Until {
    $app.Refresh()
    [FastFilesCheck.Input]::Front($app.Id) -eq $window -and
        $app.MainWindowTitle.EndsWith('　' + $sub, [StringComparison]::Ordinal) -and (Test-CurrentFile 'big5.txt')
} 'The main window did not go to the file of the result.'
Assert-FindFiles

# The same key brings the open window back, now starting at the folder gone to. Names only this time.
$dialog = Open-Find $sub
Set-Box $dialog FindText ''
Set-Box $dialog FindNames 'utf8'
Start-Find $dialog '找到 1 項，看過 3 個檔案、1 個資料夾。全部看完。' 1
Assert-Front $dialog.Handle
[System.Windows.Forms.SendKeys]::SendWait('{ESC}')
Wait-Until { [FastFilesCheck.Input]::Front($app.Id) -eq $window } 'Escape did not close the find window.'
Assert-FindFiles
Close-Window $app
if (!$app.WaitForExit(5000) -or $app.ExitCode -ne 0) { throw 'The find check window did not close normally.' }
Assert-FindFiles
Assert-PlainPath $log
'Find passed for content in UTF-8 and Big5, going to a result and a search by name, without changing any file.' |
    Tee-Object -FilePath $log -Append

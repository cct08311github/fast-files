# Child of the hosted file operations check, after check-find.ps1. Reuse its guarded input and dialog helpers.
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
    throw 'The duplicates check requires the preceding file checks on a fresh hosted Windows desktop.'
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

function Get-Filled([int]$Length, [byte]$Value, [byte]$Last) {
    $bytes = [byte[]]::new($Length)
    [Array]::Fill($bytes, $Value)
    $bytes[$Length - 1] = $Last
    return , $bytes
}

function Assert-DuplicateFiles {
    foreach ($path in $Work, $folder, $sub, $side) { Assert-PlainPath $path }
    if (@(Get-ChildItem -LiteralPath $side -Force).Count) { throw 'The other folder is not empty.' }
    if (@(Get-ChildItem -LiteralPath $folder -Force -Recurse).Count -ne $contents.Count + 1) {
        throw 'Unexpected number of files or leftover temporary item.'
    }
    foreach ($path in $contents.Keys) {
        Assert-PlainPath $path
        if ([Convert]::ToHexString([IO.File]::ReadAllBytes($path)) -cne $contents[$path]) { throw 'A compared file changed.' }
        if ((Get-FileFacts $path) -cne $facts[$path]) { throw 'The times, attributes or streams of a compared file changed.' }
    }
}

function Get-DuplicateRows($Dialog) {
    @((Find-Control $Dialog DuplicatesRows).FindAll([TreeScope]::Descendants, $rowType))
}

function Select-DuplicateRow($Dialog, [string]$Name) {
    $row = @(Get-DuplicateRows $Dialog | Where-Object { $_.Current.Name -ceq $Name })
    if ($row.Count -ne 1) { throw "Missing row $Name." }
    Assert-Front $Dialog.Handle
    $row[0].GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
}

# The command has no key of its own, so it is run by its name from the command box.
function Open-Duplicates([string]$Root) {
    Assert-Front $window
    [System.Windows.Forms.SendKeys]::SendWait('^k')
    $view = [AutomationElement]::FromHandle($window)
    $named = [PropertyCondition]::new([AutomationElement]::NameProperty, '路徑、檔名或指令')
    $command = $view.FindFirst([TreeScope]::Descendants, $named)
    if (!$command -or $command.Current.ProcessId -ne $app.Id) { throw 'No command box.' }
    Wait-Until { $command.Current.HasKeyboardFocus } 'The command box did not receive focus.'
    $edit = $command.GetCurrentPattern([ValuePattern]::Pattern)
    $edit.SetValue('找重複檔案')
    Wait-Until {
        $command.Current.HasKeyboardFocus -and $edit.Current.Value -ceq '找重複檔案' -and
            [FastFilesCheck.Input]::ShowsResult($window, $app.Id)
    } 'No duplicates command.'
    Assert-Front $window
    [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
    $dialog = Wait-Dialog '找重複檔案' DuplicatesRows
    if ((Read-Label $dialog DuplicatesRoot) -cne ('起點　' + $Root)) { throw 'Unexpected start folder.' }
    return $dialog
}

$folder = (New-Item -ItemType Directory -Path (Join-Path $Work ('Duplicates-' + [guid]::NewGuid().ToString('N')))).FullName
$sub = (New-Item -ItemType Directory -Path (Join-Path $folder 'Sub')).FullName
# The second pane starts away from the results, so that only going there can show them.
$side = (New-Item -ItemType Directory -Path (Join-Path $Work ('Duplicates-side-' + [guid]::NewGuid().ToString('N')))).FullName
foreach ($path in $folder, $sub, $side) { Assert-PlainPath $path }
# One group across folders and longer than the first read, one group within a folder.
New-Bytes (Join-Path $folder 'big.bin') (Get-Filled 70000 1 2)
New-Bytes (Join-Path $sub 'big copy.bin') (Get-Filled 70000 1 2)
New-Bytes (Join-Path $folder 'twin-a.txt') ([Text.Encoding]::ASCII.GetBytes('same twins!'))
New-Bytes (Join-Path $folder 'twin-b.txt') ([Text.Encoding]::ASCII.GetBytes('same twins!'))
# The same size and the same first 64 KiB, and a different end.
New-Bytes (Join-Path $folder 'tail-a.bin') (Get-Filled 80000 3 4)
New-Bytes (Join-Path $folder 'tail-b.bin') (Get-Filled 80000 3 5)
New-Bytes (Join-Path $folder 'empty.txt') ([byte[]]::new(0))
New-Bytes (Join-Path $folder 'linked.txt') ([Text.Encoding]::ASCII.GetBytes('one object under two names'))
$null = New-Item -ItemType HardLink -Path (Join-Path $folder 'alias.txt') -Target (Join-Path $folder 'linked.txt')
# A file of its own size, and the newest, so that it is listed first and the file gone to is not under the cursor anyway.
New-Bytes (Join-Path $sub 'solo.txt') ([Text.Encoding]::ASCII.GetBytes('solo'))
foreach ($file in Get-ChildItem -LiteralPath $folder -Force -Recurse -File) {
    $year = if ($file.Name -ceq 'solo.txt') { 2021 } else { 2020 }
    $file.LastWriteTimeUtc = [datetime]::new($year, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)
}
$contents = @{}
$facts = @{}
foreach ($file in Get-ChildItem -LiteralPath $folder -Force -Recurse -File) {
    $contents[$file.FullName] = [Convert]::ToHexString([IO.File]::ReadAllBytes($file.FullName))
    $facts[$file.FullName] = Get-FileFacts $file.FullName
}
Assert-DuplicateFiles
$app = Start-App ('"{0}" "{1}"' -f $folder, $side)
$window = Get-Window $app
$rowType = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ListItem)
$ready = [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, 'PaneTotals')
Wait-Until { $app.Refresh(); $app.MainWindowTitle.EndsWith('　' + $folder, [StringComparison]::Ordinal) } 'The folder was not shown.'

$dialog = Open-Duplicates $folder
Invoke-Choice $dialog DuplicatesStart '開始尋找'
$done = '找到 2 組重複，共 4 個檔案，多出 70,011 位元組。看過 7 個檔案、2 個資料夾。' +
    '另有 2 個檔案沒有比較（讀不到、中途變更、離線或另有其他名稱）。1 個空檔案沒有比較。'
Wait-Label $dialog DuplicatesState $done 'Unexpected duplicates state.'
Wait-Until { @(Get-DuplicateRows $dialog).Count -eq 6 } 'Unexpected number of rows.'
Assert-DuplicateFiles

$heading = '2 個相同的檔案，每個 70,000 位元組，多出 70,000 位元組'
# A file first, so that the disabled buttons of the heading are a change that is seen.
Select-DuplicateRow $dialog 'big copy.bin　Sub'
Wait-Until {
    (Find-Control $dialog DuplicatesGo).Current.IsEnabled -and (Find-Control $dialog DuplicatesView).Current.IsEnabled
} 'A file could not be gone to or viewed.'
Select-DuplicateRow $dialog $heading
Wait-Until {
    $row = @(Get-DuplicateRows $dialog | Where-Object { $_.Current.Name -ceq $heading })
    $row.Count -eq 1 -and $row[0].GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected -and
        !(Find-Control $dialog DuplicatesGo).Current.IsEnabled -and !(Find-Control $dialog DuplicatesView).Current.IsEnabled
} 'A heading could be gone to or viewed.'
Select-DuplicateRow $dialog 'big copy.bin　Sub'
Wait-Until { (Read-Label $dialog DuplicatesDetail).Contains('大小　70,000 位元組') } 'Unexpected detail.'
Invoke-Choice $dialog DuplicatesGo '前往所在位置'
Wait-Until {
    $app.Refresh()
    [FastFilesCheck.Input]::Front($app.Id) -eq $window -and
        $app.MainWindowTitle.EndsWith('　' + $sub, [StringComparison]::Ordinal) -and (Test-CurrentFile 'big copy.bin')
} 'The main window did not go to the file of the result.'
Assert-DuplicateFiles

# The same command brings the open window back, now starting at the folder gone to.
$dialog = Open-Duplicates $sub
Assert-Front $dialog.Handle
[System.Windows.Forms.SendKeys]::SendWait('{ESC}')
Wait-Until { [FastFilesCheck.Input]::Front($app.Id) -eq $window } 'Escape did not close the duplicates window.'
Assert-DuplicateFiles
Close-Window $app
if (!$app.WaitForExit(5000) -or $app.ExitCode -ne 0) { throw 'The duplicates check window did not close normally.' }
Assert-DuplicateFiles
Assert-PlainPath $log
'Duplicates passed for groups within and across folders, leaving out a different end, an empty file and hard links, and going to a result, without changing any file.' |
    Tee-Object -FilePath $log -Append

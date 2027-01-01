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
    throw 'The folder synchronisation check requires the preceding file checks on a fresh hosted Windows desktop.'
}
$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($Work))
if ($drive.DriveType -ne [IO.DriveType]::Fixed -or $drive.DriveFormat -ne 'NTFS') { throw 'Expected local NTFS.' }
$log = Join-Path $Results 'startup.txt'
foreach ($path in $env:GITHUB_WORKSPACE, $artifacts, $Work, $Results, $log, $package, $Program) {
    Assert-PlainPath $path
}

# Every item below both sides, with the content of each file, so that nothing extra and no leftover goes unseen.
function Assert-SyncFiles {
    foreach ($path in $Work, $folder, $source, $destination) { Assert-PlainPath $path }
    foreach ($side in $source, $destination) {
        $expected = if ($side -eq $source) { $leftFiles } else { $rightFiles }
        $items = @(Get-ChildItem -LiteralPath $side -Force -Recurse)
        if ($items.Count -ne $expected.Count) { throw 'Unexpected number of items or leftover temporary item.' }
        foreach ($item in $items) {
            $name = $item.FullName.Substring($side.Length + 1)
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or !$expected.Contains($name) -or
                $item.PSIsContainer -ne ($null -eq $expected[$name])) { throw 'The synthetic names changed.' }
            if (!$item.PSIsContainer) {
                if ([Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($item.FullName)) -cne $expected[$name]) {
                    throw 'The synthetic bytes changed.'
                }
                if ($untouched.ContainsKey($item.FullName) -and (Get-FileFacts $item.FullName) -cne $untouched[$item.FullName]) {
                    throw 'The times, attributes or streams of a file that was not chosen changed.'
                }
            }
        }
    }
}

# The command has no key of its own, so it is run by its name from the command box.
function Open-Sync {
    Assert-Front $window
    [System.Windows.Forms.SendKeys]::SendWait('^k')
    $view = [AutomationElement]::FromHandle($window)
    $named = [PropertyCondition]::new([AutomationElement]::NameProperty, '路徑、檔名或指令')
    $command = $view.FindFirst([TreeScope]::Descendants, $named)
    if (!$command -or $command.Current.ProcessId -ne $app.Id) { throw 'No command box.' }
    Wait-Until { $command.Current.HasKeyboardFocus } 'The command box did not receive focus.'
    $edit = $command.GetCurrentPattern([ValuePattern]::Pattern)
    $edit.SetValue('同步兩側資料夾')
    Wait-Until {
        $command.Current.HasKeyboardFocus -and $edit.Current.Value -ceq '同步兩側資料夾' -and
            [FastFilesCheck.Input]::ShowsResult($window, $app.Id)
    } 'No synchronisation command.'
    Assert-Front $window
    [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
}

function Start-Scan([string]$Summary) {
    Open-Sync
    $dialog = Wait-Dialog '同步兩側資料夾' SyncStart
    if ((Find-Control $dialog SyncStart).Current.IsEnabled) { throw 'No direction may be chosen beforehand.' }
    $way = Find-Control $dialog SyncLeftToRight
    if ($way.Current.Name -cne '左窗格 → 右窗格') { throw 'Unexpected direction.' }
    Assert-Front $dialog.Handle
    $way.GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    Wait-Until { (Find-Control $dialog SyncStart).Current.IsEnabled } 'The chosen direction did not allow a scan.'
    Invoke-Choice $dialog SyncStart '開始掃描'
    $dialog = Wait-Dialog '同步差異清單' SyncSummary
    if (!(Read-Label $dialog SyncSummary).StartsWith($Summary + [char]10, [StringComparison]::Ordinal)) {
        throw 'Unexpected difference summary.'
    }
    return $dialog
}

function Get-SyncRows($Dialog) {
    @((Find-Control $Dialog SyncRows).FindAll([TreeScope]::Descendants, $rowType))
}

# A row says its own checked state, kind and path, which is all that a screen reader hears.
function Find-SyncRow($Dialog, [string]$Start) {
    $row = @(Get-SyncRows $Dialog | Where-Object { $_.Current.Name.StartsWith($Start, [StringComparison]::Ordinal) })
    if ($row.Count -ne 1) { throw "Missing row $Start." }
    return $row[0]
}

function Select-SecondReplacement($Dialog) {
    if (@(Get-SyncRows $Dialog).Count -ne 5 -or
        @(Get-SyncRows $Dialog | Where-Object { $_.Current.Name.StartsWith('已勾選', [StringComparison]::Ordinal) }).Count -ne 3) {
        throw 'Expected five rows with only the new items checked.'
    }
    $null = Find-SyncRow $Dialog ('覆寫' + [char]0x3000 + 'second.txt')
    $row = Find-SyncRow $Dialog ('覆寫' + [char]0x3000 + 'changed.txt')
    Assert-Front $Dialog.Handle
    $row.GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    Wait-Until { (Read-Label $Dialog SyncDetail).Contains('changed.txt') } 'Unexpected difference row.'
    Invoke-Choice $Dialog SyncToggle '勾選'
    Wait-Until { $null -ne (Find-Control $Dialog SyncRun) -and
        (Find-Control $Dialog SyncRun).Current.Name -ceq '建立 1 個資料夾、新增 2 個、覆寫 1 個' } 'The choice was not counted.'
}

$folder = (New-Item -ItemType Directory -Path (Join-Path $Work ('Sync-' + [guid]::NewGuid().ToString('N')))).FullName
$source = (New-Item -ItemType Directory -Path (Join-Path $folder 'Left')).FullName
$destination = (New-Item -ItemType Directory -Path (Join-Path $folder 'Right')).FullName
$null = New-Item -ItemType Directory -Path (Join-Path $source 'sub')
foreach ($path in $folder, $source, $destination) { Assert-PlainPath $path }
# A folder has no content here.
$leftFiles = [ordered]@{ 'changed.txt' = 'blue'; 'new.txt' = 'seed'; 'same.txt' = 'mint'; 'second.txt' = 'gold'; 'sub' = $null; 'sub\inner.txt' = 'leaf' }
$rightFiles = [ordered]@{ 'changed.txt' = 'pinks'; 'only.txt' = 'corn'; 'same.txt' = 'mint'; 'second.txt' = 'lead!' }
$old = [datetime]::new(2025, 1, 1, 12, 0, 0, [DateTimeKind]::Utc)
foreach ($side in $source, $destination) {
    $files = if ($side -eq $source) { $leftFiles } else { $rightFiles }
    foreach ($name in $files.Keys) {
        if ($null -eq $files[$name]) { continue }
        $path = Join-Path $side $name
        New-Sample $path $files[$name]
        # The sources to be replaced from are later, so that the target is not marked as newer.
        [IO.File]::SetLastWriteTimeUtc($path, $(if ($side -eq $source -and $name -ne 'same.txt') { $old.AddDays(1) } else { $old }))
    }
}
$untouched = @{}
foreach ($name in $leftFiles.Keys) {
    if ($null -ne $leftFiles[$name]) { $untouched[(Join-Path $source $name)] = Get-FileFacts (Join-Path $source $name) }
}
foreach ($name in 'only.txt', 'same.txt', 'second.txt') {
    $untouched[(Join-Path $destination $name)] = Get-FileFacts (Join-Path $destination $name)
}
# Kept as it is until the overwrite is agreed to.
$replaced = Join-Path $destination 'changed.txt'
$untouched[$replaced] = Get-FileFacts $replaced
$leftTotal = '1 個資料夾、4 個檔案，16 B'
$rightTotal = '4 個檔案，18 B'
Assert-SyncFiles
$app = Start-App ('"{0}" "{1}"' -f $source, $destination)
$window = Get-Window $app
$rowType = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ListItem)
Wait-Views $source $leftTotal $rightTotal
$first = '建立 1 個資料夾、新增 2 個檔案、可覆寫 2 個、只在目的地 1 個、其他不能處理 0 個'

# Enter at the second question takes its default, which changes nothing.
$dialog = Start-Scan $first
Select-SecondReplacement $dialog

# Escape on the open list of the filter closes that list only, and what was checked stays.
$opening = (Find-Control $dialog SyncFilter).GetCurrentPattern([ExpandCollapsePattern]::Pattern)
Assert-Front $dialog.Handle
$opening.Expand()
Wait-Until { $opening.Current.ExpandCollapseState -eq [ExpandCollapseState]::Expanded } 'The filter did not open.'
Assert-Front $dialog.Handle
[System.Windows.Forms.SendKeys]::SendWait('{ESC}')
Wait-Until { $opening.Current.ExpandCollapseState -eq [ExpandCollapseState]::Collapsed } 'Escape did not close the filter.'
$dialog = Wait-Dialog '同步差異清單' SyncSummary
if (@(Get-SyncRows $dialog | Where-Object { $_.Current.Name.StartsWith('已勾選', [StringComparison]::Ordinal) }).Count -ne 4 -or
    (Find-Control $dialog SyncRun).Current.Name -cne '建立 1 個資料夾、新增 2 個、覆寫 1 個') {
    throw 'Closing the filter changed what was checked.'
}

Invoke-Choice $dialog SyncRun '建立 1 個資料夾、新增 2 個、覆寫 1 個'
$dialog = Wait-Dialog '確認覆寫' SyncOverwriteQuestion
Assert-Front $dialog.Handle
[System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
Wait-Views $source $leftTotal $rightTotal '' '已取消，未開始檔案操作。'
Assert-SyncFiles

$dialog = Start-Scan $first
Select-SecondReplacement $dialog
Save-Screen 'folder-sync'
Invoke-Choice $dialog SyncRun '建立 1 個資料夾、新增 2 個、覆寫 1 個'
$dialog = Wait-Dialog '確認覆寫' SyncOverwriteQuestion
if ((Read-Label $dialog SyncOverwriteQuestion) -cne '要覆寫 1 個檔案嗎？' -or
    (Read-Label $dialog SyncOverwriteNotice) -cne '原內容不能復原。核對後若有人換入同名檔案、改寫內容或變更附加資料，這些變更也可能被覆寫。') { throw 'Unexpected second question.' }
Assert-SyncFiles
$untouched.Remove($replaced)
Invoke-Choice $dialog SyncOverwriteProceed '覆寫並同步'
$result = Wait-Dialog '同步結果' SyncResultSummary
if ((Read-Label $result SyncResultTitle) -cne '同步完成' -or
    (Read-Label $result SyncResultSummary) -cne ('共 4 項　完成 4' + [char]10 + '可以再掃描一次核對。')) {
    throw 'Expected four completed items.'
}
Save-Screen 'folder-sync-result'
$rightFiles = [ordered]@{ 'changed.txt' = 'blue'; 'new.txt' = 'seed'; 'only.txt' = 'corn'; 'same.txt' = 'mint'; 'second.txt' = 'lead!'; 'sub' = $null; 'sub\inner.txt' = 'leaf' }
$rightTotal = '1 個資料夾、5 個檔案，21 B'
Assert-SyncFiles
# What was added or overwritten carries the time of its source.
foreach ($name in 'new.txt', 'sub\inner.txt', 'changed.txt') {
    if ([IO.File]::GetLastWriteTimeUtc((Join-Path $destination $name)) -ne
        [IO.File]::GetLastWriteTimeUtc((Join-Path $source $name))) {
        throw "The modification time of $name is not that of its source."
    }
}
Invoke-Choice $result SyncResultClose '關閉'
Wait-Views $source $leftTotal $rightTotal

# A new scan finds only the file that was left unchecked.
$dialog = Start-Scan '建立 0 個資料夾、新增 0 個檔案、可覆寫 1 個、只在目的地 1 個、其他不能處理 0 個'
if ((Find-Control $dialog SyncRun).Current.IsEnabled) { throw 'Nothing to replace may be checked beforehand.' }
Invoke-Choice $dialog SyncClose '關閉'
Wait-Views $source $leftTotal $rightTotal
Assert-SyncFiles

# A list longer than its seven rows, with names wider than the list, for a picture of the scroll bar beside the cut
# names. Only the rows in sight exist, so they are not counted, and nothing is run. The names are of a length that
# keeps the full paths within the classic limit of Windows.
foreach ($number in 1..9) {
    $name = "extra$number-" + ('abcdefghij' * 11) + '.txt'
    $path = Join-Path $source $name
    New-Sample $path 'reed'
    [IO.File]::SetLastWriteTimeUtc($path, $old.AddDays(1))
    $leftFiles[$name] = 'reed'
    $untouched[$path] = Get-FileFacts $path
}
$leftTotal = '1 個資料夾、13 個檔案，52 B'
Assert-Front $window
[System.Windows.Forms.SendKeys]::SendWait('^r')
Wait-Views $source $leftTotal $rightTotal
$dialog = Start-Scan '建立 0 個資料夾、新增 9 個檔案、可覆寫 1 個、只在目的地 1 個、其他不能處理 0 個'
Save-Screen 'folder-sync-long'
Invoke-Choice $dialog SyncClose '關閉'
Wait-Views $source $leftTotal $rightTotal
Assert-SyncFiles
Assert-Front $window
Close-Window $app
if (!$app.WaitForExit(5000) -or $app.ExitCode -ne 0) { throw 'The folder synchronisation window did not close normally.' }
Assert-SyncFiles
Assert-PlainPath $log
'Folder synchronisation passed for one new folder, two new files, one overwrite, Escape on the filter, one cancellation, a second scan and a long list.' | Tee-Object -FilePath $log -Append

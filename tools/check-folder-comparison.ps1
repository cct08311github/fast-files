# Child of the hosted file operations check, after check-batch-rename.ps1. Reuse its guarded input and dialog helpers.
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
    throw 'The folder comparison check requires the preceding file checks on a fresh hosted Windows desktop.'
}
$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($Work))
if ($drive.DriveType -ne [IO.DriveType]::Fixed -or $drive.DriveFormat -ne 'NTFS') { throw 'Expected local NTFS.' }
$log = Join-Path $Results 'startup.txt'
foreach ($path in $env:GITHUB_WORKSPACE, $artifacts, $Work, $Results, $log, $package, $Program) {
    Assert-PlainPath $path
}

function Assert-FolderFiles {
    foreach ($path in $Work, $folder, $source, $destination) { Assert-PlainPath $path }
    foreach ($side in $source, $destination) {
        $expected = if ($side -eq $source) { $leftFiles } else { $rightFiles }
        $items = @(Get-ChildItem -LiteralPath $side -Force)
        if ($items.Count -ne $expected.Count) { throw 'Unexpected number of files or leftover temporary item.' }
        foreach ($name in $expected.Keys) {
            $entry = @($items | Where-Object { $_.Name.Equals($name, [StringComparison]::Ordinal) })
            if ($entry.Count -ne 1 -or $entry[0].PSIsContainer -or
                ($entry[0].Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($entry[0].FullName)) -cne $expected[$name]) {
                throw 'The synthetic file names or bytes changed.'
            }
            $path = $entry[0].FullName
            if ($untouched.ContainsKey($path) -and (Get-FileFacts $path) -cne $untouched[$path]) {
                throw 'The times, attributes or streams of a file that was not copied changed.'
            }
        }
    }
}

function Start-Comparison([string]$Summary) {
    Assert-FolderFiles
    Wait-Views $source $leftTotal $rightTotal
    Assert-Front $window
    [System.Windows.Forms.SendKeys]::SendWait('+{F2}')
    $dialog = Wait-Dialog '比對兩側資料夾' FolderSummary
    if ((Read-Label $dialog FolderSummary) -cne $Summary) { throw 'Unexpected comparison summary.' }
    foreach ($id in 'FolderToLeft', 'FolderToRight') {
        if ((Find-Control $dialog $id).Current.IsEnabled) { throw 'Nothing may be checked beforehand.' }
    }
    return $dialog
}

function Select-FolderRow($Dialog, [int]$Count, [int]$Index, [string]$Start) {
    $list = Find-Control $Dialog FolderRows
    $rows = @($list.FindAll([TreeScope]::Descendants, $rowType) | Sort-Object { $_.Current.BoundingRectangle.Top })
    if ($rows.Count -ne $Count) { throw 'Unexpected number of comparison rows.' }
    $selection = $rows[$Index].GetCurrentPattern([SelectionItemPattern]::Pattern)
    Assert-Front $Dialog.Handle
    $selection.Select()
    Wait-Until { (Read-Label $Dialog FolderDetail).StartsWith($Start, [StringComparison]::Ordinal) } 'Unexpected comparison row.'
}

# A screen reader hears the checked state from the row itself.
function Wait-CheckedRow($Dialog, [int]$Index) {
    Wait-Until {
        $list = Find-Control $Dialog FolderRows
        $rows = @($list.FindAll([TreeScope]::Descendants, $rowType) | Sort-Object { $_.Current.BoundingRectangle.Top })
        $rows.Count -gt $Index -and $rows[$Index].Current.Name.StartsWith('已勾選', [StringComparison]::Ordinal)
    } 'The checked row did not say so.'
}

$folder = (New-Item -ItemType Directory -Path (Join-Path $Work ('Compare-' + [guid]::NewGuid().ToString('N')))).FullName
$source = (New-Item -ItemType Directory -Path (Join-Path $folder 'Left')).FullName
$destination = (New-Item -ItemType Directory -Path (Join-Path $folder 'Right')).FullName
foreach ($path in $folder, $source, $destination) { Assert-PlainPath $path }
$leftFiles = [ordered]@{ 'Changed.txt' = 'blue'; 'Only left.txt' = 'seed'; 'Same.txt' = 'mint' }
$rightFiles = [ordered]@{ 'Changed.txt' = 'pink'; 'Only right.txt' = 'corn'; 'Same.txt' = 'mint' }
foreach ($name in $leftFiles.Keys) { New-Sample (Join-Path $source $name) $leftFiles[$name] }
foreach ($name in $rightFiles.Keys) { New-Sample (Join-Path $destination $name) $rightFiles[$name] }
# Each file gets its own time, newer for later names: the panes list them opposite to the comparison window, and the
# confirmation has to follow the window.
foreach ($side in $source, $destination) {
    $time = [datetime]::new(2025, 1, 1, 12, 0, 0, [DateTimeKind]::Utc)
    foreach ($name in $(if ($side -eq $source) { $leftFiles.Keys } else { $rightFiles.Keys })) {
        [IO.File]::SetLastWriteTimeUtc((Join-Path $side $name), $time)
        $time = $time.AddMinutes(1)
    }
}
# The sources and the unchecked files on the right. The other two on the right are written by the copy.
$untouched = @{}
foreach ($path in @($leftFiles.Keys | ForEach-Object { Join-Path $source $_ }) +
    @('Only right.txt', 'Same.txt' | ForEach-Object { Join-Path $destination $_ })) {
    $untouched[$path] = Get-FileFacts $path
}
$leftTotal = $rightTotal = '3 個檔案，12 B'
$lf = [string][char]10
Assert-FolderFiles
$app = Start-App ('"{0}" "{1}"' -f $source, $destination)
$window = Get-Window $app
$rowType = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ListItem)

$dialog = Start-Comparison '只在左窗格 1，只在右窗格 1，內容不同 1，相同 1'
Select-FolderRow $dialog 3 0 ('內容不同' + $lf + '名稱　Changed.txt' + $lf)
Invoke-Choice $dialog FolderToggle '勾選'
Wait-CheckedRow $dialog 0
Select-FolderRow $dialog 3 1 ('只在左窗格' + $lf + '名稱　Only left.txt' + $lf)
Invoke-Choice $dialog FolderToggle '勾選'
Wait-CheckedRow $dialog 1
Wait-Until { (Read-Label $dialog FolderCount) -ceq '已勾選 2 項' } 'The two choices were not counted.'
if ((Find-Control $dialog FolderToLeft).Current.IsEnabled) { throw 'A file missing on the right cannot go left.' }
Assert-FolderFiles
Invoke-Choice $dialog FolderToRight '複製到右窗格'

$dialog = Wait-Dialog '確認複製' OperationQuestion
if ((Read-Label $dialog OperationQuestion) -cne '要複製這 2 項嗎？' -or
    (Read-Label $dialog OperationConflicts) -cne '1 項同名，稍後請另選處理方式。' -or
    (Find-Control $dialog OperationRefused) -or (Find-Control $dialog OperationWarnings)) {
    throw 'The confirmation did not cover exactly the two checked files.'
}
$number = 0
foreach ($name in 'Changed.txt', 'Only left.txt') {
    $number++
    $position = "第 $number 項，共 2 項"
    $plan = '來源　「' + (Join-Path $source $name) + '」' + $lf + '預定位置　「' + (Join-Path $destination $name) + '」'
    if ($number -eq 1) {
        $position += '　請留意'
        $plan = '目的地有同名項目，尚未決定如何處理。' + $lf + $plan
    }
    Wait-Label $dialog OperationPosition $position 'Unexpected confirmation item.'
    if (!(Read-Label $dialog OperationDetail).Equals($plan, [StringComparison]::Ordinal)) {
        throw 'Unexpected file or location in the copy plan.'
    }
    if ($number -eq 1) { Invoke-Choice $dialog OperationNext '下一項' }
}
Assert-FolderFiles
Invoke-Choice $dialog OperationProceed '複製'

$dialog = Wait-Dialog '同名檔案' ConflictSourceName
if ((Read-Label $dialog ConflictSourceName) -cne 'Changed.txt' -or (Read-Label $dialog ConflictTargetName) -cne 'Changed.txt') {
    throw 'The conflict was not the changed file.'
}
Assert-FolderFiles
Invoke-Choice $dialog ConflictOverwrite '覆寫'
$result = Wait-Dialog '複製結果' OperationSummary
if ((Read-Label $result OperationSummary) -cne '複製 2 項　完成 2') { throw 'Expected two completed items.' }
$rightFiles = [ordered]@{ 'Changed.txt' = 'blue'; 'Only left.txt' = 'seed'; 'Only right.txt' = 'corn'; 'Same.txt' = 'mint' }
$rightTotal = '4 個檔案，16 B'
Assert-FolderFiles
Invoke-Choice $result OperationClose '關閉'

# A new comparison shows the new state. Cancelling the confirmation changes nothing.
$dialog = Start-Comparison '只在右窗格 1，相同 3'
Select-FolderRow $dialog 1 0 ('只在右窗格' + $lf + '名稱　Only right.txt' + $lf)
Invoke-Choice $dialog FolderAllRight '勾選全部只在右窗格的'
Wait-Until { (Read-Label $dialog FolderCount) -ceq '已勾選 1 項' } 'The choice was not counted.'
Invoke-Choice $dialog FolderToLeft '複製到左窗格'
$dialog = Wait-Dialog '確認複製' OperationQuestion
Invoke-Choice $dialog OperationCancel '取消'
Wait-Views $source $leftTotal $rightTotal '' '已取消，未開始檔案操作。'
Assert-FolderFiles

# So does leaving the comparison itself.
$dialog = Start-Comparison '只在右窗格 1，相同 3'
Assert-Front $dialog.Handle
[System.Windows.Forms.SendKeys]::SendWait('{ESC}')
Wait-Views $source $leftTotal $rightTotal
Assert-FolderFiles
Assert-Front $window
Close-Window $app
if (!$app.WaitForExit(5000) -or $app.ExitCode -ne 0) { throw 'The folder comparison window did not close normally.' }
Assert-FolderFiles
Assert-PlainPath $log
'Folder comparison passed for two checked copies, one overwrite and both cancellations.' | Tee-Object -FilePath $log -Append

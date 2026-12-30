# Child of the hosted file operations check, after check-file-return.ps1. Reuse its guarded input and dialog helpers.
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
    throw 'The batch rename check requires the preceding file checks on a fresh hosted Windows desktop.'
}
$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($Work))
if ($drive.DriveType -ne [IO.DriveType]::Fixed -or $drive.DriveFormat -ne 'NTFS') { throw 'Expected local NTFS.' }
$log = Join-Path $Results 'startup.txt'
foreach ($path in $env:GITHUB_WORKSPACE, $artifacts, $Work, $Results, $log, $package, $Program) {
    Assert-PlainPath $path
}

# The three files are the whole active folder. The unrelated file sits in the other pane, so Ctrl+A cannot take it.
function Assert-BatchFiles {
    foreach ($path in $Work, $folder, $source, $destination) { Assert-PlainPath $path }
    foreach ($side in $source, $destination) {
        $expected = if ($side -eq $source) { $files } else { $unrelated }
        $items = @(Get-ChildItem -LiteralPath $side -Force)
        if ($items.Count -ne $expected.Count) { throw 'Unexpected number of files or leftover temporary item.' }
        foreach ($name in $expected.Keys) {
            $entry = @($items | Where-Object { $_.Name.Equals($name, [StringComparison]::Ordinal) })
            if ($entry.Count -ne 1 -or $entry[0].PSIsContainer -or
                ($entry[0].Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                [Convert]::ToHexString([IO.File]::ReadAllBytes($entry[0].FullName)) -cne
                    [Convert]::ToHexString([Text.Encoding]::ASCII.GetBytes($expected[$name]))) {
                throw 'The synthetic file names or bytes changed.'
            }
        }
    }
}

function Get-PreviewRows($Dialog) {
    $list = Find-Control $Dialog BatchRows
    $rows = @($list.FindAll([TreeScope]::Descendants, $rowType) | Sort-Object { $_.Current.BoundingRectangle.Top })
    if ($rows.Count -ne 3) { throw 'Expected three preview rows.' }
    return $rows
}

function Select-PreviewRow($Dialog, $Row, [string]$Start) {
    $selection = $Row.GetCurrentPattern([SelectionItemPattern]::Pattern)
    Assert-Front $Dialog.Handle
    $selection.Select()
    Wait-Until { (Read-Label $Dialog BatchDetail).StartsWith($Start, [StringComparison]::Ordinal) } 'Unexpected suggestion.'
}

# Select all three, then ask for the batch and give the example.
function Start-Batch([string]$Before, [string]$After) {
    Assert-BatchFiles
    Wait-Views $source $leftTotal $rightTotal
    Assert-Front $window
    [System.Windows.Forms.SendKeys]::SendWait('^a')
    Wait-Views $source $leftTotal $rightTotal $selectedTotal
    Assert-BatchFiles
    Assert-Front $window
    [System.Windows.Forms.SendKeys]::SendWait('^m')

    $dialog = Wait-Dialog '批次改名' PromptValue
    $value = (Find-Control $dialog PromptValue).GetCurrentPattern([ValuePattern]::Pattern)
    if ($value.Current.Value -cne $Before) { throw 'The example was not the first selected file.' }
    Assert-Front $dialog.Handle
    $value.SetValue($After)
    Wait-Until { $value.Current.Value -ceq $After } 'The example name was not entered.'
    Invoke-Choice $dialog PromptOk '確定'

    $preview = Wait-Dialog '批次改名預覽' BatchCount
    if ((Read-Label $preview BatchCount) -cne '將改名 1 項，共 3 項。至少選兩項，檢查後會再確認。') {
        throw 'Only the example may be chosen before consent.'
    }
    return $preview
}

$folder = (New-Item -ItemType Directory -Path (Join-Path $Work ('Batch-' + [guid]::NewGuid().ToString('N')))).FullName
$source = (New-Item -ItemType Directory -Path (Join-Path $folder 'Fruit')).FullName
$destination = (New-Item -ItemType Directory -Path (Join-Path $folder 'Other')).FullName
foreach ($path in $folder, $source, $destination) { Assert-PlainPath $path }
$files = [ordered]@{ '梨 01.txt' = 'seed'; '梨 02.txt' = 'juice'; '梨 03.txt' = 'orchard' }
$unrelated = [ordered]@{ 'Quiet stone.txt' = 'mint' }
$leftTotal = '3 個檔案，16 B'
$rightTotal = '1 個檔案，4 B'
$selectedTotal = '3 個已選，16 B'
$lf = [string][char]10
foreach ($name in $files.Keys) { New-Sample (Join-Path $source $name) $files[$name] }
# A pane lists the newest first. Files made in a row may or may not share a time, so give each its own: 01 newest.
$time = [datetime]::new(2025, 1, 1, 12, 0, 0, [DateTimeKind]::Utc)
foreach ($name in $files.Keys) {
    [IO.File]::SetLastWriteTimeUtc((Join-Path $source $name), $time)
    $time = $time.AddMinutes(-1)
}
foreach ($name in $unrelated.Keys) { New-Sample (Join-Path $destination $name) $unrelated[$name] }
Assert-BatchFiles
$app = Start-App ('"{0}" "{1}"' -f $source, $destination)
$window = Get-Window $app

$rowType = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ListItem)
$preview = Start-Batch '梨 01.txt' '香梨 01.txt'
$check = Find-Control $preview BatchCheck
if (!$check -or $check.Current.IsEnabled) { throw 'One name alone was not held back.' }

# One choice of reading stands for all the consents. The open list can be a window of its own.
$readings = Find-Control $preview BatchReading
$opening = $readings.GetCurrentPattern([ExpandCollapsePattern]::Pattern)
Assert-Front $preview.Handle
$opening.Expand()
$own = [PropertyCondition]::new([AutomationElement]::ProcessIdProperty, $app.Id)
$found = @{}
Wait-Until {
    $roots = @($readings) + @([AutomationElement]::RootElement.FindAll([TreeScope]::Children, $own))
    foreach ($root in $roots) {
        foreach ($item in $root.FindAll([TreeScope]::Descendants, $rowType)) {
            if ($item.Current.ProcessId -eq $app.Id -and $item.Current.Name.Contains('原名的「01」', [StringComparison]::Ordinal)) {
                $found.Item = $item
                return $true
            }
        }
    }
    return $false
} 'The reading which keeps each number was not offered.'
$found.Item.GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
$opening.Collapse()
Wait-Until { (Read-Label $preview BatchCount) -ceq '將改名 3 項，共 3 項。至少選兩項，檢查後會再確認。' } 'The reading did not choose all three.'
$rows = Get-PreviewRows $preview
foreach ($number in 1, 2, 3) {
    $detail = "原名稱　梨 0$number.txt" + $lf + "新名稱　香梨 0$number.txt"
    Select-PreviewRow $preview $rows[$number - 1] $detail
    if (!(Read-Label $preview BatchDetail).Equals($detail, [StringComparison]::Ordinal)) { throw 'A doubt remained.' }
}
Assert-BatchFiles
Invoke-Choice $preview BatchCheck '檢查所選名稱'

$dialog = Wait-Dialog '確認改名' OperationQuestion
if ((Read-Label $dialog OperationQuestion) -cne '要改名這 3 項嗎？' -or
    (Find-Control $dialog OperationRefused) -or (Find-Control $dialog OperationWarnings) -or
    (Find-Control $dialog OperationPrograms)) {
    throw 'The batch confirmation did not cover exactly three ordinary files.'
}
foreach ($number in 1, 2, 3) {
    $position = "第 $number 項，共 3 項"
    Wait-Label $dialog OperationPosition $position 'Unexpected confirmation item.'
    $plan = "來源　「$source\梨 0$number.txt」" + $lf + "預定位置　「$source\香梨 0$number.txt」"
    if (!(Read-Label $dialog OperationDetail).Equals($plan, [StringComparison]::Ordinal)) {
        throw 'Unexpected file or name in the batch plan.'
    }
    if ($number -lt 3) { Invoke-Choice $dialog OperationNext '下一項' }
}
Assert-BatchFiles
Invoke-Choice $dialog OperationProceed '改名'

$result = Wait-Dialog '改名結果' OperationSummary
if ((Read-Label $result OperationSummary) -cne '改名 3 項　完成 3') { throw 'Expected three completed items.' }
$files = [ordered]@{ '香梨 01.txt' = 'seed'; '香梨 02.txt' = 'juice'; '香梨 03.txt' = 'orchard' }
Assert-BatchFiles
Invoke-Choice $result OperationClose '關閉'

# Escape in the preview must leave everything as it is.
$preview = Start-Batch '香梨 01.txt' '甜香梨 01.txt'
$rows = Get-PreviewRows $preview
Select-PreviewRow $preview $rows[1] ("原名稱　香梨 02.txt" + $lf + "新名稱　甜香梨 02.txt" + $lf)
Invoke-Choice $preview BatchToggle '同意這一項'
Wait-Until { (Read-Label $preview BatchCount) -ceq '將改名 2 項，共 3 項。至少選兩項，檢查後會再確認。' } 'The consent was not counted.'
Assert-Front $preview.Handle
[System.Windows.Forms.SendKeys]::SendWait('{ESC}')
Wait-Views $source $leftTotal $rightTotal $selectedTotal '已取消，未開始檔案操作。'
Assert-BatchFiles
Assert-Front $window
Close-Window $app
if (!$app.WaitForExit(5000) -or $app.ExitCode -ne 0) { throw 'The batch rename window did not close normally.' }
Assert-BatchFiles
Assert-PlainPath $log
'Batch rename passed for preview, cancel, three files and contents.' | Tee-Object -FilePath $log -Append

# Child of the hosted file operations check. Reuse its guarded input and dialog helpers.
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
    throw 'The return check requires the preceding file operations check on a fresh hosted Windows desktop.'
}
$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($Work))
if ($drive.DriveType -ne [IO.DriveType]::Fixed -or $drive.DriveFormat -ne 'NTFS') { throw 'Expected local NTFS.' }
$log = Join-Path $Results 'startup.txt'
foreach ($path in $env:GITHUB_WORKSPACE, $artifacts, $Work, $Results, $log, $package, $Program) {
    Assert-PlainPath $path
}

# The undo view shows the final volume path. Query the test objects, never open a path read from a dialog.
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
namespace FastFilesCheck {
    public sealed class ReturnItem {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
            uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint size, uint flags);
        [DllImport("kernel32.dll")]
        static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, [Out] byte[] info, uint size);
        public readonly string Id, Path;
        public ReturnItem(string name) {
            // Read attributes, share all, open existing file or directory without following a final reparse point.
            using var file = CreateFileW(name, 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            var info = new byte[24]; // FILE_ID_INFO: volume serial and 128-bit file ID
            var path = new StringBuilder(512);
            if (file.IsInvalid || !GetFileInformationByHandleEx(file, 18, info, 24) ||
                (BitConverter.ToUInt64(info, 8) | BitConverter.ToUInt64(info, 16)) == 0 ||
                GetFinalPathNameByHandleW(file, path, 512, 1) is 0 or >= 512)
                throw new InvalidOperationException("Could not confirm a synthetic item's identity.");
            Id = Convert.ToHexString(info);
            Path = path.ToString();
        }
    }
}
'@

function Assert-ReturnItems {
    foreach ($path in $Work, $folder, $source, $destination) { Assert-PlainPath $path }
    if ([FastFilesCheck.ReturnItem]::new($source).Id -cne $sourceId -or
        [FastFilesCheck.ReturnItem]::new($destination).Id -cne $destinationId) { throw 'A test folder was replaced.' }
    $dirs = @(Get-ChildItem -LiteralPath $source -Force)
    $files = @(Get-ChildItem -LiteralPath $destination -Force)
    if ($files.Count -ne 1 -or $files[0].PSIsContainer -or !$files[0].Name.Equals($fileName, [StringComparison]::Ordinal) -or
        $dirs.Count -ne [int][bool]$folderName) { throw 'Unexpected synthetic directory contents.' }
    $file = $files[0].FullName
    Assert-PlainPath $file
    if ([FastFilesCheck.ReturnItem]::new($file).Id -cne $original.Id -or $files[0].Length -ne 4 -or
        [IO.File]::ReadAllText($file) -cne 'mint') { throw 'The original test file changed.' }
    if (!$folderName) { return }
    $dir = $dirs[0]
    Assert-PlainPath $dir.FullName
    if (!$dir.PSIsContainer -or !$dir.Name.Equals($folderName, [StringComparison]::Ordinal) -or
        [FastFilesCheck.ReturnItem]::new($dir.FullName).Id -cne $created.Id -or
        (Get-ChildItem -LiteralPath $dir.FullName -Force)) { throw 'Expected the same empty directory.' }
}

function Send-ReturnKey([string]$Active, [string]$Keys) {
    Assert-ReturnItems
    $left = if ($folderName) { $leftTotal } else { '0 個檔案，0 B' }
    $selected = if ($Keys -eq '{F2}') { '1 個已選，4 B' } else { '' }
    Wait-Views $Active $left $rightTotal $selected
    Assert-Front $window
    [System.Windows.Forms.SendKeys]::SendWait($Keys)
}

function Start-NamedOperation([string]$Prompt, [string]$Verb, [string]$Before, [string]$After) {
    $dialog = Wait-Dialog $Prompt PromptValue
    $edit = Find-Control $dialog PromptValue
    $value = $edit.GetCurrentPattern([ValuePattern]::Pattern)
    if ($value.Current.Value -cne $Before) { throw 'The name prompt addressed another item.' }
    Assert-Front $dialog.Handle
    $value.SetValue($After)
    Wait-Until { $value.Current.Value -ceq $After } 'The requested name was not entered.'
    Invoke-Choice $dialog PromptOk '確定'

    $dialog = Wait-Dialog ('確認' + $Verb) OperationQuestion
    $plan = if ($Before) { "來源　「$destination\$Before」" + $lf + "預定位置　「$destination\$After」" }
        else { "預定位置　「$source\$After」" }
    if ((Read-Label $dialog OperationQuestion) -cne ('要' + $Verb + '這 1 項嗎？') -or
        !(Read-Label $dialog OperationDetail).Equals($plan, [StringComparison]::Ordinal) -or
        (Find-Control $dialog OperationLeftOut) -or (Find-Control $dialog OperationWarnings)) {
        throw 'Unexpected plan for the synthetic name.'
    }
    Assert-ReturnItems
    Invoke-Choice $dialog OperationProceed $Verb
    $result = Wait-Dialog ($Verb + '結果') OperationSummary
    if ((Read-Label $result OperationSummary) -cne ($Verb + ' 1 項　完成 1')) { throw 'Expected one completed item.' }
    return $result
}

function Start-Return([string]$Detail, [switch]$Restore) {
    $title, $summary, $button = if ($Restore) {
        '還原保留資料夾', '共 1 筆保留紀錄，其中 1 筆可嘗試還原。', '還原這一項'
    }
    else { '復原', '最近一批完成 1 項，其中 1 項可嘗試復原。', '復原這一項' }
    $dialog = Wait-Dialog $title UndoSummary
    if ((Read-Label $dialog UndoSummary) -cne $summary -or
        !(Read-Label $dialog OperationDetail).Equals($Detail, [StringComparison]::Ordinal)) {
        throw 'Unexpected undo or restoration target.'
    }
    Assert-ReturnItems
    Invoke-Choice $dialog UndoConfirm $button
    Wait-Dialog '復原結果' OperationDetail
}

function Close-Result($Dialog, [string]$Detail) {
    if (!(Read-Label $Dialog OperationDetail).Equals($Detail, [StringComparison]::Ordinal)) {
        throw 'Unexpected operation result or location.'
    }
    Assert-ReturnItems
    Invoke-Choice $Dialog OperationClose '關閉'
}

$folder = (New-Item -ItemType Directory -Path (Join-Path $Work ('Return-' + [guid]::NewGuid().ToString('N')))).FullName
$source = (New-Item -ItemType Directory -Path (Join-Path $folder 'Folders')).FullName
$destination = (New-Item -ItemType Directory -Path (Join-Path $folder 'Names')).FullName
foreach ($path in $folder, $source, $destination) { Assert-PlainPath $path }
$sourceId = [FastFilesCheck.ReturnItem]::new($source).Id
$destinationId = [FastFilesCheck.ReturnItem]::new($destination).Id
$leftTotal = '1 個資料夾、0 個檔案，0 B'
$rightTotal = '1 個檔案，4 B'
$lf = [string][char]10
$folderName = ''
$initial = $fileName = 'White birch.txt'
$changed = '柳樹.txt'
$filePath = Join-Path $destination $fileName
$stream = [IO.File]::Open($filePath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try { $stream.Write([Text.Encoding]::ASCII.GetBytes('mint'), 0, 4) }
finally { $stream.Dispose() }
$original = [FastFilesCheck.ReturnItem]::new($filePath)
Assert-ReturnItems
$app = Start-App ('"{0}" "{1}"' -f $source, $destination)
$window = Get-Window $app

Send-ReturnKey $source '{F7}'
$newName = '新苗'
$result = Start-NamedOperation '新資料夾' '建立資料夾' '' $newName
$folderName = $newName
$created = [FastFilesCheck.ReturnItem]::new((Join-Path $source $folderName))
Close-Result $result ("建立資料夾完成。" + $lf + "目的地　「$source\$folderName」")

Send-ReturnKey $source '^z'
$result = Start-Return ('若這個空資料夾未使用過，會在原處另名保留。之後可還原，保留的資料夾不會自動清除。' + $lf +
    "新建資料夾　「$($created.Path)」")
Assert-PlainPath $source
$kept = @(Get-ChildItem -LiteralPath $source -Force)
if ($kept.Count -ne 1 -or $kept[0].Name -cnotmatch '^FastFiles-保留-[0-9a-f]{32}$') { throw 'Expected one retained folder.' }
$folderName = $kept[0].Name
$keptPath = [IO.Path]::Combine([IO.Path]::GetDirectoryName($created.Path), $folderName)
Close-Result $result ('復原完成。' + $lf + "原位置　「$($created.Path)」" + $lf + "保留位置　「$keptPath」" + $lf +
    '資料夾已改名保留，不會自動清除。可嘗試還原，不會覆寫同名項目。')

Send-ReturnKey $source '^k'
$condition = [PropertyCondition]::new([AutomationElement]::NameProperty, '路徑、檔名或指令')
Wait-Until {
    $box = [AutomationElement]::FromHandle($window).FindFirst([TreeScope]::Descendants, $condition)
    $box -and $box.Current.ProcessId -eq $app.Id -and $box.Current.HasKeyboardFocus
} 'Expected the command box.'
$command = [AutomationElement]::FromHandle($window).FindFirst([TreeScope]::Descendants, $condition)
$value = $command.GetCurrentPattern([ValuePattern]::Pattern)
Assert-Front $window
$value.SetValue('還原保留的資料夾')
Wait-Until { [FastFilesCheck.Input]::ShowsResult($window, $app.Id) } 'Expected one restoration command.'
Assert-ReturnItems
if (!$command.Current.HasKeyboardFocus -or $value.Current.Value -cne '還原保留的資料夾') { throw 'The command changed.' }
Assert-Front $window
[System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
$result = Start-Return ('將資料夾還原到原位置。若原名已被占用，會停止還原。' + $lf +
    "上次保留位置　「$keptPath」" + $lf + "原位置　「$($created.Path)」") -Restore
$folderName = $newName
Close-Result $result ('復原完成。' + $lf + "來源　「$keptPath」" + $lf + "目的地　「$($created.Path)」")

Send-ReturnKey $source '{TAB}'
Send-ReturnKey $destination '^a'
Send-ReturnKey $destination '{F2}'
# A change to a program extension must not proceed by default. Never create a program in this test.
$dialog = Wait-Dialog '改名' PromptValue
$value = (Find-Control $dialog PromptValue).GetCurrentPattern([ValuePattern]::Pattern)
if ($value.Current.Value -cne $initial) { throw 'Expected the selected file.' }
Assert-Front $dialog.Handle
$value.SetValue('Spruce.cmd')
Wait-Until { $value.Current.Value -ceq 'Spruce.cmd' } 'Could not set the sample name.'
Invoke-Choice $dialog PromptOk '確定'
$dialog = Wait-Dialog '確認改名' OperationProgramEnding
$button = Find-Control $dialog OperationProceed
if (!$button -or $button.Current.IsEnabled) { throw 'The change to a program name was not gated.' }
Invoke-Choice $dialog OperationProgramEnding '我了解副檔名改變後，開啟這個檔案時可能執行程式或改變開啟方式。' -Check
Wait-Until { $button.Current.IsEnabled } 'The consent did not enable the action.'
Invoke-Choice $dialog OperationCancel '取消'
Wait-Views $destination $leftTotal $rightTotal '1 個已選，4 B' '已取消，未開始檔案操作。' $true $true
Send-ReturnKey $destination '{F2}'
$result = Start-NamedOperation '改名' '改名' $initial $changed
$fileName = $changed
Close-Result $result ('改名完成。' + $lf + "來源　「$filePath」" + $lf + "目的地　「$destination\$changed」")

Send-ReturnKey $destination '^z'
$changedPath = [IO.Path]::Combine([IO.Path]::GetDirectoryName($original.Path), $changed)
$result = Start-Return ('將這一項改回原名稱。' + $lf + "操作後位置　「$changedPath」" + $lf + "預定復原位置　「$($original.Path)」")
$fileName = $initial
Close-Result $result ('復原完成。' + $lf + "來源　「$changedPath」" + $lf + "目的地　「$($original.Path)」")
Wait-Views $destination $leftTotal $rightTotal
Assert-Front $window
Close-Window $app
if (!$app.WaitForExit(5000) -or $app.ExitCode -ne 0) { throw 'The return window did not close normally.' }
Assert-ReturnItems
Assert-PlainPath $log
'File return checks passed for new folder retention, restoration and single-file rename undo.' | Tee-Object -FilePath $log -Append

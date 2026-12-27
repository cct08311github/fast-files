# Called only after the command-box check has released its isolated profile and application.
using namespace System.Windows.Automation
param([Parameter(Mandatory)][string]$Work, [Parameter(Mandatory)][string]$Results)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or !$journalDesktop -or $env:CI -ne 'true' -or $env:GITHUB_ACTIONS -ne 'true' -or
    $env:RUNNER_OS -ne 'Windows' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $MyInvocation.ScriptName -ne (Join-Path $PSScriptRoot 'check-command-box.ps1') -or
    $env:GITHUB_WORKSPACE -ne (Split-Path $PSScriptRoot)) {
    throw 'Expected the hosted keyboard test desktop.'
}
$artifacts = Join-Path $env:GITHUB_WORKSPACE 'artifacts'
$homeFolder = Join-Path $env:LOCALAPPDATA 'FastFiles'
$tree = Join-Path $Work 'CommandBox'
$one = Join-Path $tree 'TreeA\InA'
$two = Join-Path $tree 'TreeB\InB'
$three = Join-Path $tree 'Lookup'
$package = Join-Path $artifacts 'FastFiles'
if ((Split-Path $Work) -ne $artifacts -or (Split-Path $Work -Leaf) -cnotmatch '^windows-[0-9a-f]{32}$' -or
    $Results -ne (Join-Path $artifacts 'results') -or $Program -ne (Join-Path $package 'FastFiles.exe') -or
    $reports -ne $homeFolder -or [IO.Path]::GetFullPath($state) -ne (Join-Path $homeFolder 'state.txt') -or !$app.HasExited -or
    (Get-Process FastFiles -ErrorAction SilentlyContinue)) {
    throw 'Unexpected workspace test environment.'
}
foreach ($path in $env:GITHUB_WORKSPACE, $artifacts, $Work, $Results, (Join-Path $Results 'startup.txt'),
    $package, $Program, $homeFolder, $state, $tree, (Split-Path $one), (Split-Path $two), $one, $two, $three) {
    if ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'The workspace test path is redirected.'
    }
}

function Assert-WorkspaceWindow([IntPtr]$Handle) {
    if ($Handle -eq [IntPtr]::Zero -or $app.HasExited -or $app.Path -ne $Program -or
        [FastFilesCheck.Input]::Front($app.Id) -ne $Handle) { throw 'Unexpected active workspace window.' }
}

function Get-WorkspaceControl([IntPtr]$Handle, [string]$Id, [switch]$ByName) {
    Assert-WorkspaceWindow $Handle
    $property = if ($ByName) { [AutomationElement]::NameProperty } else { [AutomationElement]::AutomationIdProperty }
    $view = [AutomationElement]::FromHandle($Handle)
    $match = $view.FindFirst([TreeScope]::Descendants, [PropertyCondition]::new($property, $Id))
    if ($match -and $match.Current.ProcessId -eq $app.Id -and !$match.Current.IsOffscreen -and $match.Current.IsEnabled) {
        return $match
    }
}

function Invoke-WorkspaceControl([IntPtr]$Handle, [string]$Id, [switch]$ByName) {
    Wait-Until { $null -ne (Get-WorkspaceControl $Handle $Id -ByName:$ByName) } 'Workspace control unavailable.'
    $button = Get-WorkspaceControl $Handle $Id -ByName:$ByName
    $invoke = $button.GetCurrentPattern([InvokePattern]::Pattern)
    Assert-WorkspaceWindow $Handle
    $invoke.Invoke()
}

function Wait-WorkspacePane([string]$Folder) {
    Wait-Until {
        $app.Refresh()
        if ($app.HasExited -or $app.Path -ne $Program) { throw 'Workspace test process ended early.' }
        if ([FastFilesCheck.Input]::Front($app.Id) -ne $window -or $app.MainWindowHandle -ne $window -or
            !$app.MainWindowTitle.EndsWith('　' + $Folder, [StringComparison]::Ordinal)) { return $false }
        $view = [AutomationElement]::FromHandle($window)
        $match = [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, 'PaneTotals')
        $panes = $view.FindAll([TreeScope]::Descendants, $match)
        $panes.Count -eq 2 -and @($panes | Where-Object { $_.Current.IsOffscreen -or $_.Current.ProcessId -ne $app.Id }).Count -eq 0
    } 'The requested workspace panes did not return.'
}

function Open-Workspaces([switch]$Keyboard) {
    Assert-WorkspaceWindow $window
    $title = '儲存與切換工作區'
    if ($Keyboard) {
        Send-Key '^k' -Target $window
        $found = @{}
        Wait-Until {
            $found.Box = Get-WorkspaceControl $window '路徑、檔名或指令' -ByName
            $found.Box -and $found.Box.Current.HasKeyboardFocus
        } 'Workspace command did not receive focus.'
        $command = $found.Box
        $edit = $command.GetCurrentPattern([ValuePattern]::Pattern)
        $edit.SetValue($title)
        Wait-Until {
            $command.Current.HasKeyboardFocus -and $edit.Current.Value -ceq $title -and
                [FastFilesCheck.Input]::ShowsResult($window, $app.Id)
        } 'No workspace command.'
        Send-Key '{ENTER}' -Target $window
    }
    else { Invoke-WorkspaceControl $window $title -ByName }
    Wait-Until {
        $handle = [FastFilesCheck.Input]::Front($app.Id)
        if ($handle -eq [IntPtr]::Zero -or $handle -eq $window) { return $false }
        $null -ne (Get-WorkspaceControl $handle WorkspaceCancel)
    } 'The workspace dialog did not open.'
    $handle = [FastFilesCheck.Input]::Front($app.Id)
    $view = [AutomationElement]::FromHandle($handle)
    if ($view.Current.Name -cne '工作區' -or $view.Current.ProcessId -ne $app.Id -or
        $view.Current.AutomationId -cne 'WorkspaceWindow') { throw 'Wrong workspace dialog.' }
    return $handle
}

function Assert-WorkspaceRecord([IntPtr]$Handle) {
    Wait-Until {
        $detail = Get-WorkspaceControl $Handle OperationDetail
        if (!$detail) { return $false }
        $text = $detail.Current.Name
        $text.Replace("`r`n", "`n").StartsWith("青杉`n", [StringComparison]::Ordinal) -and
            $text.Contains($one) -and $text.Contains($two) -and $text.Contains($three) -and $text.Contains('鎖定')
    } 'Saved workspace folders, name or tab locks were lost.'
}

function Wait-WorkspaceNotice([string]$Expected) {
    Wait-Until {
        $notice = Get-WorkspaceControl $window $Expected -ByName
        if ($notice -and $notice.Current.AutomationId -ceq 'PaneNotice' -and $notice.Current.Name -ceq $Expected) { return $true }
        if (Get-WorkspaceControl $window '畫面已變更，請重新選擇工作區。' -ByName) { throw 'Workspace view changed during confirmation.' }
        if (Get-WorkspaceControl $window '已更新這個視窗，未能確認畫面紀錄已寫入。重新開啟時可能仍顯示舊紀錄。' -ByName) {
            throw 'Workspace persistence reported a failure.'
        }
        if (Get-WorkspaceControl $window '已在這個視窗記住工作區，結束時不會儲存。' -ByName) {
            throw 'Workspace persistence was unavailable.'
        }
        return $false
    } 'The visible workspace confirmation was missing.'
}

function Wait-WorkspaceCount([int]$Expected) {
    Wait-Until {
        if ((Get-Item -LiteralPath $state -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Redirected session state.' }
        $rows = @([IO.File]::ReadAllLines($state) | Where-Object { $_.StartsWith('workspace=', [StringComparison]::Ordinal) })
        $rows.Count -eq $Expected
    } 'Wrong number of workspace records on disk.'
}

Set-State @("left.tab=name,asc,locked,$three", "left.tab=name,asc,free,$one", 'left.active=1',
    "right.tab=name,asc,free,$two", 'active=1')
$app = Start-App
$window = Get-Window $app
Wait-WorkspacePane $two
$dialog = Open-Workspaces -Keyboard
if (!(Get-WorkspaceControl $dialog WorkspaceEmpty)) { throw 'Expected an empty workspace list.' }
$field = Get-WorkspaceControl $dialog WorkspaceName
$field.GetCurrentPattern([ValuePattern]::Pattern).SetValue('青杉')
Invoke-WorkspaceControl $dialog WorkspaceAdd
Wait-WorkspacePane $two
Wait-WorkspaceNotice '已儲存工作區。'
Wait-WorkspaceCount 1
'Workspace save confirmed on screen and on disk.'
Send-Key '{TAB}' -Target $window
Wait-WorkspacePane $one
Send-Key '^{TAB}' -Target $window
Wait-WorkspacePane $three
Close-Window $app
if (!$app.WaitForExit(5000)) { throw 'The first workspace window remained open.' }

$app = Start-App
$window = Get-Window $app
Wait-WorkspacePane $three
$dialog = Open-Workspaces
Assert-WorkspaceRecord $dialog
Invoke-WorkspaceControl $dialog WorkspaceRemove
Invoke-WorkspaceControl $dialog WorkspaceKeep
Invoke-WorkspaceControl $dialog WorkspaceCancel
Wait-WorkspacePane $three
Wait-WorkspaceCount 1
$dialog = Open-Workspaces -Keyboard
Assert-WorkspaceRecord $dialog
Invoke-WorkspaceControl $dialog WorkspaceOpen
Wait-WorkspacePane $two
Send-Key '{TAB}' -Target $window
Wait-WorkspacePane $one
Send-Key '^{TAB}' -Target $window
Wait-WorkspacePane $three
$dialog = Open-Workspaces
Assert-WorkspaceRecord $dialog
Invoke-WorkspaceControl $dialog WorkspaceRemove
Invoke-WorkspaceControl $dialog WorkspaceConfirm
Wait-WorkspacePane $three
Wait-WorkspaceNotice '已移除工作區紀錄，資料夾與檔案不受影響。'
Wait-WorkspaceCount 0
$dialog = Open-Workspaces
if (!(Get-WorkspaceControl $dialog WorkspaceEmpty)) { throw 'A deleted workspace was still offered.' }
Invoke-WorkspaceControl $dialog WorkspaceCancel
Wait-WorkspacePane $three
Close-Window $app
if (!$app.WaitForExit(5000)) { throw 'The second workspace window remained open.' }
Wait-WorkspaceCount 0
'Workspaces saved, restored and removed through the top button and Ctrl+K. Cancel kept the current tabs.' |
    Tee-Object -FilePath (Join-Path $Results 'startup.txt') -Append

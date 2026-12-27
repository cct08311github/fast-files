# Called by check-windows.ps1 only on its fresh, hosted CI desktop. Never open a run or copy UI text.
using namespace System.Windows.Automation
param([Parameter(Mandatory)][string]$Work, [Parameter(Mandatory)][string]$Results)
$ErrorActionPreference = 'Stop'
if (!$journalDesktop -or $env:CI -ne 'true' -or $env:GITHUB_ACTIONS -ne 'true' -or
    $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'The journal check needs a fresh hosted CI desktop.' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

function Assert-NoJournal {
    # Use the same known folder as FileJournal. Never replace, delete, read or seed a profile journal.
    $local = [Environment]::GetFolderPath('LocalApplicationData', 'DoNotVerify')
    if (!$local -or (Join-Path $local 'FastFiles') -ne $reports -or
        ((Get-Item -LiteralPath $reports -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        (Get-ChildItem -LiteralPath $reports -Force -Filter '*.ffj')) {
        throw 'An empty isolated journal directory is required.'
    }
}

function Assert-TestTarget([IntPtr]$Handle) {
    if ($Handle -eq [IntPtr]::Zero -or $app.HasExited -or [FastFilesCheck.Input]::Front($app.Id) -ne $Handle) {
        throw 'The journal input target changed.'
    }
}

function Get-TestWindow([IntPtr]$Handle) {
    Assert-TestTarget $Handle
    $root = [AutomationElement]::FromHandle($Handle)
    if ($root.Current.ProcessId -ne $app.Id) { throw 'Unexpected journal window process.' }
    $root
}

function Send-TestKey([IntPtr]$Handle, [string]$Keys, $Edit) {
    if ($Edit -and ($Edit.Current.ProcessId -ne $app.Id -or !$Edit.Current.HasKeyboardFocus)) {
        throw 'The journal keyboard focus changed.'
    }
    Assert-TestTarget $Handle
    [System.Windows.Forms.SendKeys]::SendWait($Keys)
}

function Find-JournalControl([string]$Id) {
    $match = [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, $Id)
    (Get-TestWindow $dialog).FindFirst([TreeScope]::Descendants, $match)
}

function Assert-EmptyJournal {
    $empty = [PropertyCondition]::new([AutomationElement]::NameProperty, '目前找不到可列出的操作紀錄檔。')
    Wait-Until {
        $status = Find-JournalControl JournalStatus
        $status -and $status.FindFirst([TreeScope]::Element, $empty)
    } 'The journal did not show the empty state.'
    foreach ($id in 'JournalRuns', 'JournalView', 'JournalFirst', 'JournalPrevious', 'JournalNext', 'JournalClose') {
        $enabled = $id -in 'JournalRuns', 'JournalFirst', 'JournalClose'
        Wait-Until {
            $item = Find-JournalControl $id
            $item -and !$item.Current.IsOffscreen -and $item.Current.IsEnabled -eq $enabled
        } "Unexpected empty journal control: $id."
    }
}

Assert-NoJournal
$folder = (New-Item -ItemType Directory -Path (Join-Path $Work 'Journal')).FullName
# Explicit empty panes avoid restoring a session. Do not use the clipboard or capture a screenshot.
$app = Start-App ('"{0}" "{0}"' -f $folder)
$window = Get-Window $app
$focused = [PropertyCondition]::new([AutomationElement]::HasKeyboardFocusProperty, $true)
$namedFilter = [PropertyCondition]::new([AutomationElement]::NameProperty, '篩選目前的資料夾')
$namedCommand = [PropertyCondition]::new([AutomationElement]::NameProperty, '路徑、檔名或指令')
$targets = @{}
Wait-Until {
    $main = Get-TestWindow $window
    $targets.Filter = $main.FindFirst([TreeScope]::Descendants, $focused)
    $targets.Command = $main.FindFirst([TreeScope]::Descendants, $namedCommand)
    $targets.Filter -and $targets.Filter.FindFirst([TreeScope]::Element, $namedFilter) -and
        $targets.Command -and $targets.Command.Current.ProcessId -eq $app.Id
} 'The journal test did not find the command box and focused pane filter.'
$filter = $targets.Filter
$command = $targets.Command

# A complete command can still be dismissed. A single Enter must then open the modal window once.
foreach ($cancel in $true, $false) {
    Send-TestKey $window '^k' $filter
    Wait-Until { $command.Current.HasKeyboardFocus } 'Ctrl+K did not focus the command box.'
    Assert-TestTarget $window
    $command.GetCurrentPattern([ValuePattern]::Pattern).SetValue('操作紀錄')
    Wait-Until { [FastFilesCheck.Input]::ShowsResult($window, $app.Id) } 'The journal command did not appear.'
    if ($cancel) {
        Send-TestKey $window '{ESC}' $command
    }
    else {
        Assert-NoJournal
        Send-TestKey $window '{ENTER}' $command
        Wait-Until {
            $front = [FastFilesCheck.Input]::Front($app.Id)
            $front -ne [IntPtr]::Zero -and $front -ne $window
        } 'The journal window did not open.'
        $dialog = [FastFilesCheck.Input]::Front($app.Id)
        Assert-EmptyJournal
        Send-TestKey $dialog '{ESC}'
    }
    Wait-Until {
        [FastFilesCheck.Input]::Front($app.Id) -eq $window -and $filter.Current.HasKeyboardFocus
    } 'Escape did not return to the original pane filter.'
}
Close-Window $app
if (!$app.WaitForExit(5000) -or $app.ExitCode -ne 0) { throw 'The journal test window did not close normally.' }
Assert-NoJournal
'Ctrl+K journal: cancel, empty catalog, disabled actions and Escape to the same pane passed.' | Tee-Object "$Results/startup.txt" -Append

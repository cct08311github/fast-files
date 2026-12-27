# Called by check-command-box.ps1 on its isolated desktop. Inspect the actual published windows through UI Automation.
using namespace System.Windows.Automation
param([Parameter(Mandatory)][string]$Folder)
$ErrorActionPreference = 'Stop'
if ($env:CI -ne 'true' -or !$app -or $app.HasExited -or [FastFilesCheck.Input]::Front($app.Id) -ne $window) {
    throw 'The preview checks need the foreground FastFiles test window on the CI desktop.'
}
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

function Read-Control([IntPtr]$Handle, [string]$Id) {
    if ($app.HasExited -or [FastFilesCheck.Input]::Front($app.Id) -ne $Handle) { throw 'Unexpected foreground window.' }
    $view = [AutomationElement]::FromHandle($Handle)
    if ($view.Current.ProcessId -ne $app.Id) { throw 'Unexpected preview process.' }
    $match = [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, $Id)
    $view.FindFirst([TreeScope]::Descendants, $match)
}

function Assert-Label([IntPtr]$Handle, [string]$Id, [string]$Value) {
    Wait-Until {
        $item = Read-Control $Handle $Id
        $item -and $item.Current.Name -ceq $Value
    } "Unexpected preview label: $Id."
}

function Assert-Page([IntPtr]$Handle, [string]$File, [string]$Status, [byte[]]$Bytes) {
    Assert-Label $Handle PreviewStatus $Status
    Assert-Label $Handle PreviewFile $File
    $expected = [Convert]::ToHexString($Bytes)
    Wait-Until {
        $hex = Read-Control $Handle PreviewHex
        $hex -and ($hex.Current.Name -replace '\s', '') -ceq $expected
    } 'The hex column did not show exactly the expected bytes.'
    # Assert-Clear takes an absent column for a hidden one; here the names it looks for must be found.
    Wait-Until {
        (Read-Control $Handle PreviewAscii) -and (Read-Control $Handle PreviewPositions)
    } 'A preview column was not found.'
}

function Assert-Clear([IntPtr]$Handle, [string]$Status) {
    Assert-Label $Handle PreviewStatus $Status
    foreach ($id in 'PreviewHex', 'PreviewAscii', 'PreviewPositions') {
        if ((Read-Control $Handle $id).Current.Name) { throw 'A previous preview remained on the screen.' }
    }
}

function Open-Preview {
    Send-Key '{F3}' -Target $window
    Wait-Until {
        $front = [FastFilesCheck.Input]::Front($app.Id)
        $front -ne [IntPtr]::Zero -and $front -ne $window
    } 'F3 did not open a dialog.'
    [FastFilesCheck.Input]::Front($app.Id)
}

function Close-Preview {
    Send-Key '{ESC}' -Target $dialog
    Wait-Until { [FastFilesCheck.Input]::Front($app.Id) -eq $window } 'Escape did not return to the file list.'
}

New-Item -ItemType Directory -Path $Folder | Out-Null
$alder = 'alder731.bin'
$birch = 'birch200.docx'
$long = 'cypress' + ('-leaf' * 21) + '.cmd'
$empty = 'elm016.data'
$files = @{
    $alder = [byte[]]((0..255) + (255..0) + 84)
    $birch = [Text.Encoding]::ASCII.GetBytes('FOLIO')
    $long = [Text.Encoding]::ASCII.GetBytes('rem FOLIO' + ('z' * 248))
    $empty = [byte[]]::new(0)
}
foreach ($name in $files.Keys) { [IO.File]::WriteAllBytes((Join-Path $Folder $name), $files[$name]) }
Send-Key '^k'
Set-BoxText $Folder
Send-Key '{ENTER}'
Wait-Title $app $Folder 'The preview folder did not open.'
Assert-Names $alder 'The first preview file did not load.' '{HOME}{DOWN}'
$sentinel = 'no-copy-4842'
Set-Clipboard -Value $sentinel

$firstPage = '第 1 / 3 頁　1–256 / 513 位元組'
$secondPage = '第 2 / 3 頁　257–512 / 513 位元組'
$lastPage = '第 3 / 3 頁　513–513 / 513 位元組'
$folio = '第 1 / 1 頁　1–5 / 5 位元組'
$dialog = Open-Preview
Assert-Page $dialog $alder $firstPage (0..255)
Save-Screen 'preview'
Send-Key '^g' -Target $dialog
Wait-Until {
    $front = [FastFilesCheck.Input]::Front($app.Id)
    $front -ne [IntPtr]::Zero -and $front -ne $window -and $front -ne $dialog
} 'The page prompt did not open.'
$prompt = [FastFilesCheck.Input]::Front($app.Id)
if ($prompt -eq [IntPtr]::Zero -or $prompt -eq $window -or $prompt -eq $dialog -or
    [AutomationElement]::FromHandle($prompt).Current.Name -cne '跳頁') { throw 'Unexpected page prompt.' }
Send-Key '2{ENTER}' -Target $prompt
Wait-Until { [FastFilesCheck.Input]::Front($app.Id) -eq $dialog } 'Jump did not return to F3.'
Assert-Page $dialog $alder $secondPage (255..0)
Send-Key '{PGDN}' -Target $dialog
Assert-Page $dialog $alder $lastPage @(84)
Assert-Label $dialog PreviewAscii 'T'
Send-Key '{PGUP}' -Target $dialog
Assert-Page $dialog $alder $secondPage (255..0)
Send-Key '{END}' -Target $dialog
Assert-Page $dialog $alder $lastPage @(84)
Send-Key '{HOME}' -Target $dialog
Assert-Page $dialog $alder $firstPage (0..255)

# A narrow view has 32 rows. The keyboard must reach the bottom without paging past any data.
if (![FastFilesCheck.Input]::Size($dialog, $app.Id, 480, 360)) { throw 'Could not narrow F3.' }
Wait-Until { (Read-Control $dialog PreviewPositions).Current.Name.EndsWith('000000F8') } 'Expected eight bytes per line.'
$top = (Read-Control $dialog PreviewPositions).Current.BoundingRectangle.Top
Send-Key '{DOWN 36}' 450 -Target $dialog
Wait-Until {
    $body = (Read-Control $dialog PreviewScroll).Current.BoundingRectangle
    $rows = (Read-Control $dialog PreviewPositions).Current.BoundingRectangle
    $body.Height -gt 0 -and $rows.Top -lt $top -and $rows.Bottom -le $body.Bottom + 2 -and $rows.Bottom -gt $body.Top
} 'The last bytes could not be reached with arrow keys.'
Assert-Page $dialog $alder $firstPage (0..255)
Save-Screen 'preview-narrow'
Close-Preview
'Raw preview: F3, jump, paging and narrow keyboard scrolling passed.' | Tee-Object "$Results/startup.txt" -Append

Send-Key '^q'
Assert-Page $window $alder $firstPage (0..255)
Send-Key ' '
Send-Key '{DOWN}' 550
Assert-Page $window $alder $firstPage (0..255)
Send-Key ' '
Assert-Clear $window '已選取多個項目，請只選一個檔案。'
Send-Key '{ESC}'
Assert-Page $window $birch $folio $files[$birch]
Assert-Label $window PreviewAscii 'FOLIO'
$dialog = Open-Preview
Assert-Page $dialog $birch $folio $files[$birch]
Close-Preview
Assert-Page $window $birch $folio $files[$birch]
Send-Key ' '
Send-Key 'alder' 600
Assert-Clear $window '已選取的項目未顯示，請先展開或清除篩選。'
Send-Key '{ESC}'
Assert-Page $window $birch $folio $files[$birch]
Send-Key '{ESC}'
Send-Key '{END}'
Assert-Clear $window '空白檔案，0 位元組'
Assert-Label $window PreviewFile $empty
Send-Key '{HOME}'
Assert-Clear $window '請選取一個檔案。'
Send-Key '{DOWN}{DOWN}'
Assert-Page $window $birch $folio $files[$birch]
Send-Key '{TAB}'
Wait-Title $app "$b\InB" 'Tab did not restore the covered pane.'
Send-Key '{END}'
Assert-Clear $window '空白檔案，0 位元組'
Assert-Label $window PreviewFile $needle
Send-Key '{TAB}'
Wait-Title $app $Folder 'Tab did not return to the preview folder.'
Assert-Page $window $birch $folio $files[$birch]
Send-Key '{DOWN}'
$longStatus = '第 1 / 2 頁　1–256 / 257 位元組'
Assert-Page $window $long $longStatus ($files[$long][0..255])
Assert-Label $window PreviewTitle '快速預覽　原始位元組　程式檔 .cmd'
Send-Key '^+v'
if (![FastFilesCheck.Input]::Size($window, $app.Id, 760, 420)) { throw 'Could not resize the stacked window.' }
Wait-Until {
    $body = (Read-Control $window PreviewScroll).Current.BoundingRectangle
    $rows = (Read-Control $window PreviewPositions).Current.BoundingRectangle
    $next = (Read-Control $window NextPage).Current
    $body.Width -gt 580 -and $body.Bottom -ge $rows.Top + 17 -and $rows.Top -ge $body.Top -and
        $next.IsEnabled -and !$next.IsOffscreen -and $next.BoundingRectangle.Height -gt 0
} 'No room for the bytes or page keys in the stacked layout.'
Assert-Page $window $long $longStatus ($files[$long][0..255])
Save-Screen 'preview-stacked'
Send-Key '^+v'
Send-Key '^q'
Wait-Until { !(Read-Control $window PreviewStatus) } 'The quick view stayed open.'
if ((Get-Clipboard -Raw) -cne $sentinel) { throw 'Preview changed the clipboard.' }
Assert-Names $long 'Closing the quick view changed the current file.'
'Raw preview: marks, filters, blank files, focus, Tab, dialog return, stacked view and clipboard passed.' | Tee-Object "$Results/startup.txt" -Append

& "$PSScriptRoot/check-file-comparison.ps1" -Work $Work -Results $Results -Preview $Folder -Samples $files

# Verify the entire fixture before changing one synthetic file between pages.
if (@(Get-ChildItem $Folder -Force).Count -ne $files.Count) { throw 'Preview changed the file count.' }
foreach ($name in $files.Keys) {
    $read = [IO.File]::ReadAllBytes((Join-Path $Folder $name))
    if ([Convert]::ToHexString($read) -cne [Convert]::ToHexString($files[$name])) { throw 'Preview changed a file.' }
}
Assert-Names $alder 'Could not reselect the first file.' '{HOME}{DOWN}'
$dialog = Open-Preview
Assert-Page $dialog $alder $firstPage (0..255)
[IO.File]::WriteAllBytes((Join-Path $Folder $alder), [byte[]](0..32))
Send-Key '{PGDN}' -Target $dialog
Assert-Clear $dialog '清單或檔案已變更，請重新整理後再選取。'
Close-Preview
'Raw preview: all fixture bytes preserved and a subsequent change cleared the page.' | Tee-Object "$Results/startup.txt" -Append

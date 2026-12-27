# Run inside the existing preview check, before it deliberately changes the first page's source.
using namespace System.Windows.Automation
param([Parameter(Mandatory)][string]$Work, [Parameter(Mandatory)][string]$Results,
      [Parameter(Mandatory)][string]$Preview, [Parameter(Mandatory)][hashtable]$Samples)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or !$journalDesktop -or $env:CI -ne 'true' -or $env:GITHUB_ACTIONS -ne 'true' -or
    $env:RUNNER_OS -ne 'Windows' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $MyInvocation.ScriptName -ne (Join-Path $PSScriptRoot 'check-preview.ps1') -or
    $env:GITHUB_WORKSPACE -ne (Split-Path $PSScriptRoot)) {
    throw 'The comparison check requires the hosted preview test desktop.'
}

$artifacts = Join-Path $env:GITHUB_WORKSPACE 'artifacts'
$package = Join-Path $artifacts 'FastFiles'
$tree = Join-Path $Work 'CommandBox'
$originalRight = Join-Path $tree 'TreeB\InB'
$log = Join-Path $Results 'startup.txt'
if ((Split-Path $Work) -ne $artifacts -or (Split-Path $Work -Leaf) -cnotmatch '^windows-[0-9a-f]{32}$' -or
    $Results -ne (Join-Path $artifacts 'results') -or $Program -ne (Join-Path $package 'FastFiles.exe') -or
    $Preview -ne (Join-Path $tree 'BytePreview') -or !$app -or $app.HasExited -or $app.Path -ne $Program -or
    !$window -or $window -eq [IntPtr]::Zero -or [FastFilesCheck.Input]::Front($app.Id) -ne $window) {
    throw 'Expected the packaged preview window and isolated comparison folders.'
}
$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($Work))
if ($drive.DriveType -ne [IO.DriveType]::Fixed -or $drive.DriveFormat -ne 'NTFS') {
    throw 'The comparison check needs a local NTFS test drive.'
}

function Assert-ComparisonPath([string]$Path) {
    if ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'A comparison test path is redirected.'
    }
}
foreach ($path in $env:GITHUB_WORKSPACE, $artifacts, $Work, $Results, $log, $package, $Program,
         $tree, $Preview, (Split-Path $originalRight), $originalRight) { Assert-ComparisonPath $path }

# Set the command edit through its value pattern. Do not read or replace the desktop clipboard.
if (!('FastFilesCheck.ComparisonClipboard' -as [type])) {
    Add-Type -Namespace FastFilesCheck -Name ComparisonClipboard -MemberDefinition @'
[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
[DllImport("user32.dll")] public static extern uint GetClipboardSequenceNumber();
'@
}
$sequence = [FastFilesCheck.ComparisonClipboard]::GetClipboardSequenceNumber()
function Assert-ComparisonTarget([IntPtr]$Handle) {
    if (!$sequence -or [FastFilesCheck.ComparisonClipboard]::GetClipboardSequenceNumber() -ne $sequence) {
        throw 'The clipboard changed during the comparison check.'
    }
    if ($Handle -eq [IntPtr]::Zero -or $app.HasExited -or $app.Path -ne $Program -or
        [FastFilesCheck.Input]::Front($app.Id) -ne $Handle) {
        throw 'The comparison input target changed.'
    }
}

$stamps = @{}
function Assert-ComparisonFiles([string]$Path, [hashtable]$Expected) {
    Assert-ComparisonPath $Path
    $entries = @(Get-ChildItem -LiteralPath $Path -Force)
    if ($entries.Count -ne $Expected.Count) { throw 'The comparison fixture changed size.' }
    foreach ($name in $Expected.Keys) {
        $entry = $entries | Where-Object { $_.Name.Equals($name, [StringComparison]::Ordinal) }
        if (!$entry -or $entry.PSIsContainer -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            $entry.Length -ne $Expected[$name].Length) {
            throw 'Unexpected item in the comparison fixture.'
        }
        $bytes = [IO.File]::ReadAllBytes($entry.FullName)
        $stamp = '{0}/{1}/{2}' -f $entry.CreationTimeUtc.Ticks, $entry.LastWriteTimeUtc.Ticks, $entry.Attributes
        if (!$stamps.ContainsKey($entry.FullName)) { $stamps[$entry.FullName] = $stamp }
        if ($stamp -cne $stamps[$entry.FullName] -or
            [Convert]::ToHexString($bytes) -cne [Convert]::ToHexString($Expected[$name])) {
            throw 'A comparison source changed.'
        }
    }
}

$title = '比對兩個檔案的內容'
$ready = [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, 'PaneTotals')
$filterName = [PropertyCondition]::new([AutomationElement]::NameProperty, '篩選目前的資料夾')
$commandName = [PropertyCondition]::new([AutomationElement]::NameProperty, '路徑、檔名或指令')
Assert-ComparisonTarget $window
$main = [AutomationElement]::FromHandle($window)
if ($main.Current.ProcessId -ne $app.Id) { throw 'Unexpected comparison process.' }
$filters = @($main.FindAll([TreeScope]::Descendants, $filterName) | Sort-Object { $_.Current.BoundingRectangle.Left })
$command = $main.FindFirst([TreeScope]::Descendants, $commandName)
if ($filters.Count -ne 2 -or !$command -or $command.Current.ProcessId -ne $app.Id -or
    $filters[0].Current.BoundingRectangle.Right -ge $filters[1].Current.BoundingRectangle.Left) {
    throw 'Expected two side-by-side filters and the command box.'
}
$left, $right = $filters

function Test-ComparisonFocus($Edit) {
    $Edit.Current.ProcessId -eq $app.Id -and !$Edit.Current.IsOffscreen -and $Edit.Current.HasKeyboardFocus
}

function Wait-ComparisonPane($Edit, [string]$Path) {
    Wait-Until {
        $app.Refresh()
        if ($app.HasExited) { throw 'The comparison window exited early.' }
        if ([FastFilesCheck.Input]::Front($app.Id) -ne $window -or $app.MainWindowHandle -ne $window -or
            !$app.MainWindowTitle.EndsWith('　' + $Path, [StringComparison]::Ordinal)) { return $false }
        $totals = $main.FindAll([TreeScope]::Descendants, $ready)
        $totals.Count -eq 2 -and
            @($totals | Where-Object { $_.Current.IsOffscreen -or $_.Current.ProcessId -ne $app.Id }).Count -eq 0 -and
            (Test-ComparisonFocus $Edit) -and
            [string]::IsNullOrEmpty($Edit.GetCurrentPattern([ValuePattern]::Pattern).Current.Value) -and
            !(Read-Control $window PreviewStatus)
    } 'The expected pane and both current listings did not return.'
    Assert-ComparisonTarget $window
}

function Send-ComparisonKey($Edit, [string]$Keys) {
    Assert-ComparisonTarget $window
    if (!(Test-ComparisonFocus $Edit)) { throw 'The comparison keyboard focus changed.' }
    Send-Key $Keys -Target $window
}

function Invoke-ComparisonText($Edit, [string]$Text) {
    Send-ComparisonKey $Edit '^k'
    Wait-Until { Test-ComparisonFocus $command } 'Ctrl+K did not focus the comparison command box.'
    Assert-ComparisonTarget $window
    $value = $command.GetCurrentPattern([ValuePattern]::Pattern)
    $value.SetValue($Text)
    Wait-Until {
        (Test-ComparisonFocus $command) -and $value.Current.Value.Equals($Text, [StringComparison]::Ordinal) -and
            ($Text -cne $title -or [FastFilesCheck.Input]::ShowsResult($window, $app.Id))
    } 'The expected comparison command or path was not ready.'
    Send-ComparisonKey $command '{ENTER}'
}

function Assert-ComparisonRefusal($Edit, [string]$ExpectedRefusal) {
    $note = [PropertyCondition]::new([AutomationElement]::NameProperty, $ExpectedRefusal)
    Wait-Until {
        Assert-ComparisonTarget $window
        try {
            $previous = $main.FindFirst([TreeScope]::Descendants, $note)
            !$previous -or $previous.Current.IsOffscreen
        }
        catch [ElementNotAvailableException] { return $false }
    } 'A previous comparison refusal is still visible.'
    Invoke-ComparisonText $Edit $title
    Wait-Until {
        Assert-ComparisonTarget $window
        try {
            $item = $main.FindFirst([TreeScope]::Descendants, $note)
            $bounds = $main.Current.BoundingRectangle
            $mid = $bounds.Left + $bounds.Width / 2
            (Test-ComparisonFocus $Edit) -and $item -and $item.Current.ProcessId -eq $app.Id -and !$item.Current.IsOffscreen -and
                $item.Current.Name.Equals($ExpectedRefusal, [StringComparison]::Ordinal) -and
                ($item.Current.BoundingRectangle.Left -ge $mid) -eq ($Edit.Current.BoundingRectangle.Left -ge $mid)
        }
        catch [ElementNotAvailableException] { return $false }
    } 'The comparison command did not explain why it was unavailable.'
}

function Assert-Comparison($Edit, [string]$Active, [string]$Other, [string]$Status, [switch]$Button) {
    Wait-ComparisonPane $Edit $Active
    Invoke-ComparisonText $Edit $title
    Wait-Until {
        $front = [FastFilesCheck.Input]::Front($app.Id)
        if ($front -eq [IntPtr]::Zero -or $front -eq $window) { return $false }
        # This read only locates a candidate. Revalidate the foreground, process and clipboard before input.
        try {
            $candidate = [AutomationElement]::FromHandle($front)
            $candidate.Current.ProcessId -eq $app.Id -and $candidate.Current.Name -ceq $title
        }
        catch [ElementNotAvailableException] { return $false }
    } 'The comparison did not open the expected dialog.'
    $modal = [FastFilesCheck.Input]::Front($app.Id)
    Assert-ComparisonTarget $modal
    $view = [AutomationElement]::FromHandle($modal)
    if ($modal -eq $window -or $view.Current.ProcessId -ne $app.Id -or $view.Current.Name -cne $title) {
        throw 'Unexpected comparison dialog.'
    }
    $expected = @{ CompareLeft = $birch; CompareRight = $Other; CompareStatus = $Status }
    Wait-Until {
        try {
            foreach ($id in $expected.Keys) {
                $label = Read-Control $modal $id
                if (!$label -or $label.Current.ProcessId -ne $app.Id -or $label.Current.IsOffscreen -or
                    !$label.Current.Name.Equals($expected[$id], [StringComparison]::Ordinal)) { return $false }
            }
            $true
        }
        catch [ElementNotAvailableException] { return $false }
    } 'The comparison did not show the exact two names and expected result together.'
    $close = Read-Control $modal CompareClose
    if (!$close -or $close.Current.ProcessId -ne $app.Id -or !$close.Current.IsEnabled -or $close.Current.IsOffscreen -or
        $close.Current.ControlType -ne [ControlType]::Button) { throw 'Missing comparison close button.' }
    Assert-ComparisonTarget $modal
    if ($Button) { $close.GetCurrentPattern([InvokePattern]::Pattern).Invoke() }
    else { Send-Key '{ESC}' -Target $modal }
    Wait-ComparisonPane $Edit $Active
}

Wait-ComparisonPane $left $Preview
Assert-ComparisonFiles $Preview $Samples
$originalFiles = @{ $needle = [byte[]]::new(0) }
Assert-ComparisonFiles $originalRight $originalFiles
$extra = (New-Item -ItemType Directory -Path (Join-Path $Work ('Compare-' + [guid]::NewGuid().ToString('N')))).FullName
Assert-ComparisonPath $extra
$equal = 'amber青梅.bin'
$different = 'zinnia白樺.dat'
$longer = 'olive.bin'
$pair = @{
    $equal = [Text.Encoding]::ASCII.GetBytes('FOLIO')
    $longer = [Text.Encoding]::ASCII.GetBytes('FOLIOX')
    $different = [Text.Encoding]::ASCII.GetBytes('FOLIX')
}
foreach ($name in $pair.Keys) {
    $file = [IO.File]::Open((Join-Path $extra $name), [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $file.Write($pair[$name], 0, $pair[$name].Length) }
    finally { $file.Dispose() }
}
Assert-ComparisonFiles $extra $pair

# Name order after the parent row is alder, birch, cypress, elm on the left and amber, olive, zinnia
# in the extra folder. Every comparison asserts both displayed names. Preserve the original right tab.
# check-windows.ps1 owns the isolated tree and removes it after all checks have released the tabs.
Send-ComparisonKey $left '{HOME}{DOWN}{DOWN}'
Send-ComparisonKey $left '{TAB}'
Wait-ComparisonPane $right $originalRight
Send-ComparisonKey $right '{END}'
Assert-Comparison $right $originalRight $needle '第一處差異在第 1 個位元組'
Send-ComparisonKey $right '^t'
Wait-ComparisonPane $right $originalRight
$parent = Split-Path $originalRight
$children = @(Get-ChildItem -LiteralPath $parent -Force)
if ($children.Count -ne 1 -or !$children[0].PSIsContainer -or $children[0].FullName -cne $originalRight) {
    throw 'Expected exactly one comparison subfolder.'
}
Invoke-ComparisonText $right $parent
Wait-ComparisonPane $right $parent
Send-ComparisonKey $right '{END}'
Assert-ComparisonRefusal $right '右窗格　請選取一個檔案。'
Invoke-ComparisonText $right $Preview
Wait-ComparisonPane $right $Preview
Send-ComparisonKey $right '{HOME}{DOWN}{DOWN}'
Assert-Comparison $right $Preview $birch '是同一個檔案'

Invoke-ComparisonText $right $extra
Wait-ComparisonPane $right $extra
Send-ComparisonKey $right '{HOME}'
Assert-ComparisonRefusal $right '右窗格　請選取一個檔案。'
Send-ComparisonKey $right '{HOME}{DOWN}{DOWN}'
Assert-Comparison $right $extra $longer '第一處差異在第 6 個位元組'
Send-ComparisonKey $right '{HOME}{DOWN}'
Send-ComparisonKey $right ' '
Send-ComparisonKey $right '{END}'
Assert-Comparison $right $extra $equal '內容相同' -Button
Send-ComparisonKey $right ' '
Assert-ComparisonRefusal $right '右窗格　已選取多個項目，請只選一個檔案。'
Send-ComparisonKey $right '{ESC}'
Send-ComparisonKey $right '{END}'
Send-ComparisonKey $right '{TAB}'
Wait-ComparisonPane $left $Preview
Send-ComparisonKey $left '^q'
Assert-Page $window $birch $folio $Samples[$birch]
Assert-ComparisonRefusal $left '請先按 Ctrl+Q 關閉快速預覽，再比對兩個窗格的檔案。'
Assert-Page $window $birch $folio $Samples[$birch]
Send-ComparisonKey $left '^q'
Wait-ComparisonPane $left $Preview

$difference = '第一處差異在第 5 個位元組'
Send-ComparisonKey $left ' '
Send-ComparisonKey $left '{END}'
Assert-Comparison $left $Preview $different $difference
Send-ComparisonKey $left ' '
Assert-ComparisonRefusal $left '左窗格　已選取多個項目，請只選一個檔案。'
Send-ComparisonKey $left '{ESC}'
Send-ComparisonKey $left '{HOME}'
Assert-ComparisonRefusal $left '左窗格　請選取一個檔案。'
Send-ComparisonKey $left '{HOME}{DOWN}{DOWN}'
Assert-ComparisonFiles $extra $pair
$busy = [IO.File]::Open((Join-Path $extra $different), [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
try { Assert-Comparison $left $Preview $different '無法確認比對結果' }
finally { $busy.Dispose() }
Assert-Comparison $left $Preview $different $difference

Send-ComparisonKey $left '{TAB}'
Wait-ComparisonPane $right $extra
Send-ComparisonKey $right '^w'
Wait-ComparisonPane $right $originalRight
Assert-ComparisonFiles $originalRight $originalFiles
Send-ComparisonKey $right '^q'
Assert-Clear $window '空白檔案，0 位元組'
Assert-Label $window PreviewFile $needle
Send-ComparisonKey $right '{TAB}'
Wait-Title $app $Preview 'Tab did not restore the original preview folder.'
Wait-Until { Test-ComparisonFocus $left } 'Tab did not focus the restored preview pane.'
Send-ComparisonKey $left '{END}{UP}'
Assert-Page $window $long $longStatus ($Samples[$long][0..255])
Send-ComparisonKey $left '^q'
Wait-ComparisonPane $left $Preview
Assert-ComparisonFiles $extra $pair
Assert-ComparisonFiles $Preview $Samples
Assert-ComparisonTarget $window
'File comparison passed for identity, marked equal bytes, empty, prefix, byte 5, busy and recovery, refusals, focus, sources and clipboard.' |
    Tee-Object -FilePath $log -Append

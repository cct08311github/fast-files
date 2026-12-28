# Called after check-file-clipboard.ps1 on the disposable desktop. Only the packaged app may move files.
using namespace System.Windows.Automation
param([Parameter(Mandatory)][string]$Work, [Parameter(Mandatory)][string]$Results)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or !$journalDesktop -or $env:CI -ne 'true' -or $env:GITHUB_ACTIONS -ne 'true' -or
    $env:RUNNER_OS -ne 'Windows' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $MyInvocation.ScriptName -ne (Join-Path $PSScriptRoot 'check-windows.ps1') -or
    $env:GITHUB_WORKSPACE -ne (Split-Path $PSScriptRoot)) {
    throw 'The file operations check requires the fresh hosted Windows CI desktop.'
}

$artifacts = Join-Path $env:GITHUB_WORKSPACE 'artifacts'
$package = Join-Path $artifacts 'FastFiles'
if ((Split-Path $Work) -ne $artifacts -or (Split-Path $Work -Leaf) -cnotmatch '^windows-[0-9a-f]{32}$' -or
    $Results -ne (Join-Path $artifacts 'results') -or $Program -ne (Join-Path $package 'FastFiles.exe') -or
    (Get-Running)) { throw 'Expected the isolated check folder and an idle packaged program.' }
$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($Work))
$local = [Environment]::GetFolderPath('LocalApplicationData', 'DoNotVerify')
if ($drive.DriveType -ne [IO.DriveType]::Fixed -or $drive.DriveFormat -ne 'NTFS' -or
    !$local -or (Join-Path $local 'FastFiles') -ne $reports) { throw 'Expected a local NTFS test and profile.' }

function Assert-PlainPath([string]$Path) {
    if ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'A file operation check path is redirected.'
    }
}
$log = Join-Path $Results 'startup.txt'
foreach ($path in $env:GITHUB_WORKSPACE, $artifacts, $Work, $Results, $log, $package, $Program, $reports) {
    Assert-PlainPath $path
}
if (Get-ChildItem -LiteralPath $reports -Force -Filter '*.ffj') { throw 'Expected no prior file operation journal.' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

# Generation 1 uses the original names. Only the app can add (2) and (3) or empty the source.
function Get-GenerationName([string]$Name, [int]$Number) {
    if ($Number -eq 1) { return $Name }
    [IO.Path]::GetFileNameWithoutExtension($Name) + " ($Number)" + [IO.Path]::GetExtension($Name)
}

function Assert-Files([int]$Generation) {
    foreach ($path in $Work, $folder, $source, $destination) { Assert-PlainPath $path }
    foreach ($side in $source, $destination) {
        $count = if ($side -eq $destination) { $Generation } elseif ($Generation -eq 3) { 0 } else { 1 }
        $items = @(Get-ChildItem -LiteralPath $side -Force)
        if ($items.Count -ne 2 * $count) { throw 'Unexpected number of files or leftover temporary item.' }
        for ($number = 1; $number -le $count; $number++) {
            foreach ($name in $seeds.Keys) {
                $file = Get-GenerationName $name $number
                $entry = $items | Where-Object { $_.Name.Equals($file, [StringComparison]::Ordinal) }
                $old = $side -eq $destination -and $null -ne $prior
                $expected = if ($old) { $prior[$name] } else { $seeds[$name] }
                if (!$entry -or $entry.PSIsContainer -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                    $entry.Length -ne $expected.Length -or
                    [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($entry.FullName)) -cne $expected) {
                    throw 'The synthetic file names or bytes changed.'
                }
                $stamp = '{0}/{1}/{2}' -f $entry.CreationTimeUtc.Ticks, $entry.LastWriteTimeUtc.Ticks, $entry.Attributes
                $key = if ($number -eq 3) { Join-Path $source $name } else { $entry.FullName }
                if ($old) { $key = 'before/' + $key }
                if ($withStream) {
                    $extra = [IO.File]::ReadAllBytes($entry.FullName + ':bud')
                    if ([Text.Encoding]::ASCII.GetString($extra) -cne ('+' + $expected)) {
                        throw 'Unexpected named stream after a file operation.'
                    }
                }
                # A first stamp alone would take a lost time for the true one: what came from a seed keeps the seed's.
                if (!$old -and $entry.LastWriteTimeUtc -ne $written) { throw 'A file lost its time of last writing.' }
                if (!$stamps.ContainsKey($key)) { $stamps[$key] = $stamp }
                if ($stamps[$key] -cne $stamp) { throw 'An existing file or the moved original changed.' }
            }
        }
    }
}

function Assert-Front([IntPtr]$Handle) {
    $app.Refresh()
    if ($app.HasExited -or $app.Path -ne $Program -or $Handle -eq [IntPtr]::Zero -or
        [FastFilesCheck.Input]::Front($app.Id) -ne $Handle) { throw 'The file operation input target changed.' }
}

# Both sides can show the same totals. Require the visible label on the intended half of this window.
function Test-Label($Root, [string]$Text, [bool]$Right) {
    $condition = [PropertyCondition]::new([AutomationElement]::NameProperty, $Text)
    $bounds = $Root.Current.BoundingRectangle
    foreach ($item in $Root.FindAll([TreeScope]::Descendants, $condition)) {
        $info = $item.Current
        if ($info.ProcessId -eq $app.Id -and !$info.IsOffscreen -and $info.Name.Equals($Text, [StringComparison]::Ordinal) -and
            ($info.BoundingRectangle.Left -ge $bounds.Left + $bounds.Width / 2) -eq $Right) { return $true }
    }
    return $false
}

# The row under the cursor of the left list. The list draws itself and may not be in the control view, so look in the
# raw view.
function Test-CurrentFile([string]$Name) {
    $request = [CacheRequest]::new()
    $request.TreeFilter = [Automation]::RawViewCondition
    $active = $request.Activate()
    try {
        $root = [AutomationElement]::FromHandle($window)
        $bounds = $root.Current.BoundingRectangle
        foreach ($item in $root.FindAll([TreeScope]::Descendants, [Condition]::TrueCondition)) {
            $info = $item.Current
            if ($info.ProcessId -eq $app.Id -and !$info.IsOffscreen -and
                $info.Name.StartsWith("檔案清單，$Name，", [StringComparison]::Ordinal) -and
                $info.BoundingRectangle.Left -lt $bounds.Left + $bounds.Width / 2) { return $true }
        }
        return $false
    }
    # An element can go away while being inspected. Wait-Until looks again.
    catch [ElementNotAvailableException] { return $false }
    finally { $active.Dispose() }
}

function Wait-Panes([string]$Active, [int]$Generation, [bool]$Selected = $false, [string]$Note = '') {
    $left = if ($Generation -eq 3) { '0 個檔案，0 B' } else { '2 個檔案，9 B' }
    $right = '{0} 個檔案，{1} B' -f (2 * $Generation), (9 * $Generation)
    $marks = if ($Selected) { '2 個已選，9 B' } else { '' }
    # During a paste the receiving pane is active but the marks still belong to the source.
    Wait-Views $Active $left $right $marks $Note $false
}

function Wait-Views([string]$Active, [string]$Left, [string]$Right, [string]$SelectedText = '',
                    [string]$Note = '', [bool]$SelectedRight = ($Active -eq $destination), [bool]$NoteRight = $false,
                    [string]$ExpectedFilter = '') {
    Wait-Until {
        $app.Refresh()
        if ($app.HasExited) { throw 'The file operation test program exited early.' }
        if ([FastFilesCheck.Input]::Front($app.Id) -ne $window -or $app.MainWindowHandle -ne $window -or
            !$app.MainWindowTitle.EndsWith('　' + $Active, [StringComparison]::Ordinal)) { return $false }
        $root = [AutomationElement]::FromHandle($window)
        $totals = $root.FindAll([TreeScope]::Descendants, $ready)
        if ($totals.Count -ne 2 -or @($totals | Where-Object { $_.Current.IsOffscreen -or $_.Current.ProcessId -ne $app.Id }).Count) { return $false }
        if ($root.Current.ProcessId -ne $app.Id -or !(Test-Label $root $source $false) -or !(Test-Label $root $destination $true) -or
            !(Test-Label $root $Left $false) -or !(Test-Label $root $Right $true) -or
            ($SelectedText -and !(Test-Label $root $SelectedText $SelectedRight)) -or
            ($Note -and !(Test-Label $root $Note $NoteRight))) { return $false }
        $edit = $root.FindFirst([TreeScope]::Descendants, $focused)
        $bounds = $root.Current.BoundingRectangle
        $edit -and $edit.Current.ProcessId -eq $app.Id -and $edit.Current.Name -ceq '篩選目前的資料夾' -and
            ($edit.Current.BoundingRectangle.Left -ge $bounds.Left + $bounds.Width / 2) -eq ($Active -eq $destination) -and
            [string]::Equals([string]($edit.GetCurrentPattern([ValuePattern]::Pattern).Current.Value),
                $ExpectedFilter, [StringComparison]::Ordinal) -and $edit.Current.HasKeyboardFocus
    } 'The active pane, paths, selected files, totals or status did not match.'
}

function Send-PaneKey([string]$Active, [int]$Generation, [string]$Keys, [uint32]$Version = 0) {
    Assert-Files $Generation
    Wait-Panes $Active $Generation ($Keys -in '^c', '^x', '^v', '{F5}')
    if ($Keys -eq '^v' -and (!$Version -or [FastFilesCheck.FileClipboard]::GetClipboardOwner() -ne $window -or
        [FastFilesCheck.FileClipboard]::GetClipboardSequenceNumber() -ne $Version)) {
        throw 'The clipboard changed before paste.'
    }
    Assert-Front $window
    [System.Windows.Forms.SendKeys]::SendWait($Keys)
}

function Find-Control($Dialog, [string]$Id) {
    $condition = [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, $Id)
    $item = $Dialog.Root.FindFirst([TreeScope]::Descendants, $condition)
    if ($item -and $item.Current.ProcessId -ne $app.Id) { throw 'An unexpected process owns a control.' }
    return $item
}

function Wait-Dialog([string]$Title, [string]$Id) {
    $dialog = @{}
    Wait-Until {
        $handle = [FastFilesCheck.Input]::Front($app.Id)
        if ($handle -eq [IntPtr]::Zero -or $handle -eq $window) { return $false }
        # A progress window can disappear while being inspected. Only the named dialog may take input.
        try {
            $dialog.Handle = $handle
            $dialog.Root = [AutomationElement]::FromHandle($handle)
            $dialog.Root.Current.ProcessId -eq $app.Id -and $dialog.Root.Current.Name -ceq $Title -and
                $null -ne (Find-Control $dialog $Id)
        }
        catch [ElementNotAvailableException] { return $false }
        catch {
            if ([FastFilesCheck.Input]::Front($app.Id) -eq $handle) { throw }
            return $false
        }
    } "Expected the packaged program dialog containing $Id."
    Assert-Front $dialog.Handle
    return $dialog
}

function Read-Label($Dialog, [string]$Id) {
    $item = Find-Control $Dialog $Id
    if (!$item) { throw "Missing dialog label $Id." }
    $item.Current.Name.Replace([Environment]::NewLine, [string][char]10)
}

# An intermittent timeout cannot be explained without knowing what the window showed instead.
function Wait-Label($Dialog, [string]$Id, [string]$Expected, [string]$Failure) {
    $seen = @{}
    try { Wait-Until { $seen.Text = Read-Label $Dialog $Id; $seen.Text -ceq $Expected } $Failure }
    catch {
        if ($_.Exception.Message -cne $Failure) { throw }
        $lines = @($Failure, "Expected ${Id}: $Expected", "Last read: $($seen.Text)")
        # Every test file is synthetic, and Find-Control refuses controls of other processes.
        try {
            if (Find-Control $Dialog OperationDetail) { $lines += "OperationDetail: $(Read-Label $Dialog OperationDetail)" }
        }
        catch { $lines += 'OperationDetail could not be read.' }
        foreach ($name in 'OperationPrevious', 'OperationNext') {
            try {
                $button = Find-Control $Dialog $name
                if ($button) { $lines += "$name enabled: $($button.Current.IsEnabled)" }
            }
            catch { $lines += "$name could not be read." }
        }
        throw ($lines -join [string][char]10)
    }
}

function Invoke-Choice($Dialog, [string]$Id, [string]$Caption, [switch]$Check) {
    $item = Find-Control $Dialog $Id
    if (!$item -or !$item.Current.IsEnabled -or $item.Current.IsOffscreen -or $item.Current.Name -cne $Caption) {
        throw "Unexpected dialog action $Id."
    }
    if ($Check) {
        $toggle = $item.GetCurrentPattern([TogglePattern]::Pattern)
        if ($toggle.Current.ToggleState -ne [ToggleState]::Off) { throw "Expected an unchecked $Id." }
        Assert-Front $dialog.Handle
        $toggle.Toggle()
        Wait-Until { $toggle.Current.ToggleState -eq [ToggleState]::On } "Could not check $Id."
    }
    else {
        $invoke = $item.GetCurrentPattern([InvokePattern]::Pattern)
        Assert-Front $dialog.Handle
        $invoke.Invoke()
    }
}

function Confirm-Plan([string]$Verb, [int]$Generation, [switch]$ChangeClipboard) {
    $dialog = Wait-Dialog ('確認' + $Verb) OperationQuestion
    if ((Read-Label $dialog OperationQuestion) -cne ('要' + $Verb + '這 2 項嗎？') -or
        (Find-Control $dialog OperationRefused) -or (Find-Control $dialog OperationPrograms)) {
        throw 'The transfer confirmation did not cover exactly two ordinary files.'
    }
    $prefix = ''
    if ($Generation) {
        if ((Read-Label $dialog OperationConflicts) -cne '2 項同名，稍後請另選處理方式。') {
            throw 'Expected two conflicts in this batch.'
        }
        $prefix = '目的地有同名項目，尚未決定如何處理。' + [char]10
    }
    elseif (Find-Control $dialog OperationConflicts) { throw 'The empty folder had a conflict.' }
    $permissions = Find-Control $dialog OperationWarnings
    if ($permissions) {
        if ($Verb -cne '移動' -or $permissions.Current.Name -cne '2 項移動後會保留原有權限，可能讓更多人存取。') {
            throw 'An unexpected transfer warning was shown.'
        }
        $prefix += '保留原有權限' + [char]10
    }

    # Establish an exact one-to-one match with the two source and destination paths, in either listing order.
    $expected = @{}
    foreach ($name in $seeds.Keys) {
        $detail = $prefix + '來源　「' + (Join-Path $source $name) + '」' + [char]10 +
            '預定位置　「' + (Join-Path $destination $name) + '」'
        $expected[$name] = $detail
    }
    foreach ($number in 1, 2) {
        $position = "第 $number 項，共 2 項"
        if ($prefix) { $position += '　請留意' }
        Wait-Label $dialog OperationPosition $position 'Unexpected confirmation item.'
        $detail = Read-Label $dialog OperationDetail
        $match = @($expected.Keys | Where-Object { $expected[$_].Equals($detail, [StringComparison]::Ordinal) })
        if ($match.Count -ne 1) { throw 'Unexpected file or location in the operation plan.' }
        $expected.Remove($match[0])
        if ($number -eq 1) {
            $first = $match[0]
            Invoke-Choice $dialog OperationNext '下一項'
        }
    }
    if ($permissions) {
        Invoke-Choice $dialog OperationPermissions '同意保留原有權限，可能讓更多人存取' -Check
    }
    Assert-Files $Generation
    if ($ChangeClipboard) {
        Assert-Front $dialog.Handle
        if ([FastFilesCheck.FileClipboard]::GetClipboardOwner() -ne $window) { throw 'The paste owner changed.' }
        $oldVersion = [FastFilesCheck.FileClipboard]::GetClipboardSequenceNumber()
        Set-Clipboard -Value ('new-text-' + [guid]::NewGuid().ToString('N'))
        $version = [FastFilesCheck.FileClipboard]::GetClipboardSequenceNumber()
        if (!$version -or $version -eq $oldVersion -or [FastFilesCheck.FileClipboard]::GetClipboardOwner() -eq $window -or
            ![FastFilesCheck.FileClipboard]::IsClipboardFormatAvailable(13)) { throw 'Expected replacement text.' }
    }
    Invoke-Choice $dialog OperationProceed $Verb
    return $first
}

function Confirm-Conflict([string]$First, [int]$Generation, [switch]$Cancel, [switch]$Overwrite) {
    $dialog = Wait-Dialog '同名檔案' ConflictSourceName
    $size = '{0} 位元組' -f $seeds[$First].Length
    foreach ($role in 'ConflictSource', 'ConflictTarget') {
        if ((Read-Label $dialog ($role + 'Name')) -cne $First -or (Read-Label $dialog ($role + 'Size')) -cne $size) {
            throw 'The first conflict did not compare the two expected files.'
        }
    }
    $edit = Find-Control $dialog ConflictNewName
    $expected = Get-GenerationName $First ($Generation + 1)
    if ($edit.GetCurrentPattern([ValuePattern]::Pattern).Current.Value -cne $expected) {
        throw 'The suggested name was not the next free name.'
    }
    if ($Cancel) {
        Invoke-Choice $dialog ConflictCancel '取消操作'
        Wait-Panes $source $Generation $false '已取消，未開始檔案操作。'
        Assert-Files $Generation
        return
    }
    Invoke-Choice $dialog ConflictApply '本次操作其餘同名項目也這樣處理（還有 1 項）' -Check
    Assert-Files $Generation
    if ($Overwrite) {
        if (!$prior -or !$withStream -or $Generation -ne 1 -or
            !(Read-Label $dialog ConflictWarning).StartsWith('覆寫會取代目的檔原有的內容，無法復原。', [StringComparison]::Ordinal)) {
            throw 'The overwrite test has no verified target or warning.'
        }
        Invoke-Choice $dialog ConflictOverwrite '覆寫'
    }
    else { Invoke-Choice $dialog ConflictKeepBoth '更名並保留兩者' }
}

function Confirm-Result([string]$Verb, [int]$Generation, [string]$Active) {
    # No second conflict may be answered here. The next input is only for a successful result.
    $dialog = Wait-Dialog ($Verb + '結果') OperationSummary
    $summary = $Verb + ' 2 項　完成 2'
    if ($Generation -gt 1) { $summary += [string][char]10 + '其中 2 項使用新名稱，未覆寫同名項目。' }
    if ((Read-Label $dialog OperationSummary) -cne $summary) { throw 'Unexpected operation result.' }
    Assert-Files $Generation
    Invoke-Choice $dialog OperationClose '關閉'
    Wait-Panes $Active $Generation
}

function Start-Paste([int]$Generation, [switch]$Cut) {
    Send-PaneKey $source $Generation '^a'
    $before = [FastFilesCheck.FileClipboard]::GetClipboardSequenceNumber()
    if ($Cut) {
        Send-PaneKey $source $Generation '^x'
        Wait-Panes $source $Generation $true '已剪下 2 個檔案，請在這個視窗貼上。'
    }
    else {
        Send-PaneKey $source $Generation '^c'
        Wait-Panes $source $Generation $true '已複製 2 個檔案，可貼上。'
    }
    $sequence = [FastFilesCheck.FileClipboard]::GetClipboardSequenceNumber()
    $null = [FastFilesCheck.FileClipboard]::Check($window, $before, !$Cut, $paths)
    Send-PaneKey $source $Generation '{TAB}'
    Send-PaneKey $destination $Generation '^v' $sequence
}

# What a read must leave as it was besides the bytes. The time of the last access is not among them.
function Get-FileFacts([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force
    $streams = @(Get-Item -LiteralPath $Path -Force -Stream * | ForEach-Object Stream | Sort-Object) -join ','
    '{0} {1} {2} {3}' -f $item.LastWriteTimeUtc.Ticks, $item.CreationTimeUtc.Ticks, [int]$item.Attributes, $streams
}

function New-Sample([string]$Path, [string]$Text) {
    $output = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $output.Write([Text.Encoding]::ASCII.GetBytes($Text), 0, $Text.Length) }
    finally { $output.Dispose() }
}

$prior = $null
$withStream = $false
$folder = (New-Item -ItemType Directory -Path (Join-Path $Work ('Operations-' + [guid]::NewGuid().ToString('N')))).FullName
$source = (New-Item -ItemType Directory -Path (Join-Path $folder 'Source')).FullName
$destination = (New-Item -ItemType Directory -Path (Join-Path $folder 'Target')).FullName
$seeds = [ordered]@{ 'Blue leaf.txt' = 'moss'; '青梅.bin' = 'trees' }
# A time long past, so that a copy stamped with its own time of writing cannot pass for one that kept it.
$written = [datetime]::new(2020, 1, 2, 3, 4, 5, [DateTimeKind]::Utc)
$stamps = @{}
foreach ($path in $folder, $source, $destination) { Assert-PlainPath $path }
$paths = foreach ($name in $seeds.Keys) {
    $path = Join-Path $source $name
    New-Sample $path $seeds[$name]
    [IO.File]::SetLastWriteTimeUtc($path, $written)
    $path
}
Assert-Files 0
$ready = [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, 'PaneTotals')
$focused = [PropertyCondition]::new([AutomationElement]::HasKeyboardFocusProperty, $true)
$app = Start-App ('"{0}" "{1}"' -f $source, $destination)
$window = Get-Window $app

# Apply a filter with marks on both files. F5 must show exactly one item and warn about the other one.
Send-PaneKey $source 0 '^a'
Wait-Panes $source 0 $true
$edit = [AutomationElement]::FromHandle($window).FindFirst([TreeScope]::Descendants, $focused)
$value = $edit.GetCurrentPattern([ValuePattern]::Pattern)
Assert-Front $window
$value.SetValue('Blue')
Wait-Until {
    $root = [AutomationElement]::FromHandle($window)
    $edit.Current.HasKeyboardFocus -and $value.Current.Value -ceq 'Blue' -and
        (Test-Label $root '1 個檔案，4 B（共 2 項）' $false)
} 'Filtering the marked files did not hide exactly one.'
Assert-Front $window
[System.Windows.Forms.SendKeys]::SendWait('{F5}')
$dialog = Wait-Dialog '確認複製' OperationLeftOut
$only = '來源　「' + (Join-Path $source 'Blue leaf.txt') + '」' + [char]10 +
    '預定位置　「' + (Join-Path $destination 'Blue leaf.txt') + '」'
if ((Read-Label $dialog OperationQuestion) -cne '要複製這 1 項嗎？' -or
    (Read-Label $dialog OperationLeftOut) -cne '另有 1 個已選取但沒有顯示，這次沒有包含。' -or
    !(Read-Label $dialog OperationDetail).Equals($only, [StringComparison]::Ordinal)) {
    throw 'The hidden mark changed the scope of the copy.'
}
Invoke-Choice $dialog OperationCancel '取消'
Wait-Until {
    [FastFilesCheck.Input]::Front($app.Id) -eq $window -and $edit.Current.HasKeyboardFocus -and $value.Current.Value -ceq 'Blue'
} 'Expected the filter to remain active after cancellation.'
# Ctrl+A, Ctrl+X edit a nonempty filter. They may not issue a file cut.
Assert-Front $window
[System.Windows.Forms.SendKeys]::SendWait('^a')
if (!$edit.Current.HasKeyboardFocus -or $value.Current.Value -cne 'Blue') { throw 'The active filter changed.' }
$priorText = [FastFilesCheck.FileClipboard]::GetClipboardSequenceNumber()
Assert-Front $window
[System.Windows.Forms.SendKeys]::SendWait('^x')
Wait-Panes $source 0 $true
Wait-Until {
    Assert-Front $window
    $version = [FastFilesCheck.FileClipboard]::GetClipboardSequenceNumber()
    $version -and $version -ne $priorText -and [FastFilesCheck.FileClipboard]::OwnsClipboard($app.Id) -and
        [FastFilesCheck.FileClipboard]::IsClipboardFormatAvailable(13) -and
        ![FastFilesCheck.FileClipboard]::IsClipboardFormatAvailable(15) -and
        [System.Windows.Forms.Clipboard]::GetText() -ceq 'Blue' -and $version -eq [FastFilesCheck.FileClipboard]::GetClipboardSequenceNumber()
} 'Expected a fresh text cut from the filter.'
Assert-Files 0

# A clipboard change after selecting Paste must still prevent the operation, even after confirming.
Start-Paste 0 -Cut
$null = Confirm-Plan '移動' 0 -ChangeClipboard
Wait-Views $destination '2 個檔案，9 B' '0 個檔案，0 B' '' '剪貼簿已變更，請重新複製或剪下。未開始檔案操作。' $false $true
Assert-Files 0
if (Get-ChildItem -LiteralPath $reports -Force -Filter '*.ffj') { throw 'The abandoned paste started a journal.' }
Send-PaneKey $destination 0 '{TAB}'

Start-Paste 0
$null = Confirm-Plan '複製' 0
Confirm-Result '複製' 1 $destination
Send-PaneKey $destination 1 '{TAB}'
foreach ($cancel in $true, $false) {
    Send-PaneKey $source 1 '^a'
    Send-PaneKey $source 1 '{F5}'
    $first = Confirm-Plan '複製' 1
    Confirm-Conflict $first 1 -Cancel:$cancel
}
Confirm-Result '複製' 2 $source

Start-Paste 2 -Cut
$first = Confirm-Plan '移動' 2
Confirm-Conflict $first 2
Confirm-Result '移動' 3 $destination
Assert-Front $window
Close-Window $app
if (!$app.WaitForExit(5000) -or $app.ExitCode -ne 0) { throw 'The file operations window did not close normally.' }
Assert-Files 3
Assert-PlainPath $log
'File operations passed for clipboard change, paste copy, F5 cancellation, batch keep both and same-volume cut and paste.' |
    Tee-Object -FilePath $log -Append

# A different pair of folders tests real replacements. Equal lengths alone cannot satisfy Assert-Files.
$folder = (New-Item -ItemType Directory -Path (Join-Path $Work ('Replace-' + [guid]::NewGuid().ToString('N')))).FullName
$source = (New-Item -ItemType Directory -Path (Join-Path $folder 'Source')).FullName
$destination = (New-Item -ItemType Directory -Path (Join-Path $folder 'Target')).FullName
foreach ($path in $Work, $folder, $source, $destination) { Assert-PlainPath $path }
$prior = [ordered]@{ 'Blue leaf.txt' = 'blue'; '青梅.bin' = 'peach' }
$withStream = $true
foreach ($name in $seeds.Keys) {
    foreach ($side in $source, $destination) {
        $path = Join-Path $side $name
        $text = if ($side -eq $source) { $seeds[$name] } else { $prior[$name] }
        New-Sample $path $text
        New-Sample ($path + ':bud') ('+' + $text)
        # After the stream, whose writing sets the time again.
        if ($side -eq $source) { [IO.File]::SetLastWriteTimeUtc($path, $written) }
    }
}
Assert-Files 1
$app = Start-App ('"{0}" "{1}"' -f $source, $destination)
$window = Get-Window $app
Send-PaneKey $source 1 '^a'
Send-PaneKey $source 1 '{F5}'
$first = Confirm-Plan '複製' 1
Confirm-Conflict $first 1 -Overwrite
$prior = $null
Confirm-Result '複製' 1 $source
Assert-Front $window
Close-Window $app
if (!$app.WaitForExit(5000) -or $app.ExitCode -ne 0) { throw 'The overwrite window did not close normally.' }
Assert-Files 1
Assert-PlainPath $log
'File overwrite passed for both conflicts, original sources and named streams.' | Tee-Object -FilePath $log -Append
& "$PSScriptRoot/check-file-return.ps1" -Work $Work -Results $Results
& "$PSScriptRoot/check-batch-rename.ps1" -Work $Work -Results $Results
& "$PSScriptRoot/check-folder-comparison.ps1" -Work $Work -Results $Results
& "$PSScriptRoot/check-folder-sync.ps1" -Work $Work -Results $Results
& "$PSScriptRoot/check-zip.ps1" -Work $Work -Results $Results
& "$PSScriptRoot/check-find.ps1" -Work $Work -Results $Results
& "$PSScriptRoot/check-duplicates.ps1" -Work $Work -Results $Results

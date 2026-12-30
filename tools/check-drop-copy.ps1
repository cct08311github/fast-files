# Dragging files onto a list of the packaged program, in a process of its own. Only synthetic files.
using namespace System.Windows.Automation
param([Parameter(Mandatory)][string]$Program, [Parameter(Mandatory)][string]$Work,
    [Parameter(Mandatory)][string]$Results)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or $env:CI -ne 'true' -or $env:GITHUB_ACTIONS -ne 'true' -or
    $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Drop copy checks require an isolated hosted desktop.' }
$artifacts = Join-Path (Split-Path $PSScriptRoot) 'artifacts'
if ((Split-Path $Work) -ne $artifacts -or (Split-Path $Work -Leaf) -cnotmatch '^windows-[0-9a-f]{32}$' -or
    $Results -ne (Join-Path $artifacts 'results') -or
    $Program -ne (Join-Path (Join-Path $artifacts 'FastFiles') 'FastFiles.exe')) { throw 'Unexpected drop copy folders.' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms
Add-Type -Path "$PSScriptRoot/DropDriver.cs"
Add-Type -Namespace FastFilesCheck -Name Place -MemberDefinition @'
[DllImport("user32.dll")] public static extern System.IntPtr GetForegroundWindow();
[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr window, out uint process);
[DllImport("user32.dll")] public static extern bool SetWindowPos(System.IntPtr window, System.IntPtr after, int x, int y,
    int width, int height, uint flags);
[DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(System.IntPtr context);
[DllImport("user32.dll")] public static extern System.IntPtr GetThreadDpiAwarenessContext();
[DllImport("user32.dll")] public static extern int GetAwarenessFromDpiAwarenessContext(System.IntPtr context);
'@
# Points and window places are pixels of the screen, as the program sees them.
# Setting it is refused when the host process has already chosen, which is fine unless it chose to be unaware (0).
if (![FastFilesCheck.Place]::SetProcessDpiAwarenessContext([IntPtr]::new(-4)) -and
    [FastFilesCheck.Place]::GetAwarenessFromDpiAwarenessContext([FastFilesCheck.Place]::GetThreadDpiAwarenessContext()) -le 0) {
    throw 'The check could not make itself aware of the scale of the screen.'
}

function Wait-Until([scriptblock]$Done, [string]$Failure, [int]$Consecutive = 1) {
    $streak = 0
    for ($i = 0; $i -lt 100; $i++) {
        # A refresh can replace a UI Automation element between finding it and reading its properties.
        try { $ready = & $Done }
        catch [ElementNotAvailableException] { $ready = $false }
        if ($ready) {
            $streak++
            if ($streak -ge $Consecutive) { return }
        }
        else { $streak = 0 }
        Start-Sleep -Milliseconds 100
    }
    throw $Failure
}

# The window of the program that is in front, or nothing.
function Get-Front {
    $handle = [FastFilesCheck.Place]::GetForegroundWindow()
    [uint32]$owner = 0
    $null = [FastFilesCheck.Place]::GetWindowThreadProcessId($handle, [ref]$owner)
    if ($owner -eq $app.Id) { $handle } else { [IntPtr]::Zero }
}

function Find-Id($Root, [string]$Id) {
    $Root.FindFirst([TreeScope]::Descendants, [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, $Id))
}

# What the program showed instead, for a failed wait. Only its own windows are named.
function Get-Seen {
    try {
        $front = Get-Front
        $title = if ($front -eq [IntPtr]::Zero) { '(not the program)' } else { [AutomationElement]::FromHandle($front).Current.Name }
        $notes = @([AutomationElement]::FromHandle($window).FindAll([TreeScope]::Descendants,
            [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, 'PaneNotice')) |
            Sort-Object { $_.Current.BoundingRectangle.Left } | ForEach-Object { $_.Current.Name })
        "In front: '$title'. Pane notices, left to right: '$($notes -join "' '")'."
    }
    catch { 'The windows could not be read.' }
}

# The title names the folder of the pane at work.
function Assert-Active([string]$Side, [string]$Failure) {
    try { Wait-Until {
        [AutomationElement]::FromHandle($window).Current.Name.EndsWith("\$Side", [StringComparison]::Ordinal)
    } $Failure }
    catch { throw "$($_.Exception.Message) $(Get-Seen)" }
}

function Assert-RightActive { Assert-Active '右' 'The pane that took the drop was not the active one.' }

function Test-RightPaneTotals($Root, [string]$Expected) {
    $bounds = $Root.Current.BoundingRectangle
    $items = $Root.FindAll([TreeScope]::Descendants,
        [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, 'PaneTotals'))
    if ($items.Count -ne 2 -or $bounds.Width -le 0) { return $false }
    $found = $false
    foreach ($item in $items) {
        $info = $item.Current
        if ($info.Name -notlike $Expected) { continue }
        if ($found -or $info.ProcessId -ne $app.Id -or $info.IsOffscreen -or $info.BoundingRectangle.Width -le 0 -or
            $info.BoundingRectangle.Left -lt $bounds.Left + $bounds.Width / 2) { return $false }
        $found = $true
    }
    return $found
}

function Wait-HiddenMarkNotice([bool]$Shown, [string]$Failure, [switch]$StayClear) {
    $text = '另有 1 個已選取但沒有顯示，這次沒有包含。'
    # Eleven consecutive observations, 100 ms apart, cover at least one second after the last drag.
    $samples = if ($StayClear) { 11 } else { 1 }
    Wait-Until {
        if ((Get-Front) -ne $window) { return $false }
        $root = [AutomationElement]::FromHandle($window)
        if ($root.Current.ProcessId -ne $app.Id -or !$root.Current.IsEnabled) { return $false }
        $bounds = $root.Current.BoundingRectangle
        $notes = $root.FindAll([TreeScope]::Descendants,
            [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, 'PaneNotice'))
        foreach ($note in $notes) {
            $info = $note.Current
            if ($info.ProcessId -ne $app.Id -or $info.IsOffscreen -or
                $info.BoundingRectangle.Left -lt $bounds.Left + $bounds.Width / 2) { continue }
            if (!$Shown -and $info.Name.Contains($text, [StringComparison]::Ordinal)) {
                if ($StayClear) { throw 'The hidden mark notice on the right reappeared after dragging all three files.' }
                return $false
            }
            if ($Shown -and $info.Name -ceq $text) { return $true }
        }
        # An unavailable right pane cannot establish that its notice is absent.
        return !$Shown -and (Test-RightPaneTotals $root '3 個檔案，13 B')
    } $Failure $samples
}

function Wait-Dialog([string]$Title, [string]$Id) {
    $found = @{}
    try { Wait-Until {
        $handle = Get-Front
        if ($handle -eq [IntPtr]::Zero -or $handle -eq $window) { return $false }
        $found.Root = [AutomationElement]::FromHandle($handle)
        $found.Root.Current.Name -ceq $Title -and $null -ne (Find-Id $found.Root $Id)
    } "Expected the dialog containing $Id." }
    catch { throw "$($_.Exception.Message) $(Get-Seen)" }
    return $found.Root
}

function Read-Label($Root, [string]$Id) {
    $item = Find-Id $Root $Id
    if (!$item) { throw "Missing dialog label $Id." }
    $item.Current.Name
}

function Invoke-Choice($Root, [string]$Id, [string]$Caption) {
    $item = Find-Id $Root $Id
    if (!$item -or !$item.Current.IsEnabled -or $item.Current.Name -cne $Caption) { throw "Unexpected dialog action $Id." }
    $item.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
}

function Wait-Ready {
    Wait-Until {
        (Get-Front) -eq $window -and [AutomationElement]::FromHandle($window).FindAll([TreeScope]::Descendants,
            [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, 'PaneTotals')).Count -eq 2
    } 'The two folders were not ready.'
}

# Each file with exactly its name and bytes, and nothing else, so that no temporary item is left over.
function Assert-Folder([string]$Folder, $Files) {
    $items = @(Get-ChildItem -LiteralPath $Folder -Force)
    if ($items.Count -ne $Files.Count) { throw 'Unexpected number of files after a drop.' }
    foreach ($name in $Files.Keys) {
        $entry = @($items | Where-Object { $_.Name.Equals($name, [StringComparison]::Ordinal) })
        $bytes = [Text.UTF8Encoding]::new($false).GetBytes($Files[$name])
        if ($entry.Count -ne 1 -or $entry[0].PSIsContainer -or
            [Convert]::ToHexString([IO.File]::ReadAllBytes($entry[0].FullName)) -cne [Convert]::ToHexString($bytes)) {
            throw 'A synthetic file has an unexpected name or bytes.'
        }
    }
}

# Returns the colour seen on the target. A source is never told that anything was copied or moved.
function Send-Drag([string[]]$Paths, [switch]$Leave) {
    Wait-Ready
    $reply = [FastFilesCheck.DropDriver]::Copy($window, $app.Id, $Paths, $outside, $middle, $targetX, $middle, $Leave)
    $part = $reply -split ' '
    $expected = if ($Leave) { '00040101' } else { '00040100' }
    if ($part[0] -cne $expected -or $part[1] -cne '0') { throw "Unexpected end of the drag: $reply" }
    return [int[]]$part[2..4]
}

# A receiver in this STA, above the other pane without taking focus. Do not query a provider on hover.
function Assert-Outgoing([string[]]$Names, [switch]$Leave) {
    Wait-Ready
    Assert-RightActive
    $expected = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($name in $Names) { $null = $expected.Add((Join-Path $right $name)) }
    $seen = @{ Entered = 0; Left = 0; Drops = 0; Bad = $false }
    $receiver = [System.Windows.Forms.Form]::new()
    try {
        $receiver.FormBorderStyle = 'None'
        $receiver.ShowInTaskbar = $false
        $receiver.StartPosition = 'Manual'
        $receiver.SetBounds(100, 220, 200, 140)
        $receiver.TopMost = $true
        $receiver.AllowDrop = $true
        $offer = {
            param($sender, $drag)
            $drag.Effect = 'None'
            if ($drag.AllowedEffect -ne [System.Windows.Forms.DragDropEffects]::Copy -or (Get-Front) -ne $window) {
                $seen.Bad = $true
            }
            if (!$Leave -and !$seen.Bad) { $drag.Effect = 'Copy' }
        }
        $receiver.add_DragEnter({ param($sender, $drag) $seen.Entered++; & $offer $sender $drag })
        $receiver.add_DragOver($offer)
        $receiver.add_DragLeave({ $seen.Left++ })
        $receiver.add_DragDrop({
            param($sender, $drag)
            $seen.Drops++
            $drag.Effect = 'None'
            if ($Leave -or $seen.Bad -or $seen.Entered -ne 1 -or $seen.Drops -ne 1 -or
                $drag.AllowedEffect -ne [System.Windows.Forms.DragDropEffects]::Copy -or (Get-Front) -ne $window) {
                $seen.Bad = $true
                return
            }
            try {
                $paths = $drag.Data.GetData([System.Windows.Forms.DataFormats]::FileDrop, $false)
                if ($paths -isnot [string[]] -or $paths.Length -ne $expected.Count -or !$expected.SetEquals($paths)) {
                    $seen.Bad = $true
                    return
                }
                $drag.Effect = 'Copy'
            }
            catch { $seen.Bad = $true }
        })
        if (![FastFilesCheck.Place]::SetWindowPos($receiver.Handle, [IntPtr]::new(-1), 100, 220, 200, 140, 0x50)) {
            throw 'Could not show the test drop receiver.'
        }
        $drain = [Action]{ [System.Windows.Forms.Application]::DoEvents() }
        $pump = [Func[int]]{
            $drain.Invoke()
            # A second enter or a drop on the refusal path must never stand in for DragLeave.
            if ($seen.Bad -or $seen.Entered -gt 1 -or $seen.Left -gt [int]$Leave.IsPresent -or
                $seen.Drops -gt [int](!$Leave)) { throw 'Unexpected event during the outgoing drag.' }
            $seen.Entered + $seen.Left + $seen.Drops
        }
        [FastFilesCheck.DropDriver]::DragOut($window, $app.Id, $receiver.Handle, $pump, $drain, $Leave)
        if ($seen.Bad -or $seen.Entered -ne 1 -or $seen.Left -ne [int]$Leave.IsPresent -or
            $seen.Drops -ne [int](!$Leave)) {
            throw "Incorrect outgoing offer or payload. Entered $($seen.Entered), left $($seen.Left), dropped $($seen.Drops)."
        }
    }
    finally { $receiver.Dispose() }
    Assert-RightActive
    Assert-Folder $right $both
    Assert-Folder $source $files
    Assert-Folder $left @{}
}

$folder = (New-Item -ItemType Directory -Path (Join-Path $Work ('DropCopy-' + [guid]::NewGuid().ToString('N')))).FullName
$left = (New-Item -ItemType Directory -Path (Join-Path $folder '左')).FullName
$right = (New-Item -ItemType Directory -Path (Join-Path $folder '右')).FullName
$source = (New-Item -ItemType Directory -Path (Join-Path $folder 'Source')).FullName
$files = [ordered]@{ 'leaf.txt' = 'moss'; '青梅.bin' = 'trees' }
foreach ($name in $files.Keys) { [IO.File]::WriteAllText((Join-Path $source $name), $files[$name]) }
$paths = [string[]]@($files.Keys | ForEach-Object { Join-Path $source $_ })

$width = 880
$height = 620
$screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
if ($screen.Width -lt $width + 80 -or $screen.Height -lt $height) { throw 'The screen is too small for a drag from outside.' }
$outside = $width + 40
$targetX = [int]($width * 3 / 4)
$middle = [int]($height / 2)

$app = Start-Process $Program -PassThru -ArgumentList "`"$left`"", "`"$right`""
try {
    $null = $app.Handle
    Wait-Until { $app.Refresh(); $app.MainWindowHandle -ne [IntPtr]::Zero } 'No window appeared.'
    $window = $app.MainWindowHandle
    Start-Sleep -Seconds 3
    # Room beside the window for the drag to start in.
    if (![FastFilesCheck.Place]::SetWindowPos($window, [IntPtr]::Zero, 0, 0, $width, $height, 0x14)) {
        throw 'The window could not be placed.'
    }
    Start-Sleep -Seconds 1

    $seen = Send-Drag $paths
    # The hint below the unseen target: the colour of a marked row, light or dark.
    $near = @(@(0xE3, 0xEC, 0xFB), @(0x24, 0x36, 0x56)) | Where-Object {
        [Math]::Abs($_[0] - $seen[0]) -le 3 -and [Math]::Abs($_[1] - $seen[1]) -le 3 -and [Math]::Abs($_[2] - $seen[2]) -le 3
    }
    if (!$near) { throw "The hint cannot be seen under the drop target: $($seen -join ',')." }
    $dialog = Wait-Dialog '確認複製' OperationQuestion
    if ((Read-Label $dialog OperationQuestion) -cne '要複製這 2 項嗎？') { throw 'Unexpected scope of the drop.' }
    Invoke-Choice $dialog OperationProceed '複製'
    $dialog = Wait-Dialog '複製結果' OperationSummary
    if ((Read-Label $dialog OperationSummary) -cne '複製 2 項　完成 2') { throw 'Expected two completed items.' }
    Invoke-Choice $dialog OperationClose '關閉'
    Assert-RightActive
    Assert-Folder $right $files
    Assert-Folder $source $files

    # Other content, so that the two files kept can be told apart.
    $files['leaf.txt'] = 'fern'
    [IO.File]::WriteAllText($paths[0], $files['leaf.txt'])
    # Back to the left pane, so that the second drop has to change the active pane too. Only with the window in front.
    Wait-Ready
    [System.Windows.Forms.SendKeys]::SendWait('{TAB}')
    Assert-Active '左' 'The left pane did not become the active one again.'
    $null = Send-Drag ([string[]]@($paths[0]))
    $dialog = Wait-Dialog '確認複製' OperationQuestion
    if ((Read-Label $dialog OperationQuestion) -cne '要複製這 1 項嗎？') { throw 'Unexpected scope of the drop.' }
    Invoke-Choice $dialog OperationProceed '複製'
    $dialog = Wait-Dialog '同名檔案' ConflictSourceName
    if ((Read-Label $dialog ConflictSourceName) -cne 'leaf.txt') { throw 'Unexpected conflict.' }
    Invoke-Choice $dialog ConflictKeepBoth '更名並保留兩者'
    $dialog = Wait-Dialog '複製結果' OperationSummary
    if (!(Read-Label $dialog OperationSummary).StartsWith('複製 1 項　完成 1', [StringComparison]::Ordinal)) {
        throw 'Expected one completed item.'
    }
    Invoke-Choice $dialog OperationClose '關閉'
    Assert-RightActive
    $both = [ordered]@{ 'leaf.txt' = 'moss'; 'leaf (2).txt' = 'fern'; '青梅.bin' = 'trees' }
    Assert-Folder $right $both
    Assert-Folder $source $files

    $null = Send-Drag $paths -Leave
    Start-Sleep -Seconds 1
    if ((Get-Front) -ne $window) { throw 'Leaving the list opened a dialog.' }
    $hint = Find-Id ([AutomationElement]::FromHandle($window)) DropHint
    if ($hint -and !$hint.Current.IsOffscreen) { throw 'The hint stayed after the drag had left.' }
    Assert-Folder $right $both
    Assert-Folder $source $files
    Assert-Folder $left @{}

    # Three marked items. A refused drag must not prevent the next one, even with the selection filtered.
    Wait-Ready
    Assert-RightActive
    [System.Windows.Forms.SendKeys]::SendWait('^a')
    Wait-Until {
        if ((Get-Front) -ne $window) { return $false }
        $root = [AutomationElement]::FromHandle($window)
        $bounds = $root.Current.BoundingRectangle
        # An optional version suggestion can follow the exact selection on the same line.
        $labels = $root.FindAll([TreeScope]::Descendants,
            [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, 'PaneSelectionState'))
        foreach ($label in $labels) {
            $info = $label.Current
            if ($info.ProcessId -eq $app.Id -and !$info.IsOffscreen -and $info.Name -cmatch '^3 個已選，13 B(?:　|$)' -and
                $info.BoundingRectangle.Left -ge $bounds.Left + $bounds.Width / 2) { return $true }
        }
        return $false
    } 'Expected all three files marked in the right pane before dragging.'
    Assert-Outgoing @() -Leave
    Wait-Ready
    [System.Windows.Forms.SendKeys]::SendWait('txt')
    Wait-Until {
        if ((Get-Front) -ne $window) { return $false }
        Test-RightPaneTotals ([AutomationElement]::FromHandle($window)) '2 個檔案，*（共 3 項）'
    } 'The list was not filtered to two visible files.'
    Assert-Outgoing @('leaf.txt', 'leaf (2).txt')
    Wait-HiddenMarkNotice $true 'Missing hidden mark notice on the right after the filtered drag.'
    Wait-Ready
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    Wait-Until {
        if ((Get-Front) -ne $window) { return $false }
        Test-RightPaneTotals ([AutomationElement]::FromHandle($window)) '3 個檔案，*'
    } 'The filter did not clear.'
    Wait-HiddenMarkNotice $false 'The hidden mark notice on the right did not clear after Escape.'
    Assert-Outgoing @($both.Keys)
    Wait-HiddenMarkNotice $false 'Could not observe the right pane continuously after dragging all three files.' -StayClear

    if (!$app.CloseMainWindow() -or !$app.WaitForExit(5000) -or $app.ExitCode -ne 0) {
        throw 'The drop copy window did not close normally.'
    }
}
finally {
    if (!$app.HasExited) { $app.Kill($true); $null = $app.WaitForExit(5000) }
    $app.Dispose()
}
'Drop copy passed for the overlay, confirmation, a conflict and leaving.' |
    Tee-Object -FilePath (Join-Path $Results 'startup.txt') -Append
'Outgoing copy-only drag passed for leaving a rejecting target before release, filtered marks, a hidden mark notice and three exact paths.' |
    Tee-Object -FilePath (Join-Path $Results 'startup.txt') -Append

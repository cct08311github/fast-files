# The published program, in the CI-only section of check-windows.ps1. Use its process and settings helpers.
param([Parameter(Mandatory)][string]$Work, [Parameter(Mandatory)][string]$Results)
$ErrorActionPreference = 'Stop'
if ($env:CI -ne 'true') { throw 'The keyboard and mouse checks need an isolated CI desktop.' }

Add-Type -Namespace FastFilesCheck -Name Input -MemberDefinition @'
[DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
[DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out int process);
[DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr window);
[DllImport("user32.dll")] static extern bool GetClientRect(IntPtr window, out Rect rect);
[DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
[DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr window, ref Point point);
[DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
[DllImport("user32.dll")] static extern bool GetCursorPos(out Point point);
[DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point point);
[DllImport("user32.dll")] static extern uint SendInput(uint count, MouseInput[] inputs, int size);
public struct Point { public int X, Y; }
public struct Rect { public int Left, Top, Right, Bottom; }
public struct Mouse { public int X, Y, Data, Flags, Time; public UIntPtr Extra; }
public struct MouseInput { public uint Type; public Mouse Mouse; }

static bool BelongsTo(IntPtr window, int process) =>
    GetWindowThreadProcessId(window, out var id) != 0 && id == process;

public static bool InFront(int process) => BelongsTo(GetForegroundWindow(), process);
public static IntPtr Front(int process)
{
    var window = GetForegroundWindow();
    return BelongsTo(window, process) ? window : IntPtr.Zero;
}

public static bool Size(IntPtr window, int process, int width, int height)
{
    var scale = GetDpiForWindow(window) / 96.0;
    return scale > 0 && Front(process) == window && BelongsTo(window, process) &&
        SetWindowPos(window, IntPtr.Zero, 0, 0, (int)(scale * width), (int)(scale * height), 0x16);
}

public static bool ClickLeftPane(IntPtr window, int process)
{
    // Well below the results, inside the blank part of the file list.
    if (!GetClientRect(window, out var rect)) return false;
    return Click(window, process, new Point { X = rect.Right / 10, Y = rect.Bottom * 3 / 4 });
}

public static bool ClickCommand(IntPtr window, int process) => SingleResult(window, process, true);
public static bool ShowsResult(IntPtr window, int process) => SingleResult(window, process, false);

static bool SingleResult(IntPtr window, int process, bool click)
{
    // Below the centred command box there must be a separate popup with a status line and one result.
    if (!InFront(process) || !BelongsTo(window, process) || !GetClientRect(window, out var rect)) return false;
    var scale = GetDpiForWindow(window) / 96.0;
    var probe = new Point { X = rect.Right / 2, Y = (int)(50 * scale) };
    if (scale <= 0 || !ClientToScreen(window, ref probe)) return false;
    var popup = WindowFromPoint(probe);
    if (popup == window || !BelongsTo(popup, process) || !GetClientRect(popup, out var panel)) return false;
    // Tokens.ListWidth is 640, Tokens.RoomyRow is 24. Aim halfway up the row, away from the border.
    if (Math.Abs(panel.Right / scale - 640) > 2 || panel.Bottom / scale < 48 || panel.Bottom / scale > 82)
    {
        if (!click) return false;
        throw new InvalidOperationException($"Unexpected command panel size {panel.Right} x {panel.Bottom} at scale {scale}.");
    }
    return !click || Click(popup, process, new Point { X = panel.Right / 2, Y = panel.Bottom - (int)(12 * scale) });
}

static bool Click(IntPtr window, int process, Point point)
{
    if (!ClientToScreen(window, ref point) || WindowFromPoint(point) != window || !BelongsTo(window, process) || !InFront(process) ||
        !SetCursorPos(point.X, point.Y) || !GetCursorPos(out var at) || at.X != point.X || at.Y != point.Y ||
        WindowFromPoint(at) != window || !BelongsTo(window, process) || !InFront(process)) return false;
    var click = new MouseInput[2];
    click[0].Mouse.Flags = 2; // left down
    click[1].Mouse.Flags = 4; // left up
    return SendInput(2, click, Marshal.SizeOf<MouseInput>()) == 2;
}
'@

function Send-Key([string]$Keys, [int]$Delay = 200, [IntPtr]$Target = [IntPtr]::Zero) {
    if ($app.HasExited -or ![FastFilesCheck.Input]::InFront($app.Id)) { throw 'FastFiles lost the foreground.' }
    if ($Target -ne [IntPtr]::Zero -and [FastFilesCheck.Input]::Front($app.Id) -ne $Target) { throw 'The input target changed.' }
    [System.Windows.Forms.SendKeys]::SendWait($Keys)
    Start-Sleep -Milliseconds $Delay
}

function Assert-Names([string[]]$Expected, [string]$Failure, [string]$Select = '') {
    # The title changes before the files arrive. Only repeat positioning and copying names, never Enter.
    Wait-Until {
        if ($Select) { Send-Key $Select }
        [System.Windows.Forms.Clipboard]::Clear()
        Send-Key '^+c'
        $got = @((Get-Clipboard) | Where-Object { $_ })
        $got.Count -eq $Expected.Count -and !(Compare-Object $Expected $got -CaseSensitive)
    } $Failure 12
}

function Assert-NoFileName([string]$Failure) {
    # Check more than one frame. A late refresh must not make a different file actionable.
    $sentinel = 'no-selection-3284'
    Set-Clipboard -Value $sentinel
    Wait-Until { (Get-Clipboard -Raw) -ceq $sentinel } 'Could not prime the clipboard.'
    foreach ($delay in 200, 400, 600) {
        Send-Key '^+c' $delay
        if ((Get-Clipboard -Raw) -cne $sentinel) { throw $Failure }
    }
}

function Set-BoxText([string]$Text) {
    Set-Clipboard -Value $Text
    Send-Key '^v' 450
    # Check the actual edit before using it. An empty filter takes Ctrl+A for marking files.
    Send-Key '^a'
    [System.Windows.Forms.Clipboard]::Clear()
    Send-Key '^c'
    Wait-Until { (Get-Clipboard -Raw) -ceq $Text } 'The command box did not receive the requested text.' 25
}

function Assert-FreshBox([string]$Here, [string]$Next, [string]$After, [string]$Destination = $Next) {
    Send-Key '^k'
    Send-Key '{ENTER}' 600
    $app.Refresh()
    if (!$app.MainWindowTitle.EndsWith($Here)) { throw "Ctrl+K and Enter changed folders after $After." }
    # A missed Ctrl+K or a command which took the focus would otherwise look like success.
    Set-BoxText $Next
    Send-Key '{ENTER}'
    Wait-Title $app $Destination "After $After the keyboard did not stay in the fresh command box."
    "Ctrl+K and Enter kept the folder and focus after $After." | Tee-Object "$Results/startup.txt" -Append
}

$root = Join-Path $Work 'CommandBox'
New-Item -ItemType Directory -Path $root | Out-Null
$first = Join-Path $root 'First'
$escape = Join-Path $root 'Escape'
$click = Join-Path $root 'Click'
$a = Join-Path $root 'TreeA'
$b = Join-Path $root 'TreeB'
$stacks = Join-Path $root 'Stacks'
$lookup = Join-Path $root 'Lookup'
New-Item -ItemType Directory -Path $lookup | Out-Null
$cedar = 'cedar7319.txt'
$quartz = 'quartz4321.txt'
$silver = 'silver1412.txt'
$willow = 'willow8702.txt'
foreach ($name in $cedar, $quartz) { New-Item -ItemType File -Path "$lookup\$name" | Out-Null }
foreach ($dir in "$first\Decoy", "$escape\Abacus", "$escape\AfterEscape", "$click\AfterClick", "$a\InA", "$b\InB", $stacks) {
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
}
$needle = 'maple4826.txt'
foreach ($dir in "$a\InA", "$b\InB") { New-Item -ItemType File -Path "$dir\$needle" | Out-Null }
$old = 'report_v1.txt'
$latest = 'report_v2.txt'
$dates = 'log_20260101.docx', 'log_20260201.docx'
$ready = 'zeta_v8.txt', 'zeta_v9.txt'
foreach ($name in @($old, $latest) + $dates + $ready) { New-Item -ItemType File -Path "$stacks\$name" | Out-Null }

Set-State @("left.tab=name,asc,free,$first", "right.tab=name,asc,free,$b")
$app = Start-App
$window = Get-Window $app
Wait-Title $app $first 'The keyboard check did not start in its first folder.'

# Down and Enter in the file list would enter Decoy. In the command box they pick Open on [..].
Assert-Names 'Decoy' 'The first folder or the keyboard was not ready.' '{END}'
Send-Key '{HOME}'
Send-Key '^k'
Send-Key '{DOWN}'
Send-Key '{ENTER}'
Wait-Title $app $root 'The selected Open command did not run.'
Assert-FreshBox $root $escape 'running the selected command'

Assert-Names 'AfterEscape' 'The second folder did not load.' '{END}'
Send-Key '{HOME}'
Send-Key '^k'
# Outside the box Ctrl+A would mark both folders, and Escape would only clear the filter.
Send-Key '^a'
Set-BoxText '上一層'
Send-Key '{DOWN}'
Send-Key '{ESC}'
Assert-Names 'AfterEscape' 'Escape did not return the keyboard to the list.' '{END}'
Assert-FreshBox $escape $click 'Escape'

# A whole name also runs on Enter, even without a picked row. Dismissing the box must forget both.
Send-Key '^k'
Set-BoxText '上一層'
Send-Key '{DOWN}'
if (![FastFilesCheck.Input]::ClickLeftPane($window, $app.Id)) { throw 'Could not click the left pane.' }
Start-Sleep -Milliseconds 200
Assert-Names 'AfterClick' 'Clicking outside did not return the keyboard to the list.' '{END}'
Assert-FreshBox $click $a 'clicking outside'

# The two trees are disjoint. The same query must go to a different place after switching panes.
Send-Key '^k'
Set-BoxText $needle
Send-Key '{ENTER}'
Wait-Title $app "$a\InA" 'The first search did not reach the result in A.'
Assert-Names $needle 'The result in A was not selected.'
Send-Key '{TAB}'
Wait-Title $app $b 'Tab did not reach B.'
Assert-FreshBox $b $needle 'a search in another folder' "$b\InB"
Assert-Names $needle 'The same query did not pick the file in B.'

# Positive control for the complete command dismissed above, then leave a search open and click away.
Send-Key '^k'
Set-BoxText '上一層'
Send-Key '{ENTER}'
Wait-Title $app $b 'The command typed in full did not run.'
Send-Key '^k'
Set-BoxText '上一層'
Assert-FreshBox $b "$b\InB" 'pressing Ctrl+K again while typing a command'

# A partial name matches only Up. Enter alone must do nothing. One click must run exactly that command.
Send-Key '^k'
Set-BoxText '一層'
Send-Key '{ENTER}' 600
$app.Refresh()
if (!$app.MainWindowTitle.EndsWith("$b\InB")) { throw 'An unpicked partial command ran.' }
if (![FastFilesCheck.Input]::ClickCommand($window, $app.Id)) { throw 'Could not click the command result.' }
Wait-Title $app $b 'Clicking the command result did not go up one level.'
Assert-FreshBox $b "$b\InB" 'clicking a command result'

Send-Key '^k'
Set-BoxText $needle
if (![FastFilesCheck.Input]::ClickLeftPane($window, $app.Id)) { throw 'Could not switch panes with the mouse.' }
Wait-Title $app "$a\InA" 'The mouse did not activate the left pane.'
Assert-FreshBox "$a\InA" $stacks 'leaving a search open in the other pane'

# Wait for grouping on a separate stack before selecting all. Early marks would hold every stack open.
Assert-Names $ready 'Selecting all versions did not open just the last stack.' '{END}^+g'
Send-Key '{ESC}'
Send-Key '^a'
Assert-Names ($dates + $latest + $ready) 'A date was hidden or the versions did not fold.'
Send-Key '{ESC}'
Send-Key '{HOME}'
Send-Key '^k'
Set-BoxText $old
Send-Key '{ENTER}' 500
Assert-Names $old 'The hidden search result did not open its stack.'
Send-Key '{LEFT}'
Assert-Names $latest 'Closing the stack did not return to its head.'
Send-Key 'v1' 500
Assert-Names $old 'The filter did not show the matching older file.'
'Version stacks respect explicit marks, dates, search and filters.' | Tee-Object "$Results/startup.txt" -Append

Send-Key '^k'
Set-BoxText $lookup
Send-Key '{ENTER}'
Wait-Title $app $lookup 'Could not reach the lookup folder.'
Assert-Names $cedar 'The first lookup file was missing.' '{HOME}{DOWN}'
Send-Key ' '
Assert-Names $cedar 'Mark was not retained away from the cursor.' '{END}'
Send-Key 'cedar' 500
Send-Key '^a'
[System.Windows.Forms.Clipboard]::Clear()
Send-Key '^c'
Wait-Until { (Get-Clipboard -Raw) -ceq 'cedar' } 'The control filter did not receive the query.'
Assert-Names $cedar 'The filter and mark did not select the control file.'
Send-Key '^k'
Set-BoxText $quartz
Send-Key '{ENTER}' 500
Assert-Names $quartz 'A search behind a filter acted on the old mark or cursor.'
Assert-Names $cedar 'The search left the filter or marks applied.' '{HOME}{DOWN}'
Assert-Names $quartz 'The matching file should be visible without a filter.' '{END}'

# The names below belong only to the synthetic lookup folder.
Rename-Item -LiteralPath "$lookup\$quartz" -NewName $silver
Send-Key '^r' 500
Assert-Names $silver 'Refresh missed the new name.' '{END}'
Send-Key '{HOME}{DOWN}'
Assert-Names $cedar 'Could not position the cursor before searching again.'
Send-Key '^k'
Set-BoxText $silver
Send-Key '{ENTER}' 500
Assert-Names $silver 'A fresh search used an old index.'

# A closed search cannot reuse an index, even on the same visit with no refresh in between.
Send-Key '{HOME}{DOWN}'
Assert-Names $cedar 'Could not move away from the previous hit.'
Send-Key '^k'
Set-BoxText $silver
Wait-Until { [FastFilesCheck.Input]::ShowsResult($window, $app.Id) } 'The old hit never appeared before Escape.'
Send-Key '{ESC}'
Rename-Item -LiteralPath "$lookup\$silver" -NewName $willow
Send-Key '^k'
Set-BoxText $willow
Send-Key '{ENTER}' 500
Assert-Names $willow 'A search reused a closed index on the same visit.'

# Change the name while its result is still on screen. A click must pick that result, never a fallback row.
Send-Key '{HOME}{DOWN}'
Assert-Names $cedar 'There was no control row before the missing result.'
Send-Key '^k'
Set-BoxText $willow
Rename-Item -LiteralPath "$lookup\$willow" -NewName $quartz
if (![FastFilesCheck.Input]::ClickCommand($window, $app.Id)) { throw 'Could not click the pending file result.' }
Start-Sleep -Milliseconds 600
Assert-NoFileName 'A missing result left another file ready to use.'
Assert-Names $quartz 'Explicit navigation did not restore a fresh cursor.' '{END}'
'Ctrl+K searches cleared filters, refreshed names and refused a missing hit.' | Tee-Object "$Results/startup.txt" -Append

Send-Key ' '
Send-Key '^+{F12}'
Assert-Names $quartz 'The marked-only view lost its selected file.'
Send-Key '^+a'
Send-Key '{END}'
Assert-NoFileName 'The marked-only view retained a file after clearing the marks.'
Send-Key '^{F10}'
Assert-Names $cedar 'The full list did not return after leaving marked-only view.' '{HOME}{DOWN}'
'Clearing marks updated the marked-only view.' | Tee-Object "$Results/startup.txt" -Append
& "$PSScriptRoot/check-preview.ps1" -Folder (Join-Path $root "BytePreview")
Close-Window $app
if (!$app.WaitForExit(5000)) { throw 'The command box test window did not close.' }
& "$PSScriptRoot/check-workspaces.ps1" -Work $Work -Results $Results

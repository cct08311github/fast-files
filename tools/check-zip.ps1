# Child of the hosted file operations check, after check-folder-sync.ps1. All paths and names here are synthetic.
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
    throw 'The ZIP check requires the preceding file checks on a fresh hosted Windows desktop.'
}
$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($Work))
if ($drive.DriveType -ne [IO.DriveType]::Fixed -or $drive.DriveFormat -ne 'NTFS') { throw 'Expected local NTFS.' }
$log = Join-Path $Results 'startup.txt'
foreach ($path in $env:GITHUB_WORKSPACE, $artifacts, $Work, $Results, $log, $package, $Program) {
    Assert-PlainPath $path
}

# Stored entries or fixed raw DEFLATE fixtures. Neither FastFiles nor ZipArchive supplies the headers or the CRC.
function Get-ZipCrc([byte[]]$Bytes) {
    $crc = [uint32]::MaxValue
    foreach ($b in $Bytes) {
        $crc = $crc -bxor $b
        for ($bit = 0; $bit -lt 8; $bit++) {
            if ($crc -band 1) { $crc = ($crc -shr 1) -bxor 0xEDB88320u }
            else { $crc = $crc -shr 1 }
        }
    }
    return [uint32]($crc -bxor [uint32]::MaxValue)
}

function New-ZipBytes($Entries, $Encoding, [hashtable]$Blocks = @{}, [string]$Encrypted = '', [string]$Large = '',
                      [string]$Utf8 = '') {
    $memory = [IO.MemoryStream]::new()
    $writer = [IO.BinaryWriter]::new($memory)
    try {
        # A single directory entry is a hashtable whose own Count is the number of fields.
        $directory = @(foreach ($path in $Entries.Keys) {
            $flags = if ($path -ceq $Encrypted) { 1 } else { 0 }
            if ($Utf8 -and $path -ceq $Utf8) {
                $flags = $flags -bor 0x0800
                $name = [Text.Encoding]::UTF8.GetBytes($path)
            }
            else { $name = $Encoding.GetBytes($path) }
            $data = [Text.Encoding]::ASCII.GetBytes($Entries[$path])
            $crc = Get-ZipCrc $data
            $size = [uint32]$data.Length
            $method = 0
            $packed = $data
            if ($path -ceq $Large) {
                # Only the headers claim a large size. This complete DEFLATE block produces zero bytes.
                if ($size -ne 0) { throw 'The expansion warning sample must be empty.' }
                $method = 8
                $size = [uint32](1GB + 1)
                $packed = [byte[]](3, 0)
            }
            elseif ($Blocks.ContainsKey($path)) {
                $method = 8
                $packed = [byte[]]$Blocks[$path]
            }
            $offset = [uint32]$memory.Position
            $writer.Write(0x04034B50u)
            # Needed version, flags, method, DOS time and date.
            foreach ($field in 20, $flags, $method, 0, 0x5A21) { $writer.Write([uint16]$field) }
            $writer.Write($crc)
            $writer.Write([uint32]$packed.Length)
            $writer.Write($size)
            $writer.Write([uint16]$name.Length)
            $writer.Write([uint16]0)
            $writer.Write($name)
            $writer.Write($packed)
            @{ Name = $name; Crc = $crc; Length = $size; Offset = $offset; Flags = $flags
               Method = $method; Packed = [uint32]$packed.Length }
        })
        $start = [uint32]$memory.Position
        foreach ($entry in $directory) {
            $writer.Write(0x02014B50u)
            foreach ($field in 20, 20, $entry.Flags, $entry.Method, 0, 0x5A21) { $writer.Write([uint16]$field) }
            $writer.Write($entry.Crc)
            $writer.Write($entry.Packed)
            $writer.Write($entry.Length)
            $writer.Write([uint16]$entry.Name.Length)
            # No extra field, comment, other disk or attributes.
            for ($i = 0; $i -lt 6; $i++) { $writer.Write([uint16]0) }
            $writer.Write($entry.Offset)
            $writer.Write($entry.Name)
        }
        $length = [uint32]($memory.Position - $start)
        $writer.Write(0x06054B50u)
        $writer.Write([uint32]0)
        $writer.Write([uint16]$directory.Count)
        $writer.Write([uint16]$directory.Count)
        $writer.Write($length)
        $writer.Write($start)
        $writer.Write([uint16]0)
        $writer.Flush()
        return ,$memory.ToArray()
    }
    finally { $writer.Dispose() }
}

# Start with exactly the items to be selected. Wait for the command and its own window before using any control.
function Invoke-ZipCommand([string]$Name, [string]$Total, [string]$Selected, [switch]$FilterTextFiles,
                           [string]$RightTotal = '0 個檔案，0 B') {
    Wait-Views $source $Total $RightTotal
    Assert-Front $window
    [System.Windows.Forms.SendKeys]::SendWait('^a')
    Wait-Views $source $Total $RightTotal $Selected
    if ($FilterTextFiles) {
        Assert-Front $window
        [System.Windows.Forms.SendKeys]::SendWait('txt')
        Wait-Views $source '1 個檔案，4 B（共 2 項）' $RightTotal -ExpectedFilter 'txt'
    }
    Assert-Front $window
    [System.Windows.Forms.SendKeys]::SendWait('^k')
    $view = [AutomationElement]::FromHandle($window)
    $named = [PropertyCondition]::new([AutomationElement]::NameProperty, '路徑、檔名或指令')
    $command = $view.FindFirst([TreeScope]::Descendants, $named)
    if (!$command -or $command.Current.ProcessId -ne $app.Id) { throw 'No command box.' }
    Wait-Until { $command.Current.HasKeyboardFocus } 'The command box did not receive focus.'
    $edit = $command.GetCurrentPattern([ValuePattern]::Pattern)
    $edit.SetValue($Name)
    Wait-Until {
        $command.Current.HasKeyboardFocus -and $edit.Current.Value -ceq $Name -and
            [FastFilesCheck.Input]::ShowsResult($window, $app.Id)
    } "No command for $Name."
    Assert-Front $window
    [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
}

function Test-ZipEscape($Dialog, [string]$Id) {
    $opening = (Find-Control $Dialog $Id).GetCurrentPattern([ExpandCollapsePattern]::Pattern)
    Assert-Front $Dialog.Handle
    $opening.Expand()
    Wait-Until { $opening.Current.ExpandCollapseState -eq [ExpandCollapseState]::Expanded } "Could not open $Id."
    Assert-Front $Dialog.Handle
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    Wait-Until { $opening.Current.ExpandCollapseState -eq [ExpandCollapseState]::Collapsed } "Escape did not close $Id."
    Assert-Front $Dialog.Handle
}

function Test-ZipProceedEnter($Dialog, [string]$CancelId, [string]$ProceedId) {
    $cancelButton = Find-Control $Dialog $CancelId
    $proceedButton = Find-Control $Dialog $ProceedId
    Wait-Until { $cancelButton.Current.HasKeyboardFocus } "Missing initial focus on $CancelId."
    Assert-Front $Dialog.Handle
    [System.Windows.Forms.SendKeys]::SendWait('+{TAB}')
    Wait-Until { $proceedButton.Current.HasKeyboardFocus -and $proceedButton.Current.IsEnabled -and
        !$proceedButton.Current.IsOffscreen } "Could not focus $ProceedId."
    Assert-Front $Dialog.Handle
    [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
    # Receiving the next Tab in the same dialog proves that Enter was handled before we proceed.
    Assert-Front $Dialog.Handle
    if (!$proceedButton.Current.HasKeyboardFocus) { throw "Enter moved focus off $ProceedId." }
    [System.Windows.Forms.SendKeys]::SendWait('{TAB}')
    Wait-Until { $cancelButton.Current.HasKeyboardFocus } "Enter dismissed the confirmation for $ProceedId."
    Assert-Front $Dialog.Handle
}

# Only the ordinary extraction and creation cases proceed. The expansion warning must still be declined.
function Send-ZipProceedSpace($Dialog, [string]$CancelId, [string]$ProceedId, [string]$Caption) {
    $cancelButton = Find-Control $Dialog $CancelId
    $proceedButton = Find-Control $Dialog $ProceedId
    if (!$cancelButton -or !$cancelButton.Current.HasKeyboardFocus -or !$proceedButton) {
        throw "Expected focus on $CancelId before confirming."
    }
    Assert-Front $Dialog.Handle
    [System.Windows.Forms.SendKeys]::SendWait('+{TAB}')
    Wait-Until {
        $proceedButton.Current.HasKeyboardFocus -and $proceedButton.Current.IsEnabled -and
            !$proceedButton.Current.IsOffscreen -and $proceedButton.Current.Name -ceq $Caption
    } "Could not focus $ProceedId for Space."
    Assert-Front $Dialog.Handle
    [System.Windows.Forms.SendKeys]::SendWait(' ')
}

function Select-ZipOption($Dialog, [string]$Id, [string[]]$Options) {
    $box = Find-Control $Dialog $Id
    $opening = $box.GetCurrentPattern([ExpandCollapsePattern]::Pattern)
    Assert-Front $Dialog.Handle
    $opening.Expand()
    $own = [PropertyCondition]::new([AutomationElement]::ProcessIdProperty, $app.Id)
    $found = @{}
    Wait-Until {
        # The popup can have its own top-level window.
        $roots = @($box) + @([AutomationElement]::RootElement.FindAll([TreeScope]::Children, $own))
        foreach ($root in $roots) {
            foreach ($item in $root.FindAll([TreeScope]::Descendants, $rowType)) {
                if ($item.Current.ProcessId -eq $app.Id -and $Options -ccontains $item.Current.Name) {
                    $found.Item = $item
                    return $true
                }
            }
        }
        return $false
    } "The archive did not offer the expected choice for $Id."
    Assert-Front $Dialog.Handle
    $found.Item.GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    try { $opening.Collapse() }
    catch [ElementNotAvailableException] {
        # Only changing the coding replaces this dialog. Select-ZipCoding waits for it to close.
        if ($Id -cne 'ZipCoding') { throw }
    }
}

function Wait-ZipFirstRow($Dialog, [string]$Expected, [string]$Name) {
    Wait-Until {
        $list = Find-Control $Dialog ZipRows
        if (!$list) { return $false }
        $rows = @($list.FindAll([TreeScope]::Descendants, $rowType) | Sort-Object { $_.Current.BoundingRectangle.Top })
        $rows.Count -gt 0 -and $rows[0].Current.ProcessId -eq $app.Id -and !$rows[0].Current.IsOffscreen -and
            $rows[0].Current.Name.StartsWith($Expected, [StringComparison]::Ordinal)
    } "The first ZIP row did not start with $Expected for $Name."
}

function Select-ZipCoding($Dialog, [string]$Name, [int]$Page) {
    Select-ZipOption $Dialog ZipCoding @($Name)
    Wait-Until { ![FastFilesCheck.Window]::IsWindowVisible($Dialog.Handle) } "The old view stayed open for $Name."
    $next = Wait-Dialog $zipTitle ZipRows
    # All original Chinese names are undecodable or in the private use area in both other encodings.
    # The additional 中.txt decodes in all three. Big5 puts the folder before all files.
    $codec = [Text.CodePagesEncodingProvider]::Instance.GetEncoding($Page, [Text.EncoderFallback]::ExceptionFallback,
        [Text.DecoderFallback]::ExceptionFallback)
    $expected = if ($Page -eq 950) { '資料夾　' + $codec.GetString($big5.GetBytes('報表')) + '　' }
        else { '檔案　' + $codec.GetString($big5.GetBytes('中.txt')) + '　' }
    Wait-ZipFirstRow $next $expected $Name
    if ($Page -ne 950) {
        Invoke-Choice $next ZipUnpackAll '解壓縮全部'
        $confirm = Wait-Dialog '確認解壓縮' ZipConfirmCancel
        if (!(Read-Label $confirm OperationDetail).StartsWith('名稱無法解讀，不處理。', [StringComparison]::Ordinal)) {
            throw "Missing decoding refusal for $Name."
        }
        Invoke-Choice $confirm ZipConfirmCancel '取消'
        $next = Wait-Dialog $zipTitle ZipRows
    }
    return $next
}

function Set-ZipFilter($Dialog, [string]$Text) {
    $value = (Find-Control $Dialog ZipFilter).GetCurrentPattern([ValuePattern]::Pattern)
    Assert-Front $Dialog.Handle
    $value.SetValue($Text)
    Wait-Until { $value.Current.Value -ceq $Text } 'The ZIP filter did not change.'
}

# Use the accessible names in screen order. This also checks that a recycled row did not keep its old mark.
function Wait-ZipFiles($Dialog, [string[]]$Names, [switch]$Checked, [switch]$Refused) {
    $prefix = if ($Refused) { '不處理　檔案　' } elseif ($Checked) { '已勾選　檔案　' } else { '檔案　' }
    Wait-Until {
        $list = Find-Control $Dialog ZipRows
        if (!$list) { return $false }
        $rows = @($list.FindAll([TreeScope]::Descendants, $rowType) | Sort-Object { $_.Current.BoundingRectangle.Top })
        if ($rows.Count -ne $Names.Count) { return $false }
        for ($i = 0; $i -lt $rows.Count; $i++) {
            $row = $rows[$i].Current
            if ($row.ProcessId -ne $app.Id -or $row.IsOffscreen -or
                !$row.Name.StartsWith($prefix + $Names[$i] + '　', [StringComparison]::Ordinal)) { return $false }
        }
        return $true
    } 'Unexpected order, filter or checks on ZIP rows.'
}

function Assert-ZipSource([string]$MadeHere = '') {
    foreach ($path in $Work, $folder, $source, $destination, $zipPath) { Assert-PlainPath $path }
    $expectedCount = 1
    if ($MadeHere) {
        $made = Get-Item -LiteralPath (Join-Path $source $MadeHere) -Force
        if (!$made.PSIsContainer -or $made.Name -cne $MadeHere) { throw 'Unexpected same-pane output.' }
        Assert-PlainPath $made.FullName
        $expectedCount++
    }
    if (@(Get-ChildItem -LiteralPath $source -Force).Count -ne $expectedCount -or
        (Get-FileFacts $zipPath) -cne $zipFacts -or
        [Convert]::ToBase64String([IO.File]::ReadAllBytes($zipPath)) -cne [Convert]::ToBase64String($bytes) -or
        [IO.File]::ReadAllText($zipPath + ':Zone.Identifier') -cne $mark) { throw 'The archive or its mark changed.' }
    if (@(Get-ChildItem -LiteralPath $folder -Force).Count -ne 2 -or
        (Test-Path -LiteralPath (Join-Path $folder 'out.txt')) -or (Test-Path -LiteralPath (Join-Path $destination 'out.txt'))) {
        throw 'Something escaped the new folder.'
    }
}

# The exact tree, including hidden entries. A null value means a folder.
function Assert-ZipTree([string]$Root, $Expected, [switch]$Marked, [switch]$WithNotes) {
    Assert-PlainPath $Root
    $items = @(Get-ChildItem -LiteralPath $Root -Force -Recurse)
    if ($items.Count -ne $Expected.Count) { throw 'Unexpected ZIP item count or leftover temporary item.' }
    foreach ($item in $items) {
        $name = $item.FullName.Substring($Root.Length + 1)
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $name -clike '~ff-*' -or
            $Expected.Keys -cnotcontains $name -or $item.PSIsContainer -ne ($null -eq $Expected[$name])) {
            throw 'Unexpected item in ZIP test tree.'
        }
        if (!$item.PSIsContainer) {
            $actual = [IO.File]::ReadAllBytes($item.FullName)
            if ([Convert]::ToBase64String($actual) -cne [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes($Expected[$name]))) {
                throw 'Unexpected ZIP test contents.'
            }
            if ($Marked) {
                $streams = @(Get-Item -LiteralPath $item.FullName -Force -Stream * | ForEach-Object Stream)
                $expectedStreams = @(':$DATA', 'Zone.Identifier')
                if ($WithNotes) { $expectedStreams += 'notes' }
                if ($streams.Count -ne $expectedStreams.Count -or
                    @($expectedStreams | Where-Object { $streams -cnotcontains $_ }).Count) {
                    throw 'Unexpected streams on a marked file.'
                }
                if ([IO.File]::ReadAllText($item.FullName + ':Zone.Identifier') -cne $mark) {
                    throw 'The internet mark was not preserved.'
                }
            }
        }
    }
}

function Assert-PackedFiles([string]$Path, [hashtable]$Files) {
    Assert-PlainPath $Path
    # An unflagged UTF-8 name must not pass just because the reader defaults to UTF-8.
    $archive = [IO.Compression.ZipFile]::Open($Path, [IO.Compression.ZipArchiveMode]::Read, [Text.Encoding]::Latin1)
    try {
        $remaining = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
        foreach ($name in $Files.Keys) { $remaining.Add($name, $Files[$name]) }
        foreach ($entry in $archive.Entries) {
            if (!$remaining.ContainsKey($entry.FullName)) { throw 'Unexpected or repeated entry in the new ZIP.' }
            $expected = [Text.Encoding]::ASCII.GetBytes($remaining[$entry.FullName])
            if ($entry.Length -ne $expected.Length) { throw 'Unexpected length in the new ZIP.' }
            if ($entry.Crc32 -ne (Get-ZipCrc $expected)) { throw 'Wrong CRC in the new ZIP.' }
            $inputStream = $entry.Open()
            try {
                foreach ($byte in $expected) {
                    if ($inputStream.ReadByte() -ne $byte) { throw 'Wrong content in the new ZIP.' }
                }
                if ($inputStream.ReadByte() -ne -1) { throw 'Extra content in the new ZIP.' }
            }
            finally { $inputStream.Dispose() }
            $null = $remaining.Remove($entry.FullName)
        }
        if ($remaining.Count) { throw 'An entry was missing from the new ZIP.' }
    }
    finally { $archive.Dispose() }
}

function Assert-NoZipMark([string]$Path) {
    Assert-PlainPath $Path
    $streams = @(Get-Item -LiteralPath $Path -Force -Stream * | ForEach-Object Stream)
    if (!$streams.Count -or $streams -contains 'Zone.Identifier') { throw 'Expected a file without an internet mark.' }
}

function Close-ZipApp($ResultDialog, [string]$Left, [string]$Right, [string]$Note = '', [string]$ExpectedFilter = '') {
    # The owner can be in front before the modal close has finished. Require the result to be gone,
    # both refreshed totals and the focus back in the source pane before asking the owner to close.
    Wait-Until {
        ![FastFilesCheck.Window]::IsWindowVisible($ResultDialog.Handle) -and
            [FastFilesCheck.Input]::Front($app.Id) -eq $window -and
            [AutomationElement]::FromHandle($window).Current.IsEnabled
    } 'The ZIP result did not return control to the main window.'
    Wait-Views $source $Left $Right -Note $Note -ExpectedFilter $ExpectedFilter
    Assert-Front $window
    Close-Window $app
    if (!$app.WaitForExit(5000) -or $app.ExitCode -ne 0) { throw 'The ZIP test window did not close normally.' }
}

$folder = (New-Item -ItemType Directory -Path (Join-Path $Work ('Zip-' + [guid]::NewGuid().ToString('N')))).FullName
$source = (New-Item -ItemType Directory -Path (Join-Path $folder 'Left')).FullName
$destination = (New-Item -ItemType Directory -Path (Join-Path $folder 'Right')).FullName
foreach ($path in $folder, $source, $destination) { Assert-PlainPath $path }
$big5 = [Text.CodePagesEncodingProvider]::Instance.GetEncoding(950, [Text.EncoderFallback]::ExceptionFallback,
    [Text.DecoderFallback]::ExceptionFallback)
if ((Get-ZipCrc ([Text.Encoding]::ASCII.GetBytes('123456789'))) -ne 0xCBF43926u) { throw 'Incorrect test CRC.' }
# 功 ends in 0x5C in Big5. Only a decoded backslash can be a path separator.
$entries = [ordered]@{
    '報表/一月.txt' = 'jan'; '報表/二月.txt' = 'feb'; '報表/功能.txt' = 'run'; '說明.txt' = 'read'; '中.txt' = 'test'
    '../out.txt' = 'deny'; '..\back.txt' = 'deny'; '中.txt:extra' = 'deny'
}
$bytes = New-ZipBytes $entries $big5
$zipPath = Join-Path $source 'sample.zip'
$stream = [IO.File]::Open($zipPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try { $stream.Write($bytes, 0, $bytes.Length) }
finally { $stream.Dispose() }
$mark = '[ZoneTransfer]' + [Environment]::NewLine + 'ZoneId=3' + [Environment]::NewLine
New-Sample ($zipPath + ':Zone.Identifier') $mark
$time = [datetime]::new(2025, 1, 1, 12, 0, 0, [DateTimeKind]::Utc)
[IO.File]::SetLastWriteTimeUtc($zipPath, $time)
$zipFacts = Get-FileFacts $zipPath
Assert-ZipSource
$zipTitle = 'ZIP：sample.zip'
$rowType = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ListItem)
$app = Start-App ('"{0}" "{1}"' -f $source, $destination)
$window = Get-Window $app
Invoke-ZipCommand '查看與解壓縮 ZIP' "1 個檔案，$($bytes.Length) B" "1 個已選，$($bytes.Length) B"
$dialog = Wait-Dialog $zipTitle ZipCoding
# Before any manual choice, the hosted runner's OEM 437 must decode the unflagged Big5 bytes B3 F8 AA ED.
Wait-ZipFirstRow $dialog '資料夾　│°¬φ　' 'automatic OEM 437'
$dialog = Select-ZipCoding $dialog 'GBK' 936
$dialog = Select-ZipCoding $dialog 'Shift-JIS' 932
Invoke-Choice $dialog ZipToggle '勾選'
Wait-Label $dialog ZipChecked '已勾選 1 個檔案，4 B' 'No check before changing the encoding.'
$dialog = Select-ZipCoding $dialog 'Big5' 950
Wait-Until {
    $checkedButton = Find-Control $dialog ZipUnpackChecked
    $clearButton = Find-Control $dialog ZipClear
    $checkedButton -and !$checkedButton.Current.IsEnabled -and $clearButton -and !$clearButton.Current.IsEnabled
} 'Changing the encoding did not clear the checks.'
Wait-Label $dialog ZipSummary '5 個檔案，展開後 17 B，3 個項目不處理' 'Unexpected Big5 archive summary.'
Invoke-Choice $dialog ZipToggle '勾選'
Wait-Label $dialog ZipChecked '已勾選 3 個檔案，9 B' 'The folder was not checked.'
Test-ZipEscape $dialog ZipTarget
Save-Screen 'zip-window'

# Enter cancels. The same checked folder must still be there and no file may have appeared.
Invoke-Choice $dialog ZipUnpackAll '解壓縮全部'
$confirm = Wait-Dialog '確認解壓縮' ZipConfirmCancel
Wait-Until { (Find-Control $confirm ZipConfirmCancel).Current.HasKeyboardFocus } 'Cancel did not get focus.'
Assert-Front $confirm.Handle
[System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
$dialog = Wait-Dialog $zipTitle ZipRows
Wait-Label $dialog ZipChecked '已勾選 3 個檔案，9 B' 'Cancellation lost the checked folder.'
Assert-ZipSource
Assert-ZipTree $destination @{}

Invoke-Choice $dialog ZipUnpackAll '解壓縮全部'
$confirm = Wait-Dialog '確認解壓縮' ZipConfirmProceed
$refused = @('../out.txt', '..\back.txt', '中.txt:extra')
for ($i = 0; $i -lt $refused.Count; $i++) {
    Wait-Label $confirm OperationPosition "第 $($i+1) 項，共 3 項" 'Unexpected omitted entry position.'
    Wait-Label $confirm OperationDetail ("名稱無法在 Windows 上使用，不處理。" + [char]10 + "「$($refused[$i])」") 'Unexpected omitted name or reason.'
    if ($i + 1 -lt $refused.Count) { Invoke-Choice $confirm OperationNext '下一項' }
}
Invoke-Choice $confirm ZipConfirmProceed '解壓縮'
$result = Wait-Dialog '解壓縮結果' ZipResultTitle
Wait-Label $result ZipResultTitle '解壓縮完成，有項目未處理' 'Unexpected extraction outcome.'
$tree = [ordered]@{
    'sample' = $null; 'sample\報表' = $null; 'sample\報表\一月.txt' = 'jan'; 'sample\報表\二月.txt' = 'feb'
    'sample\報表\功能.txt' = 'run'; 'sample\說明.txt' = 'read'; 'sample\中.txt' = 'test'
}
Assert-ZipSource
Assert-ZipTree $destination $tree -Marked
# While the result is still visible, neither the data stream nor the handle to the item may still be held.
Assert-Front $result.Handle
$exclusive = [IO.File]::Open($zipPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
$exclusive.Dispose()
$moved = Join-Path $source 'moved.zip'
[IO.File]::Move($zipPath, $moved)
[IO.File]::Move($moved, $zipPath)
Assert-ZipSource
Invoke-Choice $result ZipResultClose '關閉'
Close-ZipApp $result "1 個檔案，$($bytes.Length) B" '1 個資料夾、0 個檔案，0 B'
Assert-ZipTree $destination $tree -Marked
Write-Host 'ZIP extraction verified, both panes refreshed and the program closed.'

# Checked extraction. The two checks will be hidden at the time of the final request.
$folder = (New-Item -ItemType Directory -Path (Join-Path $Work ('Checked-' + [guid]::NewGuid().ToString('N')))).FullName
$source = (New-Item -ItemType Directory -Path (Join-Path $folder 'Left')).FullName
$destination = (New-Item -ItemType Directory -Path (Join-Path $folder 'Right')).FullName
foreach ($path in $folder, $source, $destination) { Assert-PlainPath $path }
$entries = [ordered]@{
    'garden/ash.txt' = 'green'; 'garden/oak.txt' = 'red'; 'garden/pine.bin' = 'skip'
    'root.txt' = 'root'; '../out.txt' = 'deny'
}
$bytes = New-ZipBytes $entries ([Text.Encoding]::ASCII)
$zipPath = Join-Path $source 'picked.zip'
$stream = [IO.File]::Open($zipPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try { $stream.Write($bytes, 0, $bytes.Length) }
finally { $stream.Dispose() }
New-Sample ($zipPath + ':Zone.Identifier') $mark
[IO.File]::SetLastWriteTimeUtc($zipPath, $time)
$zipFacts = Get-FileFacts $zipPath
Assert-ZipSource
$app = Start-App ('"{0}" "{1}"' -f $source, $destination)
$window = Get-Window $app
Invoke-ZipCommand '查看與解壓縮 ZIP' "1 個檔案，$($bytes.Length) B" "1 個已選，$($bytes.Length) B"
$zipTitle = 'ZIP：picked.zip'
$dialog = Wait-Dialog $zipTitle ZipRows
Wait-Label $dialog ZipSummary '4 個檔案，展開後 16 B，1 個項目不處理' 'Unexpected selection archive summary.'
Wait-Label $dialog ZipDetail 'garden' 'Expected the first folder.'
Wait-Until {
    $list = Find-Control $dialog ZipRows
    if (!$list) { return $false }
    $rows = @($list.FindAll([TreeScope]::Descendants, $rowType) | Sort-Object { $_.Current.BoundingRectangle.Top })
    $rows.Count -gt 0 -and $rows[0].Current.ProcessId -eq $app.Id -and
        $rows[0].Current.Name.StartsWith('資料夾　garden　', [StringComparison]::Ordinal) -and
        ($list.Current.HasKeyboardFocus -or $rows[0].Current.HasKeyboardFocus)
} 'The folder did not receive focus in the ZIP list.'
Assert-Front $dialog.Handle
[System.Windows.Forms.SendKeys]::SendWait(' ')
Wait-Label $dialog ZipChecked '已勾選 3 個檔案，12 B' 'Space did not check the folder.'
Assert-Front $dialog.Handle
[System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
Wait-Label $dialog ZipPath 'ZIP 裡的 garden' 'Could not enter the checked folder.'
Wait-Until {
    $toggle = Find-Control $dialog ZipToggle
    $allShown = Find-Control $dialog ZipCheckShown
    $toggle -and $allShown -and !$toggle.Current.IsEnabled -and !$allShown.Current.IsEnabled -and
        $toggle.Current.Name -ceq '上層已勾選' -and (Read-Label $dialog ZipDetail).Contains('上層資料夾已勾選。')
} 'A check inherited from a folder offered an unavailable action.'
Assert-Front $dialog.Handle
[System.Windows.Forms.SendKeys]::SendWait(' ')
Wait-Label $dialog ZipNote '請先取消上層資料夾的勾選。' 'Space did not explain the inherited check.'
Assert-Front $dialog.Handle
[System.Windows.Forms.SendKeys]::SendWait('{BACKSPACE}')
Wait-Label $dialog ZipPath 'ZIP 的最上層' 'Could not leave the checked folder.'
Wait-Label $dialog ZipDetail 'garden' 'Lost the selection of the checked folder.'
Wait-Until { (Find-Control $dialog ZipToggle).Current.IsEnabled } 'The selected folder could not be unchecked.'
Assert-Front $dialog.Handle
[System.Windows.Forms.SendKeys]::SendWait(' ')
Wait-Until {
    $checkedButton = Find-Control $dialog ZipUnpackChecked
    $checkedButton -and !$checkedButton.Current.IsEnabled
} 'Space did not uncheck the folder.'
Assert-Front $dialog.Handle
[System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
Wait-Label $dialog ZipPath 'ZIP 裡的 garden' 'Could not enter the ZIP folder.'
Assert-Front $dialog.Handle
[System.Windows.Forms.SendKeys]::SendWait('{BACKSPACE}')
Wait-Label $dialog ZipPath 'ZIP 的最上層' 'Backspace did not leave the ZIP folder.'
Wait-Label $dialog ZipDetail 'garden' 'Backspace did not restore the folder selection.'
Assert-Front $dialog.Handle
[System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
Wait-Label $dialog ZipPath 'ZIP 裡的 garden' 'Could not return to the ZIP folder.'
Invoke-Choice $dialog ZipSortSize '依大小排序'
Set-ZipFilter $dialog 'txt'
Wait-ZipFiles $dialog @('oak.txt', 'ash.txt')
Invoke-Choice $dialog ZipCheckShown '勾選目前顯示的項目'
Wait-ZipFiles $dialog @('oak.txt', 'ash.txt') -Checked
Invoke-Choice $dialog ZipClear '清除勾選'
Wait-ZipFiles $dialog @('oak.txt', 'ash.txt')
Wait-Until {
    $checkedButton = Find-Control $dialog ZipUnpackChecked
    $checkedButton -and !$checkedButton.Current.IsEnabled
} 'Checked extraction stayed enabled with no checks.'
Invoke-Choice $dialog ZipCheckShown '勾選目前顯示的項目'
Wait-Label $dialog ZipChecked '已勾選 2 個檔案，8 B' 'The displayed files were not checked.'
Invoke-Choice $dialog ZipUnpackChecked '解壓縮勾選的項目'
$confirm = Wait-Dialog '確認解壓縮' ZipConfirmCancel
Wait-Label $confirm ZipConfirmAmount '2 個檔案、0 個資料夾，展開後 8 B' 'Unexpected first selection plan.'
Invoke-Choice $confirm ZipConfirmCancel '取消'
$dialog = Wait-Dialog $zipTitle ZipRows
Wait-Label $dialog ZipPath 'ZIP 裡的 garden' 'Cancellation changed the folder.'
Wait-Label $dialog ZipChecked '已勾選 2 個檔案，8 B' 'Cancellation lost the checks.'
Wait-ZipFiles $dialog @('oak.txt', 'ash.txt') -Checked
if ((Find-Control $dialog ZipFilter).GetCurrentPattern([ValuePattern]::Pattern).Current.Value -cne 'txt') {
    throw 'Cancellation changed the ZIP filter.'
}
Assert-ZipSource
Assert-ZipTree $destination @{}
Set-ZipFilter $dialog 'pine'
Wait-ZipFiles $dialog @('pine.bin')
Wait-Label $dialog ZipChecked '已勾選 2 個檔案，8 B，也會解壓縮目前未顯示的勾選項目。' 'Missing notice about hidden checks.'
Invoke-Choice $dialog ZipUnpackChecked '解壓縮勾選的項目'
$confirm = Wait-Dialog '確認解壓縮' ZipConfirmProceed
Wait-Label $confirm ZipConfirmAmount '2 個檔案、0 個資料夾，展開後 8 B' 'The filter changed what would be unpacked.'
Assert-ZipTree $destination @{}
Invoke-Choice $confirm ZipConfirmProceed '解壓縮'
$result = Wait-Dialog '解壓縮結果' ZipResultTitle
Wait-Label $result ZipResultTitle '解壓縮完成' 'Unexpected checked extraction result.'
$tree = [ordered]@{ 'picked' = $null; 'picked\ash.txt' = 'green'; 'picked\oak.txt' = 'red' }
Assert-ZipSource
Assert-ZipTree $destination $tree -Marked
Invoke-Choice $result ZipResultClose '關閉'
Close-ZipApp $result "1 個檔案，$($bytes.Length) B" '1 個資料夾、0 個檔案，0 B'
Assert-ZipSource
Assert-ZipTree $destination $tree -Marked
Write-Host 'ZIP checked extraction passed for folder, sort, filter, cancellation, hidden checks, contents and marks.'

# All six blocks produce 'abc'. Detect a wrong CRC, a missing final bit and sizes too large and too small.
# Both size errors must be caught before the CRC. One stored block and one fixed Huffman block must survive.
$folder = (New-Item -ItemType Directory -Path (Join-Path $Work ('Deflate-' + [guid]::NewGuid().ToString('N')))).FullName
$source = (New-Item -ItemType Directory -Path (Join-Path $folder 'Left')).FullName
$destination = (New-Item -ItemType Directory -Path (Join-Path $folder 'Right')).FullName
foreach ($path in $folder, $source, $destination) { Assert-PlainPath $path }
$entries = [ordered]@{
    'crc.txt' = 'abd'; 'cut.txt' = 'abc'; 'size.txt' = 'abcd'; 'over.txt' = 'ab'; 'whole.txt' = 'abc'; '明細.txt' = 'abc'
}
$complete = [byte[]](1, 3, 0, 252, 255, 97, 98, 99)
$bytes = New-ZipBytes $entries ([Text.Encoding]::ASCII) @{
    'crc.txt' = $complete
    'cut.txt' = [byte[]](0, 3, 0, 252, 255, 97, 98, 99)
    'size.txt' = $complete
    'over.txt' = $complete
    'whole.txt' = $complete
    '明細.txt' = [byte[]](75, 76, 74, 6, 0)
} -Utf8 '明細.txt'
$zipPath = Join-Path $source 'blocks.zip'
$stream = [IO.File]::Open($zipPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try { $stream.Write($bytes, 0, $bytes.Length) }
finally { $stream.Dispose() }
New-Sample ($zipPath + ':Zone.Identifier') $mark
[IO.File]::SetLastWriteTimeUtc($zipPath, $time)
$zipFacts = Get-FileFacts $zipPath
Assert-ZipSource
$app = Start-App ('"{0}" "{1}"' -f $source, $destination)
$window = Get-Window $app
Invoke-ZipCommand '查看與解壓縮 ZIP' "1 個檔案，$($bytes.Length) B" "1 個已選，$($bytes.Length) B"
$dialog = Wait-Dialog 'ZIP：blocks.zip' ZipRows
Wait-Label $dialog ZipSummary '6 個檔案，展開後 18 B' 'Unexpected DEFLATE overview.'
Invoke-Choice $dialog ZipUnpackAll '解壓縮全部'
$confirm = Wait-Dialog '確認解壓縮' ZipConfirmProceed
Assert-ZipTree $destination @{}
Invoke-Choice $confirm ZipConfirmProceed '解壓縮'
$result = Wait-Dialog '解壓縮結果' ZipResultTitle
Wait-Label $result ZipResultTitle '解壓縮未完成' 'Missing DEFLATE failure.'
$expectedFailures = @{
    '「crc.txt」' = '內容核對碼（CRC）不符。'
    '「cut.txt」' = '壓縮資料已損壞。'
    '「size.txt」' = '內容大小與宣告的不同。'
    '「over.txt」' = '內容大小與宣告的不同。'
}
$failureCount = $expectedFailures.Count
for ($i = 1; $i -le $failureCount; $i++) {
    Wait-Label $result OperationPosition "第 $i 項，共 $failureCount 項　請留意" 'Unexpected DEFLATE failure position.'
    $detail = Read-Label $result OperationDetail
    $keys = @($expectedFailures.Keys | Where-Object { $detail.Contains($_, [StringComparison]::Ordinal) })
    if ($keys.Count -ne 1 -or $detail -cne ('沒有解出檔案。' + $expectedFailures[$keys[0]] + [char]10 + $keys[0])) {
        throw "Incorrect DEFLATE failure detail at item $i."
    }
    $expectedFailures.Remove($keys[0])
    if ($i -lt $failureCount) { Invoke-Choice $result OperationNext '下一項' }
}
$tree = [ordered]@{
    'blocks（解壓縮未完成）' = $null
    'blocks（解壓縮未完成）\whole.txt' = 'abc'
    'blocks（解壓縮未完成）\明細.txt' = 'abc'
}
Assert-ZipSource
Assert-ZipTree $destination $tree -Marked
Invoke-Choice $result ZipResultClose '關閉'
Close-ZipApp $result "1 個檔案，$($bytes.Length) B" '1 個資料夾、0 個檔案，0 B'
Assert-ZipSource
Assert-ZipTree $destination $tree -Marked
Write-Host 'ZIP final block verified, incomplete, CRC and size failures distinguished, stored and UTF-8 Huffman entries preserved with marks.'

# A one-entry archive. An existing file has the proposed folder name and must stay untouched.
$folder = (New-Item -ItemType Directory -Path (Join-Path $Work ('Occupied-' + [guid]::NewGuid().ToString('N')))).FullName
$source = (New-Item -ItemType Directory -Path (Join-Path $folder 'Left')).FullName
$destination = (New-Item -ItemType Directory -Path (Join-Path $folder 'Right')).FullName
foreach ($path in $folder, $source, $destination) { Assert-PlainPath $path }
$entries = @{ 'only.txt' = 'leaf' }
$bytes = New-ZipBytes $entries ([Text.Encoding]::ASCII)
$zipPath = Join-Path $source 'solo.zip'
$stream = [IO.File]::Open($zipPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try { $stream.Write($bytes, 0, $bytes.Length) }
finally { $stream.Dispose() }
New-Sample ($zipPath + ':Zone.Identifier') $mark
$zipFacts = Get-FileFacts $zipPath
Assert-PackedFiles $zipPath $entries
$taken = Join-Path $destination 'solo'
New-Sample $taken 'keep'
New-Sample ($taken + ':Zone.Identifier') $mark
$kept = Get-FileFacts $taken
$app = Start-App ('"{0}" "{1}"' -f $source, $destination)
$window = Get-Window $app
Invoke-ZipCommand '查看與解壓縮 ZIP' "1 個檔案，$($bytes.Length) B" "1 個已選，$($bytes.Length) B" -RightTotal '1 個檔案，4 B'
$dialog = Wait-Dialog 'ZIP：solo.zip' ZipRows
Wait-Label $dialog ZipSummary '1 個檔案，展開後 4 B' 'Unexpected one-entry archive summary.'
Invoke-Choice $dialog ZipUnpackAll '解壓縮全部'
$confirm = Wait-Dialog '確認解壓縮' ZipConfirmProceed
Wait-Label $confirm ZipConfirmPromise '不會覆寫任何既有項目。' 'Missing no-overwrite notice.'
if (!(Read-Label $confirm ZipConfirmPaths).EndsWith('\solo (2)', [StringComparison]::Ordinal)) {
    throw 'The confirmation did not show the numbered folder.'
}
Test-ZipProceedEnter $confirm ZipConfirmCancel ZipConfirmProceed
Assert-ZipTree $destination @{ 'solo' = 'keep' } -Marked
Send-ZipProceedSpace $confirm ZipConfirmCancel ZipConfirmProceed '解壓縮'
$result = Wait-Dialog '解壓縮結果' ZipResultTitle
Wait-Label $result ZipResultTitle '解壓縮完成' 'Unexpected result beside an occupied name.'
$tree = @{ 'solo' = 'keep'; 'solo (2)' = $null; 'solo (2)\only.txt' = 'leaf' }
Assert-ZipTree $destination $tree -Marked
Invoke-Choice $result ZipResultClose '關閉'
Close-ZipApp $result "1 個檔案，$($bytes.Length) B" '1 個資料夾、1 個檔案，4 B'
Assert-ZipSource
Assert-ZipTree $destination $tree -Marked
if ((Get-FileFacts $taken) -cne $kept) { throw 'The existing file changed during extraction.' }

# A refused entry, an empty stream declaring an oversized result and one ordinary file.
$folder = (New-Item -ItemType Directory -Path (Join-Path $Work ('Choices-' + [guid]::NewGuid().ToString('N')))).FullName
$source = (New-Item -ItemType Directory -Path (Join-Path $folder 'Left')).FullName
$destination = (New-Item -ItemType Directory -Path (Join-Path $folder 'Right')).FullName
foreach ($path in $folder, $source, $destination) { Assert-PlainPath $path }
$entries = [ordered]@{ 'blocked.txt' = 'deny'; 'large.txt' = ''; 'plain.txt' = 'seed' }
$bytes = New-ZipBytes $entries ([Text.Encoding]::ASCII) -Encrypted 'blocked.txt' -Large 'large.txt'
$zipPath = Join-Path $source 'choices.zip'
$stream = [IO.File]::Open($zipPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try { $stream.Write($bytes, 0, $bytes.Length) }
finally { $stream.Dispose() }
New-Sample ($zipPath + ':Zone.Identifier') $mark
$zipFacts = Get-FileFacts $zipPath
Assert-ZipSource
$app = Start-App ('"{0}" "{1}"' -f $source, $destination)
$window = Get-Window $app
Invoke-ZipCommand '查看與解壓縮 ZIP' "1 個檔案，$($bytes.Length) B" "1 個已選，$($bytes.Length) B"
$zipTitle = 'ZIP：choices.zip'
$dialog = Wait-Dialog $zipTitle ZipRows
Wait-Label $dialog ZipDetail ('blocked.txt' + [char]10 + '有密碼，目前不支援，請用已安裝的壓縮軟體。') 'Missing encryption refusal.'
Wait-Until {
    $list = Find-Control $dialog ZipRows
    if (!$list) { return $false }
    $rows = @($list.FindAll([TreeScope]::Descendants, $rowType) | Sort-Object { $_.Current.BoundingRectangle.Top })
    $rows.Count -eq 3 -and $rows[0].Current.ProcessId -eq $app.Id -and
        $rows[0].Current.Name.StartsWith('不處理　檔案　blocked.txt　', [StringComparison]::Ordinal) -and
        ($list.Current.HasKeyboardFocus -or $rows[0].Current.HasKeyboardFocus)
} 'Expected the refused ZIP entry first.'
Assert-Front $dialog.Handle
[System.Windows.Forms.SendKeys]::SendWait(' ')
Set-ZipFilter $dialog 'blocked'
Wait-ZipFiles $dialog @('blocked.txt') -Refused
Wait-Until {
    foreach ($id in 'ZipToggle', 'ZipCheckShown', 'ZipUnpackChecked', 'ZipClear') {
        $button = Find-Control $dialog $id
        if (!$button -or $button.Current.IsEnabled) { return $false }
    }
    return $true
} 'The encrypted item could be checked.'

# Only examine the warning. Enter on the default button and Escape must both return to the first question.
Set-ZipFilter $dialog 'large'
Wait-ZipFiles $dialog @('large.txt')
Invoke-Choice $dialog ZipCheckShown '勾選目前顯示的項目'
Wait-ZipFiles $dialog @('large.txt') -Checked
Invoke-Choice $dialog ZipUnpackChecked '解壓縮勾選的項目'
$confirm = Wait-Dialog '確認解壓縮' ZipConfirmProceed
Wait-Label $confirm ZipConfirmAmount '1 個檔案、0 個資料夾，展開後 1.0 GB' 'Unexpected declared size.'
foreach ($dismiss in '{ENTER}', '{ESC}') {
    Invoke-Choice $confirm ZipConfirmProceed '解壓縮'
    $warning = Wait-Dialog '展開後非常大' ZipExpandsCancel
    Wait-Label $warning ZipExpandsQuestion '仍要解壓縮嗎？' 'Missing expansion question.'
    $notice = '壓縮大小只有 2 B，展開後是 1.0 GB。' + [char]10 + '這可能是刻意用小檔案塞滿磁碟，不確定來源時請取消。'
    Wait-Label $warning ZipExpandsNotice $notice 'Unexpected expansion warning.'
    Wait-Until { (Find-Control $warning ZipExpandsCancel).Current.HasKeyboardFocus } 'Cancel did not have focus at the warning.'
    if ($dismiss -eq '{ENTER}') { Test-ZipProceedEnter $warning ZipExpandsCancel ZipExpandsProceed }
    Assert-Front $warning.Handle
    [System.Windows.Forms.SendKeys]::SendWait($dismiss)
    Wait-Until {
        ![FastFilesCheck.Window]::IsWindowVisible($warning.Handle) -and
            [FastFilesCheck.Input]::Front($app.Id) -eq $confirm.Handle -and $confirm.Root.Current.IsEnabled
    } 'Declining the expansion warning did not return to the original confirmation.'
    Assert-ZipSource
    Assert-ZipTree $destination @{}
}
Invoke-Choice $confirm ZipConfirmCancel '取消'
$dialog = Wait-Dialog $zipTitle ZipRows
Wait-ZipFiles $dialog @('large.txt') -Checked
Invoke-Choice $dialog ZipClear '清除勾選'
Wait-ZipFiles $dialog @('large.txt')
Set-ZipFilter $dialog 'plain'
Wait-ZipFiles $dialog @('plain.txt')
Invoke-Choice $dialog ZipCheckShown '勾選目前顯示的項目'
Wait-Label $dialog ZipChecked '已勾選 1 個檔案，4 B' 'Expected just the ordinary file.'
Select-ZipOption $dialog ZipTarget @(('這一側　' + $source), ('目前的窗格　' + $source))
Invoke-Choice $dialog ZipUnpackChecked '解壓縮勾選的項目'
$confirm = Wait-Dialog '確認解壓縮' ZipConfirmProceed
Wait-Label $confirm ZipConfirmAmount '1 個檔案、0 個資料夾，展開後 4 B' 'The final plan included another item.'
if (!(Read-Label $confirm ZipConfirmPaths).EndsWith('\Left\choices', [StringComparison]::Ordinal)) {
    throw 'The confirmation did not name the same pane.'
}
Assert-ZipSource
Assert-ZipTree $destination @{}
Invoke-Choice $confirm ZipConfirmProceed '解壓縮'
$result = Wait-Dialog '解壓縮結果' ZipResultTitle
Wait-Label $result ZipResultTitle '解壓縮完成' 'Unexpected same-pane outcome.'
Invoke-Choice $result ZipResultClose '關閉'
Close-ZipApp $result "1 個資料夾、1 個檔案，$($bytes.Length) B" '0 個檔案，0 B'
Assert-ZipSource 'choices'
Assert-ZipTree (Join-Path $source 'choices') @{ 'plain.txt' = 'seed' } -Marked
Assert-ZipTree $destination @{}
'ZIP choices verified: refused entry, expansion warning, cancellation and same-pane output.' | Tee-Object -FilePath $log -Append

# A separate pair of panes for creating the archive. A nonempty directory has no separate ZIP entry.
$folder = (New-Item -ItemType Directory -Path (Join-Path $Work ('Pack-' + [guid]::NewGuid().ToString('N')))).FullName
$source = (New-Item -ItemType Directory -Path (Join-Path $folder 'Left')).FullName
$destination = (New-Item -ItemType Directory -Path (Join-Path $folder 'Right')).FullName
$sub = (New-Item -ItemType Directory -Path (Join-Path $source 'sub')).FullName
$nested = (New-Item -ItemType Directory -Path (Join-Path $sub '資料')).FullName
foreach ($path in $folder, $source, $destination, $sub, $nested) { Assert-PlainPath $path }
$originals = [ordered]@{
    'sub' = $null; 'sub\inner.txt' = 'leaf'; 'note.txt' = 'seed'
    'sub\資料' = $null; 'sub\資料\明細.txt' = 'line'
}
$restricted = $mark.Replace('ZoneId=3', 'ZoneId=4')
$origins = @{ 'sub\inner.txt' = $restricted; 'note.txt' = $mark; 'sub\資料\明細.txt' = $mark }
$facts = @{}
foreach ($name in $origins.Keys) {
    $path = Join-Path $source $name
    New-Sample $path $originals[$name]
    New-Sample ($path + ':Zone.Identifier') $origins[$name]
    [IO.File]::SetLastWriteTimeUtc($path, $time)
    $facts[$path] = Get-FileFacts $path
}
foreach ($path in $sub, $nested) { [IO.Directory]::SetLastWriteTimeUtc($path, $time) }
Assert-ZipTree $source $originals

# Try the same selection and default name in a separate destination where that name is taken.
$emptyDestination = $destination
$destination = (New-Item -ItemType Directory -Path (Join-Path $folder 'Occupied')).FullName
Assert-PlainPath $destination
$existing = Join-Path $destination 'Left.zip'
New-Sample $existing 'keep'
New-Sample ($existing + ':Zone.Identifier') $mark
New-Sample ($existing + ':notes') 'before'
[IO.File]::SetLastWriteTimeUtc($existing, $time)
$existingFacts = Get-FileFacts $existing
$app = Start-App ('"{0}" "{1}"' -f $source, $destination)
$window = Get-Window $app
Invoke-ZipCommand '建立 ZIP' '1 個資料夾、1 個檔案，4 B' '2 個已選，4 B' -RightTotal '1 個檔案，4 B'
$dialog = Wait-Dialog '建立 ZIP' PackName
if ((Find-Control $dialog PackName).GetCurrentPattern([ValuePattern]::Pattern).Current.Value -cne 'Left.zip') {
    throw 'The existing file did not have the proposed name.'
}
Invoke-Choice $dialog PackContinue '繼續'
$confirm = Wait-Dialog '確認建立 ZIP' PackRefused
Wait-Label $confirm PackRefused '無法建立 ZIP。名稱已被占用，請換一個名稱。' 'An occupied ZIP name was not refused.'
$unavailable = Find-Control $confirm PackProceed
if ($unavailable -and !$unavailable.Current.IsOffscreen) { throw 'Packing was offered for an occupied name.' }
Assert-ZipTree $destination @{ 'Left.zip' = 'keep' } -Marked -WithNotes
Invoke-Choice $confirm PackConfirmCancel '關閉'
Close-ZipApp $confirm '1 個資料夾、1 個檔案，4 B' '1 個檔案，4 B'
Assert-ZipTree $source $originals
Assert-ZipTree $destination @{ 'Left.zip' = 'keep' } -Marked -WithNotes
if ((Get-FileFacts $existing) -cne $existingFacts -or [IO.File]::ReadAllText($existing + ':notes') -cne 'before') {
    throw 'The times, attributes or streams of the existing ZIP changed.'
}
$destination = $emptyDestination
Assert-ZipTree $destination @{}
$app = Start-App ('"{0}" "{1}"' -f $source, $destination)
$window = Get-Window $app
Invoke-ZipCommand '建立 ZIP' '1 個資料夾、1 個檔案，4 B' '2 個已選，4 B'
$dialog = Wait-Dialog '建立 ZIP' PackName
Test-ZipEscape $dialog PackTarget
$value = (Find-Control $dialog PackName).GetCurrentPattern([ValuePattern]::Pattern)
if ($value.Current.Value -cne 'Left.zip') { throw 'Unexpected default archive name.' }
Invoke-Choice $dialog PackContinue '繼續'
$confirm = Wait-Dialog '確認建立 ZIP' PackConfirmCancel
Wait-Label $confirm PackAmount '3 個檔案、2 個資料夾，共 12 B' 'Unexpected list of files to compress.'
Wait-Label $confirm PackScope '列完清單後新增的項目不會放進 ZIP。' 'Missing scope of the confirmed list.'
Test-ZipProceedEnter $confirm PackConfirmCancel PackProceed
Assert-ZipTree $destination @{}
Save-Screen 'zip-pack'
Send-ZipProceedSpace $confirm PackConfirmCancel PackProceed '建立 ZIP'
$result = Wait-Dialog '建立 ZIP 結果' PackResultTitle
Wait-Label $result PackResultTitle '已建立 ZIP' 'Unexpected packing outcome.'
$created = Join-Path $destination 'Left.zip'
Assert-PlainPath $created
$length = (Get-Item -LiteralPath $created -Force).Length
if ($length -le 0 -or $length -ge 1000) { throw 'Unexpected size for the three small ZIP entries.' }
Invoke-Choice $result PackResultClose '關閉'
Close-ZipApp $result '1 個資料夾、1 個檔案，4 B' "1 個檔案，$length B"

Assert-ZipTree $source $originals
foreach ($path in $sub, $nested) {
    if ([IO.Directory]::GetLastWriteTimeUtc($path) -ne $time) { throw 'The source folder time changed.' }
}
foreach ($path in $facts.Keys) {
    if ((Get-FileFacts $path) -cne $facts[$path]) { throw 'The times, attributes or streams of a source changed.' }
    $name = $path.Substring($source.Length + 1)
    if ([IO.File]::ReadAllText($path + ':Zone.Identifier') -cne $origins[$name]) { throw 'A source mark changed.' }
}
Assert-PlainPath $created
if ([IO.File]::ReadAllText($created + ':Zone.Identifier') -cne $restricted) {
    throw 'The ZIP did not retain the restricted zone of a nested file.'
}
if (@(Get-ChildItem -LiteralPath $destination -Force).Count -ne 1) { throw 'Unexpected file beside the new ZIP.' }
Assert-PackedFiles $created @{ 'sub/inner.txt' = 'leaf'; 'note.txt' = 'seed'; 'sub/資料/明細.txt' = 'line' }
Write-Host 'ZIP mixed marks verified, three sources unchanged, Chinese names and CRC checked, restricted zone retained.'

# Marks in the pane are different from checks inside an archive. Only the visible file is packed.
$folder = (New-Item -ItemType Directory -Path (Join-Path $Work ('FilteredPack-' + [guid]::NewGuid().ToString('N')))).FullName
$source = (New-Item -ItemType Directory -Path (Join-Path $folder 'Left')).FullName
$destination = (New-Item -ItemType Directory -Path (Join-Path $folder 'Right')).FullName
foreach ($path in $folder, $source, $destination) { Assert-PlainPath $path }
$samples = [ordered]@{ 'leaf.txt' = 'seed'; 'pond.bin' = 'reed' }
$facts = @{}
foreach ($name in $samples.Keys) {
    $path = Join-Path $source $name
    New-Sample $path $samples[$name]
    Assert-NoZipMark $path
    $facts[$path] = Get-FileFacts $path
}
Assert-ZipTree $source $samples
$app = Start-App ('"{0}" "{1}"' -f $source, $destination)
$window = Get-Window $app
$omitted = '另有 1 個已選取但沒有顯示，這次沒有包含。'
Invoke-ZipCommand '建立 ZIP' '2 個檔案，8 B' '2 個已選，8 B' -FilterTextFiles
$dialog = Wait-Dialog '建立 ZIP' PackName
Wait-Label $dialog PackHidden $omitted 'The first question did not account for the filtered mark.'
$value = (Find-Control $dialog PackName).GetCurrentPattern([ValuePattern]::Pattern)
if ($value.Current.Value -cne 'leaf.zip') { throw 'The hidden file affected the proposed ZIP name.' }
Invoke-Choice $dialog PackContinue '繼續'
$confirm = Wait-Dialog '確認建立 ZIP' PackConfirmCancel
Wait-Label $confirm PackConfirmHidden $omitted 'The confirmation did not account for the filtered mark.'
Wait-Label $confirm PackAmount '1 個檔案、0 個資料夾，共 4 B' 'The hidden file affected the ZIP plan.'
Assert-ZipTree $destination @{}
Invoke-Choice $confirm PackProceed '建立 ZIP'
$result = Wait-Dialog '建立 ZIP 結果' PackResultTitle
Wait-Label $result PackResultTitle '已建立 ZIP，有項目未放入' 'The filtered mark was not reported.'
$lines = (Read-Label $result PackResultSummary).Split([char]10)
if (@($lines | Where-Object { $_ -ceq $omitted }).Count -ne 1) { throw 'Unexpected filtered count in the result.' }
$created = Join-Path $destination 'leaf.zip'
Assert-PlainPath $created
$length = (Get-Item -LiteralPath $created -Force).Length
if ($length -le 0 -or $length -ge 1000) { throw 'Unexpected size for the filtered ZIP.' }
Invoke-Choice $result PackResultClose '關閉'
Close-ZipApp $result '1 個檔案，4 B（共 2 項）' "1 個檔案，$length B" -Note $omitted -ExpectedFilter 'txt'
Assert-ZipTree $source $samples
foreach ($path in $facts.Keys) {
    if ((Get-FileFacts $path) -cne $facts[$path]) { throw 'A source of the filtered selection changed.' }
}
if (@(Get-ChildItem -LiteralPath $destination -Force).Count -ne 1) { throw 'Unexpected item beside the filtered ZIP.' }
Assert-NoZipMark $created
Assert-PackedFiles $created @{ 'leaf.txt' = 'seed' }
Write-Host 'ZIP filtered packing passed for early notices, confirmation, result, pane, exact contents and both sources.'
Assert-PlainPath $log
'ZIP passed: GBK, Shift-JIS, Big5, Escape, cancellation, safe extraction, internet marks, source release, packing and readback.' | Tee-Object -FilePath $log -Append

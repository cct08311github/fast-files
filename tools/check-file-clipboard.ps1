# Run only from check-windows.ps1, after check-command-box.ps1 and check-journal.ps1 on its disposable desktop.
using namespace System.Windows.Automation
param([Parameter(Mandatory)][string]$Work, [Parameter(Mandatory)][string]$Results)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or !$journalDesktop -or $env:CI -ne 'true' -or $env:GITHUB_ACTIONS -ne 'true' -or
    $env:RUNNER_OS -ne 'Windows' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $MyInvocation.ScriptName -ne (Join-Path $PSScriptRoot 'check-windows.ps1') -or
    $env:GITHUB_WORKSPACE -ne (Split-Path $PSScriptRoot)) {
    throw 'The file clipboard check requires the fresh hosted Windows CI desktop.'
}

$artifacts = Join-Path $env:GITHUB_WORKSPACE 'artifacts'
$package = Join-Path $artifacts 'FastFiles'
if ((Split-Path $Work) -ne $artifacts -or (Split-Path $Work -Leaf) -cnotmatch '^windows-[0-9a-f]{32}$' -or
    $Results -ne (Join-Path $artifacts 'results') -or $Program -ne (Join-Path $package 'FastFiles.exe') -or
    (Get-Running)) { throw 'Expected the isolated check folder and an idle packaged program.' }
foreach ($path in $artifacts, $Work, $Results, $package, $Program, (Join-Path $Results 'startup.txt')) {
    if ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'A clipboard check path is redirected.'
    }
}

function Assert-NoClipboardOperation {
    $local = [Environment]::GetFolderPath('LocalApplicationData', 'DoNotVerify')
    if (!$local -or (Join-Path $local 'FastFiles') -ne $reports -or
        ((Get-Item -LiteralPath $reports -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        (Get-ChildItem -LiteralPath $reports -Force -Filter '*.ffj')) {
        throw 'The file clipboard check requires a fresh profile and must not record a file operation.'
    }
}
Assert-NoClipboardOperation

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
# Inspect only immediate formats owned by this test window. Never deserialize a clipboard object or print a name.
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
namespace FastFilesCheck {
    public static class FileClipboard {
        [DllImport("user32.dll")] public static extern uint GetClipboardSequenceNumber();
        [DllImport("user32.dll")] public static extern IntPtr GetClipboardOwner();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint id);
        public static bool OwnsClipboard(int process) {
            var owner = GetClipboardOwner();
            return owner != IntPtr.Zero && GetWindowThreadProcessId(owner, out var id) != 0 && id == process;
        }
        [DllImport("user32.dll")] public static extern bool IsClipboardFormatAvailable(uint format);
        [DllImport("user32.dll")] static extern bool OpenClipboard(IntPtr window);
        [DllImport("user32.dll")] static extern bool CloseClipboard();
        [DllImport("user32.dll")] static extern int CountClipboardFormats();
        [DllImport("user32.dll")] static extern IntPtr GetClipboardData(uint format);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern uint RegisterClipboardFormatW(string name);
        [DllImport("kernel32.dll")] static extern UIntPtr GlobalSize(IntPtr memory);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr memory);
        [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr memory);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern uint DragQueryFileW(IntPtr drop, uint index, StringBuilder name, uint capacity);

        static byte[] ReadSmall(uint format, int length) {
            var block = GetClipboardData(format);
            var size = block == IntPtr.Zero ? 0UL : GlobalSize(block).ToUInt64();
            if (size < (ulong)length || size > 32)
                throw new InvalidOperationException("Unexpected clipboard format size.");
            var bytes = new byte[(int)size];
            var data = GlobalLock(block);
            if (data == IntPtr.Zero) throw new InvalidOperationException("Could not read the clipboard format.");
            try { Marshal.Copy(data, bytes, 0, bytes.Length); }
            finally { GlobalUnlock(block); }
            // A movable block may have padding. It cannot carry additional data after the private marker.
            for (int i = length; i < bytes.Length; i++)
                if (bytes[i] != 0) throw new InvalidOperationException("Unexpected extra data in a clipboard format.");
            Array.Resize(ref bytes, length);
            return bytes;
        }

        public static Guid Check(IntPtr window, uint before, bool copy, string[] paths) {
            var marker = RegisterClipboardFormatW("FastFiles.PaneSelection.1");
            var effect = RegisterClipboardFormatW("Preferred DropEffect");
            uint sequence = GetClipboardSequenceNumber();
            if (marker == 0 || effect == 0 || sequence <= before || GetClipboardOwner() != window)
                throw new InvalidOperationException("Clipboard publication was unavailable.");
            // Another program may hold the clipboard for a moment.
            bool opened = OpenClipboard(IntPtr.Zero);
            for (int attempt = 1; attempt < 20 && !opened; attempt++) {
                System.Threading.Thread.Sleep(50);
                opened = OpenClipboard(IntPtr.Zero);
            }
            if (!opened) throw new InvalidOperationException("Could not open the clipboard.");
            Guid id;
            try {
                if (GetClipboardOwner() != window || GetClipboardSequenceNumber() != sequence ||
                    CountClipboardFormats() != (copy ? 3 : 1))
                    throw new InvalidOperationException("Unexpected clipboard owner, version or format count.");
                id = new Guid(ReadSmall(marker, 16));
                if (id == Guid.Empty) throw new InvalidOperationException("Missing selection marker.");
                if (copy) {
                    if (BitConverter.ToUInt32(ReadSmall(effect, 4), 0) != 1)
                        throw new InvalidOperationException("Explorer was not offered COPY alone.");
                    var drop = GetClipboardData(15); // CF_HDROP, still owned by Windows.
                    var expected = new HashSet<string>(paths, StringComparer.Ordinal);
                    if (drop == IntPtr.Zero || expected.Count != 2 || DragQueryFileW(drop, uint.MaxValue, null, 0) != 2)
                        throw new InvalidOperationException("Unexpected file count.");
                    for (uint index = 0; index < 2; index++) {
                        var name = new StringBuilder(260);
                        var length = DragQueryFileW(drop, index, null, 0);
                        if (length == 0 || length >= 260 || DragQueryFileW(drop, index, name, 260) != length ||
                            !expected.Remove(name.ToString())) throw new InvalidOperationException("A chosen path changed.");
                    }
                }
            }
            finally { if (!CloseClipboard()) throw new InvalidOperationException("Could not close the clipboard."); }
            if (GetClipboardOwner() != window || GetClipboardSequenceNumber() != sequence)
                throw new InvalidOperationException("Clipboard changed during inspection.");
            return id;
        }
    }
}
'@

function Assert-ClipboardTarget {
    $app.Refresh()
    if ($app.HasExited -or $window -eq [IntPtr]::Zero -or $app.MainWindowHandle -ne $window -or
        $app.Path -ne $Program -or [FastFilesCheck.Input]::Front($app.Id) -ne $window) {
        throw 'The foreground file clipboard test window changed.'
    }
}

function Get-ClipboardTestWindow {
    Assert-ClipboardTarget
    $root = [AutomationElement]::FromHandle($window)
    if ($root.Current.ProcessId -ne $app.Id) { throw 'Unexpected clipboard test process.' }
    $root
}

function Wait-ClipboardLabel([string]$Label, [string]$Failure) {
    $condition = [PropertyCondition]::new([AutomationElement]::NameProperty, $Label)
    Wait-Until {
        $item = (Get-ClipboardTestWindow).FindFirst([TreeScope]::Descendants, $condition)
        $item -and $item.Current.ProcessId -eq $app.Id -and !$item.Current.IsOffscreen
    } $Failure
}

function Assert-EmptyFilter([string]$Folder) {
    $edit = (Get-ClipboardTestWindow).FindFirst([TreeScope]::Descendants, $focused)
    if (!$app.MainWindowTitle.EndsWith($Folder, [StringComparison]::Ordinal) -or !$edit -or
        $edit.Current.ProcessId -ne $app.Id -or $edit.Current.Name -cne '篩選目前的資料夾' -or
        ![string]::IsNullOrEmpty($edit.GetCurrentPattern([ValuePattern]::Pattern).Current.Value) -or
        !$edit.Current.HasKeyboardFocus) {
        throw 'Expected keyboard focus in the empty filter of the intended pane.'
    }
}

function Send-PaneKey([string]$Folder, [string]$Keys) {
    Assert-EmptyFilter $Folder
    Assert-ClipboardTarget
    [System.Windows.Forms.SendKeys]::SendWait($Keys)
}

function Assert-ClipboardFiles {
    Assert-NoClipboardOperation
    $found = @(Get-ChildItem -LiteralPath $source -Force)
    if ($found.Count -ne 2 -or (Get-ChildItem -LiteralPath $destination -Force)) {
        throw 'An item appeared or disappeared in the clipboard test.'
    }
    foreach ($file in $files) {
        $now = Get-Item -LiteralPath $file.Path -Force
        if ($found.FullName -cnotcontains $file.Path -or $now.Attributes -ne $file.Attributes -or
            $now.CreationTimeUtc -ne $file.Created -or $now.LastWriteTimeUtc -ne $file.Written -or
            $now.Length -ne $file.Text.Length -or [IO.File]::ReadAllText($file.Path) -cne $file.Text) {
            throw 'A clipboard operation changed a synthetic source.'
        }
    }
}

$folder = (New-Item -ItemType Directory -Path (Join-Path $Work 'FileClipboard')).FullName
$source = (New-Item -ItemType Directory -Path (Join-Path $folder 'Orchard')).FullName
$destination = (New-Item -ItemType Directory -Path (Join-Path $folder 'Garden')).FullName
$data = [ordered]@{ 'Amber leaf.txt' = 'seed'; '青枝.bin' = 'trees' }
$files = foreach ($name in $data.Keys) {
    $path = Join-Path $source $name
    [IO.File]::WriteAllBytes($path, [Text.Encoding]::ASCII.GetBytes($data[$name]))
    $info = Get-Item -LiteralPath $path
    [pscustomobject]@{ Path = $path; Text = $data[$name]; Attributes = $info.Attributes
        Created = $info.CreationTimeUtc; Written = $info.LastWriteTimeUtc }
}
$focused = [PropertyCondition]::new([AutomationElement]::HasKeyboardFocusProperty, $true)
$app = Start-App ('"{0}" "{1}"' -f $source, $destination)
$window = Get-Window $app
Wait-Title $app $source 'The source pane was not active.'
$ready = [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, 'PaneTotals')
Wait-Until {
    $totals = (Get-ClipboardTestWindow).FindAll([TreeScope]::Descendants, $ready)
    $totals.Count -eq 2 -and @($totals | Where-Object { $_.Current.IsOffscreen -or $_.Current.ProcessId -ne $app.Id }).Count -eq 0
} 'Both clipboard panes must have a complete, current listing.'
Wait-ClipboardLabel '2 個檔案，9 B' 'The two source files were not listed.'
Wait-ClipboardLabel '0 個檔案，0 B' 'The destination was not empty.'
Send-PaneKey $source '^a'
Wait-ClipboardLabel '2 個已選，9 B' 'The two source files were not selected.'

$before = [FastFilesCheck.FileClipboard]::GetClipboardSequenceNumber()
Send-PaneKey $source '^c'
Wait-ClipboardLabel '已複製 2 個檔案，可貼上。' 'Ctrl+C was not confirmed.'
$copied = [FastFilesCheck.FileClipboard]::Check($window, $before, $true, $files.Path)
Assert-ClipboardFiles
$before = [FastFilesCheck.FileClipboard]::GetClipboardSequenceNumber()
Send-PaneKey $source '^x'
Wait-ClipboardLabel '已剪下 2 個檔案，請在這個視窗貼上。' 'Ctrl+X was not confirmed.'
$cut = [FastFilesCheck.FileClipboard]::Check($window, $before, $false, $files.Path)
if ($cut -eq $copied) { throw 'The cut reused the earlier marker.' }
$cutSequence = [FastFilesCheck.FileClipboard]::GetClipboardSequenceNumber()
Assert-ClipboardFiles

Send-PaneKey $source '{TAB}'
Wait-Title $app $destination 'The empty destination pane was not active.'
Assert-ClipboardTarget
if (!$cutSequence -or [FastFilesCheck.FileClipboard]::GetClipboardSequenceNumber() -ne $cutSequence -or
    [FastFilesCheck.FileClipboard]::GetClipboardOwner() -ne $window) { throw 'The cut changed before replacement.' }
$outside = 'fresh-text-' + [guid]::NewGuid().ToString('N')
Set-Clipboard -Value $outside
$changed = [FastFilesCheck.FileClipboard]::GetClipboardSequenceNumber()
if (!$changed -or $changed -eq $cutSequence -or [FastFilesCheck.FileClipboard]::GetClipboardOwner() -eq $window -or
    ![FastFilesCheck.FileClipboard]::IsClipboardFormatAvailable(13)) { throw 'A separate text clipboard was required.' }
Send-PaneKey $destination '^v'
Wait-ClipboardLabel '無法貼上，請在這個視窗重新複製或剪下。' 'Ctrl+V did not reject the replaced clipboard.'
if ([FastFilesCheck.FileClipboard]::GetClipboardSequenceNumber() -ne $changed -or
    ![FastFilesCheck.FileClipboard]::IsClipboardFormatAvailable(13)) { throw 'The rejected paste changed the clipboard.' }
Assert-ClipboardFiles
Assert-EmptyFilter $destination
Assert-ClipboardTarget
Close-Window $app
if (!$app.WaitForExit(5000) -or $app.ExitCode -ne 0) { throw 'The file clipboard test window did not close normally.' }
Assert-ClipboardFiles
'File clipboard checks passed for Explorer copy, private cut and rejection after replacement.' | Tee-Object "$Results/startup.txt" -Append

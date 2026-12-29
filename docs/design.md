# How FastFiles looks and why

The people who use it look for one document among many that are almost the same: `報告_v1.2`, `報告_v1.3 複製`, `报告 v1.3`, a dozen dates, Traditional and Simplified side by side. The list therefore answers one question first: **what is different here?**

## One idea: ink goes to what differs
- Inside a version stack the shared stem is quiet and the part that differs (`v1.3`, `20261224`, `複製`) is written in full ink and a heavier weight.
- In the date column the part that repeats the row above is quiet: a run of files from today shows the times clearly and the day once.
- The same language carries the comparison of two documents: unchanged text is quiet, changed text is not.
- Quiet never means unreadable: quiet text keeps at least 4.5:1 against its background, also on selected rows; a test computes it from the colours.
- The whole name returns to full ink under the pointer, when the row is selected and when the cursor is on it. Nobody has to act on a name that is partly quiet.
- The real ending is never quiet. A name with an ending in front of a program ending (`說明.pdf.exe`) is marked as a warning.

## Colour means something or is not there
Only three things have a colour: **selected**, **different**, **warning**. File types are told by the ending and by the shape of a small mark, not by colour.

| | Light | Dark |
|---|---|---|
| Ground (around the lists) | `#E9ECEF` | `#14181D` |
| Sheet (the lists) | `#FFFFFF` | `#1C2128` |
| Ink | `#18212C` | `#E4E8ED` |
| Quiet ink | `#5B6672` | `#9BA6B3` |
| Selected, text / row | `#1F4FA8` / `#E3ECFB` | `#A9C5FF` / `#243656` |
| Added / removed | `#1B6E4B` / `#A8322A` | `#74CDA2` / `#F29488` |
| Warning | `#8F4E00` | `#EDB25C` |

Added and removed also differ by a sign, selected rows also by a mark at the edge, so that nothing depends on seeing colour. High contrast of Windows replaces all of it.

## Type
- Segoe UI for Latin and figures (equal width figures), Microsoft JhengHei UI for Chinese.
- **One name, one font.** When JhengHei lacks a character of a name, the whole name is drawn in Microsoft YaHei UI. Two fonts inside one name look like an error and hide real differences.
- Two sizes in the window, 12 and 13 px at 100%; order comes from weight and ink. Figures and dates are right-aligned, everything else left.
- Rows are 17 px, or 24 px for those who want more room.

## Layout
```
 月結作業 ▾            [ 找檔案、資料夾或指令              Ctrl K ]
 D:\公用\月結\12月                 可用 319 GB   │  \\server\...    可用 1.2 TB
 合約  年度預算  *12月  收文                     │  *下載  12月
 名稱                        副檔名   大小  日期  │  名稱 ...
   ..                                            │
 ▤ 月結報告 v1.3        ⟨3⟩  docx      86 KB  今天 10:49
 ▤   客戶清單_20261224        xlsx     1.1 MB      09:20
 2 個已選，1.2 MB                      146 個檔案，39 MB
 F2 改名  F3 檢視  F4 編輯  F5 複製  F6 移動  F7 新資料夾  F8 刪除
```
- One line on top: the workspace on the left, the search and command field. No menus, no toolbar. An empty Ctrl K field lists the commands by group with their keys, so that nothing has to be known by heart.
- One bar at the bottom, which the user can change or hide.
- No boxes around the panes. The active pane is known by its cursor and its path in full ink; the other one's path is quiet.
- Columns are divided by space. A divider shows only while the pointer is on the heading.

## The version stack
- The mark of the row shows the edges of the sheets below, and the number stands beside it. Nothing else changes, so a list with stacks is as calm as one without.
- Right arrow opens it, left arrow closes it, a click on the number does either. Opened versions are indented by one step, newest first.
- **A stack must never make somebody overlook a file.** It starts closed only when every two of its files differ by a version number, a version word, a copy mark or a backup ending. When they differ only by a date, by a number such as `_8` or by the way a character is written, it starts open and is only marked as belonging together; it can be closed by hand. The number of files is always shown, and what a filter or a search finds inside a stack is always visible.
- A closed stack stands for **the one file that is shown**. Selecting or deleting it never touches the others. "全部版本" is a command of its own and shows every name first.
- Only files with the same ending form a stack. A docx and the pdf made from it are offered as belonging together, never joined by themselves: their names alone do not prove that they hold the same version.
- In doubt files stay apart.

## Movement and words
- Things move only as an answer to an action and only to show where something went (a stack opening), under 120 ms, and not at all when Windows says so.
- Messages say what happened and what to do next. A command has the same name in the list, on the bar and in the question before it runs.

### Buttons that act on one row

In the ZIP, undo and workspace windows, a press belongs to the object shown when the button was pressed. The display name and list index can be reused. A click after the row changes must leave the new row alone. Losing pointer capture ends a pointer press. Releasing Space or moving keyboard focus ends a key press. The two kinds of press are independent. An accessibility client may invoke a button directly, subject to the same current-row and availability checks. Undo and workspace removal still recheck the reviewed choice.

Keep the input state per button in `RowPress.cs` and wire the events through `OperationWindow.cs`. Run `dotnet test --project tests/FastFiles.Tests` for row identity, cancelled input, repeated Space and direct invocation. In the Windows measurement build, exercise the actual ZIP button across a selection change and a lost capture using only routed events inside the test window. The probe must never move the system pointer, send global keys or write an archive.

### Selection notices

Copying names, showing a Windows menu and dragging out use the visible choice. Show the count of hidden marks before any wait. When Windows cannot take some of the visible names, give that count separately. Keep both counts on success, refusal, cancellation or error. A later command, an explicit dismissal or a change of folder takes precedence over a late result, even when the new text is identical.

`PaneNotes.cs` owns the text of one pane and remembers the current action by identity. Keep only counts and messages there. `PaneView.cs` still clears the pending program confirmation when the notice changes. `MainWindow.cs` and `MainWindow.Commands.cs` retain their checks on folder visits, closure and the current drag. Keep the existing checks on safe names, clipboard text, elevation and copy-only drag effects. Do not include hidden files, offer unsafe paths, start a new operation on failure or display provider input.

Run `dotnet test --project tests/FastFiles.Tests`. Test real selections with a collapsed stack, empty and partial transfers, late results on the same pane, dismissal, errors and a second independent pane. Verify the connection to the displayed notice in the measurement build's `DropProbeWindow` using an in-memory selection. No clipboard, file, external program or system input is needed for this additional check.

### Dragging files out

The window may prepare one drag or have one with Windows. Both states block an incoming drop, including a drop
from the other pane of this window. Before handoff, release, lost capture, navigation to the other pane, hiding
or closing cancels preparation. A late storage provider reply must release its item without changing the next
drag or starting an operation. Recheck the folder visit and the window after each wait. Keep the original
selection, path checks and copy-only effect. Never ask for a move.

`OutgoingDrag.cs` tracks each attempt and the storage items it owns. `MainWindow.cs` builds the Avalonia transfer
only when ready. Once handed to `DragDrop.DoDragDropAsync`, Avalonia owns the transfer and may release pointer
capture immediately. Keep the storage items alive until the operation ends. Dispose them individually on every
exit, including provider errors, and report only the existing diagnostic category. One failed release cannot
prevent another. `MainWindow.Drop.cs` uses the same state to refuse incoming drops. Closing the window also
cancels a pending preparation in `MainWindow.Background.cs`. `PaneView.cs` signals invalidation on refresh
and pause so that the active pane can release items even while another reply is outstanding. A workspace change
in `MainWindow.Workspaces.cs` must wait throughout preparation and handoff.

Run `dotnet test --project tests/FastFiles.Tests` for late replies, cancellation, a second press, disposal
failures and the interval before and after handoff. `DragTests` uses the same visit and visibility check as
the error handler. Verify that a different attempt for the same folder cannot inherit the message of the
previous one. Use test objects without actual files or operating system
input. Check the packaged program with `tools/check-windows.ps1`. Receiving a drop from another application
and dragging out to one are separate checks.

For the outgoing check, use the same fresh folders, packaged process and timeout in
`tools/check-drop-copy.ps1`. Mark the three files on the right. Drag to a nonactivating WinForms
window owned by the test. Refuse the first offer and leave, then accept a filtered selection of
two and finally all three. Check the exact paths including the Unicode name, the notice about the
hidden mark and the offer of copy alone. The receiver never opens files. Read only the native file
list on an accepted drop. Do not print the payload. Verify all three folders and the clipboard
sequence after the gestures. This does not cover a particular mail client or Explorer.

`tools/DropDriver.cs` must restrict input to the disposable hosted desktop. Check the source process,
foreground, idle input, pointer and receiver ownership before pressing. Abort on a changed destination
or timeout. Pair every press with a release and restore the cursor on failure too. Keep the previous
incoming tests intact. Run the hosted Windows build with the packaged interaction checks. A missing
offer or drop, a move or link, a changed file or an unexpected dialog fails the check.
Showing the receiver and the first hit test need not coincide. Pump the receiver's message queue
before pressing, require both exact hits at the same time and stop after two seconds. Report only
which test surface covered a point. An unknown surface or an early drag still fails the check.

The [packaged check for `404369f`](https://github.com/cct08311github/fast-files/actions/runs/52292114843/job/161717960322)
passed the incoming and outgoing checks on a hosted Windows desktop. The receiver saw only a copy
offer, refused the first drag, then received two filtered paths and all three paths. The hidden
mark notice appeared and the source files and clipboard sequence stayed unchanged.

### Updating a folder listing

While a folder is loading it may show cached rows and then partial results. Keep the longest partial result
until the final reading. Only the current visit in a visible pane may publish a result. Record unexpected
errors locally even if a pause, cancellation or later visit prevents a screen update.

Use `PaneReading.cs` in `PaneView.cs` for the eligibility of a listing and the transition from reading to
success, partial failure or failure without new rows. If a refresh fails without any new rows, keep the old
ones with a persistent warning. If a new partial listing is already visible when reading throws, identify it
as partial. Retain the cursor and marks when applying a requested sort to the remaining rows. Disk order
requires a new reading. Dismissing a command message must keep the warning. A successful retry clears it
and replaces the old contents, including when the folder is empty.

An old or incomplete listing is never a basis for a file operation or byte preview. After a failed reading,
do not open a file, send its path to a menu or start a drag from those rows. Keep browsing available, including
navigation to a parent and copying visible names as text. Preserve checks on ordinary paths and executable
confirmation. Explain why opening a file, previewing it or comparing it is unavailable. A menu result
may update only its own message in the original visible visit. Keep exception details out of the notice.

Run `dotnet test --project tests/FastFiles.Tests` for previous, partial, failed, paused and recovered
listings. Check the actual pane in `DropProbeWindow.cs` in the Windows measurement build, using only in-memory
listings and the automation label. Do not start a program, read the disk or send any names out for this check.

## One family
These colours, sizes and spaces are the base for all tools of the family. In the program they are defined in **one file** and nowhere else; later that file is made from shared data. Ctrl K opens the commands, and Ctrl Shift P does the same.

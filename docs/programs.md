# Working with FastEdit and FastPdf

Status: format agreed with FastEdit on 2026-12-24, changed after an independent review (`reviews/2026-12-24-document-view-programs.md`; M and S are its numbers) and checked a second time (N), ready to be built after the file operations. Nothing is built. FastEdit and FastPdf agreed to the changes of the format on 2026-12-24. FastPdf builds its side after its version 1.7.1; until then its capabilities and version decide what is shown. The shared description of the format is to live in the public fast-pdf repository under `docs/` and is under review there; when it exists this file links to it and keeps only what concerns FastFiles.

## Who does what
Each program works alone. Each job is built once:

| Job | FastFiles | FastEdit | FastPdf |
|---|---|---|---|
| Quick look, read only | text, Office | | |
| Change text, encodings, line ends | | yes | |
| Compare | docx, xlsx, pptx; never sent to FastEdit | text, SQL, code, csv | pdf |
| Find text in many files | finds and lists | opens at the line | PDF folders |
| Replace in many files | hands over files and terms | preview, replace, undo | |
| Copy, move, rename, delete | yes | asks FastFiles to show the file | asks FastFiles to show the file |

Without FastEdit, FastFiles compares text line by line itself. What a program does not list in its capabilities is not shown. Until FastEdit is ready F4 uses the program set by the user, or the usual one of Windows with the existing question.

## The format
One JSON object in UTF-8, at most 1 MB, the same text and the same reader for both ways:
1. **The named pipe** of the other program when it is open already, because starting any program costs about 0.8 s on the office PC. One request per connection, in front of it its length as an unsigned 32-bit little-endian number. The length is checked against 1 MB **before** memory is reserved. Reading and writing have time limits, 5 s in all; `status` before an operation has a shorter one of 1 s (N5).
2. **`X.exe --request`** on standard input, without the length. `X.exe --capabilities` prints versions and actions and opens no window. The version is read from the version resource of the program file and remembered with its path, size and time; versions not known to have `--capabilities` are never asked. `--request` ends at once with an error when standard input is not a pipe (S14).

`--request` is only used while **nothing has been sent** through the pipe. After sending, a missing answer is shown as "沒有回應" and the request is never repeated.

- Request: `version` (integer), `request_id`, `action`, and its fields. Unknown fields are ignored, an unknown action is answered with the code for unsupported, an unknown version is refused. **A new field that the other side must understand raises `version`**; otherwise an old FastEdit would ignore `temporary` and put a list of names into its history.
- **Strict reading** (S12), written down with shared test cases because each program has a reader of its own: strict UTF-8 without byte order mark; nothing after the end; a field given twice is an error (`AllowDuplicateProperties = false`); a `\u` escape that gives invalid UTF-16 is an error; whole numbers up to 2^53−1.
- Answer: `{"version":1,"request_id":"…","code":0,"message":"…","result":{…}}`. Codes: 0, and at least malformed, too large, version not supported, action not supported, path not accepted, cancelled by the user, busy or timed out, check failed. Their numbers are given out by the shared description in fast-pdf; none are made up here. The field `result` may be missing when `code` is not 0. `message` is shown as plain text only. **Code 0 means only "taken over and given to the window"**, never "the file is open", and FastFiles words it that way. The receiver answers as soon as the form is checked and asks its user afterwards, so the time of a question does not count towards the 5 s. FastFiles does the same with `reveal`.
- Hashes are SHA-256 in lower-case hexadecimal. Volume serial numbers and file ids are hexadecimal **strings**, because JSON numbers lose digits. **An id or serial number that is 0 or could not be read means "no id"** and is never used for a comparison, neither in `status` nor in `moved`.
- `line` and `column` count from 1, a column counts **Unicode code points**. C# counts UTF-16 units, so they are converted; tests include characters outside the basic plane.

| Action | Taken by | Fields and meaning |
|---|---|---|
| `open` | FastEdit, FastPdf | files, for FastEdit with line and column; `temporary: true` keeps a file out of recent files, history and the next restore |
| `compare` | FastEdit, FastPdf | two files, older first |
| `results` | FastEdit | hits with line and column, `total`, `truncated`; above 1 MB cut and marked, not sent in parts |
| `replace` | FastEdit | files, search and replacement text, `regex`, `match_case`, `whole_word`, all false unless given. Only fills in; **the user presses replace in FastEdit** |
| `workspace` | FastEdit, later FastFiles | switches to the working set (in FastFiles the tabs) of that name; when there is none it says so and changes nothing. FastFiles never ends a running operation for it |
| `status` | FastEdit | up to as many entries as fit in 1 MB, each a path with volume serial number and file id; one of `closed`, `open`, `dirty`, `unknown` out for each. No content, no other names. **Path or identity** is enough for a match, so a file opened through another drive letter or link is found. For a folder: the strongest state of anything open below it. What was not asked for lack of room is `unknown` (S9) |
| `moved` | FastEdit | `from`, `to`, and volume serial number and file id of both, if known. FastEdit checks with what it noted when it opened the file: on the same volume the id of `to` is the one it noted; across volumes size and time agree; with an unknown id (FAT, exFAT) the tab never follows. No hash (S11). When the check fails it keeps the tab and says so. After a move across volumes FastEdit compares the content by itself and does not overwrite directly before it matches |
| `reveal` | FastFiles | show the folder with the file selected |
| `collect` | FastFiles | add to the collecting basket; no file is touched |
| `search` | FastFiles | words and a limit in; at most 20 hits out, each with number, name and kind, and if known the name of the last folder and the time of change. Never a full path |
| `open_item` | FastFiles | the number of a hit; shows and selects it, opens no file |
| `find` | FastFiles, FastPdf | opens the receiver's own search window with the words filled in; the user starts the search. In FastPdf this was called `search` before |

No action saves, deletes, moves, runs or answers a question for the user.

## Rules
- **A path must mean the same file on both sides** (M4). FastFiles can list and handle names such as `a.txt.`, `a.txt ` and `NUL`, which other programs silently turn into another file. So the sender sends no path that Windows would change (a dot or space at the end of a part, `.` and `..`, reserved device names, also with an ending such as `NUL.txt` and with superscript digits such as `COM¹` or `LPT³`) and none with invalid UTF-16; it says "這個名稱無法交給其他程式". The receiver checks the same and answers with an error; it never corrects a path. In a `status` before an operation such a file counts as `unknown`. The cases are shared.
- Only full paths. Device paths and streams are refused, by both sides. Nothing from a request becomes part of a command line.
- `reveal` with a path on a server asks first unless **that server and share** is open in a pane or tab of this FastFiles now, because reaching it already sends a sign-in (S13). A mapped drive counts as its server, also when it is disconnected. This is decided from the text of the path and the table of mapped drives, without touching the server; that reading the table does not touch it is shown by a test. For files that FastFiles sends, it is FastFiles that makes sure they lie in an open pane; what the receiver asks is up to its own rules in the shared description. FastPdf counts every mapped drive as a server in use, taken from the list on the computer; FastFiles keeps its stricter rule for what it receives. Known limit: a local folder that is itself a link to a server is recognised only when it is opened as the link, as in `file-operations.md`. `collect` touches no file and asks nothing; its entries are not looked up until the user uses them.
- The other program is found by the full path that the user set, or in the same installation folder. Never through PATH or the current folder.
- Before the first byte: the **owner of the pipe is the current user and its integrity is not lower than our own**. The client reads the integrity label of the pipe from its handle and does not use a pipe with a lower one (N4). What label a pipe gets when none is set, and that a missing label means medium, must be shown on Windows first. The program file of the server process is looked at once, to avoid sending to the wrong program; that is no protection. Then `AllowSetForegroundWindow` for it, then the request. The connection allows identification only.
- As a server FastFiles creates the pipe with `CreateNamedPipe` itself, because the .NET class cannot reject remote clients and sets `FIRST_PIPE_INSTANCE` only for a single instance (S15): first instance, remote clients rejected, access for the current user only and denied for NETWORK, few connections at a time. It reads the integrity level from the caller's token, which identification allows, and refuses any other level than its own (N4). The name holds the user's SID, the session number **and the integrity level** (S10), so that a raised and a normal FastFiles do not take each other's name. It does **not** check the caller's program.
- **A raised FastFiles** is one whose token has the type `TokenElevationTypeFull`, that is raised through UAC; when the type cannot be read it counts as raised. With UAC switched off the type is `Default`: then nothing is switched off here, and equal integrity on both sides is enough. Both cases are tested. A raised FastFiles would start other programs raised as well. So it starts none: opening a file with Enter, F4, the list of programs and all actions here are shown as not available, with the reason "以系統管理員權限執行時不開啟檔案，請改用一般方式啟動 FastFiles". It makes no pipe and takes neither `reveal` nor `collect`. Unsaved work counts as `unknown` and is shown as "無法確認". Folders, copying, moving and renaming work as usual.
- When FastFiles runs but its pipe cannot be used, a second start with `--request` ends with an error after 2 s; it does not open a second window. Until now nothing could pass from the second start to the first (`SingleInstance.cs` says so); that sentence changes together with this step.

**What this does not protect against:** another program of the same user. It can start FastFiles with a path anyway, and with effort it can pretend to be FastEdit. Safety comes from actions that do no harm and from treating everything received as untrusted, not from knowing who sent it.

## Threats and proofs

| Threat | Answer | Proof |
|---|---|---|
| A program creates the pipe name first | Owner and integrity are checked before anything is sent; if they fail, the pipe is not used | A pipe of another user and one made first by a program of the **same user with low integrity** receive no byte; a caller with low integrity gets no answer |
| The name of a file changes on the way | The rule for paths above, on both sides | `a.txt` beside `a.txt.`, `NUL`, a lone surrogate: nothing is sent, and sent by a test program it is refused |
| The same user from another computer | Remote clients rejected, NETWORK denied | Test over the loopback share name |
| The server acts in the user's name | Connection allows identification only | Test server tries |
| Raised and normal windows | Never talk to each other | Test |
| Length lies, input is slow, cut, nested, huge | Limit before memory, time limits, depth 8, limited counts, few connections, off the window's thread | Hostile samples |
| A request is carried out twice | Never sent again after the first byte | Server that reads and stays silent |
| `search` tells names to another program of the same user | No paths, last folder only, a switch | An answer never holds a path; switched off it is not offered |
| `search` is asked without end | Limits on questions and on kept numbers | Memory stays level under a flood; the window stays quick |
| The answer lies | `status` only adds a warning; the file rules stay the last defence | Lying and silent server |
| A path signs in to a foreign server | Question first, decided without touching it | Unknown server, disconnected drive; links as the known limit |
| The other program was replaced | A changed file is asked about again. Whoever can write there could change FastFiles too; said in the manual | Test |

## Unsaved work
FastEdit does not lock the file it shows. Before FastFiles overwrites, moves, renames or deletes, it asks `status` when FastEdit is open. For `dirty` files the question names them and leaves them out unless the user decides otherwise. No answer within 1 s counts as `unknown` and is shown as "無法確認"; it never blocks the operation and is never shown as saved. After a rename or move `moved` lets the tab follow, so that a later save does not bring back the old name.

## Names as text
"用 FastEdit 改檔名" changes many names with column selection and replace. It needs no action of its own:
1. The names go into a text file, one per line, UTF-8 with BOM and CRLF, in a folder that only the current user can reach, with a random name. Files whose names hold control characters or invalid UTF-16 are left out and listed.
2. `open` with `temporary: true`. FastEdit always asks before it closes such a file with unsaved changes. It saves by replacing the file, so FastFiles watches the **path** and holds no handle on the old one.
3. FastFiles shows "等待 FastEdit 存檔" with 讀取 and 取消 and stays usable. A save is only noticed; the list is read when the user presses 讀取 or comes back to FastFiles after a save. Closing without saving changes nothing: the state stays until 取消, a new list or the end of FastFiles.
4. Reading: an ordinary file, no link, limited size, strict UTF-8, one BOM removed, lines end with CRLF or LF, one empty line at the very end ignored, no Unicode normalisation. The number of lines must be the same, otherwise nothing is renamed. Refused with the line number: forbidden, control and direction characters, and equal names, ignoring case, **also against files of the folder that are not in the list**.
5. The list of old and new names is shown. After the user confirms, the ordinary batch rename does it, with its checks and undo. Each file is compared again with its identity from the time the list was made.
6. The text file is removed after the renaming, on 取消, at the end of FastFiles and at the next start after a crash. The manual says that names lie on the disk for that time.

## FastHub
A resident search program of the same family. Format settled on 2026-12-24, built together with the step for the three programs and not before.
- `search` looks only at what is in memory: the listings of open tabs and of folders opened in this run that are still held, the favourites and the basket. No index, no reading of a disk or server for it. The listings are unchanging snapshots, so it never waits for the window's thread.
- `open_item` shows and selects, and opens nothing. An item on a server follows the rule for `reveal`. A number is random, 128 bits, and valid only in this run; an old one is answered with "not found".
- When FastHub is installed FastFiles leaves Ctrl+Alt+Space to it; without it nothing changes.
- **It gives out names**, unlike every other action. Any program of the same user can ask. So no full path, only the last folder; the number of kept numbers is limited (the oldest go first), and so is the number of questions in a time; and a setting switches it off. It is on by default **only when FastHub is installed**. Switched off, it is missing from the capabilities and answered with the code for an action that is not supported. The manual says so.

## Shared data
`shared/` holds, independent of any programming language, the classes of Traditional and Simplified characters (version, SHA-256, licence, description, test cases) and the rules for version names. FastEdit writes `version-names.json` with the test cases; FastFiles takes it as it is and writes none of its own. Two names are `same`, `possible` or `different`: only `same` forms a stack, `possible` is offered as a suggestion. Every program tests itself against the same files.

## Order
With FastPdf, after the file operations: 1. the labels of pipes shown on Windows; 2. the layer, `open`, `reveal`, `collect`, `status`, `moved`; 3. names as text, `workspace`; 4. `results`, `replace`; 5. `compare`. That follows the order in which FastEdit offers them.

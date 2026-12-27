# Working with FastEdit and FastPdf

Status: agreed, reviewed (`reviews/2026-12-24-document-view-programs.md`; M and S are its numbers, a second look is not recorded there), to be built after the file operations. Nothing is built.

**The format is not described here.** It is `protocol/SPEC.md` of the public repository [fast-common](https://github.com/cct08311github/fast-common), version 1, read on 2026-12-24 at commit 5d40dfe (branch `claude/project-thread-j934em`; the link goes to the main branch once it is there). Text, codes, actions, paths and the pipe are found there, with samples in `protocol/cases/`. Where this file says something else, SPEC.md is right. The C# code for reading and for the pipe comes from fast-common too; FastFiles writes none of its own. Here stands only what FastFiles does with it.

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

## What FastFiles takes and sends
Takes: `reveal`, `collect`, `find`, `workspace`, `search`, `open_item`. Sends: `open`, `compare`, `results`, `replace`, `workspace`, `status`, `moved` to FastEdit; `open`, `compare`, `find` to FastPdf. What the other program does not list in its capabilities is not shown.

| Action | What FastFiles does |
|---|---|
| `reveal` | Shows the folder with the file selected. A path on a server asks first unless **that server and share** is open in a pane or tab of this FastFiles now (S13). That is stricter than SPEC.md, on purpose. Reading the table of mapped drives must not touch the server; a test shows it. Known limit: a local folder that is itself a link to a server is recognised only when it is opened as the link, as in `file-operations.md` |
| `collect` | Adds to the basket, asks nothing, and does not look the entries up until the user uses them |
| `find` | Opens the search window with the words filled in; the user starts it |
| `workspace` | Switches to the tabs of that name. A path on a server follows the rule for `reveal`: whether a folder or file in the request is usable is not looked up on a server before the user agrees. Without such a name, and without usable folders or files in the request, nothing changes, no window opens and the caller is told by the answer (code 8 is proposed; SPEC.md decides). Never ends a running operation |
| `search`, `open_item` | See the search from another program below |
| Sending `results` | Cut to fit the size and marked `truncated`, never sent in parts |
| Sending `status` | As many entries as fit; what was not asked for lack of room counts as `unknown` (S9) |

- **Code 0 is worded as "已交給 FastEdit"**, never as "opened". No answer after sending is shown as "沒有回應", and nothing is sent again.
- C# counts UTF-16 units, so columns are converted to code points; tests include characters outside the basic plane.
- **Names that cannot be handed over** (M4): FastFiles can list and handle `a.txt.`, `a.txt ` and `NUL`, which other programs silently turn into another file. It says "這個名稱無法交給其他程式" and sends nothing; in a `status` before an operation such a file counts as `unknown`.
- For files that FastFiles sends, it makes sure that they lie in an open pane.
- **A raised FastFiles** (SPEC.md, section 7) starts no other program, because that would run raised too: opening a file with Enter, F4, the list of programs and all actions here are shown as not available, with the reason "以系統管理員權限執行時不開啟檔案，請改用一般方式啟動 FastFiles". Unsaved work counts as `unknown` and is shown as "無法確認". Folders, copying, moving and renaming work as usual. With User Account Control switched off nothing is switched off here. Both cases are tested.
- Until now nothing could pass from a second start to the first (`SingleInstance.cs` says so); that sentence changes together with this step.

**What this does not protect against:** another program of the same user. It can start FastFiles with a path anyway, and with effort it can pretend to be FastEdit. Safety comes from actions that do no harm and from treating everything received as untrusted, not from knowing who sent it.

## Threats and proofs
The layer itself is tested in fast-common. These are repeated against the finished FastFiles on Windows, because a mistake in using the layer would undo it.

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
The file shown in an editor can have unsaved work. Before FastFiles overwrites, moves, renames or deletes, it asks `status` when FastEdit is open. For `dirty` files the question names them and leaves them out unless the user decides otherwise. No answer within 1 s counts as `unknown` and is shown as "無法確認"; it never blocks the operation and is never shown as saved. After a rename or move `moved` lets the tab follow, so that a later save does not bring back the old name. When a batch or an undo stops on the way, `moved` names only the items that are confirmed to have moved; after an undo it names them in the reverse direction.

## Names as text
"用 FastEdit 改檔名" changes many names with column selection and replace. It needs no action of its own:
1. The names go into a text file, one per line, UTF-8 with BOM and CRLF, in a folder that only the current user can reach, with a random name. Files whose names step 4 would refuse (control, direction and other forbidden characters) or that are invalid UTF-16 are left out and listed.
2. `open` with `temporary: true`. FastEdit always asks before it closes such a file with unsaved changes. An editor may save by replacing the file, so FastFiles watches the **path** and holds no handle on the old one.
3. FastFiles shows "等待 FastEdit 存檔" with 讀取 and 取消 and stays usable. A save is only noticed; the list is read when the user presses 讀取 or comes back to FastFiles after a save. Closing without saving changes nothing: the state stays until 取消, a new list or the end of FastFiles.
4. Reading: an ordinary file, no link, limited size, strict UTF-8, one BOM removed, lines end with CRLF or LF, one empty line at the very end ignored, no Unicode normalisation. The number of lines must be the same, otherwise nothing is renamed. Refused with the line number: forbidden, control and direction characters, and equal names, ignoring case, **also against files of the folder that are not in the list**. Known limit: names are matched to files by line alone, so one line removed and another added keeps the count and gives names to other files. Only step 5 shows it, and the window asks the user to check every pair.
5. The list of old and new names is shown. After the user confirms, the ordinary batch rename does it, with its checks and undo. It takes 2 to 1,024 ordinary files of one folder on a local NTFS drive, and more than 256 finished items cannot be undone. Number, kind and place are checked before the list is made; the limit of undo is said before the user confirms. Each file is compared again with its identity from the time the list was made.
6. The text file is removed after the renaming, on 取消, at the end of FastFiles and at the next start after a crash. So that a start does not remove the list of a FastFiles that is still running, each list has a marker beside it that its owner holds open without sharing deletes; a list is removed at start only when its marker can be removed or is gone. The marker is made and held first, and only then the list. The manual says that names lie on the disk for that time.

## Search from another program
Built together with the step for the other programs and not before. The format is in SPEC.md.
- `search` looks only at what is in memory: the listings of open tabs and of folders opened in this run that are still held, the favourites and the basket. No index, no reading of a disk or server for it. The listings are unchanging snapshots, so it never waits for the window's thread.
- `open_item` shows and selects, and opens nothing. An item on a server follows the rule for `reveal`. A number is random, 128 bits, and valid only in this run; an old one is answered with "not found".
- **It gives out names**, unlike every other action. Any program of the same user can ask. So no full path, only the last folder; the number of kept numbers is limited (the oldest go first), and so is the number of questions in a time; and a setting switches it off. It is on by default **only when the program that uses it is installed**. The manual says so.

## Shared data
`shared/` holds, independent of any programming language, the classes of Traditional and Simplified characters (version, SHA-256, licence, description, test cases) and the rules for version names. FastEdit writes `version-names.json` with the test cases; FastFiles takes it as it is and writes none of its own. Two names are `same`, `possible` or `different`: only `same` forms a stack, `possible` is offered as a suggestion. Every program tests itself against the same files.

## What fast-common provides
As told by its makers on 2026-12-24, not checked here yet; it is read again when this step begins.
- `protocol/csharp/Fast.Protocol.csproj` at commit 6970c99, with an example in `protocol/csharp.peer/Peer.cs`. Its samples and the exchange between both languages pass on Windows. It is **not yet reviewed** by Fable and Gemini and has never run as Native AOT. FastFiles pins one commit (a git submodule is proposed) and tests its own AOT build with it on Windows.
- Receiving: `PipeServer`. A start with `--request`: `StandardRequest.Read`, then `Reply`, and only then a window. Sending: `PipeClient.Ask`; `StartWith` follows only after `Delivery.NotRunning`, never after anything else, with a limit of 15 s for the start.
- `moved` also takes folders and answers `{"followed","kept"}`: FastFiles tells the user when tabs were kept, because a later save there would bring back the old name. `status` answers `closed` only when it is sure; everything else is shown as "無法確認".
- FastRead, the reader for documents: starting it isolated works on GitHub's Windows computer and is unproven on computers with strict security software. Until it is proven there, FastFiles does not connect it and **never runs it inside its own program**.

## Order
With FastPdf, after the file operations: 1. the labels of pipes shown on Windows; 2. the layer, `open`, `reveal`, `collect`, `status`, `moved`; 3. names as text, `workspace`; 4. `results`, `replace`, `find`; 5. `compare`. `search` and `open_item` follow together with the step for the other programs. That follows the order in which FastEdit offers them.

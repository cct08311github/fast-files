# Working with FastEdit and FastPdf

Status: format agreed with FastEdit on 2026-12-24, security review still due, nothing built. The shared description of the format is to live in the public fast-pdf repository under `docs/` and is under review there; when it exists this file links to it and keeps only what concerns FastFiles.

## Who does what
Each program works alone. Each job is built once:

| Job | FastFiles | FastEdit | FastPdf |
|---|---|---|---|
| Quick look, read only | text, Office | | |
| Change text, encodings, line ends | | yes | |
| Compare | docx, xlsx, pptx | text, SQL, code | pdf |
| Find text in many files | finds and lists | opens at the line | PDF folders |
| Replace in many files | hands over files and terms | preview, replace, undo | |
| Copy, move, rename, delete | yes | asks FastFiles to show the file | asks FastFiles to show the file |

Without FastEdit, FastFiles compares text line by line itself. What a program does not list in its capabilities is not shown. Until FastEdit is ready F4 uses the program set by the user, or the usual one of Windows with the existing question.

## The format
One JSON object in UTF-8, at most 1 MB, the same text and the same reader for both ways:
1. **The named pipe** of the other program when it is open already, because starting any program costs about 0.8 s on the office PC. One request per connection, in front of it its length as an unsigned 32-bit little-endian number. The length is checked against 1 MB **before** memory is reserved. Reading and writing have time limits, 5 s in all.
2. **`X.exe --request`** on standard input, without the length. `X.exe --capabilities` prints versions and actions and opens no window. Versions not known to have it are never asked.

`--request` is only used while **nothing has been sent** through the pipe. After sending, a missing answer is shown as "沒有回應" and the request is never repeated. FastEdit also drops a repeated `request_id`.

- Request: `version` (integer), `request_id`, `action`, and its fields. Unknown fields are ignored; **a field given twice, anything after the end of the JSON, and a known `request_id` with other content are errors**. `System.Text.Json` accepts double fields unless told otherwise, so this is switched off and tested. An unknown action is answered with the code for unsupported, an unknown version is refused.
- Answer: `{"version":1,"request_id":"…","code":0,"message":"…","result":{…}}`. Codes: 0, and at least malformed, too large, version not supported, action not supported, path not accepted, cancelled by the user, busy or timed out, check failed. Their numbers are given out by the shared description in fast-pdf; none are made up here. The field `result` may be missing when `code` is not 0. `message` is shown as plain text only.
- Hashes are SHA-256 in lower-case hexadecimal. Volume serial numbers and file ids are hexadecimal **strings**, because JSON numbers lose digits.
- `line` and `column` count from 1, a column counts **Unicode code points**. C# counts UTF-16 units, so they are converted; tests include characters outside the basic plane.

| Action | Taken by | Fields and meaning |
|---|---|---|
| `open` | FastEdit, FastPdf | files, for FastEdit with line and column; `temporary: true` keeps a file out of recent files, history and the next restore |
| `compare` | FastEdit, FastPdf | two files, older first |
| `results` | FastEdit | hits with line and column, `total`, `truncated`; above 1 MB cut and marked, not sent in parts |
| `replace` | FastEdit | files, search and replacement text, `regex`, `match_case`, `whole_word`, all false unless given. Only fills in; **the user presses replace in FastEdit** |
| `workspace` | FastEdit | switches FastEdit to the working set of that name; when there is none it says so and changes nothing |
| `status` | FastEdit | paths in; each `closed`, `open`, `dirty` or `unknown` out. No content, no other names |
| `moved` | FastEdit | `from`, `to`, volume serial number and file id of the old and the new file; across volumes also size and content hash, if the hash came about while copying. No file is read again for it. When the check fails FastEdit keeps the tab and says so |
| `reveal` | FastFiles | show the folder with the file selected |
| `collect` | FastFiles | add to the collecting basket; no file is touched |

No action saves, deletes, moves, runs or answers a question.

## Rules
- Only full paths. Device paths and streams are refused, by both sides. Nothing from a request becomes part of a command line.
- A path on a server that is not connected now is only used after a question, because reaching it already sends a sign-in. That holds for `reveal` and `collect` as well.
- The other program is found by the full path that the user set, or in the same installation folder. Never through PATH or the current folder.
- Before the first byte: the process id of the pipe's server is read, the process is opened and kept open, its program file is the expected one, user, session and integrity are the same. Then `AllowSetForegroundWindow` for it, then the request.
- As a server FastFiles creates the pipe with `FIRST_PIPE_INSTANCE`, the user's SID and the session number in its name, access for the current user only, no remote clients, and refuses callers of another integrity. It does **not** check the caller's program.

**What this does not protect against:** another program of the same user. It can start FastFiles with a path anyway, and with effort it can pretend to be FastEdit. Safety comes from actions that do no harm and from treating everything received as untrusted, not from knowing who sent it.

## Threats and proofs

| Threat | Answer | Proof |
|---|---|---|
| A program creates the pipe name first | Checks above before anything is sent; if they fail, the pipe is not used | A test program with that name receives no byte |
| Process id reused between checks | Process kept open, started before the connection, id read again | Logic tested with a fake |
| The server acts in the user's name | Connection allows identification only | Test server tries |
| Raised and normal windows | Never talk to each other | Test |
| Length lies, input is slow, cut, nested, huge | Limit before memory, time limits, depth 8, limited counts, few connections, off the window's thread | Hostile samples |
| A request is carried out twice | Never sent again after the first byte | Server that reads and stays silent |
| The answer lies | `status` only adds a warning; the file rules stay the last defence | Lying and silent server |
| A path signs in to a foreign server | Question first | Test |
| The other program was replaced | A changed file is asked about again. Whoever can write there could change FastFiles too; said in the manual | Test |

## Unsaved work
FastEdit does not lock the file it shows. Before FastFiles overwrites, moves, renames or deletes, it asks `status` when FastEdit is open. For `dirty` files the question names them and leaves them out unless the user decides otherwise. No answer within 1 s counts as `unknown` and is shown as "無法確認"; it never blocks the operation and is never shown as saved. After a rename or move `moved` lets the tab follow, so that a later save does not bring back the old name.

## Names as text
"用 FastEdit 改檔名" changes many names with column selection and replace. It needs no action of its own:
1. The names go into a text file, one per line, UTF-8 with BOM and CRLF, in a folder that only the current user can reach, with a random name. Files whose names hold control characters are left out and listed.
2. `open` with `temporary: true`. FastEdit always asks before it closes such a file with unsaved changes. It saves by replacing the file, so FastFiles watches the **path** and holds no handle on the old one.
3. When it was saved: an ordinary file, no link, limited size. The number of lines must be the same, otherwise nothing is renamed. Equal names, forbidden, control and direction characters are refused with the line number.
4. The list of old and new names is shown. After the user confirms, the ordinary batch rename does it, with its checks and undo. Each file is compared again with its identity from the time the list was made.
5. The text file is removed afterwards, also at the next start after a crash. The manual says that names lie on the disk for that time.

## Shared data
`shared/` holds, independent of any programming language, the classes of Traditional and Simplified characters (version, SHA-256, licence, description, test cases) and the rules for version names. FastEdit writes `version-names.json` with the test cases; FastFiles takes it as it is and writes none of its own. Two names are `same`, `possible` or `different`: only `same` forms a stack, `possible` is offered as a suggestion. Every program tests itself against the same files.

## Order
With FastPdf, after the file operations: 1. this file reviewed; 2. the layer, `open`, `reveal`, `collect`, `status`, `moved`; 3. names as text, `workspace`; 4. `results`, `replace`; 5. `compare`. That follows the order in which FastEdit offers them.

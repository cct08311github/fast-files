# Showing and comparing documents

Status: reviewed twice and ready to be built after the file operations (`reviews/2026-12-24-document-view-programs.md`; M and S below are its numbers, N those of the second look). The first step now covers raw bytes independently of document parsing. Sections 2–8 describe the document design. [D] documented by Microsoft or seen in the source, [T] must be proven on Windows before anything relies on it.

First step: plain text, `docx`, `xlsx`, `pptx`, and comparing them. **PDF pages and pictures get a design of their own** once the gate in section 8 holds: they bring foreign native code, fonts and paging. They are **postponed, not dropped**: they belong to the complete version that the user gets for testing. Until then PDF opens in FastPdf.

**Who builds what** (decided 2026-12-24). The restricted reader, its container, its gate and the reading of ZIP and OOXML (sections 2 to 5) are built once for all tools in the public repository `fast-common`, under the name FastRead, **following this document**. FastFiles does not build a reader or a container of its own. FastFiles builds the byte comparison (section 1), comparing (section 6) and the window; its input is the answer of FastRead (section 5), which stays untrusted. FastFiles also builds one small launcher in C# for its own starts, the shell helper first: an explicit list of handles, put into the job while it is created, every result checked. No restriction beyond that.

## Single-file byte view

The byte view takes no dependency on a document format. It reads a single page of at most 256 bytes from the main stream of an ordinary file on a local disk, up to 200 MB. It runs no shell handler, application or parser. Document rendering still requires the FastProbe check on the target computer before FastRead can be connected.

Resolve the drive letter to a local disk device before walking the path. Refuse redirected drives, reparse points, offline files and recall flags. Check the file through a metadata handle, then reopen the same object for data. Keep sharing open for writers and renames. Check the path and stamp before and after the read, close the handles and discard a failed or cancelled page. Bind later pages to the first stamp. The listing has no file ID, so matching all its fields cannot prove identity before the first open. A displayed page is a snapshot, with no claim of equality. Windows checks F57–F59 cover the handle and path assumptions.

A single visible mark takes precedence. With no marks, the cursor must be in view. A hidden mark, several marks, a missing cursor or an unfinished listing clears the view. Check the selection again after the 300 ms delay, before opening, and before displaying the page. A page shows positions, hexadecimal bytes and printable ASCII only. A period in the ASCII column stands for any byte outside 0x20–0x7E.

The quick view and F3 share one worker slot. A request expires after ten seconds including time queued behind an earlier read. Cancellation invalidates the reply immediately. A synchronous disk call may take longer to return. Only its worker releases the slot, so moving the cursor cannot pile up blocked workers.

## 1. What it does
- F3 shows text and tables without Office and without locking the file. Ctrl+Q keeps a view beside the list that follows the cursor: after 300 ms of rest, one process at a time, the old one ended at once. On servers it does not follow; there a key asks for each file. The manual says that following reads every file the cursor rests on, which a company's auditing may record.
- It shows **the content, not the look**, and says so.
- "和前一版比較" compares text and cells.

**What may be said about two files**
1. "內容完全相同（讀取當時）" only when the **main program** found all of this (M3): both sizes are equal; the **whole** main stream is equal byte for byte, streamed, without the 200 MB limit of the reader; identity, size and time of both files are the same before and after reading. If it was cancelled or could not finish, it is not said. Other streams, such as the internet mark, are not compared, hence the wording. When both names are one and the same file, that is said instead.
2. Otherwise at best "比對到的文字與儲存格沒有差異，但兩個檔案不同", with everything that differs without being understood:
   - a part that was not read, by name and hash;
   - a part that **was** read and shows no difference in its text but has another hash: "此部分另有未比對的差異（格式或未辨識內容）" (S6);
   - for plain text: byte order mark, line ends, encoding.
3. Nothing comparable on a side (an empty answer, an error, a limit reached, an answer without its end mark): no statement about equality at all.

**Read, or read and marked:** body text, tables, headers, footers, foot- and endnotes, comments, text boxes, deleted and inserted text of tracked changes, field codes and results, hidden text, hidden and very hidden sheets, rows and columns, formulas **and** stored values, link targets, external relationships, slide order and notes. **Named but not read:** macros, a macro file with an ordinary ending, embedded objects, pivot caches, `customXml`, document properties such as the author, pictures, charts, SmartArt, master slides. White or tiny text is not recognised as hidden; the window does not suggest that all hidden content was found.

## 2. Who reads the file
A document is untrusted. The main program never parses it.

**Opening** (S2). As in `file-operations.md` 2.2: relative to the held folder, by the listed name, as the link itself, with the tag read back from the handle. Links are not followed: a link in a local folder that points to a foreign server would send a sign-in as soon as the cursor rests on it. Only ordinary files on a disk; no stream, no device, not online-only.

`FastFiles.View.exe`, one process per document:
- **It gets bytes, not a file.** The main program reads at most 200 MB, closes the file and sends the bytes to standard input; the answer comes on standard output. The process learns no name or path. Above 200 MB there is no preview; the byte comparison of section 1 still works.
- **Without win32k** (M1): system calls of windows and graphics are switched off for the process. This is a **condition** and not an extra, because only it keeps windows, the screen and the clipboard out of reach. If NativeAOT cannot start that way, there is no preview [T].
- **AppContainer without capabilities.** First the stricter kind (LPAC) is tried; only when the program cannot start in it, the ordinary kind [T]. What the ordinary kind may reach is more: some system files, common registry keys and COM objects, and files opened to all application packages [D]. The sentence in the manual follows the kind that is used. Isolation is per container and not per process, so the two sides of a comparison use two containers, each with one process at a time.
- **Job**: one process, memory limit, ends when the main program ends. **No limits on the user interface**: such a job cannot be nested [D], so the preview would vanish wherever something else already put FastFiles into a job, and without win32k they add nothing (S1). The process is put into the job **while it is created** (`PROC_THREAD_ATTRIBUTE_JOB_LIST`), so there is no moment without it.
- Also set at creation: no dynamic code, no child processes, no extension points, no program files from the network, an explicit list of handles, a minimal environment, the system folder as current folder, no console.
- Before the bytes are sent, the main program reads back container, job and win32k setting. If anything is missing the process is ended. **There is no start without these limits.** The window says "無法預覽" and offers the usual program with the existing question.
- Handles that can be inherited also go to any other program started at the same moment. So **all** starts of FastFiles, the shell helper and those in `Bench.cs` included, go through one launcher with a handle list. It replaces the present way in `Helper.cs` (start first, job afterwards, results ignored).
- No error reports with content: `WerSetFlags` without heap in both programs. Dumps set up by the company, the page file and hibernation can still hold content; the manual says so.

**Self-check on each computer** (S8). Company software may replace the part of Windows that keeps the network away from a container. So the reader has a check that tries what the first row of section 7 lists and expects each to fail. **It never leaves the computer** (N1): the only targets are a listener on this computer and a file made for the purpose, both by the main program, and creating a socket. Names, the intranet, the internet and shares are tried only at the gate and in the automatic checks, never on the user's computer. It runs before the first preview on a computer and again for each new version of FastFiles or Windows. If anything succeeds there is no preview.

**Profile.** Measured at the gate: whether the container works with only its derived identity, without a profile. Then nothing is written to the computer. Otherwise the profile leaves a folder in `%LOCALAPPDATA%\Packages` and an entry in the user's registry, both writable by the container; they are emptied before each start, the manual names them, and a command removes them. The reader's program lies in a folder of its own, on which the container gets read and execute rights and nothing more. From a network drive or a FAT disk there is no preview.

**Nothing waits for anything else** (S3). Reading the file, sending it and receiving the answer run at the same time and never on the window's thread; sending and receiving in turn would lock both programs. Every time limit ends the job. A slow or broken disk only stops this view. The view draws only visible lines and cuts a line for showing at 10,000 characters, with a mark.

## 3. Reading OOXML
No package.

**ZIP** (M2). The built-in `ZipArchive` is **not used to read entries**: `Open()` stops at the claimed size, so nothing around it can see what follows; it also does not check CRC-32, accepts entries marked as encrypted and keeps equal names [D]. The bytes are in memory, so we read the central directory and local headers ourselves and unpack with `DeflateStream` up to the natural end of the data. CRC-32 is our own small function.
Refused: an encryption mark; methods other than stored and deflate; name, size or method that differ between local header and central directory (Zip64 fields and sizes given after the data are allowed and checked; for stored data with sizes after it, the size in the central directory counts, and the record after the data and the CRC must agree with it, otherwise refused) (N2); more than one possible end record; overlapping entries; equal names ignoring case; real size or CRC-32 that differ from the claim. The message is "檔案損壞，無法比對". `DeflateStream` does not say how many packed bytes it used, so extra bytes between the end of the data and the end of its section are **not** noticed; no test claims that. They never reach the view, and the byte comparison sees them.

**XML**: `XmlReader` with `DtdProcessing.Prohibit`, no resolver, `MaxCharactersInDocument` set, read as a stream, no recursion, our own depth count.

**Easy to get wrong**
- The main part is found through the relationships. Names from the file are only looked up in the list of entries, never used on the disk.
- `mc:AlternateContent`: the first `Choice` whose namespaces we know, otherwise `Fallback`, never both.
- The strict form of OOXML and unknown root elements are "不支援", never an empty document.
- Cells are kept sparsely; the claimed range reserves no memory. A cell address given twice is refused.
- An OLE header means "可能有密碼、受權限保護，或是舊格式".

**Text** is decoded strictly. Bytes that do not fit are shown as such and compared as bytes, so that two different unreadable places never look equal. UTF-8, UTF-16, Big5, GB18030; the guess is shown and can be changed, which starts the reader again.

| | Limit |
|---|---|
| File | 200 MB |
| Entries | 10,000 |
| One part / all parts unpacked | 200 MB / 500 MB, counted while reading |
| XML depth / shared strings | 256 / 100 million characters |
| Answer: bytes / blocks / one string | 100 MB / 3 million / 1 million characters |
| Table cells | 2 million |
| Time from "ready" | 10 s; starting has its own limit |
| Processes at once | 2 |

**These numbers do not fit together yet** (S4): with a memory limit .NET keeps its heap to 75% of it unless told otherwise [D for containers, T for jobs], and 200 MB of file, 100 million characters and the answer do not fit into the 512 MB planned first. The heap limit is set explicitly, and job memory and limits are fixed together from measurements before section 3 is built. Reaching a limit is shown as "內容過大，只顯示前面的部分".

## 4. Old formats: doc, xls, ppt
Not supported. A reader of our own would be large and the likeliest place for wrong text, which is worse than none. Office automation and Windows preview components run foreign code with the user's rights. The window offers the usual program.

The rule "no preview components" of the project means the preview handlers and thumbnails of Windows. This reader of our own is within the scope (confirmed 2026-12-24).

## 5. The answer
Untrusted as well. Blocks with type, length and content; sums that cannot overflow; unknown types, bad UTF-8 and bytes after the end end the view. **The last block is an end mark** that says whether the content is complete and which limits were reached (S5). Without it, or with an exit code other than 0, the answer is an error and nothing is said about equality; what arrived may be shown as incomplete.

Text is only text. Control and direction characters are replaced for showing only; the comparison uses the original and makes such a difference visible. Copying a result is kept out of clipboard history and cloud sync.

### Prepared display fields

The current tests start with supplied values. They do not open a document. Each visible value has a separate caption chosen by the window. Keep all runs in a table cell, their markings, and empty cells. Show a formula, its stored value, its display text and its format as separate fields. Never evaluate a formula or follow a link. Make hidden and omitted content explicit. Use the same rules for invisible characters as file names, and stop at a text element boundary when a field would exceed 10,000 UTF-16 units. The marks for clipping and replaced characters belong to the view, never to the original value.

The examples in `fast-common/read/cases/answers.json` (revision `e7a3eed`) also exercise these fields in an isolated contract check. Its input is the public sample data and the supplied answer validator. Neither the validator nor a document reader is linked into the application. The display tests give no evidence of sandbox availability, document decoding or visual fidelity.

## 6. Comparing
- Paragraphs first (Myers, limited), then words, Chinese per character. Tables: rows are aligned first, so that one inserted row is one difference. Sheets by name.
- Cells are compared by formula, **stored raw value** and format code. A date is worked out only for showing; another date system (1904) is one difference of the whole workbook.
- Beyond the limit it stops and says so. Traditional and Simplified are **different** here; folding is only for finding.
- Colour and sign for each change, one key to the next.

## 7. Threats and proofs

| Threat | Proof |
|---|---|
| The reader is taken over | From inside, each must fail: open a named user file; open any key of HKCU for reading; write to HKCU; start any COM server outside the process; create a window; open the clipboard; copy the screen; open the main program or the other reader; start a process, also by WMI; resolve a name; connect to the intranet and the internet; open a share |
| One side influences the other, or the next view | Container A opens the process of B; leaves something in its folder and registry and the next run looks for it |
| A handle leaks | Shell helper and reader started at the same time; the helper's handles are listed |
| The start fails half way | Container, rights, job, win32k, each made to fail: no process without limits runs. Once more with FastFiles inside a job |
| A link sends a sign-in | Links to a file, a folder and a server in a local folder; the cursor rests on each; nothing is opened |
| External content is fetched | The parser **without** the container, with external entities, `xml-stylesheet`, `schemaLocation`, relationships to `file://` and to a share, against a silent listener. What counts: no resolver is set and none of the samples reaches the listener. The published reader should hold no `System.Net`; if parts of it cannot be trimmed away, the remaining types are listed and looked at by a person (N3) |
| ZIP | Claimed size too small, wrong CRC, equal names, names differing by case, local and central header differ, encryption mark, two end records, overlap, too many entries, Zip64, bomb |
| Wrong trust | Formula changed and value not, link target, picture, header, tracked deletion, field code, unknown element, invalid Big5, only line ends: never "完全相同". Two files above 200 MB that differ in the last byte |
| Cut answer | The reader ended at every kind of block: an error, no statement |
| Hanging | A reader that sleeps; one that answers before it has read everything; a disk that does not answer; one line of a million characters and 2 million cells; the main program killed |
| Content left behind | Forced crash; the container's folder **and** the places for dumps are watched |
| The main program parses after all | Check at build time: the App project refers neither to the reader nor to `System.IO.Compression` or `System.Xml`. A list of loaded modules proves nothing with NativeAOT (S7) |

## 8. Order of work
1. In `fast-common`: the restricted process and the first five rows of section 7. **A gate**, run with the published NativeAOT program at its real place. Order of trying: win32k off with LPAC, win32k off with an ordinary container. If neither holds, nothing after it is built. Measured here as well: a container without a profile, memory limits, and the time to start; if that is long, one reader may be started ahead and wait for its single document.
2. Text. 3. docx, xlsx, pptx. 4. Comparing. 5. PDF pages and pictures, with a design and review of their own, still before the version for testing.

Open until tried on computers with strict security software: whether it allows an unsigned program to use a container, and whether it encrypts files for programs it does not know.

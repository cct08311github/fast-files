# Showing and comparing documents

Status: second draft after a security review; nothing is built. [D] documented by Microsoft or seen in the source, [T] must be proven on Windows before anything relies on it.

First version: plain text, `docx`, `xlsx`, `pptx`, and comparing them. **PDF pages and pictures get a design of their own** once the gate in section 8 holds: they bring foreign native code, fonts and paging. They are **postponed, not dropped**: they belong to the complete version that the user gets for testing, after text and Office and after the restricted process is proven. Until then PDF opens in FastPdf.

## 1. What it does
- F3 shows text and tables without Office and without locking the file. Ctrl+Q keeps a view beside the list that follows the cursor: after 300 ms of rest, one process at a time, the old one ended at once. On servers it does not follow; there a key asks for each file.
- It shows **the content, not the look**, and says so.
- "和前一版比較" compares text and cells.

**What may be said about two files**
- "完全相同" only when the main program itself found every byte equal.
- Otherwise at best: "比對到的文字與儲存格沒有差異，但兩個檔案不同", with the list of parts that were not read.
- Nothing comparable on a side (a scan, an empty answer, an error, a limit reached): no statement about equality at all.

**Read, or read and marked:** body text, tables, headers, footers, foot- and endnotes, comments, text boxes, deleted and inserted text of tracked changes, field results, hidden text, hidden and very hidden sheets, rows and columns, formulas **and** stored values, link targets, external relationships, slide order and notes. **Not read:** pictures, charts, SmartArt, embedded objects, macros, master slides. Every part that is not read is listed with its hash, so a changed picture or macro shows up as a difference without being understood. White or tiny text is not recognised as hidden; the window does not suggest that all hidden content was found.

## 2. Who reads the file
A document is untrusted. The main program never parses it.

`FastFiles.View.exe`, one process per document:
- **It gets bytes, not a file.** The main program opens the file (an ordinary file on a disk by its listed name, no stream, no device, not online-only), reads at most 200 MB, closes it and sends the bytes through a pipe to standard input; the answer comes on standard output. The process learns no name or path and works on one fixed state of the file. Identity, size and time are read before and after; a difference is shown.
- **AppContainer without capabilities** [T]. Isolation is per container and not per process, so the two sides of a comparison use two containers, and each container has one process at a time. The folder that Windows makes for a container is writable by it; it is emptied and checked before each start, or its write access is taken away [T].
- **Job**: one process, 512 MB, ends when the main program ends, and limits on clipboard, handles of other windows, desktop, global atoms and system settings. If an outer job (remote desktop, company tools) makes this impossible, there is no preview [T].
- **Order of the start:** created suspended with an explicit list of the pipe handles, a minimal environment and the system folder as current folder; put into the job; container and job limits read back; then resumed. Any failure ends it. **There is no start without these limits.** The window says "無法預覽" and offers the usual program with the existing question.
- Handles that can be inherited also go to any other program started at the same moment. So **all** starts of FastFiles, the shell helper included, go through one launcher with a handle list. The present way in `Helper.cs` (start first, job afterwards, results ignored) is replaced by it.
- For readers of text and OOXML, win32k calls are switched off as well if NativeAOT allows it [T].
- No error reports with content: `WerSetFlags` without heap in both programs. Dumps set up by the company, the page file and hibernation can still hold content; the manual says so.

**What this leaves on the computer:** the container needs a profile (`%LOCALAPPDATA%\\Packages\\...` and an entry in the user's registry). The manual says so, and a command removes it. Its program lies in a folder of its own, on which the container gets read and execute rights and nothing more. From a network drive or a FAT disk there is no preview.

Files that everybody may read (rights for "ALL APPLICATION PACKAGES") remain readable in the container. The claim is therefore: it reads nothing that was not opened to all programs.

## 3. Reading OOXML
Built-in classes, no package. The built-in ZIP reader is too trusting [D]: it stops at the size that the file claims, does not check CRC-32 in .NET 10 and keeps entries with equal names. So:
- Equal names, ignoring case, are refused. Every part is read to its real end; size and CRC-32 are checked by our own code. A mismatch means "檔案損壞，無法比對".
- The main part is found through the relationships, not by a fixed path. Names from the file are only looked up in the list of entries, never used on the disk.
- `XmlReader` with `DtdProcessing.Prohibit`, no resolver, `MaxCharactersInDocument` set, read as a stream, no recursion, our own depth count.
- An OLE header means "可能有密碼、受權限保護，或是舊格式".
- Text is decoded strictly. Bytes that do not fit are shown as such and compared as bytes, so that two different unreadable places never look equal. UTF-8, UTF-16, Big5, GB18030; the guess is shown and can be changed, which starts the reader again.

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

The numbers are fixed after measuring in the 512 MB job. Reaching one is shown as "內容過大，只顯示前面的部分" and rules out any statement about equality.

## 4. Old formats: doc, xls, ppt
Not supported. A reader of our own would be large and the likeliest place for wrong text, which is worse than none. Office automation and Windows preview components run foreign code with the user's rights. The window offers the usual program.

The rule "no preview components" of the project means the preview handlers and thumbnails of Windows. This reader of our own is within the scope (confirmed 2026-12-24).

## 5. The answer
Untrusted as well. Blocks with type, length and content; sums that cannot overflow; unknown types, bad UTF-8 and bytes after the end end the view. Text is only text. Control and direction characters are replaced for showing only; the comparison uses the original and makes such a difference visible. Copying a result is kept out of clipboard history and cloud sync.

## 6. Comparing
- Paragraphs first (Myers, limited), then words, Chinese per character. Tables: rows are aligned first, so that one inserted row is one difference. Sheets by name.
- Formula and stored value are both compared. Dates know the 1904 system. Number formats are shown when only they differ.
- Beyond the limit it stops and says so. Traditional and Simplified are **different** here; folding is only for finding.
- Colour and sign for each change, one key to the next.

## 7. Threats and proofs

| Threat | Proof |
|---|---|
| The reader is taken over | From inside the container each must fail: a user file, HKCU, clipboard, other windows, a picture of the screen, opening the main program or the other reader, a child process, WMI, COM, DNS, the intranet, a share |
| One side influences the other, or the next view | Container A opens the process of B; writes to its folder and the next run looks for it |
| A handle leaks | Shell helper and reader started at the same time; the helper's handles are listed |
| The start fails half way | Profile, rights, job, outer job, each made to fail: no unlimited process runs |
| External content is fetched | The parser is tested **without** the container against a local listener that must stay silent, because the container alone would hide the mistake |
| ZIP and XML | Claimed size too small, wrong CRC, equal names, names differing by case, local and central header differ, too many entries, Zip64, bomb, depth |
| Wrong trust | Formula changed and value not, link target, picture, header, tracked deletion, invalid Big5: never "完全相同" |
| Hanging | A reader that sleeps; the main program killed |
| Content left behind | Folder watched, crash forced |
| The main program parses after all | List of its loaded modules |

## 8. Order of work
1. The launcher for all starts, the restricted process and the tests of what it cannot do. **A gate**, run with the published NativeAOT program at its real place, not from the build folder. If it does not hold, nothing after it is built.
2. Text. 3. docx, xlsx, pptx. 4. Comparing. 5. PDF pages and pictures, with a design and review of their own, still before the version for testing.

Open until the office PC: whether its security software allows an unsigned program to use a container, and whether files are encrypted for programs it does not know.

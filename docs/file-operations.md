# Stage A design: file operations in FastFiles.Core

Status: rename, new folder, move on one volume, copy of files and undo are built, and so are replacing a file (NTFS here or on a server; exFAT, FAT32 and ReFS only on this computer) and moving files to another volume (NTFS, ReFS, exFAT and FAT32, here or on a server); the rest is design. Section 11 holds what the tests on Windows showed. Where the code differs from the first design, this text follows the code.

- **[D]** = documented by Microsoft.
- **[A]** = assumed from general knowledge.
- **[T]** = must be proven by a test on Windows before the code relies on it.

## 0. The design in short

- **Flow:** plan (read only) -> answers (data) -> execute. There are no questions in the middle of a run. A conflict that appears after planning is reported, never overwritten.
- **Folders:** held by handle, and children are opened relative to that handle.
- **File content:** copied by `CopyFile2`, using paths derived from the held handles. A hand-written copier would have to rebuild streams, EAs, compression, EFS and SMB offload, and each is a chance to lose data.
- **Commit:** always a rename of a finished temp file in the target folder.
- **Overwriting moves:** always copy, replace, then remove the source, also on one volume. There is only one overwrite path to review.
- **Recycling:** only in FastFiles.Shell.exe. Everything else is handle-based in Core.

### Findings in the current code that affect this
- `FileEntry` has no file ID, so the planner must open each item and record its identity.
- `FileEntry.IsLink` is true for every reparse point. Deduplicated and cloud files are reparse points but not links, so operations must decide by tag.
- `Helper.Start` and the Shell protocol separate names by line. A name containing a newline would become two names, which is dangerous for delete. `recycle` needs NUL-separated fields, and names with control characters are refused.
- `SafeNames.IsExact` does not reject `:`, `\`, `/` or control characters. New names need a stricter rule.
- The comment in `Settings.TrySave` ("the only thing this library writes") becomes untrue.

## 1. API (`src/FastFiles.Core/Operations/`)

The block shows the first design in short. `Types.cs` is current and has more members; `ItemResult`, for one, also carries `AlternateName`, `Retention`, `TempLeft`, `NotRecorded` and `SourceChangedAfterCopy`.

```csharp
enum OperationKind { Copy, Move, Rename, CreateFolder, Delete }
readonly record struct FileIdentity(ulong Volume, UInt128 File, bool OnServer);   // IsKnown: Volume is not 0, File is not 0 and not all FF
sealed record ItemStamp(FileIdentity Id, long Size, long Modified, long Changed,
                        FileAttributes Attributes, uint ReparseTag, uint Links);

sealed class Selection   // the only way to name existing items
{ static Selection? From(Listing listing, IEnumerable<int> indexes, out Reason why); }  // the listing knows its folder

sealed record OperationRequest(OperationKind Kind, Selection? Items, string? TargetFolder, string? NewName);

sealed record OperationPlan(Guid Id, OperationRequest Request, IReadOnlyList<PlannedItem> Items,
                            long Files, long Bytes, IReadOnlyList<Warning> Warnings);
sealed record PlannedItem(int Number, string RelativePath, ItemStamp Source, Conflict? Conflict, Reason Refused);
sealed record Conflict(ItemStamp Target, bool MayOverwrite);       // both sizes and times for the question

enum ConflictChoice { Unanswered = 0, Skip, Overwrite, KeepBoth }  // default never overwrites
sealed record Answers(IReadOnlyDictionary<int, ConflictChoice> Conflicts, Confirmed Confirmed = Confirmed.None);
[Flags] enum Confirmed { None = 0, PermanentDelete = 1, KeepsOldPermissions = 2, LosesStreams = 4 }

enum Outcome { Unknown = 0, Done, Skipped, Refused, Failed, Cancelled, CopiedSourceKept }
sealed record ItemResult(int Number, Outcome Outcome, Reason Reason, int WindowsError, UndoRecord? Undo);

sealed class FileOperations(IFileSystem files, IRecycler recycler, IOperationJournal journal)
{
    OperationPlan Prepare(OperationRequest request, CancellationToken stop);
    OperationResult Execute(OperationPlan plan, Answers answers, IProgress<OperationProgress>? progress, CancellationToken stop);
    OperationResult Undo(UndoRecord record, CancellationToken stop);
}
```

**Rules**
- `Selection.From` returns null when `Listing.Complete` is false. That covers "old content cannot be deleted or overwritten".
- Ask for each name conflict before writing. Offer overwrite only when allowed, a new name to keep both files, skip and cancel. The user can apply the same choice to remaining eligible conflicts in this batch. Never remember an overwrite for a future batch or use it for a newly appeared file.
- Use `Answers.ForPlan` with the exact plan that was shown. Selection, items and warnings are immutable. Only the first confirmation can be used, once. Warning consent is limited to each item and kind that appeared in the plan. Plain answers cannot grant overwrite or keep-both rights.
- `Unanswered` gives `Skipped`, reason `NoAnswer`. A missing confirmation gives `Refused`.
- An `Overwrite` answer is valid only for the target stamp in the plan. If the target's ID, size or time changed, the result is `Refused(TargetChanged)`.
- `DecideConflicts` presents the actual spelling from the destination handle when available. Applying a choice to the rest never changes previous answers. Entered names apply to just that item, and the chosen name is checked again before use. For an automatic `KeepBoth`, try `name (2).ext` onwards without replacing. Reserve both the original selection and all names entered for this batch. Keep the full extension and shorten only at a text element boundary. A failed rename cannot switch to an overwrite. The journal, result and move undo refer to the name actually chosen.
- Folder onto an existing folder: `Overwrite` means merge, and each file conflict inside is its own planned item. File against folder, or a link on either side, allows only Skip or KeepBoth.
- **Cancellation** is checked before each item and in every `CopyFile2` callback. It is not checked between commit and source removal.
- **Progress** holds bytes, files and the item number, without names. It is reported after every item. An error in the receiver is ignored and never ends an operation.
- `Unknown` is never reported as failed or done. On a server a repeated rename can find the name it just assigned. Check the target once. A distinct name holding the expected known ID and exactly one link confirms success. A name conflict with a provably different item confirms refusal. A case-only change, an unavailable identity or an inconclusive lookup leaves that conflict unresolved. Other clear refusals include a sharing conflict, access denied, an invalid name, a different volume, a nonempty directory and a full disk. A lost answer without proof of success, an uncertain folder rollback, an unconfirmed target folder after a move or an unforeseen error during the change gives `Unknown`.
- **A doubtful copy** (`CopiedWhileOpen`) is told apart from one that is simply done, and never replaces a file: overwrite becomes keep both, judged right before the replacing rename. A copy from a server replaces a file only after the comparison in 3.1. For plain copies from a server the result carries one note for the whole batch. `ItemResult.NotRecorded` says that the journal failed; `TempLeft` names what was left, with its full path when it is not in the target folder.
- For a folder the listing's time of creation must agree with the folder that is opened.

**Selection in a large folder**

- In `Operations/Types.cs`, keep the spelling index in `Selection.Capture` proportional to the chosen rows. Inspect every listing row, including filtered or unmarked entries, for names equal under `OrdinalIgnoreCase`. A second position is ambiguous even if both spellings are identical. Repeating one index does not add a second position.
- Keep the order, exact metadata checks and hidden count from `Selection.FromChoice`. The choice cannot supply a folder or substitute for a fresh check of the files. Keep the existing refusal for a duplicate exact name, incomplete listing or changed row. Keep both public entry points and their refusal reasons. This step uses only the immutable listing and performs no file operations.
- In `FileCommandTests`, map one selected row in a 50,001-row listing through each entry point. After warming up, each call should allocate less than 64 KiB on the calling thread, excluding construction of the listing. Check for a twin before and after a selected row and two selected spellings of the same name. Run `dotnet test --project tests/FastFiles.Tests` and the Windows package checks for visible and hidden choices.
- On macOS ARM64 with .NET 10.0.16 (Debug), the same warmed test before and after `d07d16e` measured 1,467,400 then 1,376 bytes for `FromChoice` and 1,467,136 then 1,112 bytes for `From`. These counts cover a single selection and exclude the listing itself.

**Journal**
- `IOperationJournal.Write(JournalRecord)` must return only when the record is safe. Any exception, even while recording a failure, stops the batch before another item can start. Preserve the original cause and set `NotRecorded`. After writing intent, check cancellation again before changing a name or creating or removing a folder.
- `FileJournal` creates a new `operations-<id>.ffj` beside the local settings. Never truncate or resume a previous file. Check the held private file before every write and flush it to disk before returning. These records contain exact paths and must stay private. They are separate from the diagnostic reports, which omit paths and free text.
- FFJ1 frames carry the file ID, ordinal, byte count and SHA-256 checksum to detect incomplete writes and corruption. The checksum cannot establish trust. Read the initial length in bounded pages. A missing, invalid or incomplete ending, or a page with `EarlierUnfinished`, calls for inspection. Display with `SafeNames.Shown`. Never follow the paths, infer permission to undo, delete, or resume an operation from a record.
- For the browser, list only canonical run names in the verified private directory. F85 checks listing and refusal of an extra access grant. Directory order is not chronological. The time is a hint only. Each page scans up to 512 entries plus one lookahead and returns at most 64 candidates. Read at most 64 new records or 1 MiB per page. Carry up to another 64 records and 1 MiB of pending context and flag anything left behind. Never hide earlier unresolved attempts on reaching a clean end.
- A record holds:
  - operation ID, item number, attempt ID, step, UTC time
  - source and target folder: final path and identity
  - source and target name, temp name
  - source stamp, replaced target stamp, result stamp
  - replaced yes/no, same-volume yes/no
- The steps are `Intended`, `TempComplete`, `Committed`, `SourceRemoved`, `Finished` and `Failed`. To keep an incomplete creation, use `Retaining` then `Retained`.

**Room for stage B:** the plan is plain data, one item is executed by one stateless method, and every step already passes through the journal. Queue, pause, parallel copying and resume are not built.

## 2. Windows mechanism

### 2.1 Holding a folder
The user's path is opened once, normally. Links in ancestors are allowed because the user navigated there.

```
NtCreateFile(FILE_LIST_DIRECTORY | FILE_TRAVERSE | FILE_READ_ATTRIBUTES | SYNCHRONIZE,
  share FILE_SHARE_READ | FILE_SHARE_WRITE            // no FILE_SHARE_DELETE
  FILE_OPEN, FILE_DIRECTORY_FILE | FILE_SYNCHRONOUS_IO_NONALERT)
```

What each part achieves:
- **Rename or delete of the folder itself** needs DELETE access, which conflicts with the missing `FILE_SHARE_DELETE`. [D: [share check](https://learn.microsoft.com/openspecs/windows_protocols/ms-fsa/8c0e3f4f-0729-49f4-a14d-7f7add593819)]
- **Attribute-only handles protect nothing.** The share check looks only at opens with read, execute, write, append or delete access. So the list/traverse rights are required. [D]
- **The ancestor chain:** NTFS refuses to rename a directory with anything open beneath it. Holding the final folder therefore protects every real ancestor, whatever its share flags. [D: [rename](https://learn.microsoft.com/openspecs/windows_protocols/ms-fsa/87f86c9b-6c2a-4803-84b7-131a74a434fa), notes 185/186] This is NTFS behaviour; ReFS, Samba and NAS need [T].
- **A junction in the path** can still be retargeted. The handle stays on the original folder, and paths come from the handle (2.3), not from the user's text.
- **`FILE_SHARE_WRITE` must stay.** A rename into the folder opens it with FILE_WRITE_DATA. [D]
- **Remaining gap:** an empty folder can be turned into a junction by anyone with write access, even while held. [D: the folder must be empty, write or write-attributes access is enough] A source folder is never empty. For a target, a file (`.hold`, deleted when closed) keeps the folder from being empty during a copy or move, and the held handle is read again after it was made and at the end. One such file and one handle for each folder serve the whole run; on a server the file is looked for by its name before every further item and made again when it is gone. A folder that takes no files refuses the operation and says so. That file shares reading and writing, not deleting, so nobody can move it away. On a server this rests on the server keeping to the rules of sharing (decision 11).
- **Second line:** when the first stream starts, the real path of the destination handle must lie directly in the held folder; otherwise the copy is cancelled and the place is told. Only that first stream has to be readable; handles of named streams may not allow it.
- **Reusing a server folder:** check each held folder before opening another child. If a check fails, reopen the folder and verify it against the plan. A lost handle without a known folder ID cannot be recovered from the name alone. Reopening the target requires a fresh anchor and a fresh answer about stream support.

### 2.2 Children
`NtCreateFile` with `RootDirectory` = folder handle, `ObjectName` = the exact listed name, `OBJ_CASE_INSENSITIVE`, and `FILE_OPEN_REPARSE_POINT`.

- `FILE_OPEN_REPARSE_POINT` opens the link itself, so its tag can be read. The tag read back from the handle is the protection that counts. `OBJ_DONT_REPARSE` is documented to fail on any reparse [D] and is used in addition when descending into subfolders that must be ordinary; which links it really refuses is measured in F08. The folder the user is in is opened by its full path without the flag, because links above it are followed on purpose; from then on only the handle counts (2.1).
- Names are one component. Refuse `\`, `/`, `:`, control characters, `.` and `..`.
- `a.txt.` and `NUL` stay literal, because DOS name rules belong to the Win32 path layer. [A for NTFS; T for NTFS and SMB]
- Refuse items whose folder also holds a name differing only by case.
- Identity is `FileIdInfo`. The structure page lists no supported client, so [T] on Windows 11. An unknown ID (0 or all FF) means: no undo, and no overwrite if source and target could be the same file.

### 2.3 Why `\\?\` paths are still used once
`CopyFile2` takes paths. Both come from `GetFinalPathNameByHandleW` on held handles plus the raw name: volume-GUID form locally, UNC form on servers (GUID paths do not exist there [D]). On SMB, normalised names can fail with access denied [D]; then use `FILE_NAME_OPENED`. The `StreamStarted` callback supplies both open handles [D], so compare the source identity there and cancel on a mismatch. Record the temp file's ID at the same time.

### 2.4 Copying one file
1. Hold both folders. Open the source with `FILE_READ_DATA | FILE_READ_ATTRIBUTES | READ_CONTROL | SYNCHRONIZE`, share READ only. Nobody can then write, rename or delete it.
2. If that fails because a program has it open for writing, see decision 3.
3. Compare the stamp with the plan. Write journal `Intended`.
4. `CopyFile2` to `~ff-<32 hex>.tmp` in the target folder, with `COPY_FILE_FAIL_IF_EXISTS`. Never pass `ALLOW_DECRYPTED_DESTINATION`.
5. For a known ID, reopen the temp relative to the folder and check its ID. Otherwise keep a handle from the first stream and use [ReOpenFile](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-reopenfile) on that object for every later open needed to finish the copy. A different path vetoes the operation. Require one link to an ordinary file. For a read-only file, verify the object before clearing that attribute under read-only sharing. To finish, request write data, write attributes, read attributes and delete, with write-through and read-only sharing. Retry sharing violations for about 2 seconds.
6. Set attributes and times through `FileBasicInfo`, then `FlushFileBuffers`. Compare both stream lists and sizes with the initial source list. When stream support is unknown, accept the exact list or an empty list with prior consent to any loss. Check the source through its handle and by name. For a known ID held against writers and renames, the stamp by name and the stream query on the original handle suffice. Check the held stamp separately in all other cases. Write `TempComplete` only after the checks.
7. Rename on the same handle with `NtSetInformationFile(FileRenameInformation)`, `RootDirectory = NULL`, simple name, no replace. [D: valid for a same-folder rename; T over SMB]
8. Write `Committed`.

On failure or cancellation, keep any temporary file left by the system. The copy callback requests a stop so that Windows can leave the partial file in place. Close the writer and look for the name, reporting a possible location through `TempLeft` if it remains or cannot be checked. Another program may have changed or replaced it, even without changing any stream length. Never use that name or a journal entry to resume a deletion.

In `CopyOperationTests`, `VerifiedCopyTests` and `ReplacementTests`, check the bytes left after cancellation or a failed comparison, including equal-length edits and extra streams. On NTFS, F161 adds a stream at `TempComplete` or at the first lookup after releasing the writer. The unchanged control must also remain. Check the streams, location and last journal entry.

| Property | Behaviour |
|---|---|
| Permissions | Temp inherits from the target folder; `CopyFile2` does not copy security [D] |
| Zone.Identifier, other streams, EAs, attributes | Copied by `CopyFile2` [D], checked in step 6 |
| Creation time | Kept for a move, new for a copy |
| Sparse | May become fully allocated. `ENABLE_SPARSE_COPY` needs Windows 11 22H2 [D]; use where available |
| Compressed | Follows the target folder [A, T] |
| EFS | Refused when the target cannot encrypt [D: CopyFile fails] |
| Hard links | Become independent files; reported |
| Offline / online-only | Decision 7. Expose placeholders per thread with `RtlSetThreadPlaceholderCompatibilityMode(2)` [D] |

### 2.5 Overwriting
`ReplaceFile` is rejected. It is not one atomic step: errors 1176/1177 leave the old name missing. It also merges old streams into the new file, so an old internet mark could stick to a new file. [D: [ReplaceFileW](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-replacefilew)]

**Permissions**
- Compare the target's DACL with the temp's. If equal, do nothing.
- Otherwise set the target's DACL on the temp, including the protected flag, before the rename. If that fails, nothing is replaced (decision 1). Owner and SACL are not copied.
- A share with only "Change" permission probably refuses `WRITE_DAC` [T].

**Where a file is replaced.** `NeedsPosix` in `FileOperations` is the one place that decides, by the file system of the target folder. What was measured is in [transfer-measurements.md](transfer-measurements.md).

| Target folder | Rename |
|---|---|
| NTFS here or on a server; exFAT and FAT32 on this computer | the plain replacing rename |
| ReFS on this computer | the POSIX replacing rename; the plain one can leave the target empty when the disk goes away |
| ReFS on a server, any other or unknown file system | no overwrite (`NotSupported`); skip or keep both |
| A server that gives no file id, as a share of exFAT does | no overwrite (`UnknownIdentity`); skip or keep both |

Overwriting on shares of exFAT and FAT32 was open at first and closed later: on a server both files now need a file id, so that they are known to be two files.

A move to another volume needs each side to be NTFS, ReFS, exFAT or FAT32. Two folders are on different volumes when both are on this computer and their volume numbers differ, else when the roots of their final paths differ.

Before offering to overwrite, read the old file and all its named streams under guard, bypassing the cache on a server. Keep a single SHA-256 digest in the plan. Include the lengths and the exact UTF-16 stream names in sorted order to distinguish the streams and their boundaries. Release the readers while the user decides. A read failure leaves Skip and Keep Both available.

**The one path of an overwrite**, for a copy and a move:

1. Show the existing spelling, details and permission warning from an issued plan. Hold both folders, the source (with the right to delete for a move, sharing only reads) and then the old file. Check identities, stamps, exact spelling, named streams, access lists and one link. Read-only, encrypted and online-only files, links and folders get no overwrite choice. 本機磁碟沒有檔案身分時（exFAT、FAT32），兩個檔案能同時開啟、其中一個有修改權限且彼此都不分享該權限，即視為兩個檔案。來源或目的地在伺服器上時，兩邊的身分都要取得，否則不覆寫（`UnknownIdentity`，仍可略過或保留兩者）；排定與執行時都檢查。
2. Read the old contents again and check the digest. If the contents have changed, refuse before the first journal or file write, even when times and lengths agree. Hold the readers until the final checks before the rename. Write `Intended`, copy to a temporary name in the target folder, check the copy, give it the access list of the old file, flush, check again and write `TempComplete`. Where the target keeps access lists, the temporary file is first made private, before its first byte: a protected list with one line, full control for OWNER RIGHTS (S-1-3-4), read back, and the file is opened once more to prove that it can still be renamed and removed. A sharing violation on the rename probe can come from the active copy writer. Treat other probe failures as a stop, and restore the original list only on the same empty, single-link file with no named streams and the private list still in force. A share that denies permission changes can continue only after a denial on the initial request for write access to the list, or after a verified restoration on a denied change or probe. In both cases the temporary file must already have the exact access list of the old target. An unreadable list stops the copy. The exact list of the old file, bytes and protection, is kept from here on. A volume that keeps lists now and did not at the question, or the other way round, is refused.
3. Compare source and temporary file byte by byte, every stream, for a copy too.
4. Look again at both folders, the old file, the source, the temporary file and the proof, and at whether a cancel was asked for. Release the readers of the copy but keep its handle. For local ReFS, open a second reader of the old main stream by handle before closing the guard. It blocks writes but shares delete. Keep it open through the POSIX rename. Refuse if the handover or the size check fails. For a plain rename, close the guard just before replacing because an open reader would prevent the rename.
5. A clear refusal (the name is taken or in use, access denied, invalid name, another volume, not empty) means that the old target stays in place. Keep any remaining temporary file. After any other answer, disk full included, look once: the new file under the name with one link means done; the temporary file still there and the old file under the name means failed; anything else, or no identities to tell by, is `Unknown`. Never rename a second time.
6. Windows can give the renamed file the creation time of the old one (name tunnelling); it is then set back once. Check the placed file by the same handle, its access list exactly against the one kept from the old file (a difference is `Unknown` and keeps the source), flush and write `Committed`. For a copy close it, open it once more by its name (trying again for a while if a scanner holds it) and check stamp, access list and that the temporary name is gone. A source that changed meanwhile is told. For a move go on with 3.1, which compares every byte of the file under its final name once more before the source is deleted.

**Limits of the last check.** For a plain rename, another program can change the old target after the guard closes. On local ReFS the additional reader protects the main stream against new writers but still allows name changes. There can also be changes to named streams or to the source before removal. The last check cannot exclude all such changes, and a change may be lost. The original measurement and decision of 2026-12-29 are in [transfer-measurements.md](transfer-measurements.md).

A move never loses a named stream: where the target keeps none it is refused (`CannotKeepStreams`), and so is an overwrite by a copy that would lose one. A volume that says it keeps no access lists has none to keep. A volume without named streams may round the times of a copy by up to two seconds. If the operation fails or is cancelled before the rename, keep any remaining temporary file and report its possible location for inspection. A confirmed replacement has no undo record.

**Checks before implementation.** F62 observes name sharing separately from data sharing. It checks that holding the old file with read and delete access and sharing only reads blocks a second change handle. It also checks a non-replacing rename, a collision and a return to the original name. F63 checks both stream lists while the original pair is held, and checks them again after releasing the pair. Any additional stream must invalidate the proof. F64 uses the first callback identity of the actual copy, reopens the held temporary file and compares the ordered access entries and protection bit. It checks both full and change-only shares. None of these tests authorises replacing an item by its name alone.

F66 exercises the operation layer. Open the original through the held folder with read and delete access and only read sharing. Refuse recalls and reparses. A generic reopen does not grant this role. The temporary file must be the separate, single-link object from the first copy callback, held for finishing. Both are ordinary files with known identities on the same volume. Read and, only if necessary, change the temporary DACL by handle. Check it again, including ACE order and protection, and verify that the original did not change. A failed attempt may still have changed the temporary permissions. Never publish such a copy as a fallback.

F69 and F70 overwrite by a copy and by a move on each kind of storage where that is offered, and on a share of exFAT check that it is not offered and that both files stay as they were; F86 overwrites within one volume. F71 shows that nothing is overwritten on a ReFS share. F73 keeps the target open or mapped elsewhere, F74 makes it read-only, F76 checks that the access list of the old file and the streams of the new one are there afterwards, F77 cancels, F82 changes the target after the question, and F87 reaches one file by two paths.

F88 uses the operation layer with disposable files in 21 cases, on one volume and in both directions between two volumes. It checks the destination spelling, all streams, DACL and protection, journal, progress and file identities. It covers confirmed copies and moves, cancellation with a prepared copy, cancellation during the second comparison or immediately before removal, and a one-bit difference in the main stream before the rename or in the named stream after it. These tests cannot establish recovery after power loss.

### 2.6 Rename and move on one volume
- Open the source with `DELETE | FILE_READ_ATTRIBUTES | SYNCHRONIZE`, verify, and rename on the same handle without replace.
- Move uses `RootDirectory` = target folder handle locally. On the SMB wire that field must be zero [D]. Whether the client translates it is [T]; otherwise pass the full name from the held target handle.
- `STATUS_NOT_SAME_DEVICE` selects the cross-volume path. Volume serials are only used for the plan.
- **Case-only rename** works without replace. [D]
- **Trap:** renaming one hard link onto another link of the same file removes a name even without replace. [D in the algorithm] Refuse when the target has the same ID and is not a case-only change.

### 2.7 Links
| Tag | Treatment |
|---|---|
| Name surrogate bit `0x20000000` (symlink, junction, mount point) | A link. Rename, same-volume move and permanent delete act on the link through its own handle. Never entered |
| Dedup, WOF | Ordinary file |
| Cloud | Ordinary file with the offline rule |
| Any other tag | Refused |

A link inside a tree being moved across volumes is not copied, so its source folder stays and the result says so.

### 2.8 Same file, folder into itself
- Same file: equal `FileIdentity`. This also covers subst and `\\localhost`, provided the server passes real IDs [T].
- Folder into itself:
  1. Compare the source ID with the target's ancestors from its final path.
  2. While scanning the source, stop if a child has the target folder's ID. This catches aliases where the share root hides the ancestors.
  
  Both happen before anything is written.
- Second net: the source is held without sharing delete, so replacing it with itself fails.

### 2.9 Reading a drop from Explorer

These are test requirements. See the [handoff](HANDOFF.md) for actual Windows results.

F93 and F94 test the file list before it can become a request. Ask for Unicode CF_HDROP in global
memory only. Copy at most 8 MiB while the block is locked. The input must be one complete list of
ordinary drive paths with one parent. A malformed name, ambiguous spelling, extra data or missing
terminator rejects the entire list. Never turn an unexpected file medium into a request to delete it.
A clipboard copy, a cut in this window and an incoming drop are separate operations.

F95 through F97 check the actual directories and entries, independently of the path spelling. Use the
same fixed NTFS and handle checks as the recycle inspection. Read the entire source directory through
the held folder, including later pages that might contain a case twin. Keep every selected main stream
open while checking the identities again. At most 1,024 files can be held in one inspection. Release
all handles on return, including on cancellation or refusal. Neither this inspection nor a new matching
inspection gives permission to copy. A confirmed operation must obtain its own guards.

F98 checks the reparse flag on an ordinary file and separately on a test link with a locked target.
Links remain ineligible. No drop target is registered by these checks.

F99 through F105 exercise the copy engine on disposable data. Release the handles during confirmation.
For each suggested name and once again at submission, hold both original directories and every selected
file, repeat the full inspection and compare the identities, locations, order and stamps. Do not start
the batch if that fails. A new operation needs a new plan and new answers. A drop cannot supply a
clipboard selection, a cut or a move.

Use the existing copy, conflict, journal and replacement rules. In the drop path, require fixed local
NTFS and normalised volume GUID paths, refuse shared writers and request no delete access on the
source. A replacement goes the way of 2.5. Keep the original sources. If cancellation comes after the first success, report that
success separately. A worker setting warning must not discard a completed result. An interrupted copy
can leave a temporary name for inspection. Report it without assuming ownership of its contents.

F106 calls the native x64 IDropTarget slots with signed screen coordinates. F107 checks that each
private child window has its own registration on the owning STA. Retire the target before revoking
and revoke before destroying the child. Never take over another registration. F108 uses the shell
folder's data object on the same STA. These tests do not register a target in the main window.

On entry and on hover, offer at most Copy and do no work on the provider. On release, require both
the previous offer and the current intent to permit Copy. Read the bounded file list synchronously
during the borrowed call. The recipient receives only a private copy of that list. Check the visit
again after the provider returns. Discard interrupted visits and results older than two seconds.
This check cannot interrupt a blocked provider. Drop reports no completed effect to the source.
No file changes can start until the destination and the entire list pass inspection and the user
confirms the operation. Window integration and cross-process behaviour still need separate tests.

## 3. Move to another volume

**Where.** Each side is NTFS, ReFS, exFAT or FAT32, on this computer or on a server. If either end is on a server, require both file IDs to authorise source removal. After placing a new copy with a missing ID, check the names and keep the source. Report the reason as unknown identity when the names still match. Record `SourceKept` without a removal proof or undo. The window warns before a server overwrite or a cross-volume move involving a server, after the choices are known. `Prepare` still refuses a different volume; `PrepareInteractive`, which the application uses, plans the verified move of 3.1.

**Original proposal.** The verified paths in sections 2.5 and 3.1 supersede these preliminary steps. They never delete a temporary file to recover an interrupted transfer.

1. Before copying, open the source once with DELETE to check the right, then close it.
2. Do 2.4 steps 1 to 6. The source must be opened without write sharing, with no fallback, and a file that somebody has open for writing is refused (`MayRemoveSourceAfterCopy`). The source is compared as in 3.1.
3. Rename, then `FlushFileBuffers` again on the same handle. Without this, the source removal could reach its disk before the target's rename reaches the other.
4. Close and reopen the target by name. Check ID, size, streams and time. Write `Committed`.
5. Remove the source through the handle that was held since before the copy (3.1). Shown by F50.
6. Compare ID, size, modified and changed time with the stamp taken before the copy.
7. Equal: clear read-only if set, then `FileDispositionInformation`. Different, or not openable: keep the source, `CopiedSourceKept`.
8. Remove source folders bottom-up, only when empty, never recursively. A folder with its own named streams is kept and reported.

- **Source changed during a copy:** delete the temp, `Failed(SourceChanged)`, the target stays untouched.
- **Cleanup rule for stage B:** never delete a temp automatically if its source is missing or its journal reached `TempComplete`. It may be the only copy.

### 3.1 Comparing the contents

What decides is whether the last good copy of something could be lost (decided on 2026-12-24):

| Operation | Compared |
|---|---|
| Move to another volume, any source | Always, before the source is removed. There is no switch |
| Copy that replaces a file, any source | Always, before it replaces |
| Plain copy | No |
| Move or rename on one volume without replacement | Nothing is copied |
| Move with replacement, including on one volume | Before the rename and again after the rename, before source removal |

**Comparison during a move**. When the target is new, the engine places the copy at its final name, compares it and only then removes the source. The window shows the three steps "複製", "核對", "移除來源". Cancelling while it compares keeps both files and says so. When the copy was changed by somebody meanwhile, the source stays. A move that **replaces** a file follows section 2.5. Each comparison is bound to the held source and prepared copy. The second comparison covers the renamed object before source removal.

1. The handle of the source stays open from before the copy until the end. It has the right to delete, so that the source is removed through this same handle and never by its name. `CopyFile2` can read the file meanwhile (F50).
2. After the flush both files are read and compared byte by byte, named streams too. A source on a server is read past the cache of this computer (`FILE_NO_INTERMEDIATE_BUFFERING`); reading it from the cache would only compare the first reading with itself. A source on this computer is read through the cache, which shows the same pages as a mapping. A copy on a server is read past the cache as well, because the cache only knows what was sent. A copy on this computer is read through the cache: that proves what was written, and the flush brings it to the disk.
3. Then identity, size and times are compared again, and only then the source is removed or the file replaced.
4. If reading past the cache is not possible, reading fails, a byte differs or the user cancels, the source and the existing file stay.
5. The window says "正在核對", and the bytes of the comparison count in the progress.

**Lifetime of the check.** Both proofs require the original two handles, in order, open for data and sharing only reads. On success the proof owns the copy and holds the named streams of both files. The caller keeps the source open. A failed check leaves both handles with the caller. Only the byte comparison of all streams can give a removal proof. A confirmed ordinary copy that loses a stream never gives one.

Where both file IDs are complete they must differ. Without them, both handles must keep writers out and the handle of the copy must have the right to write, which two handles on one file cannot. A read through the last partial sector can return short. Check its end against the stream handle's own length. At issue and before use, check each held stream handle and its length. Then query the stamps and stream lists, copy first and source last. Only the original pair may use a proof. A failed recheck on that pair retires the proof permanently, even if the next query succeeds. Dispose the proof to release its handles. If the final rename changes a stamp, compare again before any removal. The verified move adds the following checks before removing a source.

**The end of a move**, to another volume or replacing a file. The copy has its final name, is flushed and is on the journal. Compare every byte through the handle that has been open since it was made. Then look at both folders, both names and stamps, ask `MayRemoveSourceAfterCopy` and whether a cancel was asked for, and delete the source by the handle that was compared. Where a file was replaced, the access list of the new one is compared once more just before. Before the delete, a cancel or a clear refusal keeps both files (`CopiedSourceKept`); a lost proof or a changed file keeps the source. An answer that is not a clear refusal is `Unknown`. When the delete was accepted, close our handles and look for the name: gone means done. While it is still waiting to be deleted because another program has the file open, look again up to 20 times, 100 ms apart, then `Unknown`; never delete a second time. After `Unknown` the batch stops. Source removal and completion are recorded separately.

F72 moves to a new name in both directions, F75 refuses to lose a stream, F78 has a view of the source mapped, F80 has another reader on it and F83 a writer. F79 adds Keep Both, cancellation, a writable view and one wrong bit injected into a read buffer of the main or named stream. These tests do not establish recovery after power loss. The application requests this path through `PrepareInteractive`; `Prepare` alone does not.

**From this computer to a server.** Flush the copy and keep its handle open through comparison and removal of the source. Check its final name separately against that handle. Read the contents back from the server and check identity, size, times and the list of streams. An inconclusive check leaves the source in place. Measure the cost on a slow server before considering any change.

**What is a server:** mapped drives and UNC paths alike, asked from the open handle and not from the path. When that gives no clear answer it is taken as a server.

F65 exercises both directions between a second NTFS volume and a local folder or a share on the same computer. Set creation and last-write times, flush, rename without replacing, flush again and close. Reopen the final name and check the same ID, exact times, contents and byte count including the named stream. Test moving the held source aside and restoring it, leaving both files. An open source and a successful byte comparison by themselves do not authorise automatic cleanup.

## 4. Recycle bin

The [separate Windows trial](https://github.com/cct08311github/fast-files/blob/01502be192b96b88c8c53d8a8bf6975096ee9c48/docs/recycle.md) records the verification steps and is still pending. Until the checks and independent review pass, the application permits neither recycling nor permanent deletion. A failed recycle request must never turn into a permanent deletion.

**Read-only preflight.** F84 inspects one ordinary local file and its parent twice. It tests refusal of stale input, links and redirection. Unit tests also cover ambiguous names. The bounded UTF-8 message describes only a candidate. It includes the volume GUID, full identities, times and attributes. Keep the message in memory. Never log its values or include them in public results. Missing evidence, elevation or a policy veto rules out a candidate. Record when the host cannot exercise the eligible round trip. No shell action is enabled by this preflight. Per-volume settings, the warning for large files and the final held-object checks remain to be proved.

F90 keeps the old objects alive and changes the file or parent behind an identical listing row. Test
the file and parent IDs independently. F91 checks a drive letter on a new test VHD against its mount
point before creating the test file. A path through the mount point must be refused. If policy or
elevation blocks a candidate, the eligible packet comparison is **untested** on that host. F92 reopens
the same checked parent for listing without sharing deletes. Verify a conflict in both directions,
including during the final checks, and release on return. These checks do not hold the objects through
a later confirmation. Before enabling recycling, bind the confirmation to the observed objects and
revalidate them in the helper.

**When the app may ask Shell.exe to recycle** (all must hold):
- `DRIVE_FIXED`, NTFS, local after resolving subst
- the name is `IsExact`, without control characters, and the full path is under 260 characters [T whether longer works]
- `NoRecycleFiles` policy is not set
- the item is not a link, until [T] proves only the link is moved

Everything else is refused for recycling and offered as permanent delete, which needs `Confirmed.PermanentDelete`. This covers servers, USB sticks and `a.txt.`.

**Shell.exe `recycle`**
1. Input is NUL-separated: folder path, folder ID, then name, ID, size and time per item.
2. Shell.exe itself opens and holds the folder as in 2.1 and checks every ID. The path given to `SHCreateItemFromParsingName` comes from its own handle.
3. Flags: `FOFX_RECYCLEONDELETE | FOFX_ADDUNDORECORD | FOF_WANTNUKEWARNING | FOF_NO_CONNECTED_ELEMENTS | FOFX_NOCOPYHOOKS`. Do not set `FOF_NOCONFIRMATION`, `FOF_SILENT` or `FOF_NOERRORUI`, so Windows can still ask.
4. `PreDeleteItem`: return `E_ABORT` unless `TSF_DELETE_RECYCLE_IF_POSSIBLE` (0x80) is set. An error cancels the item and all later ones. [D] Check the ID again here.
5. In [PostDeleteItem](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nf-shobjidl_core-ifileoperationprogresssink-postdeleteitem), first check the result for this item. A success code can also indicate a skipped item. Require explicit evidence that deletion occurred. A null result object after a failed or cancelled request does not prove deletion. On a successful deletion, a null object indicates permanent deletion and requires a prominent warning. Otherwise verify the recycled item's identity.
6. Always query [GetAnyOperationsAborted](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nf-shobjidl_core-ifileoperation-getanyoperationsaborted) after attempting the queued operation. The return code alone cannot confirm completion. An uncertain result requires inspection, never a second attempt or a fallback to permanent deletion.

**Limit of the guarantee:** the flag says "if possible". No documented call promises beforehand that an item will fit, so an oversized item depends on Windows' own warning. CI must prove that the warning appears and that the file still exists while it waits. If not, recycling must be refused above a measured size.

**Remaining race:** another program could swap the item between check and move. The swapped item would be in the bin, not lost.

**Permanent delete (Core):** open by handle with `FILE_OPEN_REPARSE_POINT`, check the stamp, recurse only into ordinary folders, delete bottom-up with `FileDispositionInformation`. No POSIX delete, so files in use stay visible.

## 5. Undo

| Operation | Undo | Checks |
|---|---|---|
| Rename, same-volume move | Rename back, no replace | Parent ID, item ID, size, time; old name free |
| Create folder | Retain under a fresh name in the same folder and offer restoration | Original creation record, parent and folder IDs, timestamps, no children or named streams |
| Cross-volume move | Move back per file by section 3 | Same, against the result stamp |

- The attributes Archive and Normal are not compared: Windows may set Archive on a rename.
- A new folder needs valid creation, last-write and change times. Check all three before writing the intent and again on the held folder. Keep it if any named stream exists or the stream list cannot be read. Read the children through a second handle to the same folder. Recheck the held folder and cancellation after enumerating the children and streams. A late write stays with the original object.
- A changed stamp, a named stream or a nonempty folder retires the creation record, even if the folder later appears empty with the original times. Copies of the record share one attempt. A cancellation, a busy handle or a journal failure before the rename allows a retry. An uncertain outcome does not. Rebuilding the public fields from a log cannot grant a new attempt.
- For renamed and moved folders only the ID and parent are compared. Their time changes with their content, and renaming back loses nothing.
- **Refused:** unknown file ID, changed item, occupied old name, missing folder, anything that replaced a file, permanent delete, copy (decision 5). Recycled items are restored from the Windows bin.
- Every undo requires the record issued by the operation. Copies of the same undo record share one attempt, including for renames and same-volume moves. Check the kind, both parent paths and IDs, both names, the result stamp and how each item was reached against that record, then check the opened items. The journal alone cannot prove an original name.

A same-volume return checks the current normalized paths and the access route of the held file and folders before the intent and again before renaming. If the move back could carry broader permissions than a new entry in the original folder, or those permissions cannot be checked, it stops. Resolving an occupied name permits a fresh attempt only when the engine knows the original return has not been submitted. An uncertain result consumes the attempt. F89 is designed to check the exact spelling and single use of the record for local and shared items. See HANDOFF.md for its Windows run status.

When the listing supplied a creation time, compare it when preparing the interactive command and again on the actual source handle. A stale item does not suppress another item's permission warning. A matching time alone cannot establish identity.

For a move between two volumes of this computer whose files have identities, issue a single-use record in memory only after the move, both postconditions and final journal writes succeed. Check the original spelling, both parents and the moved item again. Never replace an occupied name. While comparing for the forward move, also compute a SHA-256 digest over the main stream followed by named streams in order. Check the exact stream list and sizes separately. Before the first write on undo, check this digest against the held file. Compare every byte again on the reverse move and require a matching digest before removal. The reverse move cannot itself be undone, and a move whose source had access rights of its own (6) gives no record, because undo would not bring them back. F81 exercises this route and its refusal cases.

### Keeping a new folder for recovery

The new decision replaces removal on undo and on an incomplete creation with retention in the same parent. Keep the original object, make the location clear, offer restoration without overwriting, and do not clean it up automatically. When the parent, item or recording of the intended change cannot be confirmed, leave it where it is and say what is known.

F60 tests the Windows prerequisites before the operations rely on them. Open a second handle for listing only, sharing deletion with the first handle, and check that both identify the same folder. Start a fresh enumeration with [FileFullDirectoryRestartInfo](https://learn.microsoft.com/en-us/windows/win32/api/minwinbase/ne-minwinbase-file_info_by_handle_class), then continue with FileFullDirectoryInfo. In the [returned entries](https://learn.microsoft.com/en-us/windows/win32/api/winbase/ns-winbase-file_full_dir_info), ignore at most one exact `.` and one exact `..`. Require an explicit end and stop on a child, an invalid response or any other error. Check named streams separately. A relative, non-replacing rename on the original handle must keep both a late child and a late stream. F60 also tests restoration on the local disk and through a share of the same computer.

Before moving the folder aside, record the intended recovery name. Undo writes `Intended` then `Finished`. An incomplete creation already has an intent, so recovery writes `Retaining` then `Retained` and keeps the original reason. Both use the original handle and a fresh name without replacement. Report a recovery location and offer an engine-issued restore record only after the rename succeeds. A lost reply leaves both possible names for inspection, never an instruction to try again.

Restoration checks the parent, folder, creation time, tag and path again, without requiring current contents to be empty. A conflict before renaming, or a definite local refusal because the name was taken or in use, allows another attempt. An uncertain change consumes the record. F34 checks undo and refusal to replace another item. F61 checks both undo and incomplete creation, including a late file and a late named stream, before and after restoration.

## 6. Warning about permissions
A same-volume move keeps the old permissions. [D: [KB 310316](https://learn.microsoft.com/troubleshoot/windows-client/windows-security/permissions-on-copying-moving-files)]

- Warn when the item, or for a folder also what it passes on to files or folders, allows an account a right that the inheritable entries of the target folder would not give a new item, or lacks one of their denies. CREATOR OWNER is read as the owner that a new item would get, which for an elevated program is the group of administrators.
- Warn when the owner of the item is neither the current user nor that owner, unless the target gives this owner full control anyway and refuses nothing.
- Warn when an allow stands before a deny in the item's list, because Windows goes by the order. Lists inherited over several levels can have that too; then the warning is one too many.
- Warn when a list or the current user cannot be read, or a list has an entry other than allow or deny.
- The list of the target is read again before **every** item, because it can change during a long run. When a warning became due that was not asked about, that item stays where it is. At the end the result says when the list changed.
- On a NAS where files belong to other accounts this warns on every move. The window therefore asks once for the whole batch, never file by file.
- Not covered: nested groups, share permissions, deeper items with their own DACL. The text must say "may".
- A move to another volume under a new name gives the file the list of its new folder. When the source keeps lists and the file has a line that is not inherited, no line, or a list that cannot be read, the user confirms this once for the batch (`LosesPermissions`); a new name that brings back the creation time of a file just deleted there is corrected as in 2.5 step 6. 覆寫會保留舊檔的清單，不另詢問。例外：移動覆寫的目的磁碟不保存清單時，來源檔案自己的權限會遺失，同樣要確認（`LosesPermissions`，Core 執行時也檢查），畫面寫明目的地無法保留權限。
- When the decision on a name determines whether this warning applies, resolve the conflicts before confirming the batch. Show the choices in the confirmation window. Count new names, including Keep Both, and overwrites that lose the source permissions because the volume supports no lists. F165 checks the exact consent and the refused operations on exFAT against a replacement on NTFS. 略過不需要也不會取得權限遺失的同意；覆寫只有在目的磁碟無法保留權限時需要。 Cancelling either dialog leaves all files untouched. Keep the original plan and bind the choices once, after confirmation.
- Exercise `ConflictDecisions`, the text and warning list used by `OperationConfirmWindow`, and execution with mixed new, skipped, renamed and overwritten files. Verify the checkbox is needed only for affected files. Run `dotnet test --project tests/FastFiles.Tests` and the Windows desktop checks.

## 7. What is on disk after a failure

| Step | Crash | Disk full | In use | Connection lost |
|---|---|---|---|---|
| Plan | Unchanged | - | Reported | Unchanged |
| Copying to temp | Old target intact, partial temp | Partial temp may remain | Nothing or partial temp | Partial temp may stay on the server; `Failed` |
| Temp complete, before rename | Old target intact, complete temp | - | Temp kept | Temp may stay |
| Rename | Old or new target, whole; temp only if not done | Not done | Old target intact | `Unknown`; check IDs later |
| After commit, before source removal (move) | Both copies | - | Both copies, `CopiedSourceKept` | Both copies |
| Source removal | Target whole; source there or gone | - | Both copies | Target whole; source unknown |
| Folder tree | Finished files whole; the rest not started | Same | That file reported, others continue | Stop at this item |
| Permanent delete of a tree | Some items gone, as confirmed | - | Those stay, with their folders | Stop, remainder stays |
| Recycle, Shell.exe dies | Item in place or in the bin; app checks by ID | Windows asks or fails | Item stays | - |

Power loss is covered only as far as the flushes reach. CI cannot prove it.

**What remains and cannot be excluded**
- A program that writes on the NAS itself past the share, or through a mapping there, is not seen. On this computer Windows refuses to open a file for replacing or moving while a writable view of it exists (2.5). The end check of size, times and identity still applies.
- Whether a server enforces sharing cannot be asked from here. A first version opened the file a second time and expected a refusal. The network layer of Windows very likely refuses that by itself when the file is already open on this computer, so the server is never asked. This is taken from the code of ReactOS, which rewrote that layer; it is not confirmed for Windows, and a share of the same computer cannot show it.
- Windows gives a file the old time of creation when a file of the same name was removed or renamed away shortly before, also by a rename onto that name. The time of creation is therefore never the only proof of anything.
- Between the last look and the replacing rename (2.5) or the removal of the source (3.1) somebody can still change the file; that change is lost.
- If a path was diverted in spite of the anchor, an empty file can exist elsewhere for a moment before the check cancels the copy.
- A folder deleted and made again within about 15 seconds can get its old time of creation from Windows. This matters for deleting: before that is built, the listing needs the file number or the user must confirm the folder that was really opened.

## 8. Tests

**macOS and Windows:** the engine against an in-memory `IFileSystem`. A wrapper stops before and after every single call. After each stop: the source content or the target content exists whole, no final name has partial content, and nothing outside the test changed.

**Windows CI only:** the real layer. System tests run when `FASTFILES_SYSTEM_TESTS=1`; with it set, a missing requirement is a failure, not a skip.

| Rule | Test | Where |
|---|---|---|
| Temp first, no broken file | Stop at every step; a child program ends itself at step N | Both; Windows |
| Time kept, target's permissions, old permissions on overwrite | Compare time and DACL; share with "Change" only | Windows |
| No answer = no overwrite; changed target | Default answers; change target after the plan | Both |
| Source removed only after success | Fault at flush, rename, verify; change source mid-copy | Both, Windows |
| Never silently permanent | Bin off by policy, tiny bin, plain delete | Windows |
| Links | Delete, move and scan junction and symlink; target unchanged | Both, Windows |
| Swapped folder | Rename or replace parent and ancestor at every hook; empty target to junction | Windows |
| `a.txt.`, NUL, newline | Delete `a.txt.`, `a.txt` stays; local and share | Windows |
| Internet mark | Bytes equal after copy, both kinds of move, overwrite | Windows |
| Undo refused | Change file; alter each record field | Both |
| Same file, into itself | subst, `\\localhost`, junction, hard link | Windows |
| Case-only rename, over 260 characters, Chinese names | Direct | Windows; partly both |
| Old listing | `Selection.From` refuses | Both |
| Disk full, second volume, FAT | Small VHD made with `diskpart`, file inside the test folder | Windows |
| Connection lost | Local share, `Close-SmbSession` during a slowed copy | Windows |
| Main program's loaded parts | Module list after recycling | Windows |

- Whether `diskpart` VHDs and SMB sessions work on the hosted runner is [T]. `New-SmbShare` is already used in `check-windows.ps1`.
- Recycle tests use the VHD, so they never touch the user's bin.
- Each test creates its own folder with a marker file. Cleanup refuses without the marker and never follows links.

## 9. Commits in order

First let the uncommitted change in the tree land. Sizes are code + tests, estimated.

| # | Content | Main files | Lines | Review focus |
|---|---|---|---|---|
| 1 | Types, `Selection`, new-name rules | `Operations/Types.cs`, `SafeNames.cs` | 200+150 | Defaults are safe |
| 2 | Native layer and **fact tests** for every [T]; VHD and share fixtures | `Operations/Native.cs`, `WindowsFiles.cs`, `IFileSystem.cs`, workflow | 450+400 | Access, share, struct layout |
| 3 | Fake file system, fault wrapper, rename, create folder, undo | `FileOperations.cs`, `Undo.cs` | 300+300 | Identity checks |
| 4 | Same-volume move, into-itself, permission warning | `Planner.cs`, `Permissions.cs` | 300+250 | ID and DACL logic |
| 5 | Copy one file | `CopyFile.cs` | 300+300 | Order, temp retention |
| 6 | Overwrite | `Replace.cs` | 200+250 | Guard, DACL, server path |
| 7 | Folder trees, merge, KeepBoth, links | `Planner.cs` | 250+250 | Never enters links |
| 8 | Cross-volume move and undo | `MoveAcross.cs` | 200+300 | When the source is removed |
| 9 | Permanent delete | `DeleteItems.cs` | 150+200 | Recursion |
| 10 | Recycle | `Shell/Recycle.cs`, `Helper.cs`, `check-windows.ps1` | 350+200 | COM tables, warning, protocol |
| 11 | Crash program, full failure matrix | `tests/FastFiles.Crash` | 50+250 | Covers section 7 |

Commit 2 is a gate. If a fact is wrong, change the design before continuing. Commits 5, 6, 8, 9 and 10 need two reviews.

**Left out:** queue, pause, parallelism, resume, elevation, copying owner/SACL, recreating links, overwriting read-only files, restoring from the bin, FAT-specific support. One file at a time will not meet the robocopy target for many small files; that belongs to stage B.

## 10. Decisions

Decided by the coordinator of the project on 2026-12-24. They are defaults, not answers of the owner, and are listed when the program is handed over.

1. **Old permissions cannot be kept when overwriting:** do not overwrite; offer to keep both.
2. **Overwriting on a server** (superseded by 2.5): one rename. Directly before it the identity, size and time of the target are compared again with what the user was shown; if they differ, stop and ask again. A file that someone has open for writing is not overwritten. A very short gap remains and is stated in the manual.
3. **A file that is open elsewhere:** may be copied; if its size, times or identity change meanwhile the copy is discarded and listed. Windows updates the time of change only surely when the writing handle is closed, so "no change seen" proves nothing: a copy made while somebody had the file open for writing is marked "複製時檔案正在使用，內容可能不一致" for that file, and never replaces an existing file; both are kept. A move that removes the source refuses it. For plain copies from a server the result says once for the whole batch that changes by others at the same time cannot be excluded there; marking every file would only teach the user to overlook the mark.
4. **The target cannot store the internet mark or other streams:** ask once for the whole batch before copying; refuse a move and say why.
5. **Undo of a copy:** not offered; the window says why.
6. **Links inside copied folders:** skipped and listed.
7. **Files that are only online:** not handled yet; the reason is shown.
8. **Every copied file is flushed to the disk.** Many small files are compared with robocopy; a large difference is reported, not removed by relaxing this.
9. **Before the source of a move is removed:** size, streams, time and a successful flush are checked. The contents are compared byte by byte, wherever the source is. Replacing a file by a copy compares as well (table in 3.1).
10. **Items too large for the recycle bin:** rely on the question of Windows if the tests prove that it always appears; otherwise do not recycle above a fixed size and ask for a permanent delete.
11. **The target folder must not be exchanged during a copy:** the anchor and the checks after it are always used. On a server it cannot be proven that they hold, which is said in the manual. The risk that remains needs somebody who may already write in that target folder, and a server that does not keep to the rules of sharing: then a temporary file with a random name can land elsewhere. The folder is read again after the copy, and on any difference the operation stops and gives no final name.

## 11. What the tests on Windows showed

GitHub's Windows runner (f3cb3e7): all 32 facts in 67 cases ran on NTFS and through a share of the same computer. 353 checks hold, 9 differ. The share is served by Windows; **Samba and NAS devices are not covered.**

Holds, on the disk and through the share unless noted:
- A held folder and its parents cannot be renamed or removed (F01). A retargeted junction above does not move the handle (F04). A temporary file inside keeps an empty target folder from becoming a junction (F06).
- `a.txt.`, `a.txt ` and `CON.txt` stay separate files (F07), also through derived paths (F26). Rename, move and delete act on a link itself (F14). Moving with `RootDirectory` works over the share as well (F12).
- The guard is refused while another program uses the file (F17), and with it open nobody can write to the target (F16, disk). A changed target is seen at once through the share by identity, size or time (F21).
- Permissions set on the temporary file survive the replace (F22). A share that only allows changes refuses to set them (F23). Copies take the permissions of the target folder (F27).
- `CopyFile2` keeps the internet mark, streams, modified time and the hidden attribute (F25). Volumes without streams are recognised before copying; there the mark would be lost silently (F31).
- Another volume (F29) and a full disk (F30) fail clearly and leave other files alone.

What `OBJ_DONT_REPARSE` really does (F08): it refuses a junction or folder link **in the middle** of a path and a followed one at the end. It does **not** refuse a link that is opened itself with `FILE_OPEN_REPARSE_POINT`, which is how children are opened here. So for children the tag read from the handle is the only protection, and it was shown to refuse alone. Every step that opens a child must read the tag. A plain drive letter does not trip the flag, a `subst` drive does.

Differs, and what follows:
- F07: the server refuses to create, open or delete `NUL` and `COM1` with 0xC0000022, and nothing else is touched. Such names on a server are reported as not possible, never retried under another name.
- F19: the POSIX replace over a share answers 0xC000000D instead of 0xC00000BB; the target stays the old one and the classic replace works. The program does not try the POSIX replace on servers, and treats **any** failure of it as "not replaced".

Learned beside the expectations:
- F32: when the connection broke, `CopyFile2` failed with 0x8007003B and left a temporary file on the server that already had the **full size** of the source (67108864 bytes). Size therefore never proves that a copy is complete. Only the successful return of the copy followed by the flush does. The journal must know the temporary name before the copy starts, and leftovers are never offered as a finished copy.
- F32: the held folder answered again after the session was closed, because Windows reconnects by itself. During the gap nothing was held. On a server the identity of source, target and folder is read again right before the rename and before any source is deleted.
- F31: FAT32 and exFAT, as on most USB sticks, give no file identity. "Unknown" means "may be the same file", so overwriting there is refused and "keep both" is offered, which was the rule then. Since 2026-12-29 the handles held tell two such files apart (2.5).

Second run (2aea69d), with the expectations changed to the behaviour above: 372 checks hold, none differs, 32 are only noted. New in it:
- F31: the older 64-bit file index is no way out for FAT32 and exFAT. It is there, but a rename changes it (FAT32 400020 to 4000A0, exFAT 54060 to 540C0), so it cannot tell whether a file is still the same one.
- F31: the final path of one file was the same for another case, an 8.3 name and a `subst` drive. That is noted only; nothing relies on it. Mapped drives and server names were not part of it.
- A volume serial number of 0 also means that there is no identity.

### Runs of the operations themselves

**51580885142 (33bd0a1), 400 tests, 6 failed; 51585938197 (551affe), 461 tests, 3 failed.** Each on the disk and on a share of the same computer. No file was lost or replaced.

- **The internet mark stopped a copy.** In the callback of `CopyFile2` the destination handle of every named stream refuses to be read (error 5); the handle of the first stream can be read. Every downloaded file was therefore refused. Now only the first stream has to be readable, and files with a mark, read-only files, both, and files with two streams are copied whole.
- **Archive is set late.** After a rename of a file without that attribute the open handle still shows it missing, and a new handle shows it set. Undo no longer compares it.
- **Time says nothing about a mapping.** Writing through a mapping during a copy left the times of writing and change as they were, on the disk even after closing. The copy held the new content and was marked as made while the file was open.
- **The anchor holds** against moving, deleting and deleting with POSIX semantics, on the disk and on the share of the same computer. For real servers this proves nothing (decision 11).
- Still open after the second run: a warning about permissions between two like folders, and different reasons when a new folder that is not empty is not removed. The next run (51588912062, e9b7c86) showed that the second is chance and has nothing to do with the share.

**51588912062 (e9b7c86), 840 tests, 4 failed; 51590348630 (3e120cb), 913 tests, 1 failed.** The operations were changed only for the second.
- **The false warnings had the cause that was guessed:** what an elevated program makes belongs to the group of administrators. They are gone.
- **A writer with only a mapping left** (F44): on the disk and on the share of the same computer, a file cannot be opened sharing only reading while such a writer exists (error 32). It therefore counts as in use. FAT and exFAT were not tried.
- **Step 5 of section 3 works** (F50): a source held with the right to delete can be copied, read again and removed through the same handle.
- **A copy inside one server** can be done by the server itself. 5 MB came in a single step. That cannot show how fast cancellation between steps is.

### Progress, cancellation and comparison

GitHub Windows runs 51595796664 (`0aa5a47`) and 51916230376 (`cec97a0`). The share was on the same computer. The figures include no separate NAS or network link.

- In the first run F53 reported 16 MiB steps inside the share and 1 MiB in the other three directions. Cancellation during those steps took 1–12 ms to return. After the last step the flush gave no further progress for about 0.24 s at 64 MiB and 0.96 s at 256 MiB. A cancellation there still had to wait. Show "仍在進行" after a second without news and keep "正在取消" until the operation returns.
- F54 could rename the copy and remove the source while the named streams were held. A rename can change a timestamp. Recheck the proof before removal and compare again if needed.
- F55 timed the copy including its flush, then a byte comparison. Each cell gives copy / comparison in milliseconds. These are individual observations. Even if comparison takes longer than copying, a move to another volume always requires it.

| Run | Destination | One 512 MiB file | 1,000 files of 4 KiB |
|---|---|---:|---:|
| 51595796664 | local | 2,568 / 132 | 912 / 133 |
| 51595796664 | share | 3,283 / 3,657 | 4,570 / 1,939 |
| 51916230376 | local | 2,269 / 122 | 966 / 126 |
| 51916230376 | share | 2,672 / 1,052 | 4,692 / 2,024 |

### Rechecking the proof and local volumes

Run 51918337177 (`fa3e918`) passed all 56 tests in 115 cases. The files, share and virtual disks were on the Windows runner.

- F49 got error 87 for both an unaligned length and an unaligned offset, locally and on the share.
- F54 blocked writes to both main and named streams. After release the writers could change those streams. All twelve renames of equal copies invalidated the proof. The test checked the identity of the renamed copy and compared the bytes again before removing the synthetic source through its original handle.
- On both FAT32 and exFAT virtual disks F56 saw zeroes for the file and volume in the file identity. A separate volume query gave the same serial for the folder and its file. The older file index changed on rename. Even a one-tick increase of the chosen last-write time read back two seconds later. Neither the time nor the serial identifies a file.
- On both disks a writable mapped view left on its own prevented an open sharing only reads (error 32). A held reader prevented writing, renaming and deleting (32), all of which succeeded after release. Ordinary copying and a move on that same disk preserved the data. No undo was offered for the move and the comparison refused to authorise source removal (`UnknownIdentity`). This gives no approval for a move across volumes.

### Retrying a folder undo

Run 51922716138 (`5150862`) had one difference in F34 on local storage. After a refusal, the second attempt succeeded on an empty folder that had been used. Section 5 now accounts for the first refusal independently of timestamp resolution. F34 still requires both refusals and a successful undo of a freshly created empty folder.

Run 51924707019 (`07af33e`) passed F34 on the local disk and on the same computer's share. Both showed no named streams for a new empty folder. Each reported the three-byte stream added to a folder, refused its undo and preserved the contents. Both also refused the second undo of the folder that had held a child and removed the unused folder on its first undo.

### Keeping a temporary file open

In F56, run 51933613359 (`e6fb2f3`), both FAT32 and exFAT allowed a second handle to the first stream during the copy. After the copy, reopening the object with the rights needed to finish succeeded. After a rename, reopening it still reached that object at its new name. This applies to a temporary copy only. What replacement and removal need with incomplete IDs is now in 2.5 and 3.1.

Run 51936512927 (`7cf0883`) confirmed F56 with the open-reparse-point flag on both volumes. The regular copy and the read-only copy kept their bytes and read-only state.

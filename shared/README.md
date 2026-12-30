# Shared by FastFiles and FastEdit

Data and rules that both programs must follow alike, in no programming language. Each program tests itself against these
files. `.gitattributes` keeps Git from changing their line ends, because files are checked by SHA-256.

| File | What it is |
|---|---|
| `folding.txt` | Characters that are found as the same. Its header has version, date, sources, licences, counts and SHA-256. |
| `folding-cases.json` | Pairs of texts that must fold to the same (`equal`) or not (`unequal`). |
| `runnable-endings.txt` | Endings of files that run or install something, one per line. A test compares it with the list in the program. |
| `version-names.json` | Cases and main rules for names of versions. Written by FastEdit's project, not changed here. |

## Folding

For **finding** only: filtering, searching, selecting, commands. It never decides that two names are one file, that a
name is taken or that a name is safe.

- A data line of `folding.txt` is one class: code points in hex, one space apart. All of them fold to the first one.
  Text after `#` is a comment.
- A UTF-16 unit that no line names folds to itself. One unit always becomes one unit, so a place in folded text is the
  same place in the text. Surrogates never change, so nothing outside the Basic Multilingual Plane is folded, also not
  its upper and lower case.
- To find a word in a text, fold both and compare unit by unit. Upper and lower case are already in the table; do not
  add a case function of the language.
- In FastFiles selection and custom filters, split alternatives on ASCII `;`. Recognise ASCII `*` and `?` as
  wildcards before folding the literals. Backslashes are literal, as are full-width `＊` and `？`. A plain word finds
  a substring, while a wildcard pattern matches the whole name. The pattern `*.*` also matches a name without a dot.
- Left out: what needs two units (half width kana with a voiced mark, "½", "ﬁ"), accents written as separate marks, and
  words that differ between Taiwan and the mainland ("軟體", "软件").
- All characters that one Simplified character stands for are one ("乾", "幹", "干"), so more is found than is meant.
- Six one-unit aliases cover ß and ẞ, İ and i, 衛 and 衞, 麵 and 麪, 値 and 值, 查 and 査. They take part in the
  same classes as the existing forms, including 卫 and 面. Preserve the original text and offsets in the results.
  Keep ß distinct from ss, and İ distinct from an i followed by a combining dot. Exact content search is unchanged.
  A match alone must never hide either file in a version stack.

Maintain the aliases in `tools/make-folding.py`. Run `python3 tools/make-folding.py <FoldingTable.cs of FastPdf>`
on macOS with the source pinned by the script, then run it again with `--check`. A wrong source must stop the
generator before it writes either file. Check the data in `folding.txt` and `src/FastFiles.Core/FoldingTable.cs`
against each other and compare every UTF-16 unit with the previous data. Only the six additional mappings may
change. Run `dotnet test --project tests/FastFiles.Tests` for `folding-cases.json`, filters, the name index,
exact and folded content search, and version grouping.

`folding-cases.json`: `{"version":1,"equal":[["發","发"]],"unequal":[["甲","乙"]]}`; fold both, then compare.

Made by `tools/make-folding.py` on a Mac (no download). `--check` makes it again and compares. Licences:
`../licenses/FastPdf-folding.txt` (MIT) and `../licenses/Unicode.txt` (Unicode License v3).

## Names of versions

`version-names.json` is the shared reference. Each case has `id`, `a`, `b`, `expect` and `why`. Test both orders. The
answer describes how the names look. It never proves identity, equal contents or permission to replace a file.

### Read a name

1. Require a valid new name under [SafeNames.IsNewName](../src/FastFiles.Core/SafeNames.cs). This excludes empty
   names, paths, devices, streams, trailing dots or spaces, prohibited characters, malformed UTF-16 and names over
   255 UTF-16 units. Also exclude names beginning with `~$`. The display rules for existing names are separate.
2. Fold as above. Strip any final sequence of `.bak`, `.backup`, `.orig` and `.old`. Remember the name without those
   endings and retain all the endings for comparison. Check the last extension before the backups against
   [runnable-endings.txt](runnable-endings.txt), even for a long extension. Only source code in the table below
   can qualify when that check matches.
3. For parsing marks, the ending begins at the last dot unless it is the first character. It has 2 to 17 UTF-16
   units including the dot. The part after the dot cannot contain a space, consist entirely of digits, or start
   with a digit and contain a hyphen. Thus `app.log.1` and `app.log.2` keep their numbers in the stem.
4. Recognise a leading `Copy of `, `副本 ` or `複製 `. Read at most eight trailing marks from right to left. Trim
   spaces, underscores, hyphens, dots, en dashes and em dashes between marks and at the end of the stem. The
   remaining stem needs at least two Unicode code points. A surrogate pair counts as one.

| Mark | How to recognise it |
|---|---|
| Version | `v`, `ver`, `version` or `版本` immediately followed by one to four groups of one to four digits separated by dots. A Latin marker cannot immediately follow an ASCII letter. No space or dot is allowed before the first digit. Also `第2版` or `第二版`. |
| Version word | 最終版 最終 定稿 定版 修正版 修訂版 初稿 草稿 may touch the preceding name. 修正 修訂 重跑 need a separator. English `old new draft rerun final` need an underscore, hyphen, en dash, em dash or bracket. A word may have a one- or two-digit count. |
| Copy | 複製 副本 拷貝 and `copy` follow the separated-word rules. A copy word can also precede a space and one to three digits. A bracket around one to three digits gives a number. It counts as a copy number only immediately after a copy word or with a copy prefix. |
| Full date | `20260105`, `2026-01-05`, `2026.01.05`, `2026_01_05`, `2026年1月5日` and corresponding three-digit Republic years such as `1150105`. Require a valid day, Gregorian year 1990–2099, and a Republic year of at least 100 when used. Optional 24-hour time follows an underscore, as in `_1430` or `_143005`. |
| Period | Gregorian year or year and month, such as `2026`, `202601` or `2026-01` (also dot or underscore), with a year from 1990 to 2099. A full date is tried first and a month and day last, so `2026` is a year and `1224` is not. |
| Month and day | `1224` counts only when a version, version word or copy word occurs among the trailing marks. A bracketed number alone does not qualify. Otherwise keep the month and day and everything to its left in the stem. |
| Series | One or two digits after an underscore, as in `_8`. Exclude media and counted things as described below. |
| Brackets | `() [] 【】 〔〕` can contain up to three marks, all within the eight-mark limit. Never split a bracket to fit. A nested bracket stays in the stem. Environment labels stay in the stem too. Other nonempty bracket text is a note, trimmed and compared in its original order. |

Check dates and periods before version numbers. For example, the years in `甲乙_v2025.docx` and
`甲乙_v2026.docx` make the pair `possible`. A bare month and day in `甲乙_v1224.docx` stays in the stem.
If that date shares brackets with other marks, keep the whole bracket in the stem. A Chinese edition uses
either Arabic numerals or Chinese numerals. A mixture of both or a repeated tens sign is not an edition.
The media exception for series numbers also applies inside brackets. A dot or spaces alone before an English word
do not make it a mark. For example, `leaf.copy.docx` and `leaf.docx` are different. A trailing `.old` is still a backup.

The start of a bracket's contents can also start a separated word. Environment labels are `prod prd test uat sit dev qa
stg staging`, 正式 測試 生產, optionally followed by digits, spaces, underscores or hyphens.

A series number cannot follow a stem ending in `step part page chapter ch vol no img dsc photo scan` or
步驟 附件 附表 附圖 章 節 頁 冊 卷 期 第 照片 掃描 發票. A preceding ASCII letter makes an English suffix part of a
longer word. For example, `part_1.sql` counts things and `notepart_1.sql` can carry a series number.

| Type | Endings without the dot |
|---|---|
| Documents | doc docx odt rtf ppt pptx odp |
| Code | sql cs java c cpp h js jse ts py pyw rs go php rb kt swift vb vbs wsf ps1 psm1 sh bat cmd pas pkb pks prc fnc trg html css |
| Media | jpg jpeg png gif bmp tif tiff heic heif avif webp svg ico psd raw dng cr2 cr3 nef arw orf rw2 raf mp3 wav m4a flac aac ogg opus wma aif aiff amr mid mp4 m4v mov avi mkv wmv webm flv mpg mpeg 3gp mts m2ts |

### Judge a pair, in order

1. Return `different` if either name is ineligible.
2. Return `same` if at least one is a backup and the folded names match after removing backup endings.
3. If stems differ, return `possible` when removing internal version marks such as `_v1_` makes them agree.
   Otherwise return `different`.
4. Return `possible` for different endings (including backup endings), ordered notes, periods or numbers in
   brackets without a copy word. Only the last series number can vary under rule 5. Compare all earlier
   series in order, including their written digits, keeping them distinct from bracketed numbers.
   A missing value on one side counts as a difference.
5. Outside documents and code, return `possible` for different dates, times or series numbers. In documents and
   code, return `possible` when both series numbers are present and more than five apart.
6. If neither name has a mark, a copy prefix or a backup ending, and only folding makes them alike, return
   `possible`. Differences in case, full-width ASCII or full-width space are allowed. Notes alone are not marks.
7. Otherwise return `same`.

### Groups and visibility in FastFiles

Leave out directories and every runnable ending, including scripts even when a pair of scripts is judged `same`.
When a reading includes a directory and a file with identical names, leave that file out of grouping too.
Join the connected components of `same`, including through intermediate names. A `possible` pair never causes a
join. Offer a suggestion for names sharing a stem after removing internal version marks when more than one
component remains. Apply the 200-file limit to each stack and to the whole suggestion separately.

A stack may start closed only when `Firm` is true and its order is not flagged unclear. For `Firm`, every file must have an empty `Unlike` list, and each pair
must differ in its set of explicit version numbers, version words with counts, copy marks or backup endings.
The original extensions must match, ignoring case, after removing only backup endings present in the
original spelling. Folding cannot supply a missing dot or change an extension to make a stack close.
Order and repeated marks make no difference. Neither do trailing zero components in a version (`v2` and `v2.0`).
Dates and series numbers alone never justify closing. `Unlike` marks original stem or note positions that differ
apart from case, even when folding makes them match.

Prefer non-backups. Use the highest version when all non-backups have numbers and the order is clear. Otherwise
use the newest modification time first. Flag unclear order when a lower version or an earlier comparable date
is newer, an unnumbered file is newer than the highest version, or a backup is newer or has a higher number than
all non-backups. Within one number, check word order against modification times too. `old` comes before a plain
name. Drafts precede revisions and revisions precede final versions. A count such as `final2` comes after `final`.

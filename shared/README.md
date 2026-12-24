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
- Left out: what needs two units (half width kana with a voiced mark, "½", "ﬁ"), accents written as separate marks, and
  words that differ between Taiwan and the mainland ("軟體", "软件").
- All characters that one Simplified character stands for are one ("乾", "幹", "干"), so more is found than is meant.

`folding-cases.json`: `{"version":1,"equal":[["發","发"]],"unequal":[["甲","乙"]]}`; fold both, then compare.

Made by `tools/make-folding.py` on a Mac (no download). `--check` makes it again and compares. Licences:
`../licenses/FastPdf-folding.txt` (MIT) and `../licenses/Unicode.txt` (Unicode License v3).

## Names of versions

> **Not up to date (2026-12-24).** The rules in the program changed after the review in
> `docs/reviews/2026-12-24-name-tools.md`; this section still describes the ones before. Until it is rewritten, the
> cases in `version-names.json`, the table of decisions in that review and the code win over it.

`version-names.json` wins over this text. Each case: `id`, `a`, `b`, `expect` (`same`, `possible`, `different`), `why`;
the answer is the same with `a` and `b` swapped. Run all cases both ways.

What FastFiles does beyond what the file says, so that FastEdit can answer alike:

**Reading a name.** Fold it (above). Cut off backup endings (`.bak .backup .orig .old`). The ending is from the last dot,
2 to 17 units with the dot, not only digits, without spaces. Take "Copy of ", "副本 " or "複製 " from the front. Then take
marks from the end, one after another (at most 8), separated by space `_ - .` or dashes:

- version: `v`, `ver`, `version`, `版本` and a number of up to 4 parts of up to 4 digits; `第2版`, `第二版`;
- words, which may carry a count of 1 or 2 digits: 最終版 最終 定稿 定版 final 修正版 修訂版 修正 修訂 初稿 草稿 draft 重跑 rerun old new;
- copy words 複製 副本 拷貝 copy, also "copy 2"; `(1)` to `(999)`;
- date: `20260105`, `2026-01-05` (also `.` `_`), `1150105`, `115.01.05`, each with an optional time `_1430` or `_143005`;
  a year 1990–2099, a year and month; month and day (`1224`) only next to a version, word or copy mark, else it and all
  before it are part of the stem;
- `_8`: one or two digits behind an underscore, unless the name before it counts things (step part page chapter ch vol no
  img dsc photo scan 步驟 附件 附表 附圖 章 節 頁 冊 卷 期 第 照片 掃描 發票), and never for pictures, sound and video;
- brackets `() [] 【】 〔〕`: marks inside them count as above; prod prd test uat sit dev qa stg staging 正式 測試 生產 (also
  with a number) belong to the name; any other text is a note.

What remains is the stem; it needs two characters.

**Judging two names**, in this order:

1. `different` if a name cannot be written on Windows, starts with `~$`, is a rotated log (`app.log.1`), ends like a
   program that is not source code, or has a stem of one character.
2. `same` if one is a backup and both are equal without the backup endings.
3. Stems differ: `possible` if they are equal once version marks in their middle (`_v1_`) are removed, else `different`.
4. `possible` if the endings differ, the notes differ, or the year or month differs or is missing on one side.
5. `possible` if the date or time differs or is missing on one side, unless the ending is a document (doc docx odt rtf
   ppt pptx odp) or source code (sql cs java c cpp h js jse ts py pyw rs go php rb kt swift vb vbs wsf ps1 psm1 sh bat
   cmd pas pkb pks prc fnc trg html css).
6. `possible` if the `(n)` without a copy word differ, also when one name has none: a download of the same name may be
   another file. Behind 複製 副本 拷貝 copy, or "Copy of " in front, `(n)` is the number of the copy and does not count.
   FastFiles has this in one line of `NameParts`.
7. `possible` if both have a `_8` number and they are more than 5 apart.
8. Else `same`.

Pictures, sound and video, which never have `_8` numbers: jpg jpeg png gif bmp tif tiff heic heif avif webp svg ico psd
raw dng cr2 cr3 nef arw orf rw2 raf mp3 wav m4a flac aac ogg opus wma aif aiff amr mid mp4 m4v mov avi mkv wmv webm flv
mpg mpeg 3gp mts m2ts.

**Groups.** The connected components over `same`: files in between join 8 and 80. `possible` never joins. Suggestions are
all files whose stems are equal without middle version marks, when they fall into more than one group.

**Limit.** A group or a suggestion of more than 200 files is not offered: that is a series, not one document.

**FastFiles only.** Folders and files that can run, scripts too, are never put into a stack, although two scripts can be
judged `same`.

A stack says that its order is unclear, and then shows the newest file, when a lower version number is newer than a
higher one; when between files of one number the words disagree with the times (old before new; 初稿 草稿 draft before
修正 修訂 重跑 rerun new before 最終 定稿 定版 final; "final" before "final2"); when an "old" file is newer than one of
the same number without any word; or when a backup is newer, or has a higher number, than every file that is no backup.

Where stems or notes in brackets are one only by folding (乾料 and 幹料), each file of the stack carries the places that
differ, so that they can be marked.

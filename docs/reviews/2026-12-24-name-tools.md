# 檔名工具審查與處理決定（2026-12-24）

審查：Fable，獨立進行，沒有參與撰寫。對象：commit e9b7c86。報告原文在後半。

## 處理決定

原則：**版本疊是整理畫面的建議，不可讓人漏看檔案。** 判定（`same`）與要不要收合分開。

| 項目 | 決定 | 實作狀態 |
|---|---|---|
| 高 1 只靠摺疊才相同 | 採用。兩邊都沒有任何記號，而原名不只差大小寫或全半形時，最多 `possible` | 已實作 |
| 收合條件（新） | 疊只在每個檔案都靠明確的版本號、版本用詞或複本字樣相連時才預設收合。只靠日期、只靠 `_8` 這類數字，或 `Unlike` 不是空的，都預設展開，只標示可能是同一份，使用者可以手動收合 | 已實作；先後不確定的疊後來也改為預設展開 |
| 中 1 `NextVersion` 例外 | 採用。名稱、副檔名與位置都在同一個摺疊後的字串上計算，不可只補範圍檢查 | 已實作 |
| 中 2a 不需分隔的詞 | 部分採用。沒有分隔也算的只留 最終版、最終、定稿、定版、修正版、修訂版、初稿、草稿；其餘中文詞要有分隔或括號。英文詞前面只有空白時不算，要有底線、連字號或括號 | 已實作 |
| 中 2b `_8` | 採用。只有程式碼與文件類的副檔名是 `same`，其餘 `possible` | 已實作 |
| 中 2c 文件的日期 | 判定照共用案例 s61 維持 `same`；由收合條件處理，不會藏起每週的會議紀錄 | 已實作 |
| 中 3 最新的一份 | 採用。檔名日期與修改時間相反，或沒有編號的檔案比最高編號新，都標示次序不明 | 已實作 |
| 中 4 README 不一致 | 採用。先刪掉沒有案例需要的特殊規則，留下的才寫進 README；程式類副檔名清單放進 `shared/`，兩個程式共用 | 已實作 |
| 中 5 測試空洞 | 採用。20 個都補上測試；因刪減規則而消失的除外 | 已補測試，未逐項對照 20 個 |
| 中 6 撞名檢查 | 採用。同時檢查 `files` 與 `existing` | 已實作 |
| 低 1 兩種解讀 | 採用。確認前一定列出另一種解讀的結果，使用者選定才算確定 | 已實作（批次改名視窗） |
| 低 2 看不見的字元 | 採用。新名稱不可加入這些字元（200C、200D、FE0F 除外），畫面一律顯示方框。原檔已有的名稱照樣能複製、搬移、刪除 | 已實作 |
| 低 3 程式副檔名 | 部分採用。補上會直接執行或安裝的種類。xlsm、docm、pptm、html 不列入，它們需要版本疊，開啟時由各自的程式保護 | 已實作 |
| 低 4 `x.tar_v2.gz` | 不處理，沒有害處 | 不處理 |
| 低 5 刪減 | 採用。日期解析、複本字樣與中文數字各只留一份 | 已實作 |
| 效能 | 分組在背景執行，清單先顯示，不受分組影響。減少每個名稱的配置；60 毫秒改為發佈版在 Windows 上量測後再定 | 分組已在背景執行；Windows 發佈版的量測結果尚未記錄 |

---

# FastFiles「檔名工具」獨立評審（commit e9b7c86）

**結論：搜尋（摺疊）與改名推論修掉下面幾個小項後可以接到介面；版本疊在修掉「高 1」之前不能以「預設收合」接上，因為沒有任何版本記號的兩個不同檔案現在會被疊成一疊。**

被審目錄沒有改動（`git status` 乾淨，只多了 bin/obj）。原有測試 840 項：747 過、93 略過、0 失敗。以下每項都標明「親自執行」或「推測」。行號所屬檔案都在 `src/FastFiles.Core/`。

---

## 高

### 高 1　只靠摺疊才相同、完全沒有版本記號的兩個檔案被判成 same 並疊起來（親自執行）
- **位置**：`Versions.cs:46-49`（比的是摺疊後的 Stem）、`NameParts.cs:123`（整個名稱先摺疊再解析）。
- **重現與實際輸出**：
  - `Judge("頭髮.txt","頭發.txt")` → `Same`。`Folding.cs:9-10` 的註解正好拿這一對當「絕不能當成同一個」的例子。
  - 同樣是 `Same`：`松山報告.docx／鬆山報告.docx`、`皇后.docx／皇後.docx`、`里程表.xlsx／裡程表.xlsx`、`發票明細.xlsx／髮票明細.xlsx`、`姓范.docx／姓範.docx`、`面條.txt／麵條.txt`。
  - `Find(頭髮.txt@5, 頭發.txt@9)` → 一疊，`shown=頭發.txt`，`unclear=False`，兩個檔的 `PartLength=0`（沒有可畫的版本差異），只有 `Unlike=[1]`。
- **預期**：沒有任何版本、複本、日期記號，而原字不同的兩個名稱，最多是 possible。
- **後果**：介面若把疊收合，`頭髮.txt` 會藏在 `頭發.txt` 後面，正是最要避免的「因歸類而漏看」。
- **最小修改**：在 `Judge` 裡，兩邊都沒有任何記號、且原始名稱不是「只差大小寫或全半形」時，回 `Possible`。共用案例 s31（`帳務報表_v1`／`帐务报表_v2`）、s32、s05 都帶記號，不受影響。介面另外要保證：有 `Unlike` 的疊不可預設收合。

---

## 中

### 中 1　`Versions.NextVersion` 遇到特定檔名會丟例外（親自執行）
- **位置**：`Versions.cs:260-270`。
- **重現**：`NextVersion("規格書 v1.２", [])`（２ 是全形）→ `ArgumentOutOfRangeException`。`"規格書_v2.①"`、`"報告V.1．2"` 也一樣。隨機測試 297,592 輪中出現 244 次。
- **原因**：260 行在原始名稱上找副檔名（`.２` 不是純數字，被當成副檔名），262 行卻在摺疊後的名稱上解析（`.2` 是純數字，版本號變成 `1.2`），位置落在 stem 之外，270 行切字串越界。
- **預期**：回傳名稱或 null，不丟例外。
- **後果**：只要資料夾裡有這種檔名，「另存下一版」就可能讓程式中止。不會動到檔案。
- **最小修改**：260 行改在 `FindFolding.Fold(name)` 上算 `EndingStart`，或在 270 行前加 `stop <= stem.Length`，否則回 null；並把這三個名稱加進 `HostileNamesDoNotFail`。

### 中 2　版本疊把常見的不同文件判成 same（親自執行；(c) 是共用規格的決定）
- **(a) 中文詞不需分隔符號，copy 當一般單字**（`NameParts.cs:323-331`）。以下都是 `Same`：
  - `Marketing copy.docx／Marketing.docx`
  - `病毒複製.pptx／病毒.pptx`
  - `資料庫複製.docx／資料庫.docx`
  - `誤差修正.xlsx／誤差.xlsx`
  - `NBA draft.xlsx／NBA.xlsx`
  - `What is new.docx／What is.docx`
  - `合約副本.docx／合約.docx`（`Versions.cs:277` 的註解卻說「合約副本是自己的名稱」，兩處不一致）
  
  建議：詞前面必須有分隔符號或括號；複本詞只認檔案總管的寫法（` - 複製`、` - Copy`、`Copy of `）。共用案例裡的詞全都有分隔或括號，不會受影響。
- **(b) `_N` 對所有非媒體副檔名都算版本**（`NameParts.cs:353-358`）。`Find(合約_1.pdf, 合約_2.pdf, 合約_3.pdf, 合約_12.pdf)` → 前三個成一疊，`shown=合約_3.pdf`。`客戶_1/2/3.xlsx` 也成一疊。共用案例只要求 `.sql`（s06–s08）。建議：`_N` 只在程式碼與文件類副檔名算 same，其餘 possible。
- **(c) 文件類的日期算版本**（`NameParts.cs:163`、`Versions.cs:47`）。`會議紀錄_20261210／1217／1224.docx` 成一疊。這符合 version-names.json s61 與 rules[1]，但每週會議紀錄是不同文件，需要使用者決定這條規則是否也適用於檔案管理員。

### 中 3　疊的「最新」不看檔名裡的日期，也不提示次序不明（親自執行）
- **位置**：`Versions.cs:160-190`（排序與 `unclear` 只看版本號、詞、備份）。
- **實際輸出**：
  - `Find(日報_20261223.docx@9, 日報_20261224.docx@5)` → `shown=日報_20261223.docx`，`unclear=False`。
  - `Find(會議紀錄_20261210@30, _20261217@20, _20261224@10)` → `shown=…1210`，`unclear=False`。
  - `Find(合約.docx@9, 合約_v2@5, 合約_v3@6)` → `shown=合約.docx`，`unclear=False`。
  - 四個檔修改時間相同時（`報告_old／new／final／報告`），`shown=報告.docx`：詞的階段不參與排序，只靠檔名順序。
- **預期**：檔名日期與修改時間相反時應為 `UnclearOrder=true`，與「版本號和時間相反」同等對待。
- **最小修改**：在 `Stack()` 加一項：兩檔 Date 不同，且日期較新者修改時間較舊 → unclear。沒編號的檔比最高編號新時是否算 unclear，請使用者決定。

### 中 4　README 與程式不一致，另一個語言照 README 做會得到不同答案（親自執行）
位置：`shared/README.md` 第 40-71 行。下表每列都是實際輸出。

| README 寫的 | 程式實際 | 例子與輸出 |
|---|---|---|
| 先切掉備份副檔名，副檔名是最後一個點之後 | 備份檔的 Ending 含備份尾（`NameParts.cs:162`） | `甲乙_v1.docx.bak｜甲乙_v2.docx` → Possible；照 README 會是 same |
| 記號「以空白 _ - . 分隔」 | 不需要分隔；只有英文詞前面不可是英文字母 | `甲乙定稿.docx｜甲乙.docx` → Same；`abfinal.docx｜ab.docx` → Different |
| `v` 加數字 | 中間可有最多 2 個空白或點（`NameParts.cs:340`） | `甲乙 v  2.docx` → Same；三個空白 → Different |
| 時間只寫 `_1430` | 空白和 `-` 也接受（`NameParts.cs:417`） | `甲乙_20260105 1430.sql｜甲乙.sql` → Same |
| 副檔名：2–17 單位、非純數字、無空白 | 另有兩條：開頭的點不算；數字開頭且含 `-` 不算（`NameParts.cs:131,134`） | `.甲乙_v1｜.甲乙_v2` → Same；`甲乙.1-rc｜甲乙_v2.1-rc` → Different |
| 括號內其他文字是註記 | 括號最多往回找 24 單位；內含 `()[]` 不算（`NameParts.cs:290,294`） | 26 字的括號註記對 `甲乙.txt` → Different；照 README 是 possible |
| 註記不同 → possible | 註記去頭尾空白、排序後比較 | `甲乙(a)(b)｜甲乙(b)(a)` → Same |
| 月日只在版本、詞、複本記號「旁邊」才算 | 名稱任何位置有即可；`(1)` 不算 | `甲乙_1224 (1)｜甲乙_1225 (1)` → Different；`甲乙_1224 - 複製｜甲乙_1225 - 複製` → Possible |
| `_8` 前面「數東西」的詞 | 必須在結尾，英文詞前不可是字母 | `notepart_1｜_2` → Same；`part_1｜_2` → Different；`學期_1`、`日期_1`、`網頁_1` → Different |
| 輪替記錄檔（只給 `app.log.1`） | 倒數第二段是 1–5 個英文字母、最後一段純數字（`NameParts.cs:140-145`） | `甲乙.final.2｜.3`、`甲乙.docx.1｜.2`、`data.v.2｜.3` → Different |
| 「像程式的副檔名」「Windows 寫不出的名稱」 | 清單與規則只在 `SafeNames.cs`，README 沒有 | `手冊_v1.chm｜_v2.chm`、`.iso`、`.jar`、`.rdp`、`.reg`、`.inf` → Different；`.py` → Same |
| 「stem 一個字元」 | 以碼位計，不是 UTF-16 單位或字形 | `𠮷.txt｜𠮷_v2.txt` → Different；`é`（e 加組合符號）→ Same |
| `第2版`、`第二版` | 中文數字到 99；`第0版` 算，`第〇版`、`第兩版` 不算 | 已執行 |

- **後果**：FastEdit 的 65 個共用案例都會過，但實際檔名上兩個程式的歸類會不同。
- **最小修改**：把上表每條補進 README；每條在 version-names.json 加一個案例（該檔由 FastEdit 專案維護，需請對方加）；把程式副檔名清單放進 `shared/`。

### 中 5　測試空洞：把檢查拿掉，測試仍全過（親自執行）
我在複本目錄上做了 84 個單點改壞：61 個被測試抓到，23 個全數通過。其中 3 個是等價改動，其餘 20 個是真空洞：

| 改壞的地方 | 位置 | 說明 |
|---|---|---|
| 拿掉新名稱的最後一道 `IsNewName` | `RenameByExample.cs:444` | `HostileNamesDoNotFail` 產生不出不安全的名稱，所以沒測到；我的隨機測試有涵蓋，程式本身正確 |
| `Bounded` 恆為 true | `RenameByExample.cs:283` | 「cat 不可在 category 裡被當成原名片段」沒有測試 |
| 拿掉 DateDoubt 的理由 | `RenameByExample.cs:453` | `DigitsOfADateInNoKnownWritingMakeEveryFileUnsure` 的兩個檔其實是因為「新名稱相同」才 Unsure；`計畫_20260105.txt` 這種檔沒測 |
| 「新名稱互撞」改成分大小寫 | `RenameByExample.cs:395-396` | 例：`Ab_c.txt` 與 `a_Bc.txt` 去掉底線 |
| 日期的日數檢查改成 ≤31 | `RenameByExample.cs:371` | 測試只用了 13 月 |
| 數字左界、日期後接組合符號 | `RenameByExample.cs:240,310` | 無測試 |
| stem 一個字元、代理對算一個字元 | `NameParts.cs:194,252` | 無測試 |
| 程式副檔名不參與判定 | `NameParts.cs:252` | `Judge("setup_v1.exe","setup_v2.exe")` 沒被測，只測了 `Find` |
| 輪替記錄檔規則整條拿掉 | `NameParts.cs:140-145` | 共用案例 d48 沒有這條也是 different |
| 內層括號、24 上限、副檔名 17 上限、數字加 `-`、最多 8 個記號、v 與數字間的空白 | `NameParts.cs:294,290,131,134,10,340` | 無測試，README 也沒寫（見中 4） |
| `Copy of ` 前綴加 `(n)` | `NameParts.cs:222` | 無測試 |
| 建議的 200 上限 | `Versions.cs:91` | 無測試 |
| 程式清單少一項（`.scr`） | `SafeNames.cs:6-11` | 只測了 lnk、EXE、settingcontent-ms |

`VersionTests.HostileNamesDoNotFail` 沒有全形數字或全形點，所以沒抓到中 1。

### 中 6　`Propose` 的撞名檢查完全靠呼叫端傳 `existing`（親自執行）
- **位置**：`RenameByExample.cs:380-401`。
- **重現**：`Propose(rule, others, files: ["報告_2.txt","2_報告.txt"], existing: [])`，範例是 `報告_1.txt → 1_報告.txt`。
- **實際**：`報告_2.txt => 2_報告.txt [Certain]`，而 `2_報告.txt` 就在 `files` 裡。專案自己的測試有 8 處傳 `[]`。
- **預期**：Unsure「資料夾裡已經有這個名稱」。
- **最小修改**：400 行的迴圈改成走 `existing.Concat(files)`，介面漏傳時仍然安全。

---

## 低

1. **只打一次的數字有第二種解讀仍標成確定**（`RenameByExample.cs:389` 的 `!o.AsTyped`，設計如此；親自執行）。`台北_3.docx → 第3季_台北.docx`，`高雄_5.docx` 得到 `第5季_高雄.docx [Certain]`，同時列出的另一條規則會給 `第3季_高雄.docx`。`照片_2026.jpg → 2026旅行_照片.jpg` 同理。建議這類檔案標 Unsure，或確認前強制顯示兩種解讀。
2. **看不見的字元沒被擋，也沒被 `Shown` 畫成方框**（`SafeNames.cs:27-30`；親自執行）。U+00AD、200C、200D、034F、115F、1160、3164、FFA0、2800、180E、2061–2064、206A–206F、FFF9–FFFB、FE0F 都 `IsNewName=True`。例：輸入 `報告\u00AD.docx` → `計畫\u00AD.docx [Certain]`。開頭空白也給 Certain（` a.txt` → ` b.txt`）。方向控制字元（202A–202E、2066–2069、200E/F、061C）都有擋。建議把 Unicode Cf 類加韓文填充字擋掉（200C/200D 可留），開頭空白標 Unsure。
3. **程式副檔名清單有缺**（`SafeNames.cs:6-11`；親自執行）。不算程式的有：mst wsc sct ws ps1xml psd1 cdxml hlp appinstaller searchconnector-ms website diagcab msu theme themepack xll xlam docm dotm xlsm pptm mht html htm svg accde mde ade xbap pyz pyzw wsb cab。對改名影響小（副檔名一變就是 Unsure），但這份清單也決定版本疊與開啟前的確認。
4. **`NextVersion("x.tar.gz")` → `x.tar_v2.gz`**（親自執行），無害但難看。
5. **可刪減或合併（第 7 項）**：
   - `RenameByExample.cs:268,439` 的「日期早於民國元年」到不了（`Day()` 只收 1990–2099），`Written` 可改成不回 null。
   - 日期解析寫了兩份（`RenameByExample.cs:334-373` 與 `NameParts.cs:411-472`），接受的寫法不同（只有前者認 `2026年1月5日`）。
   - 複本記號寫了兩份且互相矛盾（`Versions.cs:286` 與 `NameParts.cs:77,87`，見中 2a）。
   - 中文數字表兩份（`NameParts.cs:71`、`Versions.cs:294`）。
   - `NameFilter.cs:15` 以 U+3000 切詞是死碼（摺疊後已是半形空白；改掉後測試全過）。
   - `NameParts.SeriesGap` 永遠是 5，可改常數。
   - `NameParts.cs:140-145` 的輪替記錄檔規則拿掉後，共用案例與所有測試仍全過，請確認是否還需要。

---

## 確認沒問題的重點（都親自執行）

- **改名安全不變式**：隨機測試 60 秒，168 萬組範例、2,707 萬個提案、91.8 萬個 Certain，下列違規都是 0 次：
  - 新名稱不合 `IsNewName`（結尾點或空白、裝置名、方向控制字元、半個代理對、超過 255）
  - 非程式變成程式
  - Certain 而 Windows 看到的副檔名改變
  - Certain 而與既有名稱或另一個提案撞名（忽略大小寫）
  - 規則套回範例檔得不到使用者輸入的名稱
- **交換與循環**：`1_2.txt⇄2_1.txt`、`a_b⇄b_a` 全部 Unsure。
- **變成執行檔**：`a.txt→a.txt.exe` 全部回 null；`x_exe` 經 `a_b→a.b` 也不會變成 `x.exe`。
- **裝置名**：CON、COM1、LPT¹、CONIN$、`CON .txt`、`AUX.a.b` 都擋下。
- **分組等於兩兩判定的連通結果**：29,375 輪隨機資料夾（含備份、程式、括號註記），0 次不符；`Judge(a,b)` 與 `Judge(b,a)` 0 次不對稱；297,592 輪中疊裡沒有出現程式或 Windows 寫不出的名稱，位置都在範圍內。
- **摺疊沒有用在撞名或安全判定**：`RenameByExample` 完全不摺疊；`Propose` 與 `NextVersion` 的撞名只用 `OrdinalIgnoreCase`；`SafeNames` 都看原始名稱；Operations 沒有呼叫摺疊（只 grep 確認，未審該目錄）。唯一例外是高 1。
- **摺疊表**：5,599 對與 `shared/folding.txt` 一致，SHA-256 `240beed8…` 與交接訊息相同；沒有字元摺成 NUL 或控制字元，代理對不變，摺兩次等於一次。
- **README 的摺疊一節**與程式一致。

## 量到的效能

機器是 4 核 Linux 虛擬機，JIT 執行（不是 Windows NativeAOT），量測時負載 0.5–1.2，數字會受負載影響。

| 項目（10 萬個名稱，除非另註） | 最佳 | 中位數 | 最差 |
|---|---|---|---|
| `Versions.Find`，一般混合 | 77–88 ms | 108–390 ms | 496–844 ms |
| `Versions.Find`，全部同一個 stem | 98 ms | 158 ms | 249 ms |
| `Versions.Find`，500 疊各 200 個且都帶詞 | 130 ms | 211 ms | 531 ms |
| `Versions.Find`，約 230 字且滿是記號 | 930 ms | 1,159 ms | 1,454 ms |
| `Versions.Find`，240 個分隔符號 | 165 ms | 350 ms | 398 ms |
| `NameFilter.Apply` | 3.6 ms | 5.3 ms | 7.7 ms |
| `NameIndex.Search`，100 萬個名稱 | 7.6 ms | 9.0 ms | 12.3 ms |
| `Propose`，一般規則 | 514 ms | 604 ms | 625 ms |
| `Propose`，8 條規則、每名 126 個片段 | 1,422 ms | 1,429 ms | — |
| `Rules`，27 個日期全部改寫（單次） | 108 ms | 120 ms | 163 ms |

- **沒有平方級或指數級**：解讀搜尋被 8 條規則封頂；`NameParts.Read` 只解析 255 字以內的名稱；疊內的平方比較被 200 上限封住。
- 後續備註：上一項的「沒有平方級」尚未確認。下一項的數字裡，20 萬到 40 萬個名稱的時間約增為 5.6 倍，需再量測。
- **60 毫秒目標在這台機器上沒達到**。`Find` 的次數分布：2.5 萬 26 ms、5 萬 29 ms、10 萬 77 ms、20 萬 196 ms、40 萬 1,094 ms（最佳值；越大的資料夾同名 stem 越密，疊也越多）。
- **抖動來自配置**：10 萬個名稱每次呼叫配置約 57 MB，30 次呼叫觸發 7 次 gen2 回收。最大宗是每個名稱一份摺疊字串加一份 `Core` 字串（`NameParts.cs:158`，只有備份才用得到），可改成需要時才取。

## 沒有檢查的部分

- 沒有在 Windows 上執行：93 項 Windows 測試略過；NTFS 大小寫表與 .NET `OrdinalIgnoreCase` 的差異、8.3 短檔名撞名、NativeAOT 下的行為都未驗證。
- `src/FastFiles.Core/Operations` 依指示沒有審；改名實際執行時的順序與競態不在這次範圍。
- `tools/make-folding.py` 需要 macOS 的 ICU，這裡無法重跑；只讀了程式並核對產出的表與測試，沒有逐字審 4,600 個漢字類別的語意。
- 介面還沒接：高 1、中 2、中 3 的實際嚴重度取決於疊是否預設收合、是否顯示數量。

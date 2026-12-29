# FastFiles 交接

**接力棒：** 進行中（2026-12-30 00:00 UTC+8，Claude，分支 `claude/project-thread-weyth2`，[#13](https://github.com/cct08311github/fast-files/issues/13)）。只做「放寬覆寫與搬移的磁碟限制」：先用 `windows.yml` 的 `measure_transfer` 實測，通過的環境才改 `Operations` 的覆寫與搬移。ZIP 整合不在這裡做，不在 `codex/zip-integration` 提交。兩邊要改同一段程式時，先在 #13 登記。

**ZIP 整合的接力棒：** 可接手（2026-12-29 21:42 UTC+8，Codex 已解除本次送審凍結）。先核對 [#6](https://github.com/cct08311github/fast-files/issues/6) 的交棒紀錄，從 `codex/zip-integration` 接續 [4f8dc75](https://github.com/cct08311github/fast-files/commit/4f8dc750671e1553f734ca90ae3532bb21a0b185)。驗收未完成，禁止合併與發佈。原分支 `codex/zip` 保留回收實驗。

**審查規則已更新（使用者 2026-12-29）：** 最多三輪，只剩低風險時列清單一次決定，合併和發佈前先問。見 [工作方式](workflow.md#審查與交付)。#6 已超過三輪，再送審前先向使用者回報現況與選項。

接手與交棒的步驟見 [AGENTS.md](../AGENTS.md)，合併與分支清理依[工作方式](workflow.md)辦理。逐次的審查與測試紀錄在 [history.md](history.md)，查證時才讀。

## 現況

- 已接到畫面：雙窗格、頁籤、版本疊、Ctrl+K、複製、搬移、改名、新增資料夾、貼上、復原、操作紀錄、位元組預覽、兩個檔案比對、工作區、批次改名（Ctrl+M）、兩側資料夾差異比對（Shift+F2）、拖入複製、搜尋檔案名稱與內容（Alt+F7）、找重複檔案（Ctrl+K）。
- 2026-12-28 接到畫面：同步兩側資料夾（Ctrl+K）。單向或兩側補齊，先列差異，確認後才新增或覆寫，永遠不刪除。設計、限制與量測見 [sync.md](sync.md)。
  - 一萬個小檔全部新增兩次均通過。`5190519` 在 Windows 虛擬機 NTFS 以 Native AOT 掃描百萬項六次皆相符，耗時 1.495 至 2.012 秒，整個程序工作集峰值 205.88 MiB。
- 2026-12-28 已將 `bf85a1b` 的 ZIP 核心與視窗接到主畫面。按 Ctrl+K 可「查看與解壓縮 ZIP」及「建立 ZIP」。支援勾選、改名稱編碼及取消，確認後才寫入新資料夾或新檔。見 [ZIP 設計與驗證](zip.md)。
  - `d215c33` 的 Linux ARM64 與 macOS 各 4,218 項通過、0 失敗、423 項限 Windows 略過。[Windows build 52238317815](https://github.com/cct08311github/fast-files/actions/runs/52238317815) 共 4,641 項，4,640 項通過、0 失敗、1 項 ZIP 量測另以 Release 執行並通過。147 組系統驗證、421 個案例相符。
  - 封裝版已驗證 GBK、Shift-JIS、Big5、取消保留勾選、拒絕上層路徑、網路來源標記、來源檔釋放、混合選取建立 ZIP 與讀回。`44c58dd` 的高對比列色彩、桌面操作與 Release ZIP 量測通過[獨立封裝檢查](https://github.com/cct08311github/fast-files/actions/runs/52261201719/job/161615229729)，仍待實際切換 Windows 主題驗收。
  - `44c58dd` 已驗證解壓與建立時取消、保留變動的檔案或資料流。當時 Windows 的 F151 至 F153（本版 ZIP 的 F148 至 F150）共 12 案、45 項觀察相符，核對保留位置須用磁碟區 GUID 路徑。主檢查 4,713 項通過、3 項回收前提失敗、1 項另跑量測。
  - `bbd95a7` 至 `4c896d5` 已核對改名前變動、來源區域、等待、完整目錄及準備紀錄後取消。`e65050f`、`83e4090` 的 [Windows 封裝檢查](zip.md#封裝版實測) 通過排序、篩選、取消與隱藏勾選提示。解壓依整份 ZIP 的勾選，建立只收可見勾選。`1cb2b62`、`f726ae8` 補上準備階段最後一刻取消，`d07d16e` 降低大目錄單選的配置量。本輪以 `293d372` 為基準，涵蓋 ZIP 核心、接線和操作檢查。
- 還沒做完：資源回收、文字與圖片預覽、Office 內容。
- [PR #11](https://github.com/cct08311github/fast-files/pull/11) 已合入資料夾同步（`3bf9c84`）。三庫流程維護由 [PR #12](https://github.com/cct08311github/fast-files/pull/12) 完成，`8814f06` 通過 Gemini 4 Neon Medium 獨立複審與 4,217 項 Windows 測試，整合提交 `293d372` 的檔案樹相同。

### 審查與交付

- 這批只整合開發版，正式版的全版審查尚未開始。每個正式版本發佈前，要以 `ai-review` 技能審完全部程式碼（含安全）並通過，由哪一層模型審都算；寫程式的對話自己檢查不算。發現依[審查規則](workflow.md#審查與交付)分類處理，合併前以 `review_gate.py` 核對收據。
- 舊差異 `4ae67a7..a357958` 已分 45 段全部審完並逐項查證，屬實的已修正；沒有查到會直接遺失檔案的問題。修正與資料夾同步（`a357958` 之後）的審查結果與收據記在 PR #11，`ai-review` 第五輪全過。
- #6 本次整合 [ZIP 與同階段已完成的修正](zip.md#本次整合的驗收範圍)。`c43bd1e` 首輪十段已核對，`a618ebb` 完成修正。macOS 與 Linux ARM64 各通過 4,562 項，另 457 項略過。[Windows 驗收](https://github.com/cct08311github/fast-files/actions/runs/52426857408)主測試通過 5,018 項，另跑的 Release 量測通過，157 組、455 案相符。`a2de04a` 與 `1d02f9a` 第二、三輪各十一段已核對。第三輪的 [Windows 主測試](https://github.com/cct08311github/fast-files/actions/runs/52440399707)通過 5,067 項，另跑的 Release 量測通過。處理結果與驗收範圍見 [ZIP 複查](zip.md#整合後的複查)。`49c574c` 第四輪十二段已核對，修正與複驗範圍見上述文件。`683897c` 第五輪十二段中有十一段取得報告，該版未通過交付關卡。修正後須重新審查完整差異。`4371678` 第六輪十三段均已核對，修正與測試見上述文件。`660c366` 第七輪十四段均已核對，修正及複驗範圍見上述文件。`10fd778` 第八輪十四段均已核對，修正及複驗範圍見上述文件。`a857c85` 驗收時發現鍵盤選單問題，未送審，修正與複驗範圍見上述文件。[4f8dc75 驗收](https://github.com/cct08311github/fast-files/actions/runs/52522915295) 的 Windows 主測試 5,274 項及另跑的 Release 量測通過，157 組、455 案、5,038 筆觀察相符。兩份封裝的選單和 ZIP 操作與六次 NTFS 量測通過。macOS、Linux ARM64 各 4,818 項通過，457 項限 Windows 略過。程式碼檢查後獨立審查共 14 段，交棒盤點時已收到第 1 至 12 段的報告（Claude Opus 5.6），第 13、14 段請先核對原始送審紀錄。未確認交付收據。驗收未完成，禁止合併與發佈。主線進度見 [PR #1](https://github.com/cct08311github/fast-files/pull/1)。
- 同一階段的功能、修正與文件先累積，Linux 與 Windows 檢查都過、提交凍結後才整批送審；一輪的意見一次修完才送下一輪。
- 確認後不改的事項：空檔案另外計數，不算漏看；代表檔中途變更時整組重複丟棄；UTF-8 命中後不再驗證檔案後段的編碼（理由見 [find.md](find.md)）。覆寫提交後來源再也打不開時回報「結果無法確認」，不改報完成。
- 驗收和審查通過後，依[工作方式](workflow.md)提出合併，使用者同意後才合併並清理已整合的任務分支。合併前先核對發佈條件。正式發佈（含會自動發佈的合併）須另取得該版本的同意，只交付完整的正式版。

## 下一步

1. 先私下向使用者核對 `4f8dc75` 第 5 段待辦及其餘審查狀態。查原始報告和待核實紀錄，勿重送。修正後在新提交上重跑完整驗收，先做 Code Review 與安全檢查，經使用者同意加開一輪後再整批送審。核對全部收據和必要檢查後先問使用者，同意後併回 `claude/project-thread-sxvr5v`，再對 [PR #1](https://github.com/cct08311github/fast-files/pull/1) 做全版程式碼與安全審查、驗收，通過後先問使用者，同意後合併至 `main` 並清理已整合分支。這次不發佈。
2. [回收實驗](https://github.com/cct08311github/fast-files/blob/01502be192b96b88c8c53d8a8bf6975096ee9c48/docs/recycle.md)單獨留在 `codex/zip` 的 `01502be`，本次不合併、不清理。原分支的 [Windows 驗收](https://github.com/cct08311github/fast-files/actions/runs/52365544111/job/161968177063) 通過 F148，F149、F150 尚未驗證實際回收、容量警告和獨立讀回。接續時先核對與主線的差異及[測試編號](zip.md#本次整合的驗收範圍)。驗收與審查前不開放回收或永久刪除。
3. 同步已量測一萬個小檔與百萬項 NTFS 掃描。實體外接磁碟另見第 6 項。要由伺服器端參與的同步是另一項設計，目前只支援本機 NTFS。
4. fast-common [PR #15](https://github.com/cct08311github/fast-common/pull/15) 已於 2026-12-28 合併。該版 `1b4d7cf` 仍待完整審查，不能用於發佈。待共用程式定案後，依[共用程式交接](https://github.com/cct08311github/fast-common/blob/main/docs/HANDOFF.md)核對版本並更新到 `cc4c323` 之後的定案提交，以免工具互相呼叫失效。
5. Office 內容的預覽與比對依 [FastProbe 於 2026-12-28 的紀錄](https://github.com/cct08311github/fast-common/blob/02655229976c54cdf868655e2909083eb0f610a9/docs/HANDOFF.md#L32)，最嚴格的隔離在當時的目標電腦可用。等第 4 項換版後重驗再接。隔離啟動失敗就不提供該功能，不可改在主程式裡讀。
6. 發佈前在真實的外接 NTFS 磁碟測一次同步覆寫（[sync.md](sync.md) 已寫明未測）。
7. 完整版本審查與整合驗收。

## 已查過的問題，不要重查

- `codex/zip` 的 Windows 回收測試沒有配對權杖。早期的 `0xC0000142` 無法靠更換主控台、繼承桌面或只停用管理員群組解決。`f454100` 起以第二份降權副本限制新物件的預設存取，原分支的回收測試 F149 和 F150 已能啟動，尚未通過。不同身分的帳戶無法讀取顯示站，非互動視窗站不能驗證警告。不得用提升權限代跑。
- ZIP 視窗的下拉清單展開時，Esc 應先收起清單。封裝檢查關閉結果後，要等主視窗可操作、兩側清單更新、焦點回到來源再關閉程式（`d215c33`）。
- 封裝版檢查偶發的「Unexpected confirmation item」與「The example was not the first selected file」同一個原因：窗格預設依修改時間由新到舊，連續建立的測試檔跨過時鐘刻度時順序會變。新的檢查若依賴順序，要替測試檔設定固定時間。
- 拖入後按「複製」沒有動作：只切換作用中窗格、沒有移動鍵盤焦點，確認視窗關閉後焦點還給另一側，複製因此被拒絕。要同時移動焦點，不可放寬檢查。
- Windows 檢查不必先開 PR：已推送的分支可以手動執行 `Windows build`（workflow_dispatch）。送審前先跑，有些問題只在 Windows 才會失敗。
- 重新開啟一個項目來核對身分時，存取權要包含讀取屬性，否則 `ReadStamp` 一律失敗。
- 執行機的字碼頁是 437：tar.exe 讀不了中文名稱的 ZIP（Windows 自己建立的也一樣），檔案總管也不能建立含中文名稱的 ZIP。不是本程式的錯，F140 已用英文名稱與對照組區分。
- 建立檔案時若同名的是資料夾，`NtCreateFile` 回 0xC00000BA，不是「名稱已存在」；已對應成名稱被占用。
- 清單只建立看得到的列。檢查要數列數時，列數不可超過 7。
- 提交改變後，只有內容沒變的檔案可沿用收據，例外以技能的最新說明為準。先把已知問題一次修完再送。

## 已定案，不重議

| 決定 | 原因 |
|---|---|
| 搬到別的磁碟，一律逐位元組核對後才刪來源；覆寫也一律核對後才取代。本機 NTFS 上不覆寫的一般複製不核對 | 安全優先，伺服器也不例外 |
| 覆寫只有一條路：暫存檔核對後改名取代，不用交易式檔案。最後檢查到取代（或刪除來源）之間的幾毫秒空檔不再加檢查 | 使用者 2026-12-29 已接受，審查再提出時照此回覆。開放範圍見 [實測](transfer-measurements.md) |
| 版本疊只在每個檔案都有明確版本記號時才預設收合 | 不可讓人漏看檔案 |
| 繪圖用軟體繪圖加精確計時 | 顯示卡繪圖捲動稍好，但啟動慢很多 |
| 關閉視窗後預設留在背景，可關掉；不登入自動啟動 | 有些電腦啟動程式本身就慢；使用者同意 |
| 不做 NTFS 快速索引、FTP、外掛、自動更新、Windows 預覽元件 | 安全 |
| 不照抄 Total Commander，常用快速鍵沿用，Ctrl+Z 是復原 | 使用者要求以實用為準 |
| 裝了啟動中心時讓出 Ctrl+Alt+空白鍵；Office 比對歸本工具，文字與 CSV 歸 FastEdit，PDF 歸 FastPdf | 一件事只有一個負責的工具 |

## 未解決與待確認

- 已在 macOS 用 `tools/make-folding.py` 補齊 ß/ẞ、İ/i、衛衞、麵麪、値值、查査。重建與逐碼比對通過，65,536 個碼元只改這六個對照。共用資料維護方仍需同步 `shared/folding.txt`、`shared/folding-cases.json` 及說明。
- [a062146 封裝檢查](https://github.com/cct08311github/fast-files/actions/runs/52272657677/job/161653217602) 通過選取遺漏提示、主窗格讀取失敗和恢復。清單更新失敗時保留警告與舊列，成功重讀後才恢復檔案操作和預覽。[404369f 封裝檢查](https://github.com/cct08311github/fast-files/actions/runs/52292114843/job/161717960322) 在 Windows 自建接收視窗通過拖入、向外拖曳只允許複製、拒收、篩選及隱藏勾選提示。

- 要協調共用資料的維護方同步 `shared/runnable-endings.txt` 與 [共用說明](../shared/README.md)。建議下輪共用案例加入雙向判定，未修改 `version-names.json`。
  - `same` 包括 `Copy of notes (2).txt` 與 `notes.txt`、`甲乙(v1_8).sql` 與 `甲乙(v2_8).sql`。
  - `possible` 包括 `notes (2).txt` 與 `notes.txt`、`甲乙(v1_8).jpg` 與 `甲乙(v2_8).jpg`、`甲乙_v2025.docx` 與 `甲乙_v2026.docx`。
  - `different` 包括 `leaf.copy.docx` 與 `leaf.docx`、`甲乙(a【b】).txt` 與 `甲乙.txt`、`甲乙_v 1.txt` 與 `甲乙.txt`、`Copy of notes.searchconnector-ms` 與 `notes.searchconnector-ms`。

- `cf6b3b3` 的 [Windows 搜尋](find.md) 驗證 F58、原 F161 和 F162（本版 F156、F157）及封裝檢查通過。子目錄只沿原父目錄把手開啟。還原讀取設定失敗要在 `catch` 內判斷，搜尋只保留已核對的批次，同步掃描捨棄整份結果。批次改名、資料夾比對、ZIP、復原與工作區都已處理按住時換列，`2757ab8` 的 ZIP 通過 Windows 封裝檢查。
- 只能在實機驗證：檔案伺服器速度、防毒影響、注音與倉頡、拖到 Outlook、和 Total Commander 比較。
- 還沒驗證：檔案操作途中斷電後的狀態、實體檔案伺服器（目前只測過同一台電腦的共用資料夾）、區分大小寫的 NTFS 資料夾。
- 前往 FastPdf 的比較、合併、轉 Word 等動作還沒接。FastPdf 1.8 起已有 `--request` 與 `--capabilities`，格式見 fast-common 的 `protocol/SPEC.md`；等「下一步」第 4 項換版後一起接。
- 自動安全審查（2026-12-25，8a4d7f4）的兩項低風險已修正並通過封裝測試。正式版仍須完整審查。
  - 已在 `FastFiles.Shell` 另外檢查標準輸入。`43bf310` 封裝版通過 7 種不合規輸入的拒絕檢查與一般選單實測。未以外部程式實際開啟檔案。
  - 一般版拒絕 `--bench`、`--time-start`、`--drawing`、`--compare`。量測工具在封裝後獨立建置，不裝入下載檔。Ctrl+K「測量這個資料夾」保留，繪圖子程序改用有限長度和時間的管線，報告只在私人資料夾使用 16 個固定名稱中未占用的位置，不覆蓋或自動移除。

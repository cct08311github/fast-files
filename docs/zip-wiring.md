# ZIP：接到主畫面的規格（尚未動工）

前提：資料夾同步的修正（分支 `claude/project-thread-fxxug4`）已併回主工作分支，並合併進 ZIP 的分支。設計見 [zip.md](zip.md)。寫法照 `src/FastFiles.App/MainWindow.FolderSync.cs`；視窗已經做好：`ZipWindow`、`ExtractConfirmWindow`、`PackOptionsWindow`、`PackConfirmWindow`、`ZipResultWindow`、`PackResultWindow`。做完後刪除本文件，留下的事實併入 zip.md。

## 不可違反
1. 開 ZIP、規劃用 `FileOperations.ForWindows(new ReadOnlyJournal(), Program.Reports)`；只有真正執行的那一次才開 `OperationJournal(static () => new FileJournal(), …)`。
   注意：`OpenArchive` 把 `_drop` 與選取比對；HeldArchive 可以交給另一個引擎執行（同 RunSync 的做法）。若引擎不允許，停下回報。
2. `HeldArchive` 在任何離開方式（取消、例外、視窗被隱藏、關閉程式）都要 Dispose，用一個 `using`／`finally` 包住整個流程。工作執行緒還在用時不可 Dispose（一律先 await 完）。`Watch` 被取消時若工作已經開好檔案，傳回值也要 Dispose。
3. 每個 `await` 之後先看 `stop`、`_closed`、`_hidden` 再繼續。
4. 開始寫入前才 `_history.Retire()` 與 `submitted()`，順序同 RunFolderSync。規劃或取消都不可 Retire。
5. 引擎一律用 LongRunning 專用執行緒。UI 執行緒不碰磁碟，也不做 `ZipContents.Build`。
6. 送出後丟例外：交給 FileWork 現有的「無法確認完整結果」，不自行吞掉。

## 指令
- `zip.open`「查看與解壓縮 ZIP」、`zip.create`「建立 ZIP」，群組「檔案」，沒有預設按鍵，放在 `folder.sync` 之後。加進 `Launching.IsFileAction`。
- `CanUseFiles`：兩個都只要求 `_active.ReadyForFiles`（另一側讀不到時仍可查看；目的地由引擎重新核對並拒絕）。
- `FileCommandTests`、`LaunchingTests` 各加兩個指令的 InlineData；`RunCommand` 加分派。

## 新檔 `MainWindow.Zip.cs`
### OpenZip(pane, stop, submitted)
1. `CloseQuick()`。用 `FileView(pane, pane.List.Choose())`；項目數不是 1 或是資料夾：`pane.Note = "請先選取一個 ZIP 檔案。"`（沒有選到任何項目且有 SaysLeftOut 時用它）。不看副檔名：是不是 ZIP 由內容決定。
2. 背景取得 `Selection.FromChoice`；為 null → `OperationText.ReasonText`。之後 `Current()` 不成立 → `ChangedFiles`。
3. 在 `Watch`（ReadingWindow，標題「讀取 ZIP 進度」，「正在讀取 ZIP」）開檔並建立內容：`OpenArchive` → `ZipNames.For(reader.Entries, coding, ZipNames.OemPage())` → `ZipContents.Build` → `new ZipView(contents, coding, names.Used)`。`ZipException` 若由 Build 丟出（TooDeep、TooMany）要轉成 `ZipText.Problem`，不可變成一般錯誤。失敗 → `pane.Note = ZipText.OpenFailed(...)`。
4. 迴圈：顯示 `ZipWindow(name, archive, view, 目前資料夾, 另一側資料夾, _stacked)`。
   - null → 結束，`pane.Note = null`。
   - `Coding` 有值 → 用同一個 HeldArchive 重建 names／contents／view（保留 ToOther），回到迴圈。重建失敗 → 寫 Note 結束。
   - 否則在 `Watch` 裡 `PrepareExtract(archive, view.Contents, Selected, 目的資料夾, stop)`（標題「準備解壓縮」），再 `ExtractConfirmWindow(plan)`；false → 回到迴圈，同一個 view（位置、勾選、排序不變）。true → 執行並結束迴圈。
   - 準備期間按取消：整個流程結束（stop 只能用一次），`BeforeFiles`。
   - 開 ZIP 後兩側資料夾不會變（視窗是模態）；目的地路徑在流程開始時取一次。
5. 執行：`OperationProgressWindow.ForUnpack(plan.Files, plan.Bytes, stop.Cancel)`，其餘照 RunFolderSync；兩側都重新整理；最後 `ZipResultWindow(plan, result)`。**archive 在顯示結果視窗之前就 Dispose**，讓使用者看結果時可以搬移該 ZIP。
### CreateZip(pane, stop, submitted)
1. `CloseQuick()`、取得選取（同上；沒有選取 → 「請先選取項目。」或 SaysLeftOut）。
2. `PackOptionsWindow(items, 目前, 另一側, _stacked)`；null → `pane.Note = null`。
3. `Watch`（標題「列出要壓縮的項目」）`PreparePack(items, target, name, reading, stop)`。`ReadingWindow` 加 `IProgress<int>`：「已找到 N 個項目」。
4. `PackConfirmWindow`；false → `BeforeFiles`（計畫被拒絕時 → `pane.Note = null`）。
5. 執行 `ForPack`、重新整理兩側、`PackResultWindow`。
### 其他
- 在檔案清單選取包含被摺疊而未選的版本時（`choice.SaysLeftOut` 不是 null），建立 ZIP 的結果結束後把它寫到 `pane.Note`，與複製相同的處理；先看現有複製怎麼做並照做。

- `ExtractConfirmWindow` 自己會再問一次「展開後非常大」，呼叫端只等 true／false。
- 20 萬個項目的資料夾第一次進入約 0.4 秒（Linux、Debug），`ZipViewTests` 的上限是 0.5 秒。慢的執行機若超過，要加快排序，不可放寬上限。

## 測試
- 沒有 headless 套件，主視窗流程由 Windows 操作檢查涵蓋；純函式（指令、ReadingWindow 文字、把 ZipException 轉成文字的小函式）寫單元測試。照既有讀原始碼的測試寫法，確認：`HeldArchive` 由 using/finally 釋放、`_history.Retire()` 在 `submitted()` 前且只出現在兩個執行函式。

## `tools/check-zip.ps1`（check-folder-sync.ps1 之後、check-find.ps1 之前呼叫）
沿用它的開頭防護（訊息、檔頭改成 ZIP）與 helper；不改既有檢查。全部用自造資料。
1. 用 .NET `ZipArchive` 之外的方式，在腳本裡逐位元組寫一個 stored ZIP（本地標頭、目錄、結尾；CRC 自算），名稱是 Big5 位元組、無 UTF-8 旗標：`報表/一月.txt`、`報表/二月.txt`、`說明.txt`。Big5 用 `[Text.CodePagesEncodingProvider]`。另加一個 `../外面.txt`（ASCII `../out.txt` 即可）要列為不處理。
2. 給該 ZIP 寫 `Zone.Identifier`（ZoneId=3）。
3. 開程式（左 = 來源，右 = 目的），選該 ZIP，從 Ctrl+K 執行「查看與解壓縮 ZIP」。
4. 用 ZipCoding 依序選 GBK、Shift-JIS、Big5，每次等視窗重開並核對清單第一列的名稱等於用同一編碼在腳本裡解出的名稱（解不出來的就核對「名稱無法解讀」）；最後 Big5 名稱要正確。這是 Native AOT 程式帶得到字碼頁的證明。
5. 解壓縮全部 → 確認視窗按 Enter（預設取消）→ 回到 ZIP 視窗，磁碟沒有變化。
6. 再一次 → 「解壓縮」→ 結果標題「解壓縮完成，有項目未處理」→ 核對目的地整棵樹、內容、每個檔案的 `Zone.Identifier` 是 ZoneId=3、沒有 `~ff-` 殘留、上層沒有 out.txt、ZIP 位元組與修改時間不變。此時（結果視窗還開著）要能改名該 ZIP 再改回來，證明控制代碼已放開。
7. 選來源的一個資料夾與一個檔案，「建立 ZIP」→ 名稱用預設 → 確認 → 結果「已建立 ZIP」→ 用 .NET ZipFile 讀回核對名稱與內容；來源的時間與內容不變。
8. 存兩張畫面：`zip-window`、`zip-pack`。把一行結論寫進 startup.txt（同其他檢查）。

## 使用說明
`tools/使用說明.txt` 的「同步兩側資料夾」後面加「查看、解壓縮與建立 ZIP」一節，語氣照舊、8 行以內：怎麼開、勾選（空白鍵）、進出（Enter／Backspace）、解到新資料夾且不覆寫、不支援密碼、亂碼時改名稱編碼、建立只產生新檔、不能用 Ctrl Z 復原、結果無法確認時先核對。README 的功能段加一句。

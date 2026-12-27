# FastFiles 交接

**接力棒：** 進行中，Claude，2026-12-27 22:30（UTC+8）。主工作分支 claude/project-thread-sxvr5v（草稿 PR #1，目標 main）；目前在 claude/project-thread-be6kjq 開發，PR 的目標是主工作分支。追蹤 #6。

接手與交棒的步驟見 [AGENTS.md](../AGENTS.md)。逐次的審查與測試紀錄在 [history.md](history.md)，查證時才讀。

## 現況

- 接手起點 `6aa272f` 的 Windows `build` 全部通過：3,802 項測試，0 失敗、0 略過，127 組事實測試 400 例相符。先前失敗的兩項，工作區儲存與跨程序拖放，都在封裝版通過。
- 已接到畫面：雙窗格、頁籤、版本疊、Ctrl+K、複製、搬移、改名、新增資料夾、貼上、復原、操作紀錄、位元組預覽、兩個檔案比對、工作區。
- 2026-12-27 接到畫面並在 Windows 通過封裝版檢查（`ba92649`，`build` 工作 161186751979）：批次改名（Ctrl+M）、兩側資料夾差異比對（Shift+F2）、拖入複製。
- 2026-12-27 核心與畫面完成，本機測試通過，未在 Windows 驗證畫面：搜尋檔案名稱與內容（Alt+F7）、找重複檔案（Ctrl+K）。設計與限制見 [find.md](find.md)。驗證結果看 PR 8 最新的 `build`。
- 還沒做完：資源回收、ZIP、資料夾同步、文字與圖片預覽、Office 內容。

### 審查與交付

- 每個正式版本發佈前，要以 `ai-review` 技能審完全部程式碼（含安全）並通過，由哪一層模型審都算；寫程式的對話自己檢查不算。屬實的問題修正並複查，合併前以 `review_gate.py` 核對收據。
- 尚未完成的複審：`c2ffc43` 相對於 `4ae67a7` 的第 12、13 段有待修事項未確認，第 14 段沒有完整回應，不重送相同內容。`24aeb97` 之後的差異都待審。
- 合併到 main 與發佈要先得到使用者同意。只交付完整的正式版，不安排中途試用。

## 下一步

1. 確認 `check-find.ps1` 與 `check-duplicates.ps1` 在 Windows 通過，不過就先修。
2. PR 8 以 `ai-review` 送審，取得收據後合併到主工作分支。
3. 資源回收仍須驗證一般權限下的候選與封包比對、容量與系統警告、實際操作前後的身分及取消保證。驗證和審查前不開放回收或永久刪除。
4. ZIP 與資料夾同步：先寫設計並評審，再實作。Office 內容等 fast-common 的隔離讀取在目標電腦證實可用。
5. fast-common 定案後，把使用的提交換到 `cc4c323` 或之後的審查完成版。
6. 完整版本審查與整合驗收。

## 已定案，不重議

| 決定 | 原因 |
|---|---|
| 搬到別的磁碟，一律逐位元組核對後才刪來源；本機 NTFS 的一般複製與覆寫不核對 | 安全優先，搬到伺服器時也不例外 |
| 版本疊只在每個檔案都有明確版本記號時才預設收合 | 不可讓人漏看檔案 |
| 繪圖用軟體繪圖加精確計時 | 顯示卡繪圖捲動稍好，但啟動慢很多 |
| 關閉視窗後預設留在背景，可關掉；不登入自動啟動 | 有些電腦啟動程式本身就慢；使用者同意 |
| 不做 NTFS 快速索引、FTP、外掛、自動更新、Windows 預覽元件 | 安全 |
| 不照抄 Total Commander，常用快速鍵沿用，Ctrl+Z 是復原 | 使用者要求以實用為準 |
| 裝了啟動中心時讓出 Ctrl+Alt+空白鍵；Office 比對歸本工具，文字與 CSV 歸 FastEdit，PDF 歸 FastPdf | 一件事只有一個負責的工具 |

## 未解決與待確認

- 請 Claude 協調共用資料的維護方同步 `shared/runnable-endings.txt` 與 [共用說明](../shared/README.md)。建議下輪共用案例加入雙向判定，未修改 `version-names.json`。
  - `same` 包括 `Copy of notes (2).txt` 與 `notes.txt`、`甲乙(v1_8).sql` 與 `甲乙(v2_8).sql`。
  - `possible` 包括 `notes (2).txt` 與 `notes.txt`、`甲乙(v1_8).jpg` 與 `甲乙(v2_8).jpg`、`甲乙_v2025.docx` 與 `甲乙_v2026.docx`。
  - `different` 包括 `leaf.copy.docx` 與 `leaf.docx`、`甲乙(a【b】).txt` 與 `甲乙.txt`、`甲乙_v 1.txt` 與 `甲乙.txt`、`Copy of notes.searchconnector-ms` 與 `notes.searchconnector-ms`。

- 只能在實機驗證：檔案伺服器速度、防毒影響、注音與倉頡、拖到 Outlook、和 Total Commander 比較。
- 前往 FastPdf 的比較、合併、轉 Word 等動作，要等 FastPdf 1.8 有 `--capabilities`。
- 隔離讀取程式要等 fast-common 的 FastProbe 在目標電腦證實可用，才能接上。
- 自動安全審查（2026-12-25，8a4d7f4）的兩項低風險已修正並通過封裝測試。正式版仍須完整審查。
  - 已在 `FastFiles.Shell` 另外檢查標準輸入。`43bf310` 封裝版通過 7 種不合規輸入的拒絕檢查與一般選單實測。未以外部程式實際開啟檔案。
  - 一般版拒絕 `--bench`、`--time-start`、`--drawing`、`--compare`。量測工具在封裝後獨立建置，不裝入下載檔。Ctrl+K「測量這個資料夾」保留，繪圖子程序改用有限長度和時間的管線，報告只在私人資料夾使用 16 個固定名稱中未占用的位置，不覆蓋或自動移除。

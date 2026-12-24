# FastFiles：給開發代理的說明

Codex 直接讀這份檔案；Claude Code 經由 `CLAUDE.md` 讀同一份。只改這裡，不要在 `CLAUDE.md` 另外寫規則。

> **這是公開儲存庫。** 程式、提交、PR、測試輸出與文件任何人都看得到。不可出現公司名稱、個人資料、使用者電腦的細節、內部路徑，也不可寫出其他私人儲存庫的內容或未修正的安全問題。

Windows 用的雙窗格檔案管理程式。.NET 10、Avalonia、Native AOT；檔案處理（`FastFiles.Core`）與畫面（`FastFiles.App`）分開，右鍵選單、開啟檔案與資源回收筒在獨立的 `FastFiles.Shell`。

**工作分支：** claude/project-thread-sxvr5v（草稿 PR 1，目標 main）

**現況與下一步：** [docs/HANDOFF.md](docs/HANDOFF.md)

## 建置與測試

- 測試：`dotnet test --project tests/FastFiles.Tests`（需要 .NET SDK 10.0.1xx）。
- 還原套件：`dotnet restore FastFiles.slnx --locked-mode`。
- 建置下載檔與操作檢查只能在 Windows：`./tools/pack.ps1`、`./tools/check-windows.ps1`；沒有 Windows 時靠 PR 的 GitHub Actions。

先讀的文件（工作分支上）：`docs/design.md`（外觀）、`docs/file-operations.md`（檔案操作）、`docs/document-view.md`（文件檢視）、`docs/programs.md`（和其他工具合作）、`docs/reviews/`（審查與處理決定）。

## 這個儲存庫要注意的事

- 在 Linux 用 `-r` 發佈會改壞 `packages.lock.json`，之後要還原。
- `docs/file-operations.md` 標 [T] 的假設要先在 Windows 用測試證實，程式才能依賴。
- 覆寫只有一條路：先寫好暫存檔，再改名。不要另外加捷徑。
- 必要檢查名稱是 `build`；改工作名稱前要先改主線規則。

## 接力規則（八個儲存庫相同）

Claude 與 Codex 輪流開發，只靠儲存庫內容交接。對話、記憶與本機檔案對方都看不到，沒推上 GitHub 就等於沒做。

**接手**

1. `git fetch origin`，切到上面寫的工作分支。分支裡還沒有 `AGENTS.md` 時，先合併 `origin/main`。
2. 讀工作分支上的 `docs/HANDOFF.md`。它和 `main` 上的不同時，以工作分支為準。
3. 看最上面的「接力棒」：
   - 「可接手」：把它改成「進行中」，寫上自己（Claude 或 Codex）與日期時間，單獨提交並立刻推送。推送被拒絕，代表對方先接了，停下來重讀。
   - 「進行中」而且不是自己：不要在這個分支提交。請使用者確認對方已停下，才可以接手。
4. 跑一次測試，確認起點和交接文件寫的一樣；不一樣就先查原因，並寫進文件。

**進行中**

- 小步提交，每完成一段就推送。用量用完時，已推送的部分才接得下去。
- 沿用工作分支與它的 PR。工具只能推自己的分支時，從工作分支開 `codex/<主題>` 或 `claude/<主題>`，PR 的目標設為工作分支，不是 `main`，並把分支名稱寫進接力棒。
- 不強制推送，不改寫已推送的歷史，不刪對方的分支。
- 不同儲存庫可以同時由不同工具進行；同一個儲存庫一次只有一方。

**交棒**

1. 測試通過後推送。沒通過也可以交棒，但要寫明哪一項失敗、查到哪裡，不可略過或刪除測試。
2. 更新 `docs/HANDOFF.md`：現況、下一步、已試過不要重做的事、哪些還沒審查。只寫確認過的事，推測要標明。
3. 把接力棒改成「可接手」，提交並推送。

## 使用者的長期規則（八個儲存庫相同）

- 用繁體中文回覆使用者。複雜工作先給步驟計畫；交付前自我檢查並修正。
- 安全是必要條件，做不到就不交付該功能。不說「沒有弱點」，只說通過哪些測試、還剩什麼風險。
- 每個正式版本發佈前，要由 Fable 與 Gemini 各自獨立審查全部程式碼，包括安全審查；屬實的問題修正並複查後才發佈。Codex 寫的程式也一樣。無法呼叫其中一方時，在交接文件標明「待 Fable 審查」或「待 Gemini 審查」，不可發佈。Codex 自己的審查可以另外加做，但不能取代這兩方。
- 直接推進，不逐步請使用者確認。只有安全或資料損壞問題、不可復原的動作、只有使用者能做的事才打擾。
- 功能完整、介面精緻，而且審查完成後，才請使用者測試一次，並附一份短清單。
- 架構保持簡潔：每件功能只有一個負責的工具，共用的放 `fast-common`，不重複做，也不預先做用不到的抽象。
- 速度要用實測數字，並附上環境；沒有同機比較前，不說比某軟體快幾倍。
- PR 說明與提交訊息不寫使用者的名字或電子郵件。提交用 GitHub 的 noreply 信箱。
- 公司名稱、個人資料、主機位址、帳號、密碼、使用者貼過的工作內容，任何儲存庫都不可放。測試資料一律自造。
- 所有操作都在專案目錄內，不用系統的暫存目錄。工具鏈與暫存放在不提交的 `.work/` 或 `artifacts/`。
- 下列動作要先得到使用者同意：合併到 `main`、發佈、改變儲存庫的公開狀態或規則、建立或更換金鑰。

## 全家桶

公開的有 fast-pdf（PDF，C#）、fast-files（檔案管理，C#）、fast-edit（文字編輯，Rust）、fast-common（共用部分，Rust 與 C#）。FastRemote、FastNotes、FastHub、FastVault 在使用者的私人儲存庫。

整體設計與本工具的完整計畫在私人儲存庫 fast-hub 的 `docs/suite.md` 與 `docs/plans/`。有權限時先讀；沒有時，依本儲存庫的文件進行。溝通格式只以 fast-common 的 `protocol/SPEC.md` 為準。

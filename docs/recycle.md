# 資源回收的驗證

## 範圍

沿用 [檔案操作第 4 節](file-operations.md#4-recycle-bin)。先驗證一個本機固定 NTFS 磁碟上的普通檔案。候選、確認和回收結果各自需要證據。這一階段不接通使用者的刪除鍵，不提供永久刪除、不清空回收筒、不改系統設定。Windows 實測、獨立審查及複驗未通過前，正式程式仍拒絕刪除。

## 1. 一般權限與候選

- 保留 F84、F90 至 F92 及 F123。它們在權限提升時仍能驗證拒絕，不能證明一般使用者的成功路徑。另在 `tests/FastFiles.Tests/Facts` 加入 F148，更新 `FactCount.cs`。不改應用程式的權限判斷。
- 只在一次性 Windows 執行機執行。父程序用既有 `TestDisk` 建立空白 VHD，確認掛載點與直接磁碟機代號都指向這顆獨立的固定 NTFS 磁碟。核對磁碟區 GUID、根目錄身分和測試標籤。只在這顆磁碟上建立樣本，測完先關閉把手再卸載。
- 父程序使用自己身分的受限副本啟動同一份測試執行檔，只執行指定的測試。禁止模擬他人、繼承可操作檔案的父程序把手或轉交任意命令。子程序先核對身分、實際未提升權限、沒有管理員角色及磁碟身分。失敗或逾時就停止，不能改由父程序代跑。
- 子程序自己建立新的測試目錄和有具名資料流的樣本。用 `FolderReader.Read`、`RecycleInspection.Inspect`、`RecycleInput` 和 `RecycleConfirmation` 實測完整清單、合格封包、一次性確認、取消、同名同大小同修改時間的檔案及父目錄替換。替換期間保留原物件，避免檔案編號被重用。舊封包必須被拒絕，新候選必須相符。封包和觀察值只在記憶體內，比對失敗不顯示值。
- 子程序成功退出還不夠，必須核對本次驗證的結束記號及樣本。報告只記錄固定的步驟名稱及結果。候選不可用、政策阻擋、缺一個案例、沒有執行或沒有證據都算未通過。

## 2. 容量、警告與實際回收

- 沿用同一隔離方式及 `FastFiles.Shell` 的程序邊界。先在測試中驗證 Shell 回呼的判讀。每次只允許一次操作，先核對持有的父目錄及檔案，再比對回呼中的來源、回收旗標和取消狀態。來源或父目錄不明、封包重播、確認失效、取消、沒有回收旗標，一律拒絕。未確認前不異動原檔。
- [SHQueryRecycleBinW](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/nf-shellapi-shqueryrecyclebinw) 的位元組數是目前內容量，不能推算上限。分別觀察一般檔案與超過容量的樣本。Windows 必須保留系統警告，當警告仍在畫面時核對原檔身分與內容，只准取消。無法觀察警告或無法核對取消，就不能把回收視為安全。
- 使用 [IFileOperation](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nn-shobjidl_core-ifileoperation) 單項回收，不壓制警告。檢查每個回呼結果、實際來源位置、回收後的物件與內容，以及 `GetAnyOperationsAborted`。略過、失敗、取消、永久刪除與結果不明分開處理。結果不明停下，絕不以重送或永久刪除補救。
- 實際回收只可在已核對的測試 VHD，對測試程序自行全新建立的樣本進行。不得接受任意使用者路徑。暫存、警告前、取消後及回收後都要核對把手與資料。若 Windows 無法提供完整證據，保留限制和未驗證項。

## 驗收

`dotnet restore FastFiles.slnx --locked-mode`、`dotnet build FastFiles.slnx --no-restore`、`dotnet test --project tests/FastFiles.Tests`。非 Windows 測試核對判斷與失敗路徑。Windows build 需核對事實測試數、各項實測紀錄與操作結果。未實測不可僅憑建置成功放行。

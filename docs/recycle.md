# 資源回收的驗證

## 範圍

沿用 [檔案操作第 4 節](file-operations.md#4-recycle-bin)。先驗證一個本機固定 NTFS 磁碟上的普通檔案。候選、確認和回收結果各自需要證據。這一階段不接通使用者的刪除鍵，不提供永久刪除、不清空回收筒、不改系統設定。Windows 實測、獨立審查及複驗未通過前，正式程式仍拒絕刪除。

## 1. 一般權限與候選

- 保留 F84、F90 至 F92 及 F123。它們在權限提升時仍能驗證拒絕，不能證明一般使用者的成功路徑。另在 `tests/FastFiles.Tests/Facts` 加入 F148，更新 `FactCount.cs`。不改應用程式的權限判斷。
- 只在一次性 Windows 執行機執行。父程序用既有 `TestDisk` 建立空白 VHD，確認掛載點與直接磁碟機代號都指向這顆獨立的固定 NTFS 磁碟。核對磁碟區 GUID、根目錄身分和測試標籤。只在這顆磁碟上建立樣本，測完先關閉把手再卸載。
- 父程序先使用本身的受限副本啟動同一份測試執行檔，只執行指定的測試。只有下述已核對的初始化失敗可以使用新建的一次性一般帳戶。禁止使用其他現有帳戶、繼承可操作檔案的父程序把手或轉交任意命令。子程序先核對身分、實際未提升權限、沒有管理員角色及磁碟身分。失敗或逾時不能改由父程序代跑。
- 一般權限測試只使用本次建立的桌面。F148 另建非互動視窗站，F149 和 F150 使用下述執行機視窗站的新桌面。依照 Windows 的[視窗站連線](https://learn.microsoft.com/en-us/windows/win32/winstation/process-connection-to-a-window-station)及[桌面連線](https://learn.microsoft.com/en-us/windows/win32/winstation/thread-connection-to-a-desktop)規則指定桌面，子程序也要核對兩者名稱。禁止繼承把手、使用剪貼簿、讀取畫面、切換顯示中的桌面、變更既有權限或用提高權限的程序執行回收。父程序須關閉所有額外把手。
- 建立測試磁碟之前，先確認同一人的權杖副本未提升、沒有管理員角色、[完整性等級](https://learn.microsoft.com/en-us/windows/win32/secauthz/mandatory-integrity-control)為一般。若系統提供配對的一般權杖便先核對再使用。否則從自己的權杖建立受限副本。兩者都停用額外特權。無法核對或條件不符就記錄不符、終止該案，不能略過。紀錄只顯示類別，不含身分。
- 受限副本一律以 [CreateProcessAsUserW](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-createprocessasuserw) 明確指定隔離桌面。子程序再查一次身分、權限和桌面。Windows build 執行完整測試，回收驗證失敗仍須保留其餘項目的檢查結果，整體不可報通過。
- 子程序自己建立新的測試目錄和有具名資料流的樣本。用 `FolderReader.Read`、`RecycleInspection.Inspect`、`RecycleInput` 和 `RecycleConfirmation` 實測完整清單、合格封包、一次性確認、取消、同名同大小同修改時間的檔案及父目錄替換。替換期間保留原物件，避免檔案編號被重用。舊封包必須被拒絕，新候選必須相符。封包和觀察值只在記憶體內，比對失敗不顯示值。
- 子程序成功退出還不夠，必須核對本次驗證的結束記號及樣本。報告只記錄固定的步驟名稱及結果。候選不可用、政策阻擋、缺一個案例、沒有執行或沒有證據都算未通過。

### 受限副本仍是高完整性等級

- 只在一次性 GitHub 託管的 Windows 測試執行機，沿用 F148 至 F150。先找系統提供的一般權杖。沒有配對時，`RecycleContextFacts.Process.cs` 先用原方式建立受限副本。只有與父程序同一身分、未提升、沒有管理員角色且仍為高完整性等級的受限副本，才用 [DuplicateTokenEx](https://learn.microsoft.com/en-us/windows/desktop/api/securitybaseapi/nf-securitybaseapi-duplicatetokenex) 建立不可繼承的主要權杖副本。已是一般等級就沿用，其他等級不得提高。
- 只用 [SetTokenInformation](https://learn.microsoft.com/en-us/windows/win32/api/securitybaseapi/nf-securitybaseapi-settokeninformation) 設定新副本的完整性標籤為一般。完整性、安全識別碼、提升狀態或角色不符、權限不足、設定失敗、讀回不符都在建立測試磁碟前停止。核對父程序與第一份副本未變，子程序仍須核對自己與本次獨立桌面。只報告類別、步驟與錯誤碼，不輸出識別碼、封包、權杖或原始環境。
- 不改正式程式、帳戶、現有權限、桌面存取控制或系統政策。維持自建磁碟、樣本、同一個測試執行檔、固定測試方法與獨立讀回。不降低既有判準。執行 `dotnet test --project tests/FastFiles.Tests`，Windows build 核對 F123、F148 至 F150 和 F159。完整性相符本身不能證明子程序能啟動或回收成功。
- `1ec15c9` 的 [Windows 主檢查](https://github.com/cct08311github/fast-files/actions/runs/52311935462/job/161784457093) 共 5,001 項，4,997 項通過，3 項失敗，另 1 項留給 Release 量測。F148 至 F150 都成功把第二份副本降至一般完整性，核對原身分未變及新磁碟一致。子程序三次都以 `0xC0000142` 結束，未留下執行證據。尚未證明一般權限下的回收行為。

### 在新的視窗站驗證子程序（初次實驗，F148 沿用）

- 原執行機的桌面與視窗站都維持原狀。先在 `RecycleContextFacts.Station.cs` 為每個測試建立全新的非互動視窗站與桌面，只在建立新物件時給本次身分及系統使用。沿用已核對的受限副本。名稱由父程序為該次測試產生，若視窗站已存在就失敗。不得把新桌面切到前景，或將任何把手轉交子程序。
- 建立桌面期間需暫時選用新視窗站，因此 Windows 事實測試不可與其他集合並行。啟動子程序前，父程序要切回原視窗站並讀回確認。子程序必須在建立樣本前獨立核對視窗站、桌面、身分和磁碟。失敗時不能改用現有桌面，不操作現有帳戶。結束時釋放新桌面與視窗站。
- 驗收以 F148 至 F150 的完整證據為準。另由只使用本次身分與自建空桌面的測試核對視窗站名稱、隔離、重名拒絕、失敗時還原和關閉後重建。執行 `dotnet test --project tests/FastFiles.Tests` 和 Windows build，仍要求全部事實測試與案例相符。
- `b960da1` 的 [Windows F163](https://github.com/cct08311github/fast-files/actions/runs/52316020839/job/161798383017) 通過獨立視窗站的重名拒絕、例外還原與關閉後重建。F148 至 F150 在新站仍以 `0xC0000142` 結束。163 組、461 案都有執行，這三案合計 37 個觀察不符。

### 副本啟動失敗後的一次性一般帳戶（僅 F148 沿用）

- 只有本庫 GitHub 託管的一次性 Windows 執行機，且只有 `Windows build` 的 `build` 工作可使用。現限 F148。已啟動的降權子程序只接受初始化失敗 `0xC0000142`，未啟動的限制見下方「F148 啟動前的磁碟查詢」。重新核對原始掛載點、磁碟機代號與磁碟身分，完整列舉確認本輪沒有建立樣本目錄後，才能使用一次臨時一般帳戶。逾時、其他錯誤、不能確認或已有樣本就失敗，絕不再做一次檔案操作。
- 在 `RecycleContextFacts.Account.cs` 用 `NetUserAdd` 建立本機一般帳戶。每案使用隨機名稱、識別記號和隨機密碼，重名就失敗，不操作原帳戶。只用於本次固定的測試，用 `CreateProcessWithLogonW` 載入該帳戶自己的設定。密碼只留在本次呼叫的記憶體，使用後清除。不得交給命令列、環境變數或輸出。子程序只取得必要的系統和測試欄位，不沿用父程序的使用者資料夾或認證。
- 每次啟動都換一個全新的桌面，僅供系統、本次父程序身分和測試身分使用。F148 也要換新的非互動視窗站。子程序照樣逐一核對一般完整性、未提升、沒有管理員角色、身分、視窗站、桌面、磁碟，再建立樣本。F149 的父程序只讀回該測試身分在新磁碟上的回收項目。其餘證據與拒絕條件不變。
- 不調整現有帳戶、服務、偏好設定或系統政策。無論啟動、驗證或清理是否成功，都要核對本輪記號與身分，清除該新帳戶的設定檔及帳戶並查證。任何失敗都不能判為通過。公開結果只記原因類別、步驟和錯誤碼。以 `TrialAccountTests` 驗證執行機、工作、啟動結果與樣本限制。執行 `dotnet test --project tests/FastFiles.Tests` 和 Windows build，核對清理、所有原始觀察與獨立讀回。

## 2. 容量、警告與實際回收

- 沿用同一隔離方式及 `FastFiles.Shell` 的程序邊界。先在測試中驗證 Shell 回呼的判讀。每次只允許一次操作，先核對持有的父目錄及檔案，再比對回呼中的來源、回收旗標和取消狀態。來源或父目錄不明、封包重播、確認失效、取消、沒有回收旗標，一律拒絕。未確認前不異動原檔。
- [SHQueryRecycleBinW](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/nf-shellapi-shqueryrecyclebinw) 的位元組數是目前內容量，不能推算上限。分別觀察一般檔案與超過容量的樣本。Windows 必須保留系統警告，當警告仍在畫面時核對原檔身分與內容，只准取消。無法觀察警告或無法核對取消，就不能把回收視為安全。
- 使用 [IFileOperation](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nn-shobjidl_core-ifileoperation) 單項回收，不壓制警告。檢查每個回呼結果、實際來源位置、回收後的物件與內容，以及 `GetAnyOperationsAborted`。略過、失敗、取消、永久刪除與結果不明分開處理。結果不明停下，絕不以重送或永久刪除補救。
- 實際回收只可在已核對的測試 VHD，對測試程序自行全新建立的樣本進行。不得接受任意使用者路徑。暫存、警告前、取消後及回收後都要核對把手與資料。若 Windows 無法提供完整證據，保留限制和未驗證項。

### 回呼判定和隔離測試

- `src/FastFiles.Core/Operations/RecycleReport.cs` 只判讀證據。預設為結果不明。只有單次通過回收前檢查、項目與整體都明確成功、作業結束且未中止、來源確實消失、回收物身分一致時才算回收。找不到路徑和存取失敗要分開。若項目回報成功、沒有回收物件、原檔也不在，須優先警告可能已永久刪除。只有原檔仍完整才可回報略過、取消或失敗。`RecycleReportTests.cs` 逐一拿掉或改變上述證據，含預設值、回呼次序異常、正值結果、查詢中止狀態失敗和矛盾的回報。
- F149 在測試執行檔的獨立 STA 執行緒，沿用第 1 節的限制，不把 COM 或刪除命令裝入主程式。只使用本次建立、再由把手核對的普通檔案。測試透過 `IFileOperation::Advise` 收一次回呼，不重複註冊單項通知。所有非刪除動作、非預期項目或重入均中止。先驗證一次在回呼中取消，再以另一個新建檔案實際回收。跨過回呼保留父目錄與只讀屬性的追蹤把手，在最後檢查之後才釋放禁止改名的讀取把手。保留追蹤把手不能排除其他程序在最後一刻換檔，因此此實驗只限隔離樣本。
- F150 在另一顆新磁碟驗證容量警告。只觀察自己程序的警告，不輸入確認、不變更偏好設定，若系統直接拒絕、沒有足夠證據或視窗無法辨識就保留限制。視窗監測不得傳送全域按鍵。
  - 在 512 MiB 磁碟實寫 352 MiB，另寫具名資料流。操作前、警告等待中、取消後與父程序讀回時都查驗內容。只接受同一程序、可見視窗、同一檔名、容量原因和永久刪除字樣同時出現的英文系統警告。只可對唯一可見且啟用的 No 或 Cancel 按鈕呼叫 UI Automation。缺一項就不輸入任何動作，逾時由父程序終止自己的測試子程序並判定失敗。
  - 取消後必須核對原檔身分、內容、具名資料流、回收筒統計和作業結果。保留大小檔案及系統環境的實測差異。一次實測不能推論其他容量、政策或 Windows 版本也會顯示警告。

### 分辨系統回報與警告監測

- [Windows build 52319853505](https://github.com/cct08311github/fast-files/actions/runs/52319853505/job/161811526007) 在 `08f85e5` 跑了 163 組、461 案。三個受限副本均在建立樣本前啟動失敗，三個臨時一般帳戶與設定檔均已清除。F148 的候選、取消、換檔與換目錄全部相符，父程序讀回也相符。F149 已證實取消後原檔未變，下一個樣本有收到回收前通知及查詢結果，未證實回收物件。F150 已排入佇列，沒有取得警告視窗的證據。兩案仍有 14 項觀察不符。
- 在 `tests/FastFiles.Tests/Facts` 的 `TrialTrace` 和 `RecycleContextFacts` 各部分記錄單次操作。沿用子程序在自建樣本下建立的空白記號檔，限固定操作、固定欄位和八位十六進位數字。父程序核對磁碟後只解讀符合格式的記號，不讀檔案內容，不輸出路徑、帳戶、介面文字或例外訊息。診斷紀錄不能代替任何原始證據。
- 分開記錄回收旗標、項目、結束、執行與查詢結果，保留「未收到」與零的差別。警告監測先確認自有視窗列舉和自動化介面可用才允許送出，記錄讀取階段與判定類別。若監測失敗或逾時即停止，不再送出。仍須核對原本各案的操作前後、警告與父程序獨立讀回。用 `TrialTraceTests` 驗證結果碼、格式拒絕與重複觀察，重跑全套測試及 Windows build。

### 等候中的項目與作業視窗

- [Windows build 52323798100](https://github.com/cct08311github/fast-files/actions/runs/52323798100/job/161824950714) 在 `6b53506` 仍有 F149 與 F150 共 14 項不符。F149 取消的樣本未變，另一個樣本雖已通過操作前核對，單項結果是 `0x0027000B`，作業回傳 `0x80004004`，沒有完整結束紀錄。原檔未變，回收筒為空。依 [Windows SDK](https://github.com/microsoft/win32metadata/blob/main/generation/WinSDK/RecompiledIdlHeaders/um/sherrors.h)，這個單項結果是因錯誤排入等候的 `COPYENGINE_S_PENDING`，不能當成回收成功。F150 的監測已經能列舉視窗，仍未觀察到警告。
- 在 `TrialProgress` 記錄首個遭拒的回呼種類與結果碼，保留最初的單項紀錄。用 `TrialProgressTests` 驗證等候後又收到操作要求、額外結果或結束通知都不會放行第二次操作或覆蓋第一次的證據。仍須回報可能遺失的情形。
- 在 `RecycleContextFacts` 的 STA 只為這次作業建立一個無控制項的自有視窗。先驗證其身分與可見性，再隱藏並指定為 [Shell 作業視窗](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nf-shobjidl_core-ifileoperation-setownerwindow)。限原本的隔離桌面，不切到前景，不使用其他視窗，結束後銷毀。監測仍只認本程序的可見警告及唯一的否定按鈕。
- 釋放禁止改名的讀取把手後，從已核對的父目錄再開啟測試檔，確認關閉把手後具備改名所需的刪除存取權。只檢查權限、位置及原檔身分，不改權限，不寫入或刪除。開啟失敗、原檔變動或取消就拒絕。保留原有追蹤把手與所有結果檢查，重跑全套測試及 Windows build。

### 區分視窗顯示與列舉

- [Windows build 52328170745](https://github.com/cct08311github/fast-files/actions/runs/52328170745/job/161840040865) 在 `09eafcc` 通過 F148。F149、F150 已核對自有視窗的建立者，但在顯示或列舉階段停止，兩案均未送出操作。三案均確認清理完成。
- 在 `RecycleContextFacts.Owner.cs` 沿用 F159 的空白對話框類別與不啟用視窗的樣式，不加入按鈕。先呼叫 [ShowWindow](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-showwindow) 隱藏，避免第一次顯示受啟動設定影響。另記錄顯示樣式、可見性、擁有者執行緒及本程序的列舉結果。建立這次的桌面時沿用 F159 所需的讀取物件權限，不調整既有桌面。
- 在 `RecycleContextFacts.Warning.cs` 先以已驗證的視窗執行緒自行列舉，再列舉本程序的其餘執行緒。沿用原本的程序核對、視窗總數上限與二次核對。F150 的監測執行緒也必須先找到這一個自有視窗。送出操作前必須隱藏並核對，不能把自建視窗當成系統警告。任何一步不符都停止，沿用 F149、F150 全部判準。重跑全套測試及 Windows build，連同 F156、F159、F163 一併核對。

### 讓系統能在隔離桌面顯示警告

- [Windows build 52332080787](https://github.com/cct08311github/fast-files/actions/runs/52332080787/job/161853476715) 的 `e6c2ee6` 在 F149、F150 都觀察到 `WS_VISIBLE`，但未通過 `IsWindowVisible` 的檢查。兩案都沒有送出操作，F148 通過，三案的帳戶與設定檔均清理完成。依 [Windows 視窗站說明](https://learn.microsoft.com/en-us/windows/win32/winstation/window-stations)，只有互動視窗站可顯示介面。
- F149、F150 沿用 F159 的做法。在 `RecycleContextFacts.Station.cs` 和 `Desktop.cs` 限一次性執行機原本就位於 WinSta0 的情況，另建隨機命名的桌面。只設定新物件的存取範圍，不開啟或更改其他桌面的權限。因 [CreateDesktopW](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-createdesktopw) 可能開啟同名桌面，先確認該名稱尚未使用，重名或無法核對時拒絕。只把明確的視窗站和新桌面名稱傳給固定測試，禁止切換到新桌面或使用預設桌面。
- 在 `RecycleContextFacts.Process.cs` 由測試項目決定視窗站，父子程序各自核對。子程序確認實際視窗站、桌面名稱與本次隨機值都相符後才可建立樣本。權限不足、可見性不符、清理失敗都要報錯。保留 F148 的私有視窗站及 F149、F150 全部判準。新增 F164，核對測試桌面重名拒絕、例外清理、關閉後重建和原桌面未變，更新 `FactCount.cs`。執行全套測試與 Windows build。

### 比對一般權限程序的啟動條件（先前實驗）

- [Windows build 52335613455](https://github.com/cct08311github/fast-files/actions/runs/52335613455/job/161865532427) 在 `610919f` 跑齊 164 組、462 案。F148、F156、F159、F163 和 F164 通過。F149、F150 建好新桌面，受限副本仍在初始化時失敗，臨時帳戶的程序在第一個記號前逾時。兩案均未見操作證據。帳戶與設定檔均清理完成。
- 在 `RecycleContextFacts.Desktop.cs` 以 [CreateProcessWithTokenW](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-createprocesswithtokenw) 啟動 F149、F150 的已降權副本。只用原本驗過的本機受限權杖、測試程式、指定測試和最小環境。沿用 `Process.cs` 的檢查和逾時上限。明確指定本次新桌面，不允許空值或沿用父程序桌面。不授予任何額外權限。啟動失敗就報錯，仍僅限原先核准的初始化錯誤與空磁碟可改用一次性帳戶。
- F148 維持獨立視窗站。在 `Candidate.cs` 另以 [OpenWindowStationW](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-openwindowstationw) 試開執行機視窗站，僅要求讀取屬性的權限，立即關閉。不得連接到該站、列舉桌面、讀取視窗資訊或改變權限。`TrialTrace` 只記成功或錯誤碼。這項觀察來自另一個測試身分，不能代替 F149、F150。以 `TrialTraceTests` 核對格式、執行全套測試和 Windows build，核對失敗後的清理與原有判準。

### 單獨驗證新程序與執行緒的初始存取範圍

- [Windows build 52339245347](https://github.com/cct08311github/fast-files/actions/runs/52339245347/job/161878007507) 的 `c65ee4c` 在 F149、F150 建立受限程序時均回傳錯誤 5。即使觀察表沒有不符，兩案仍在中途失敗。F148 成功，臨時帳戶試開 WinSta0 讀取屬性回傳錯誤 5。該帳戶與設定檔已清理完畢。
- 恢復使用 CreateProcessAsUserW。只有 F149、F150 在建立全新測試程序與主執行緒時，明確指定僅本身身分與系統的存取描述，沿用新桌面的不可繼承設定及一般完整性。依 [Windows 程序安全說明](https://learn.microsoft.com/en-us/windows/win32/procthread/process-security-and-access-rights) 分開驗證預設存取的影響。這是實驗，尚未確定初始化錯誤原因。只用已降權副本，不能更改執行機原有的程序、權杖、桌面或視窗站。
- 在 `RecycleContextFacts.Station.cs` 僅於建立期間提供存取描述，`Desktop.cs` 核對目標，`Process.cs` 在受限副本的身分下檢查視窗站讀取權，不記名稱。F148 保留原啟動與清理檢查。因一般帳戶的視窗站讀取已受阻，F149、F150 不再建立無法使用的帳戶。啟動失敗、缺少任何執行證據仍須失敗。F163、F164 核對隔離物件的存取描述存在並可釋放，執行全套測試與 Windows build。

### 測試副本新建的同步物件

- [Windows build 52342376456](https://github.com/cct08311github/fast-files/actions/runs/52342376456/job/161888776866) 的 `70cbaec` 跑齊 164 組、462 案。F148 和隔離桌面測試通過。F149、F150 的降權副本能讀取視窗站，明確指定新程序與主執行緒的存取範圍後仍以 `0xC0000142` 結束。兩者都沒有建立樣本的證據。
- [同步物件](https://learn.microsoft.com/en-us/windows/win32/sync/synchronization-object-security-and-access-rights)預設依建立者的權杖決定存取範圍。先查降權副本能否重新開啟自己剛建立的本機事件。使用單次隨機名稱，遇到同名就停止，結束即關閉，不向其他程序送訊號。
- 僅在本庫指定的 Windows build 工作，F149、F150 的第二份降權副本初始化時，為這份副本之後新建的物件限定[預設存取清單](https://learn.microsoft.com/en-us/windows/win32/api/winnt/ns-winnt-token_default_dacl)，只列本身與系統。拒絕空白、不完整或含拒絕條目的來源，不能移除既有拒絕限制。這不改變任何既有物件的權限。不得改動父程序、第一份副本、配對權杖、帳戶或視窗站。F148 保留原路徑。
- 在 `RecycleContextFacts.Process.cs` 和 `RecycleContextFacts.Defaults.cs` 核對身分、讀回新清單、比對原本兩份清單未變。副本須能重新開啟另一個新事件。只記成功與否，不記身分和名稱。讀回、隔離或一般權限檢查失敗時在建立磁碟前停止。以 `TrialAccountTests` 核對 `TrialAccountGate` 對錯誤工作和清單長度的拒絕，跑完整測試與 Windows build。啟動與實際回收仍分開判定。

### 定位送出前停止的步驟

- [Windows build 52345710581](https://github.com/cct08311github/fast-files/actions/runs/52345710581/job/161900150155) 的 `f454100` 跑齊 164 組、462 案。F149、F150 均已由同一人的降權副本通過啟動、一般權限、新磁碟與空回收筒檢查，均在取得候選確認記號前停止。測試事件在設定新物件預設值前後都能重開。只證明這次能啟動，不能從事件測試推論初始化失敗的唯一原因。F148 已以一般帳戶通過並清理。
- 在 `RecycleContextFacts.Process.cs`、`Desktop.cs` 將上節的副本初始化、新程序與執行緒設定同樣用於 F148，仍使用獨立非互動視窗站。只有原本允許的初始化錯誤且磁碟未用時才能嘗試一次一般帳戶。候選不符、系統拒絕或無法確認時不得改用另一身分。保留所有隔離、候選與操作判準。
- 在 `Candidate.cs` 與 `Operation.cs` 以 `TrialTrace` 記下建目錄、樣本寫入、列舉、候選檢查、再次核對的進度。失敗時只容許固定步驟、已取得的候選狀態及數值錯誤碼，不記錄路徑、名稱、身分或例外文字。紀錄失敗不能使測試通過，不能使操作重試。用 `TrialTraceTests` 核對輸出格式和不明欄位，重跑全套及 Windows build。只用本次自建樣本，不變更任何既有權限或政策。

### 分辨新目錄的拒絕原因

- [Windows build 52349659227](https://github.com/cct08311github/fast-files/actions/runs/52349659227/job/161913759811) 的 `5397d3d` 三個降權副本都成功啟動，沒有建立臨時帳戶。F148 能建立、寫入及列舉樣本，但沒有取得候選觀察資料，不能推斷系統政策的值。F149、F150 核對新目錄時失敗，尚未送出操作。
- 在 `RecycleContextFacts.Candidate.cs`、`Operation.cs` 僅於上述失敗時由新檔 `RecycleContextFacts.Folder.cs` 做一次唯讀查證。沿用 `WindowsFiles`，只查已驗證磁碟上剛建立的測試目錄。區分裝置對應、NTFS、固定磁碟、檔案身分、三種最終路徑、第二次開啟、時間或屬性變化。只讀回把手資料，拒絕重解析，不跟隨傳回的名稱，不從字串推定通過。
- `TrialTrace.cs` 只傳遞固定欄位的比對結果與系統狀態碼。`TrialTraceTests.cs` 檢查路徑不符、未取得、系統錯誤與相符能分開。查證不重試檔案操作、不改權限，不能改變原本的失敗判定。正式程式與 `FixedDirectory` 不變。重跑本機、Linux 及完整 Windows build。

### 查證同一人降權後的磁碟機對應

- [Windows build 52352824428](https://github.com/cct08311github/fast-files/actions/runs/52352824428/job/161924627135) 的 `22b72eb` 在 F148、F149、F150 均已由一般完整性的副本核對新磁碟，未收到取消。三案查詢測試磁碟機代號時，`QueryDosDeviceW` 均傳回錯誤 5，尚未驗證實際回收。這與先前另一帳戶的視窗站讀取遭拒是兩種檢查。
- [磁碟機名稱](https://learn.microsoft.com/en-us/windows/win32/fileio/defining-an-ms-dos-device-name)可以因登入工作階段不同而有不同對應。依舊必須查詢目前的對應。不得另設磁碟代號、直接假定全域對應、把目錄路徑交由提升權限的程序判定，或用父程序的結果授權子程序操作。
- `RecycleContextFacts.Process.cs` 在沒有配對權杖時，使用 [SaferCreateLevel](https://learn.microsoft.com/en-us/windows/win32/api/winsafer/nf-winsafer-safercreatelevel) 開啟系統的一般使用者層級，以 [SaferComputeTokenFromLevel](https://learn.microsoft.com/en-us/windows/win32/api/winsafer/nf-winsafer-safercomputetokenfromlevel) 衍生同一人的受限副本。只使用 `SAFER_LEVELID_NORMALUSER`，不寫入政策，沿用停用額外特權及只調降完整性等級的檢查。父子程序都要拒絕管理員與進階使用者角色。維持 F123 原測試。
- 父程序與子程序各自唯讀查詢本次磁碟代號，紀錄是否可查與系統錯誤碼，不記名稱。只使用測試執行檔、隔離磁碟與自建樣本。任一核對失敗不能進行檔案操作。無法建立受限副本時不得拿原身分代跑，不修改既有權限。執行全套測試與 Windows build，三案均需各自核對對應和原有見證。

### 分開比對測試磁碟的代號與磁碟區名稱

- [Windows 主檢查 52356917980](https://github.com/cct08311github/fast-files/actions/runs/52356917980/job/161938706953) 的 `eefe1c8` 共 5,032 項，5,028 項通過，3 項失敗，1 項留給 [Release 量測及獨立封裝](https://github.com/cct08311github/fast-files/actions/runs/52356917980/job/161938706418)並通過。F123 的受限副本未提升。F148 至 F150 的 Normal User 副本都未通過同一人、未提升及一般角色的聯合檢查，沒有進到測試磁碟。現有結果不能指出其中哪一項不符。
- `RecycleContextFacts.Process.cs` 在沒有配對權杖時，恢復 F123 及 `22b72eb` 已實測的 [CreateRestrictedToken](https://learn.microsoft.com/en-us/windows/win32/api/securitybaseapi/nf-securitybaseapi-createrestrictedtoken) 方式。沿用完整性與角色檢查，記錄各項是否符合。保留兩份副本及父程序未變的核對。無法確認就失敗，不能只靠層級名稱判定權限。
- 在 `RecycleContextFacts.Folder.cs` 以 [QueryDosDeviceW](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-querydosdevicew) 分別查本次隔離磁碟的代號與磁碟區 GUID，與已核對的根目錄把手比對。只比較第一筆對應。父程序、以降權副本身分進行的唯讀觀察、子程序分開記錄，不傳遞裝置名稱或把手，不能以任一結果代替另一個。代號仍須通過正式程式的檢查。磁碟區名稱沒有對應、兩者不同或任一必要檢查失敗均不得操作樣本，也不能改用別的帳戶重試。
- `TrialTrace.cs` 只增加數值觀察，以 `TrialTraceTests` 核對錯誤碼及固定欄位。不得更動既有權限、磁碟對應或正式程式。執行本機全套、Windows build、獨立封裝與 ZIP 量測，F148 至 F150 的操作見證和獨立讀回仍須全部通過。

### F148 啟動前的磁碟查詢

- [Windows 主檢查 52361339399](https://github.com/cct08311github/fast-files/actions/runs/52361339399/job/161953796070) 的 `d4457d9` 跑齊 164 組、462 案。F148 至 F150 的受限副本均已通過身分、一般完整性及角色檢查。父程序的代號與磁碟區查詢均相符，同一程序使用降權副本時兩項都回傳拒絕存取（5），無法啟動驗收。三案均未啟動子程序、未建立樣本。[獨立封裝及 ZIP 量測](https://github.com/cct08311github/fast-files/actions/runs/52361339399/job/161953796660)通過。
- `TrialAccountGate.cs` 將「尚未啟動」與任何程序結束碼分開。只在 F148 的非互動視窗站測試，父程序兩項皆相符，而受限副本啟動前兩項皆回傳錯誤 5、沒有啟動過子程序、仍為指定工作且測試磁碟未使用，才由一次性一般帳戶執行。單邊拒絕、名稱不符、查不到、已有執行結果均不能走這條路。已啟動過的程序維持原有初始化錯誤限制。F149 與 F150 仍須完整檢查，無法使用顯示站的帳戶不執行這兩案。
- `RecycleContextFacts.Process.cs` 重新核對兩個掛載位置、代號與磁碟區，再確認無樣本。新程序使用新的隨機名稱，先以自身權限核對原來的身分、角色與磁碟要求，再自行查證代號和磁碟區。舊程序的查詢結果不能授權操作。不得改動既有權限、切換桌面或操作其他帳戶。`RecycleContextFacts.Account.cs` 在建立前也要核對固定測試及工作，沿用原有的設定檔與帳戶清理檢查。
- `TrialAccountTests` 核對混合錯誤、任意結束碼、工作不符、已有樣本、無法完整列舉時一律拒絕。執行全套測試、Windows build 及獨立封裝。F148 須有候選、取消、換檔、換目錄、獨立讀回和清理的全部證據。任何失敗仍須如實回報。

- [Windows 主檢查 52365544111](https://github.com/cct08311github/fast-files/actions/runs/52365544111/job/161968177063) 在 `8948963` 執行 5,034 項，5,031 項通過，F149 與 F150 失敗，另 1 項 [ZIP 量測](https://github.com/cct08311github/fast-files/actions/runs/52365544111/job/161968176264)在 Release 通過。164 組、462 案都有紀錄，必須同時核對測試結束碼與各案見證。
  - F148 首次啟動前的兩項查詢均遭拒。重新確認新磁碟未使用後，臨時一般帳戶自行核對代號與磁碟區，空檔案、具名資料流、取消、換檔、換目錄及父程序讀回都相符。帳戶及設定檔已清除。
  - F149、F150 的降權副本仍無法查詢代號與磁碟區。F148 的臨時帳戶嘗試讀取顯示站屬性時也遭拒。這些查詢都回傳錯誤 5。兩項回收作業均未送出。自建視窗測試通過仍不足以證明系統警告可見。

### 容量警告的再次確認

- F150 讀回大型樣本需要時間。核對前與核對後，`RecycleContextFacts.Warning.cs` 都必須從原來的視窗重新找一次。兩次都要有本次檔名、容量原因、永久刪除字樣，以及同一程序內唯一可見且啟用的否定按鈕。文字或狀態讀不到、視窗不明、檢查結束都不操作。
- 用 [IUIAutomation::CompareElements](https://learn.microsoft.com/en-us/windows/win32/api/uiautomationclient/nf-uiautomationclient-iuiautomation-compareelements) 分別比對兩次的視窗元素及按鈕元素。否定按鈕的文字也要一致，呼叫前再查擁有者、可見性和啟用狀態。無法證實同一個警告就失敗，不改找別的按鈕。各次取得的介面分別釋放，不記錄視窗文字。
- 以 `TrialWarningTextTests` 模擬按鈕重複、資料不明、程序不同、標題或提示缺漏和控制項變動。重跑回收相關與全套測試。這些檢查不操作磁碟，也不能代替 F148 到 F150。
- Windows F156 單獨檢查讀取警告的介面。只在一次性 Windows 執行機，以 `NewDesktop` 建立不切換到前景的測試桌面，讓新的視窗執行緒及[獨立的 UI Automation 執行緒](https://learn.microsoft.com/en-us/windows/win32/winauto/uiauto-threading)在該桌面測試。只讀取自己建立的視窗把手，核對同一個視窗、文字相同的另一個視窗、兩個否定按鈕和一般詢問。逾時或無法分辨都算失敗。
- F156 不呼叫按鈕、不觸發 Shell 操作，不改權限、不操作檔案或使用者桌面。測試結束後關閉自建的視窗與桌面。這項檢查不判定一般權限、容量或實際回收結果。
- `f430204` 的 [Windows 主檢查](https://github.com/cct08311github/fast-files/actions/runs/52283117984/job/161687988053) 在第一次查詢測試桌面名稱時停止，尚未核對警告。原來的判斷沒有區分讀取失敗與傳回格式不符。
- `RecycleContextFacts.Desktop.cs` 在 F156 新建測試桌面的把手上要求[建立視窗與讀取桌面物件](https://learn.microsoft.com/en-us/windows/win32/winstation/desktop-security-and-access-rights)，仍使用預設安全描述元。以 [GetUserObjectInformationW](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getuserobjectinformationw) 查名稱，區分系統錯誤與長度或終止字元異常。兩條執行緒都必須核對本次完整名稱才可繼續。失敗只記錄錯誤碼或步驟，不輸出名稱、視窗文字或畫面。
- `RecycleContextFacts.Warning.cs` 和 `RecycleContextFacts.Dialog.cs` 區分讀取失敗及取得控制項後拒絕選擇的結果。F156 的兩個反例都必須確實走到選擇步驟，無法取得視窗、子項目或屬性不算通過。跑回收測試、全套測試和 Windows build，保留 F148 至 F150 的獨立判定。

- [Windows build 52286619790](https://github.com/cct08311github/fast-files/actions/runs/52286619790/job/161699577063) 在 `bbd95a7` 執行 F156。兩次讀取辨識為同一個視窗和按鈕，同文的另一個視窗辨識為不同，雙按鈕與一般詢問也都拒絕。四項相符。F148 至 F150 仍在一般權限條件停止，沒有建立回收測試磁碟。

### 在自建視窗驗證取消

- F159 沿用 F156 的隔離桌面、視窗執行緒和 UI Automation 執行緒。F156 維持唯讀。F159 只准在測試自己的視窗上驗證 [Invoke](https://learn.microsoft.com/en-us/windows/win32/api/uiautomationclient/nf-uiautomationclient-iuiautomationinvokepattern-invoke)。不呼叫 Shell，不操作檔案或現有視窗，不更改權限或前景桌面，不模擬鍵盤或滑鼠。
- 在 `RecycleContextFacts.Warning.cs` 讓 F150 和 F159 共用最後一次讀取、比對和取消。只接受剛才的同一個警告和同一個否定按鈕。操作已結束、文字變成一般詢問、換成同文的另一個視窗或多出否定按鈕，都應在呼叫前拒絕。讀取失敗或無法確認一律停止，不找替代按鈕。
- `RecycleContextFacts.Dialog.cs` 與 `RecycleContextFacts.Click.cs` 只能由建立視窗的執行緒用 [SetWindowSubclass](https://learn.microsoft.com/en-us/windows/win32/api/commctrl/nf-commctrl-setwindowsubclass) 計數。驗收 [BN_CLICKED](https://learn.microsoft.com/en-us/windows/win32/controls/bn-clicked) 時同時核對父視窗、子視窗和識別碼。拒絕案例不得收到通知，唯一通過的案例應恰好一次。逾時或錯誤都要關閉自建物件。更新 `FactCount.cs`，跑回收相關測試、全套測試和 Windows build。只有自建按鈕的結果，不足以通過 F150。

- [Windows build 52292114843](https://github.com/cct08311github/fast-files/actions/runs/52292114843/job/161717959557) 在 `404369f` 執行 F159。操作結束、換視窗、兩個否定按鈕及變更文字的四個情境合計收到 0 次通知。原視窗的「否」收到 1 次，父視窗、按鈕與識別碼都相符。F148 至 F150 在建立測試磁碟前停止，仍未測到系統回收。

### 同時看見幾個視窗

- F150 只有一個測試樣本。檢查大型樣本前及確認取消前，`RecycleContextFacts.Warning.cs` 各自以 [EnumThreadWindows](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-enumthreadwindows) 讀取測試子程序各執行緒的可見視窗，不列舉其他程序。保留 32 個視窗的上限，超過就停止，不取前面一部分。沒有視窗的執行緒也會回傳零，另以回呼紀錄超量。列舉是當時的觀察，無法保證之後不變。
- `TrialWarningText` 只略過可完整判讀為無關的視窗。相符的警告要恰好一個，出現兩個相符的警告、否定按鈕有歧義、或同批有無法讀取的視窗，都不能按下按鈕。兩次判讀的視窗把手、視窗元素與按鈕必須相同。保留原有的身分、文字、按鈕狀態與完成旗標檢查。每次釋放所有不用的介面，失敗不改找其他按鈕。
- `TrialWarningTextTests` 核對順序、空清單、上限與不完整的判讀。F159 在原有的測試桌面用 `RecycleContextFacts.Click.cs` 驗證兩個同文警告、無效把手與重複按鈕都沒有通知，只有一個警告及另有一般詢問時才允許原按鈕收到一次通知。不改帳戶、檔案、系統設定或回收前提。執行 `dotnet test --project tests/FastFiles.Tests` 與 Windows build。

- 在 F159 另以建立範例視窗的執行緒核對原生列舉。先檢查四個把手都在，並模擬清單只剩三個位置，核對超量記號及界限之外的哨值。四個視窗中同時有多個相符警告時不能操作。將多餘測試視窗的標題改為一般詢問後重新列舉，仍需核對原本的唯一按鈕。
- `4b111ab` 的 [Windows F159](https://github.com/cct08311github/fast-files/actions/runs/52304838520/job/161760462895) 通過上述列舉與超量檢查。操作結束、替換、重複、無法讀取和內容改變等情境共收到 0 次通知。唯一相符的原視窗「否」收到 1 次。這項測試只用自建視窗，系統警告另由 F150 驗證。

### 回呼期間與結束時的查證

- `RecycleContextFacts.Shell.cs` 只在項目排入佇列、最後一次確認身分之後，緊接著呼叫 `PerformOperations` 之前才接受操作回呼。註冊或排入佇列期間收到提前的操作回呼，或重複要求開始時，一律停止，不得進入釋放讀取把手的步驟。用假回呼驗證前提，不改 Shell 旗標。

- 依 [PostDeleteItem](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nf-shobjidl_core-ifileoperationprogresssink-postdeleteitem) 判讀單項結果。遇到成功且沒有回收物件的回報，只有再確認原檔已消失才警告可能永久刪除。來源不明、改變或仍在時不能由此推定已刪除。略過或失敗時沒有物件也不算證據。
- `TrialProgress.cs` 在單次操作結束後停止接受回呼，查詢中止狀態、取消註冊並釋放介面後再讀取最後紀錄。多餘、重入或遲到的回呼不得變成成功。若其中出現成功但沒有回收物件的回報，保留第一筆紀錄及額外的警示，交由 `RecycleReport.cs` 一起判讀。
- `RecycleContextFacts` 在查詢失敗、監測視窗或釋放介面發生例外時，也要核對上述警示。用獨立的固定記號傳給父程序，即使子程序失敗也要回報。缺少必要證據仍須失敗。不得重試、紀錄來源內容、變更權限或開放刪除。
- 用 `TrialProgressTests.cs`、`RecycleReportTests.cs` 模擬失序、重複、例外、查詢缺失與互相矛盾的回報。只用記憶體中的資料，不操作檔案。Windows 實測仍以 F148 至 F150 為準。
- `TrialProgressInteropTests.cs` 用測試程式自己的 `TrialProgress` 產生 COM 介面，依 [Windows SDK 的 IFileOperationProgressSink](https://github.com/microsoft/win32metadata/blob/main/generation/WinSDK/RecompiledIdlHeaders/um/ShObjIdl_core.h) 識別碼查詢，照介面方法的固定順序呼叫。核對來源、回收物、旗標、略過及失敗的結果碼。取消、例外、額外操作或停止後的回呼均須中止。
- 上述介面測試只傳入測試內的代號，不讀取指標內容，不呼叫 Shell。查詢及建立介面取得的參考即使失敗也要分別釋放。用下列測試指令驗收，不能代替 Windows 一般權限的實測。
- `TrialProgress.Observe` 查驗來源前就停止接受回呼，查驗完才取最後紀錄。查驗期間收到額外回呼要拒絕，不能沿用先前的成功或取消判定。若收到成功但沒有回收物件的回報，且來源證實消失，只警告一次。原來的項目紀錄仍要保留。用 `TrialProgressTests` 和 `TrialProgressInteropTests` 重現進度、重複通知和無物件的回報，核對來源檢查僅一次。只驗證測試程式，不動磁碟、權限或正式程式。

## 驗收

`dotnet restore FastFiles.slnx --locked-mode`、`dotnet build FastFiles.slnx --no-restore`、`dotnet test --project tests/FastFiles.Tests`。非 Windows 測試核對判斷與失敗路徑。Windows build 需核對事實測試數、各項實測紀錄與操作結果。未實測不可僅憑建置成功放行。

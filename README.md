# fast-files

Windows 用的快速雙窗格檔案管理程式，開發中。

開發版提供雙窗格、頁籤、排序、篩選、檔名搜尋和單檔位元組預覽。確認檔案操作後會實際建立資料夾、改名、複製、移動或覆寫檔案。覆寫無法復原。刪除尚未開放。

可以同步兩側資料夾（含子資料夾）：先列出差異，確認後才新增或覆寫，不刪除任何項目。

頁籤和所在資料夾的路徑會記在本機（可在設定關閉），說明見使用說明「記住的畫面」。

- `src/FastFiles.Core`：讀資料夾、排序、篩選、檔名索引與檔案操作，不含畫面
- `src/FastFiles.App`：畫面
- `src/FastFiles.Shell`：另外執行的小程式，負責 Windows 的右鍵選單與開啟檔案；其他公司的元件當掉時，主程式不受影響
- `tools/pack.ps1`：在 Windows 建置可下載的壓縮檔
- `tools/check-windows.ps1`：在 Windows 執行並測速

操作方式見 [使用說明](tools/使用說明.txt)。

本專案採用 [MIT 授權](LICENSE)，第三方元件的授權見 [licenses](licenses)。

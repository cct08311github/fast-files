# fast-files

Windows 用的快速雙窗格檔案管理程式，開發中。

目前是速度試作：只能瀏覽、排序、篩選與找檔案，不會改動任何檔案。

- `src/FastFiles.Core`：讀資料夾、排序、篩選、檔名索引，不含畫面
- `src/FastFiles.App`：畫面
- `src/FastFiles.Shell`：另外執行的小程式，負責 Windows 的右鍵選單與開啟檔案；其他公司的元件當掉時，主程式不受影響
- `tools/pack.ps1`：在 Windows 建置可下載的壓縮檔
- `tools/check-windows.ps1`：在 Windows 執行並測速

操作方式見 [使用說明](tools/使用說明.txt)。

本專案採用 [MIT 授權](LICENSE)，第三方元件的授權見 [licenses](licenses)。

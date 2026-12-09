# 專案交接單（等待現場實機驗證 / Pending Field Validation）

> **目前狀態**：**等待現場實機驗證（Pending Windows + HP M751 Field Validation）**  
> 本分支（`feat/windows-gatekeeper-accounting`，基於 PR #12 `refactor/hp-m751-accounting-only`）已完成所有**不依賴現場硬體**的軟體核心、API／CLI、現場診斷工具、維運手冊與自動化 CI；**外部 Windows 實機與 HP M751 現場測試交由下一位接手人員執行與回填。**

---

## 1. 已完成並驗證之軟體基線

| 模組 | 說明 | 自動化驗證狀態 |
|---|---|---|
| [linux-accounting/](linux-accounting/README.md) | Python 3.12 + FastAPI + SQLite WAL 帳本（名冊匯入／換卡、站台驗證、`scrypt`、嚴格隱私拒收、冪等事件、原子批次核銷 `verify-batch`、可負餘額結算 CSV、`backup-db` 熱備份、Docker／`systemd`／Caddy 範本） | **`pytest` 18/18 通過** + Docker 容器實測通過 |
| [windows-gatekeeper/](windows-gatekeeper/README.md) | .NET 10 LTS：`Core`（`LOCKED`/`UNLOCKED`/`DRAINING` 狀態機、SQLite Outbox、離線快取、重啟恢復、Named Pipe IPC、協調器）、`Service` 宿主骨架（目前掛載 [`DryRunNoOpPrinterGateController`](windows-gatekeeper/src/CampusPrint.Gatekeeper.Core/Engine/DryRunNoOpPrinterGateController.cs)）、`Diagnostics`（Spooler / Event 307 / 安全 ACL CLI） | **`dotnet build` 0 警告 0 錯誤**；**`dotnet test` 25/25 通過**（含真實 Named Pipe IPC 與真實 FastAPI HTTP E2E） |
| [.github/workflows/ci.yml](.github/workflows/ci.yml) | GitHub Actions CI（`ubuntu-latest` 全套測試 + `windows-latest` 打包免裝 .NET SDK 的診斷工具） | **CI 雙平台通過**，提供 `windows-diagnostics-win-x64` 下載包 |
| [docs/operator_runbook.md](docs/operator_runbook.md) | Linux 帳務管理員日常操作、異常單審查、批次核銷與備份演練 SOP | 已完成與 CLI 對齊 |

---

## 2. 交接後待辦檢查清單（由接手人員執行）

請依序於**現場 Windows 測試機（含標準使用者帳號）＋ HP Color LaserJet Enterprise M751** 執行以下步驟，詳細指令與驗收表格見 [docs/field_validation_matrix.md](docs/field_validation_matrix.md)：

- [ ] **準備診斷工具包**：從 GitHub Actions 最新成功執行的 CI 下載 `windows-diagnostics-win-x64` Artifact（或於開發機依 [README.md](README.md) 第 5.3 節自行 `dotnet publish`）。
- [ ] **環境唯讀檢查**：執行 [windows-gatekeeper/scripts/verify-field-prereqs.ps1](windows-gatekeeper/scripts/verify-field-prereqs.ps1)，確認印表機佇列名稱、帳號權限、`PrintService/Operational` 日誌與 Linux 網路連通性。
- [ ] **Matrix A（計數與出紙量核對）**：執行 [windows-gatekeeper/scripts/run-matrix-a-capture.ps1](windows-gatekeeper/scripts/run-matrix-a-capture.ps1) 完成 A1–A6（Word／Chrome／PDF、單雙面、多份、彩黑、取消、卡紙），人工清點實際出紙張數並填入 `comparison.csv`。**不可未經實測即假設 `TotalPages × dmCopies` 等於實際印量。**
- [ ] **Matrix B（標準使用者 ACL 攔截與繞過路徑）**：依序執行 `acl inspect` → `acl backup` → `acl test-lock --dry-run` → `--apply`（`remove-allow`／`deny-sid`）測試 B1–B6，測完**務必立刻執行 `acl restore --apply`** 並二次 `acl inspect` 確認 SDDL 與備份 SHA-256 一致。**未實測通過前，不得把定期刷新 ACL 或事後刪工作視為可靠攔截。**
- [ ] **Matrix C（兩人切換／斷線補傳／負餘額續印）**：於現場環境復驗兩人交接 `DRAINING`、Linux 斷線時離線快取放行與復線補傳、以及負餘額允許列印。
- [ ] **外部業務與硬體規格確認**：
  - 取得系辦正式學生／NFC 名冊 CSV 格式（比對 [samples/sample_roster.csv](samples/sample_roster.csv)）。
  - 確認現場 NFC 讀卡機介面（USB HID 模擬鍵盤 vs. PC/SC）。**此項必須在撰寫 `KioskUi` 之前決定**，見第 3 節安全風險。
  - 取得校方核准的計費單位、黑白／彩色費率（`policy_version`）與學期起迄邊界。
- [ ] **Matrix C 新增項目 C4–C7**：DRAINING 卡住自動解除、停用站台立即生效、錯卡不影響使用中學生、連續錯卡冷卻（2026-12 審閱後新增，僅在開發環境驗證過）。
- [ ] **接續實作並部署上線**：
  - 依 Matrix B 結果於 [CampusPrint.Gatekeeper.Service](windows-gatekeeper/src/CampusPrint.Gatekeeper.Service/Program.cs) 替換 `DryRunNoOpPrinterGateController`，接上真實 `IPrinterGateController` 與 Spooler/Event 307 追蹤。
  - 建立標準使用者桌面 `KioskUi`（透過 [`NamedPipeIpcClient`](windows-gatekeeper/src/CampusPrint.Gatekeeper.Core/Ipc/NamedPipeIpcClient.cs) 連線服務），並以 NTFS ACL 鎖定站台金鑰與本機 SQLite。
  - 依 [docs/operator_runbook.md](docs/operator_runbook.md) 部署 Linux 正式服務（`systemd` + TLS + 每日熱備份）。

---

## 3. 已知風險與尚未定案的設計決策

- **卡號可被冒用（需在寫 `KioskUi` 前定案）**：目前設計是標準使用者權限的 UI 讀卡後，經 Named Pipe 把 `card_uid` 送給 Service。站台上任何以互動使用者身分執行的程式都能送出 `unlock` 請求，**知道他人卡號（卡號並非秘密）即可冒用其身分列印並由對方付費**。已加上錯卡節流（`MaxFailedUnlockAttempts`），只能減緩猜號，無法防冒用。建議方向：讀卡機採 PC/SC，由 Service（SYSTEM）直接讀卡，UI 只負責顯示；若現場只能用 HID 鍵盤模擬，需另行評估（例如 UI 程式簽章／路徑驗證、或加 PIN）。
- **DRAINING 逾時與長工作**：`DrainStallTimeout` 以「最後一次遙測更新」計時。正式的 Spooler 追蹤器必須在列印進度變化時持續回報，否則數百頁的正常長工作可能被誤判為卡住（見 Matrix C4）。
- **現場 PowerShell 腳本**：`verify-field-prereqs.ps1`、`run-matrix-a-capture.ps1` 尚未在真實 Windows 上執行過（CI 只做建置），首次現場使用可能需小幅修正。

---

## 4. Repo 以外的交接事項（由交付人填寫，勿寫入任何密碼或金鑰）

| 項目 | 內容 |
|---|---|
| 專案負責人／交付人 | |
| 接手人 | |
| 系辦／校方窗口（名冊、費率、學期） | |
| 現場測試機位置與管理員帳號申請方式 | |
| 私有 repo 存取權限（是否已加入 collaborator） | ☐ 已開通 |
| Linux 主機位置與登入方式 | |
| 站台 API 金鑰交付管道（僅限安全管道，不得進 Git／聊天截圖） | |

---

## 5. 現場實測結果回填表（Sign-off）

> 接手人員完成實機驗證後，請將結果填入下表並連同去識別化 `comparison.csv` 留存於團隊紀錄（勿將真實學生資料或明文金鑰推入 Git）：

| 欄位 | 填寫內容 |
|---|---|
| 測試日期／時間 | `YYYY-MM-DD HH:MM` |
| 測試人員 | |
| Windows 版本與使用者權限 | `Windows 10/11 ... (Standard User / Admin)` |
| 測試用 HP 驅動名稱與版本 | |
| HP M751 韌體與安裝儲存裝置 | |
| Matrix A 結論（可用計數欄位／需拆黑白彩色佇列嗎？） | `PASS / FAIL — 備註：` |
| Matrix B 結論（`remove-allow` / `deny-sid` / 繞過路徑阻擋） | `PASS / FAIL — 備註：` |
| Matrix C 結論（C1–C7：兩人切換 / 斷線補傳 / 負餘額 / 卡住解除 / 停用站台 / 錯卡） | `PASS / FAIL — 備註：` |
| 卡號冒用風險之處理方式（PC/SC 或其他） | |
| 是否同意進入 P1（實作正式服務攔截層）？ | `GO / NO-GO` |

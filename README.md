# Campus Print Gatekeeper & Accounting（交接與架構手冊）

> **以此分支為準**：`feat/windows-gatekeeper-accounting`（基於 PR #12 `refactor/hp-m751-accounting-only` 延伸實作）。預設分支 `main` 仍是舊設計（PostgreSQL / Linux 收件閘道），**請勿以 `main` 的文件或程式為依據**；入口為本分支的 draft PR。  
> **目標印表機**：HP Color LaserJet Enterprise M751（先前觀測裝置識別碼 `094957`，請於現場複核）。  
> **目前階段**：**等待現場實機驗證（Pending Windows + HP M751 Field Validation）** — 軟體核心、診斷工具、維運手冊與 CI 皆已完成並自動驗證通過；**外部實測交由下一位接手人員處理，請先看 [HANDOFF.md](HANDOFF.md)。**

---

## 1. 系統架構總覽

本系統將**列印資料路徑**與**帳務管理路徑**徹底分離：

```text
[公用 Windows 站台 (標準使用者帳號，非管理員)]
  ├─ 刷 NFC 學生證 / 輸入識別號 ──▶ (UI) 透過本機 IPC 請求開鎖 / 查詢餘額
  └─ Gatekeeper Service (未來常駐) / GatekeeperEngine (Core 已完成)
       ├─ 狀態機：LOCKED / UNLOCKED / DRAINING（接納工作即固定綁定 session 與學號）
       ├─ 原生列印直連 ───────────────────────────────▶ [HP Color LaserJet M751]
       │                                                   (網路 ACL 只放行授權公用機)
       └─ 僅傳送帳務中繼資料 (HTTPS JSON + Bearer Token)
            ├─ 離線時改由 SQLite cached_roster 驗證放行
            └─ Outbox 持久化 event_uid，恢復連線後補傳
                        │
                        ▼
[Linux Accounting Core (`linux-accounting/` — Python 3.12 + FastAPI + SQLite WAL)]
  ├─ /api/v1/sessions/authorize   (查名冊與餘額；負餘額照樣放行)
  ├─ /api/v1/roster/snapshot      (同步學生與 NFC 卡號快取)
  ├─ /api/v1/usage-events         (冪等接收原始計數；不收檔名、不自動入帳)
  ├─ /api/v1/stations/heartbeat   (回報鎖狀態與待補傳筆數)
  └─ 維運 CLI：名冊匯入、核銷入帳 (verify-event)、結算 CSV、WAL 熱備份
```

---

## 2. 交接必守紅線（Non-Negotiable Invariants）

詳細規則亦載於 [AGENTS.md](AGENTS.md) 與 [docs/architecture_decisions.md](docs/architecture_decisions.md)：

1. **Linux 嚴格僅收帳務中繼資料**：絕不接收、暫存、解析、雜湊或轉送列印檔案、文件名稱（`JOB_INFO_2W.pDocument` / Event ID 307 `<Param2>`）或 spool 內容；FastAPI 請求模型強制 `extra="forbid"`（違規回 HTTP `422`）。
2. **`student_id` 為不可變帳務主鍵**：NFC 卡號與歷史換卡紀錄存於 `student_cards`，換卡僅停用舊卡並綁定新卡，保留該學號全部歷史帳務。
3. **負餘額允許列印，絕不阻擋**：免費額度僅為結算基準，餘額為 `0` 或負數時 `/authorize` 與離線快取仍放行（`allowed=true`），超印由校方事後結算追繳。
4. **原始計數不直接當作確定費用**：Windows 回傳的原始欄位（`raw_total_pages`、`raw_pages_printed`、`raw_dm_copies`、`raw_event307_pages`）先存入 `raw_print_events`（`PENDING_VERIFICATION` / `EXCEPTION_REVIEW`），必須經人工或核准規則執行 `verify-event` 才進入 `confirmed_charges`。
5. **不得預設 `TotalPages × dmCopies` 等於實際出紙量**：驅動在多份、雙面、取消與卡紙下的回報差異須先以 Matrix A 實測確認。
6. **離線延續與冪等重啟安全**：Linux 離線時可依本地 `cached_roster` 刷卡；`event_uid` 於工作接納時一次產生並持久化於 SQLite，重送、斷線補傳與重啟恢復（`INTERRUPTED_BY_RESTART`）皆沿用同一 `event_uid`。
7. **未實測前不宣稱 ACL／刪工作為可靠攔截**：在完成真實 Windows 標準使用者與 HP M751 的 Matrix B 實測前，不可假設定期刷新 ACL 或事後刪工作能百分之百阻擋未授權列印。

---

## 3. 倉庫目錄導覽

| 路徑 | 狀態 | 說明 |
|---|---|---|
| [HANDOFF.md](HANDOFF.md) | **交接入口** | 軟體基線總結、現場實測待辦清單與實機驗證 Sign-off 回填表 |
| [linux-accounting/](linux-accounting/README.md) | **現役實作** | Python 3.12 + FastAPI + SQLite WAL 帳本核心、API、維運／批次核銷 CLI、`systemd`/Caddy/備份腳本與選配 Dockerfile |
| [windows-gatekeeper/](windows-gatekeeper/README.md) | **現役實作** | .NET 10 LTS：`Core`（狀態機、SQLite Outbox、同步、Named Pipe IPC 與協作器）、`Service`（Windows Service 宿主骨架，待接實測閘門）、`Diagnostics`（Spooler/Event 307/安全 ACL 工具）、xUnit 測試與 PowerShell 輔助腳本 |
| [docs/architecture_decisions.md](docs/architecture_decisions.md) | **現役文件** | 從 PR #12 延伸至 Windows Gatekeeper 的架構決策與不變量 |
| [docs/field_validation_matrix.md](docs/field_validation_matrix.md) | **現役文件** | Windows + HP M751 現場測試指令與 Matrix A / B / C 驗收矩陣 |
| [docs/operator_runbook.md](docs/operator_runbook.md) | **現役文件** | Linux 帳務管理員日常維運 SOP（名冊、換卡、站台啟停、批次核銷、結算與備份還原） |
| [samples/](samples/sample_roster.csv) | **現役範本** | 合成測試名冊（`sample_roster.csv`、`sample_roster_card_replacement.csv`，不含真實個資） |
| [AGENTS.md](AGENTS.md) | **現役規範** | 專案開發與 AI 協作守則、邊界紅線與驗證指令 |
| [.github/workflows/ci.yml](.github/workflows/ci.yml) | **現役 CI** | 自動執行 `pytest`＋`.NET 10` 測試，並於 `windows-latest` 打包可下載的 `windows-diagnostics-win-x64` 執行檔 |
| [database/accounting_schema.sql](database/accounting_schema.sql) | **PR #12 基準** | PR #12 原 SQLite 帳本草稿（保留參考，勿刪除） |
| [legacy/](legacy/README.md)、[linux-gateway/](linux-gateway/README.md)、[windows-helper/](windows-helper/README.md)、`scripts/`、`database/schema.sql` | **歷史保留** | 舊版 Gateway / Helper / PostgreSQL 規格與腳本，**切勿部署或執行** |

---

## 4. 交接現況與後續作業順序

### 已完成並於開發環境自動驗證

- **Linux 帳本核心**（`pytest` **18/18 通過**）：名冊匯入／換卡／對調與衝突回滾、站台啟停與 `scrypt` 驗證、422 隱私攔截、重複事件 `200`／衝突 `409`、未核銷與已確認帳務隔離、原子化批次核銷（`verify-batch --dry-run`/執行）、負餘額放行、結算／未核銷 CSV 匯出、WAL 線上備份＋完整性檢查。
- **Windows Core + Service Skeleton + Diagnostics**（`dotnet build` **0 警告 0 錯誤**；`dotnet test` **25/25 通過**；已驗證 `win-x64` 發佈與 Linux Docker 容器實測）：`LOCKED`/`UNLOCKED`/`DRAINING` 狀態機、兩人切換排空、離線快取、持久化 `event_uid` 重啟恢復、真實 Named Pipe IPC Server/Client、週期協調器、`Gatekeeper.Service` 宿主骨架（目前掛載 [`DryRunNoOpPrinterGateController`](windows-gatekeeper/src/CampusPrint.Gatekeeper.Core/Engine/DryRunNoOpPrinterGateController.cs) 不改系統 ACL），以及跨程序對真實 FastAPI 的斷線／復線端對端測試。
- **GitHub Actions CI**：每次 push 自動執行測試並產出 `windows-diagnostics-win-x64` Artifact（內含免裝 .NET SDK 的診斷執行檔與 PowerShell 輔助腳本）。

### 接下來待接手作業（依序推進）

1. **P0 — Windows + HP M751 現場實機驗證（阻塞項，優先執行）**
   - 可直接從 GitHub Actions 下載 `windows-diagnostics-win-x64` Artifact，或在連有 HP M751 的 Windows 電腦建置並跑唯讀前置檢查（`verify-field-prereqs.ps1`）。
   - 完成 [field_validation_matrix.md](docs/field_validation_matrix.md) 的 **Matrix A**（以 `run-matrix-a-capture.ps1` 實測單雙面／多份／彩黑／取消／卡紙之實際出紙張數）與 **Matrix B**（標準使用者下測試 `acl test-lock` 的 `remove-allow` / `deny-sid` 攔截與繞過路徑，測完即 `acl restore --apply`）。
   - 向校方／系辦取得確認：正式名冊 CSV 欄位、現場 NFC 讀卡機介面（USB HID 模擬鍵盤 vs. PC/SC）、計費費率與黑白／彩色佇列規劃。
2. **P1 — 依 P0 實測結果接上真實攔截與桌面 UI**
   - 在已完成的 `CampusPrint.Gatekeeper.Service` 宿主骨架中，將 `DryRunNoOpPrinterGateController` 替換為通過 Matrix B 驗證的 `IPrinterGateController`，並接上即時 Spooler／Event 307 追蹤。
   - 建立標準使用者桌面 `KioskUi`（透過已實作的 `NamedPipeIpcClient` 連線服務，收 NFC 卡號、顯示餘額與倒數、提供「完成／立即上鎖」按鈕），並以 NTFS ACL 保護站台 API Key（`station.key`）與本機 SQLite（`C:\ProgramData\CampusPrintGatekeeper\`）。
3. **P2 — Linux 正式部署與營運化**
   - 依 Matrix A 與校方核准費率設定核銷流程（或依 [operator_runbook.md](docs/operator_runbook.md) 執行 `export-unverified-csv` → `verify-batch`）。
   - 使用 [linux-accounting/deploy/](linux-accounting/deploy/campus-print-accounting.service) 範本部署 `systemd` + TLS 反向代理（Caddy）＋每日 `backup-accounting.sh` 備份。

---

## 5. 快速指令手冊

### 5.1 開發環境驗證（Linux / Windows 開發機）

```bash
# Linux accounting 單元、API 與 CLI 測試
linux-accounting/.venv/bin/pytest -v linux-accounting/tests

# Windows Core + Diagnostics（含 net10.0-windows）建置與 xUnit + 跨端 E2E 測試
dotnet build windows-gatekeeper/CampusPrint.Gatekeeper.sln -c Release
dotnet test windows-gatekeeper/CampusPrint.Gatekeeper.sln -c Release --no-build --verbosity normal
```

### 5.2 選配 Docker 測試（快速起 Linux 帳本服務）

```bash
cd linux-accounting
docker compose up -d --build
docker compose exec accounting campus-print-accounting register-station --db /data/accounting.db --station-id win-kiosk-01 --name "Kiosk 01"
```

### 5.3 Windows 現場診斷快速指令（測試機）

```powershell
# 1. 發佈 Windows x64 診斷 CLI
cd windows-gatekeeper
dotnet publish src\CampusPrint.Gatekeeper.Diagnostics\CampusPrint.Gatekeeper.Diagnostics.csproj -c Release -r win-x64 --no-self-contained -o .\publish\diagnostics

# 2. 唯讀檢查環境（不會修改任何系統設定）
.\scripts\verify-field-prereqs.ps1 -LinuxUrl http://<Linux主機IP>:8000

# 3. Matrix A 頁數／份數擷取與併排 CSV
.\scripts\run-matrix-a-capture.ps1 -PrinterName "HP Color LaserJet M751" -DiagnosticsExe .\publish\diagnostics\CampusPrint.Gatekeeper.Diagnostics.exe

# 4. Matrix B ACL 檢視 -> 備份 -> Dry-run -> 套用測試 -> 立即還原
.\publish\diagnostics\CampusPrint.Gatekeeper.Diagnostics.exe acl inspect --printer "HP Color LaserJet M751"
.\publish\diagnostics\CampusPrint.Gatekeeper.Diagnostics.exe acl backup --printer "HP Color LaserJet M751" --backup-file .\field_data\m751_acl_backup.json
.\publish\diagnostics\CampusPrint.Gatekeeper.Diagnostics.exe acl test-lock --printer "HP Color LaserJet M751" --backup-file .\field_data\m751_acl_backup.json --mode remove-allow --target-sid WD,BU
.\publish\diagnostics\CampusPrint.Gatekeeper.Diagnostics.exe acl test-lock --printer "HP Color LaserJet M751" --backup-file .\field_data\m751_acl_backup.json --mode remove-allow --target-sid WD,BU --apply
.\publish\diagnostics\CampusPrint.Gatekeeper.Diagnostics.exe acl restore --printer "HP Color LaserJet M751" --backup-file .\field_data\m751_acl_backup.json --apply
```

---

## 6. PR #12 基準設計文件與 HP 官方參考（Baseline Reference）

- PR #12 原始架構與設計文件（作為原則與名詞對照基準）：
  - [Hardware and policy validation](docs/current_state_checklist.md)
  - [Architecture](docs/architecture.md) / [Workflow](docs/workflow.md)
  - [Data contract](docs/message_schema.md) / [Database design](docs/database_schema.md) / [SQLite draft](database/accounting_schema.sql)
  - [Security](docs/security_notes.md) / [Reconciliation states](docs/state_machine.md) / [Implementation handoff](docs/handoff_tasks.md)
  - [Legacy notes](legacy/README.md)
- HP 官方文件：
  - [HP SJA configuration](https://support.hp.com/gb-en/document/ish_7139281-5186749-16)
  - [HP SJA usage](https://support.hp.com/au-en/document/ish_4629697-7491669-16)
  - [HP FutureSmart scheduled user statistics email](https://support.hp.com/my-en/document/ish_6894626-6894815-16)

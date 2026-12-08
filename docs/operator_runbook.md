# Linux 帳務管理員操作手冊（Operator Runbook）

本手冊說明 `linux-accounting` 服務的日常維運、名冊與換卡更新、異常單審查、批次核銷、結算匯出及 WAL 熱備份與還原演練。

> **執行前提醒**：
> - 正式環境請透過 `systemd` + TLS（如 [Caddyfile.example](../linux-accounting/deploy/Caddyfile.example)）暴露 API，避免站台 Bearer Token 明文走區網。
> - 資料庫啟用 SQLite WAL 模式，**嚴禁直接用 `cp` 複製正在寫入的 `.db` 檔**；請一律使用 `backup-db` 或 [backup-accounting.sh](../linux-accounting/deploy/backup-accounting.sh)。

---

## 1. 學期初初始化與匯入

```bash
DB=/var/lib/campus-print-accounting/accounting.db

# 1. 初始化資料庫（重複執行為安全冪等）
campus-print-accounting init-db --db "$DB"

# 2. 建立學期計費區間（使用 UTC ISO-8601）
campus-print-accounting create-period \
  --db "$DB" \
  --period-id 2026-fall \
  --starts-at 2026-09-01T00:00:00Z \
  --ends-at 2027-02-01T00:00:00Z

# 3. 匯入學生與 NFC 卡號對照表（可含 status, allowance_units）
campus-print-accounting import-roster \
  --db "$DB" \
  --csv ./samples/sample_roster.csv \
  --period-id 2026-fall

# 4. 註冊公用 Windows 站台（明文 api_key 僅顯示這一次，請妥善存於站台受保護目錄）
campus-print-accounting register-station \
  --db "$DB" \
  --station-id win-kiosk-01 \
  --name "3F Print Kiosk 01"
```

---

## 2. 學生換卡、停權與補發額度

- **學生遺失換卡／復學／離校**：準備更新後 CSV（同 `student_id` 對應新 `card_uid`，離校設 `status=INACTIVE`），執行：
  ```bash
  campus-print-accounting import-roster --db "$DB" --csv ./roster_update.csv
  ```
  - 舊卡立即失效，新卡繼承同一 `student_id` 下所有的 `confirmed_charges`、`adjustments` 與餘額。
  - 若同一張卡仍 active 綁在另一位學生身上，系統會自動回滾整批匯入以防帳務錯位。
- **單純更新某學期免費額度**：
  ```bash
  campus-print-accounting import-allowances --db "$DB" --period-id 2026-fall --csv ./allowances.csv
  ```

---

## 3. 站台監控與停用

```bash
# 查看各公用 Windows 站台最後心跳、鎖定狀態、待補傳 Outbox 數量及是否逾時失聯
campus-print-accounting list-stations --db "$DB" --stale-after-minutes 10

# 若站台故障、重灌或金鑰疑洩露，立即停用（API 立刻回 HTTP 401）
campus-print-accounting deactivate-station --db "$DB" --station-id win-kiosk-01

# 若確認恢復並重發或保留金鑰後重新啟用
campus-print-accounting activate-station --db "$DB" --station-id win-kiosk-01
```

---

## 4. 審查異常事件與核銷入帳（單筆 / 批次）

> **注意**：系統不會把未經核銷的 `raw_print_events` 自動扣入 `confirmed_charges`，也不會擅自假設 `TotalPages * dmCopies` 就是實際出紙張數。

### 4.1 檢視與處理異常單（重啟中斷、衝突重複事件、未知學號）

```bash
# 列出所有尚未解決的異常紀錄
campus-print-accounting list-exceptions --db "$DB" --status OPEN

# 確認未出紙、作廢的工作 -> 拒認（狀態改 REJECTED，不扣額度，同時關閉相關 OPEN 例外）
campus-print-accounting reject-event \
  --db "$DB" \
  --event-uid <EVENT_UID> \
  --reason "Printer jam / cancelled before paper output" \
  --reviewed-by op-admin

# 若是 409 CONFLICTING_DUPLICATE_EVENT 等需純人工紀錄的例外，處理完成後關閉例外：
campus-print-accounting resolve-exception \
  --db "$DB" \
  --exception-id <EXCEPTION_ID> \
  --resolution "Confirmed duplicate log; kept original event" \
  --reviewed-by op-admin
```

### 4.2 匯出未核銷清單並進行原子化批次核銷

```bash
# 1. 匯出 PENDING_VERIFICATION 與 EXCEPTION_REVIEW（含空白審核欄：period_id, verified_units, policy_version, verified_by, action, notes）
campus-print-accounting export-unverified-csv --db "$DB" --output ./unverified_review.csv

# 2. 人工覆核填入各列 action (VERIFY / REJECT / SKIP) 與 verified_units 後，先做 dry-run 預檢（不寫入 DB）：
campus-print-accounting verify-batch \
  --db "$DB" \
  --csv ./unverified_review.csv \
  --verified-by op-admin \
  --policy-version m751-v1 \
  --dry-run

# 3. 預檢無誤後正式寫入（單一交易原子提交，任一列失敗全批回滾）
campus-print-accounting verify-batch \
  --db "$DB" \
  --csv ./unverified_review.csv \
  --verified-by op-admin \
  --policy-version m751-v1
```

---

## 5. 人工帳務調整與期末結算匯出

```bash
# 遇卡紙退費或人工補扣（units 可正可負，append-only 留稽核軌跡）
campus-print-accounting add-adjustment \
  --db "$DB" \
  --period-id 2026-fall \
  --student-id SYNTH-S001 \
  --units 5 \
  --reason "Refund for paper jam" \
  --approved-by op-admin

# 匯出學期結算 CSV（包含 confirmed_balance_units、overage_units 及尚未核銷事件計數）
campus-print-accounting export-settlement \
  --db "$DB" \
  --period-id 2026-fall \
  --output ./settlement_2026_fall.csv
```

> 結算前建議先確認該學期 `unverified_event_count` 皆已清零（`has_pending_unverified == false`），確保無遺漏未核銷作業。

---

## 6. WAL 線上熱備份與還原演練

```bash
# 使用內建線上備份指令（自動建立暫存、執行 SQLite backup API 與 PRAGMA integrity_check == ok）
campus-print-accounting backup-db \
  --db "$DB" \
  --output /var/backups/campus-print-accounting/accounting_manual.db

# 或直接排程執行腳本（預設保留 30 天）
./linux-accounting/deploy/backup-accounting.sh "$DB" /var/backups/campus-print-accounting
```

**定期還原演練步驟**：
1. 取最新備份檔到隔離測試目錄，執行 `sqlite3 <backup.db> "PRAGMA integrity_check;"` 確認回傳 `ok`。
2. 用該備份啟動測試 API 並執行 `export-settlement` 驗證帳目筆數與餘額無誤。

## 補充：審閱後新增的行為（2026-12）

- **核銷期別檢查**：`verify-event` / `verify-batch` 會拒絕把事件記入「不包含該事件 `job_accepted_at`」的期別（錯誤訊息含 `outside period`）。跨期補記請改用 `add-adjustment`。
- **`INTERRUPTED_BY_DRAIN_TIMEOUT` 事件**：站台卡在 DRAINING 超過設定時間（預設 10 分鐘無進度）時會自動上鎖，並把未完成工作以此狀態送進 `EXCEPTION_REVIEW`。請比對印表機實際出紙後再 `verify-event` 或 `reject-event`。
- **停用站台立即生效**：`deactivate-station` 後該站台即使有離線名冊快取也無法開鎖（回應 `STATION_REJECTED_HTTP_401`）；待補傳事件會保留在站台端，重新 `activate-station` 後自動補傳。
- **資料庫還原後**：站台若持有比伺服器更新的名冊版本，下次同步會自動取得完整名冊，不需手動清除站台快取。


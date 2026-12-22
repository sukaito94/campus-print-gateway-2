# Linux Accounting Core (`linux-accounting`)

Metadata-only accounting service and SQLite ledger for the Windows Gatekeeper + HP M751 printing architecture.

## Boundaries

- **Never** receives, parses, spools, stores, or accepts print documents, document filenames (`pDocument` / `DocumentName`), or spool hashes.
- Request models use strict schema validation (`extra="forbid"`) and reject document metadata with HTTP 422.
- Raw page/copy telemetry from Windows (`Spooler API` and `Event 307`) is stored verbatim in `raw_print_events` with `verification_status = 'PENDING_VERIFICATION'` (or `'EXCEPTION_REVIEW'`).
- Raw counts are **never** automatically booked as confirmed charges; charges enter `confirmed_charges` only via explicit verification (`verify-event`).
- Balances may go negative and **never** trigger print-side blocking.

## Setup (Development)

```bash
python3 -m venv .venv
.venv/bin/pip install -e ".[dev]"
.venv/bin/pytest -v
```

## CLI Quickstart

```bash
# 1. Initialize SQLite database
python -m campus_print_accounting init-db --db ./accounting.db

# 2. Register a Windows kiosk station (prints plaintext API key once)
python -m campus_print_accounting register-station --db ./accounting.db --station-id win-kiosk-01 --name "Lab Kiosk 01"

# 3. Create an accounting period
python -m campus_print_accounting create-period --db ./accounting.db --period-id 2026-fall --starts-at 2026-09-01T00:00:00Z --ends-at 2027-02-01T00:00:00Z

# 4. Import student/NFC card roster CSV (headers: student_id,card_uid[,status,allowance_units])
python -m campus_print_accounting import-roster --db ./accounting.db --csv ./roster.csv --period-id 2026-fall

# 5. Start API server
python -m campus_print_accounting serve --db ./accounting.db --host 127.0.0.1 --port 8000

# 6. Inspect unverified events, verify into confirmed_charges, and export settlement CSV
python -m campus_print_accounting list-unverified --db ./accounting.db
python -m campus_print_accounting export-unverified-csv --db ./accounting.db --output ./unverified.csv
python -m campus_print_accounting verify-event --db ./accounting.db --event-uid <UUID> --period-id 2026-fall --verified-units 4 --policy-version v1 --verified-by admin
python -m campus_print_accounting verify-batch --db ./accounting.db --csv ./unverified_reviewed.csv --verified-by admin --policy-version v1 --dry-run
python -m campus_print_accounting verify-batch --db ./accounting.db --csv ./unverified_reviewed.csv --verified-by admin --policy-version v1
python -m campus_print_accounting reject-event --db ./accounting.db --event-uid <UUID> --reason "Cancelled before output" --reviewed-by admin
python -m campus_print_accounting export-settlement --db ./accounting.db --period-id 2026-fall --output ./settlement.csv

# 7. Station monitoring, exception review, and WAL-safe online backup
python -m campus_print_accounting list-stations --db ./accounting.db --stale-after-minutes 10
python -m campus_print_accounting deactivate-station --db ./accounting.db --station-id win-kiosk-01
python -m campus_print_accounting activate-station --db ./accounting.db --station-id win-kiosk-01
python -m campus_print_accounting list-exceptions --db ./accounting.db --status OPEN
python -m campus_print_accounting resolve-exception --db ./accounting.db --exception-id 1 --resolution "Verified manually" --reviewed-by admin
python -m campus_print_accounting backup-db --db ./accounting.db --output ./backups/accounting_bak.db
```

For full day-to-day operational procedures, see [Operator Runbook](../docs/operator_runbook.md).

## Production Deployment Templates (Recommended Native systemd + TLS)

- [deploy/campus-print-accounting.service](deploy/campus-print-accounting.service): Hardened `systemd` unit bound to `127.0.0.1:8000` running as dedicated `cpg-accounting` user.
- [deploy/Caddyfile.example](deploy/Caddyfile.example): TLS reverse proxy template so station `Authorization: Bearer` tokens never cross LANs in plaintext HTTP.
- [deploy/backup-accounting.sh](deploy/backup-accounting.sh): Cron/systemd-timer script running `backup-db` (SQLite online backup + `PRAGMA integrity_check`) with retention cleanup.

## Optional Container Testing (Docker)

Docker is **not required** for production, but [Dockerfile](Dockerfile) and [docker-compose.yml](docker-compose.yml) are provided for reproducible local/container testing:

```bash
cd linux-accounting
docker compose up -d --build
docker compose exec accounting campus-print-accounting register-station --db /data/accounting.db --station-id win-kiosk-01 --name "Lab Kiosk 01"
```


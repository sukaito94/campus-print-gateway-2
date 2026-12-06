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
python -m campus_print_accounting verify-event --db ./accounting.db --event-uid <UUID> --period-id 2026-fall --verified-units 4 --policy-version v1 --verified-by admin
python -m campus_print_accounting export-settlement --db ./accounting.db --period-id 2026-fall --output ./settlement.csv
```
